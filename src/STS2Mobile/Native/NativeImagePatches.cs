using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using HarmonyLib;
using Mono.Cecil;

namespace STS2Mobile.Native;

// Connects Harmony to native (AOT) mode, in two roles:
//  - Capture (a normal JIT launch): every patch Harmony builds for a native-mode assembly is
//    baked into a copy of that assembly (StaticPatchBaker, one per assembly). The copies and
//    their manifests are written when asked; the AOT pipeline then compiles them.
//  - Native run (baked copies are loaded): methods whose exact patch set is in a manifest get
//    no runtime detour, because their precompiled bodies already contain the patches.
internal static class NativeImagePatches
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, StaticPatchBaker> Bakers = new(StringComparer.Ordinal);
    private static readonly HashSet<string> NativeAssemblies = new(StringComparer.Ordinal);
    private static int _skippedDetours;
    private static int _staleDetours;

    // Native run so far: detours skipped because compiled in, and patches missing from the image.
    internal static bool NativeRun { get { lock (Gate) return NativeAssemblies.Count > 0; } }
    internal static int SkippedDetours => _skippedDetours;
    internal static int StaleDetours => _staleDetours;

    // True when this assembly was loaded as a baked copy with its native code.
    internal static bool IsNative(string assemblyName)
    {
        lock (Gate)
            return NativeAssemblies.Contains(assemblyName);
    }

    // Starts baking every Harmony patch on methods of the named assemblies (copies of the files
    // in publishDir).
    internal static void StartCapture(string publishDir, IEnumerable<string> assemblyNames, Action<string> log)
    {
        lock (Gate)
        {
            Bakers.Clear();
            foreach (var name in assemblyNames)
                Bakers[name] = new StaticPatchBaker(Path.Combine(publishDir, name + ".dll"));
            StaticPatching.ReplacementBuilt = (original, key, body) =>
            {
                lock (Gate)
                {
                    if (!Bakers.TryGetValue(original.Module.Assembly.GetName().Name ?? string.Empty, out var baker))
                        return;
                    if (!baker.TryBake(original, key, (MethodDefinition)body, out var reason))
                        log?.Invoke($"[Native] not baked: {StaticPatchBaker.Describe(original)}: {reason}");
                }
            };
        }
    }

    // Writes every baked assembly and its manifest; returns the manifests.
    internal static IReadOnlyList<NativeImageManifest> WriteCapture(NativeModeFiles files)
    {
        lock (Gate)
        {
            if (Bakers.Count == 0)
                throw new InvalidOperationException("Static patch capture was not started.");
            var manifests = new List<NativeImageManifest>();
            foreach (var (name, baker) in Bakers)
            {
                var patchedMvid = baker.Write(files.CaptureAssembly(name));
                var manifest = new NativeImageManifest
                {
                    AssemblyName = name,
                    SourceMvid = baker.SourceMvid.ToString("N"),
                    PatchedMvid = patchedMvid.ToString("N"),
                    SpirelinkMvid = NativeImageManifest.CurrentSpirelinkMvid,
                    HarmonyMvid = NativeImageManifest.CurrentHarmonyMvid,
                    Baked = baker.Baked.Select(m => new NativeImageManifest.Method { Token = m.Token, Name = m.Name, PatchKey = m.PatchKey }).ToList(),
                    Skipped = baker.Skipped.ToList(),
                };
                File.WriteAllText(files.CaptureManifest(name), JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
                manifests.Add(manifest);
            }

            return manifests;
        }
    }

    // For a run on baked assemblies: skip detours whose patches are compiled in. Each manifest
    // whose baked copy is not the loaded assembly is left out (that assembly patches as usual).
    // onStale gets the name of the assembly whose method has a patch that isn't compiled in.
    internal static void EnableBakedSkip(IEnumerable<NativeImageManifest> manifests, Action<string> log, Action<string> onStale = null)
    {
        // Per native assembly: each baked method's patch set, as the set of its key's parts
        // without assembly MVIDs. Baked code calls the patch methods by name, so after a
        // Spirelink update (until the image is rebuilt, from the next start) it already runs
        // their new code, and detouring on top would apply the same patches twice.
        // Keyed by method signature (StaticPatchBaker.MethodId), not by token.
        var images = new Dictionary<string, (Guid Mvid, Dictionary<string, HashSet<string>> Baked)>(StringComparer.Ordinal);
        foreach (var manifest in manifests)
        {
            // The baked copy, if it is loaded (prefer it over a same-named original, e.g. in tests).
            var sameName = AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name == manifest.AssemblyName).ToList();
            var loaded = sameName.FirstOrDefault(a => a.ManifestModule.ModuleVersionId.ToString("N") == manifest.PatchedMvid) ?? sameName.FirstOrDefault();
            var loadedMvid = loaded?.ManifestModule.ModuleVersionId ?? Guid.Empty;
            if (!string.Equals(manifest.PatchedMvid, loadedMvid.ToString("N"), StringComparison.OrdinalIgnoreCase))
            {
                log?.Invoke($"[Native] {manifest.AssemblyName}: the loaded assembly is not the baked one; runtime patching as usual.");
                continue;
            }

            images[manifest.AssemblyName] = (loadedMvid, manifest.Baked.ToDictionary(
                m => m.Name, m => new HashSet<string>(KeyParts(m.PatchKey), StringComparer.Ordinal), StringComparer.Ordinal));
        }

        lock (Gate)
        {
            NativeAssemblies.Clear();
            NativeAssemblies.UnionWith(images.Keys);
        }
        if (images.Count == 0)
            return;

        StaticPatching.SkipDetour = (original, key) =>
        {
            if (!images.TryGetValue(original.Module.Assembly.GetName().Name ?? string.Empty, out var image)
                || original.Module.ModuleVersionId != image.Mvid)
                return false;
            if (image.Baked.TryGetValue(StaticPatchBaker.MethodId(original), out var parts) && KeyParts(key).All(parts.Contains))
            {
                Interlocked.Increment(ref _skippedDetours);
                return true; // all of these patches (maybe more, still to come) are compiled in
            }

            // A method of a native assembly with a patch that isn't compiled in: precompiled
            // callers won't see it, so the image must be rebuilt.
            Interlocked.Increment(ref _staleDetours);
            var missing = parts is null ? "method not baked" : "missing " + string.Join(" | ", KeyParts(key).Where(part => !parts.Contains(part)));
            log?.Invoke($"[Native] STALE: {StaticPatchBaker.Describe(original)} has a patch that isn't compiled in ({missing}); the image is rebuilt from the next start.");
            onStale?.Invoke(original.Module.Assembly.GetName().Name ?? string.Empty);
            return false;
        };
    }

    // A patch key's parts ("kind:method@mvid"), with the "@mvid" ends removed.
    private static IEnumerable<string> KeyParts(string key) =>
        key.Split('|').Select(part => part.LastIndexOf('@') is var at and > 0 ? part.Substring(0, at) : part);

    // Turns both roles off (tests, or when native mode is abandoned mid-launch).
    internal static void Reset()
    {
        lock (Gate)
        {
            StaticPatching.ReplacementBuilt = null;
            StaticPatching.SkipDetour = null;
            Bakers.Clear();
            NativeAssemblies.Clear();
        }
    }
}

// What a native image of one assembly was built from: the patched copy's MVID and every baked
// method.
internal sealed class NativeImageManifest
{
    public string AssemblyName { get; set; }
    public string SourceMvid { get; set; }
    public string PatchedMvid { get; set; }
    // The Spirelink and Harmony builds that made the patches: an update to either can change
    // them, so the image is only used with the same builds.
    public string SpirelinkMvid { get; set; }
    public string HarmonyMvid { get; set; }
    public List<Method> Baked { get; set; } = new();
    public List<string> Skipped { get; set; } = new();
    // Compiled unchanged (no patches baked in; see NativePlainAssemblies).
    public bool Plain { get; set; }

    internal static string CurrentSpirelinkMvid => typeof(NativeImageManifest).Assembly.ManifestModule.ModuleVersionId.ToString("N");
    internal static string CurrentHarmonyMvid => typeof(HarmonyLib.Harmony).Assembly.ManifestModule.ModuleVersionId.ToString("N");

    // Made by this Spirelink + Harmony, from the assembly with this MVID.
    internal bool MatchesCurrentBuild(string sourceMvid) =>
        string.Equals(SourceMvid, sourceMvid, StringComparison.OrdinalIgnoreCase)
        && SpirelinkMvid == CurrentSpirelinkMvid
        && HarmonyMvid == CurrentHarmonyMvid;

    internal static NativeImageManifest Read(string path) =>
        JsonSerializer.Deserialize<NativeImageManifest>(File.ReadAllText(path));

    public sealed class Method
    {
        public int Token { get; set; }
        public string Name { get; set; }
        public string PatchKey { get; set; }
    }
}
