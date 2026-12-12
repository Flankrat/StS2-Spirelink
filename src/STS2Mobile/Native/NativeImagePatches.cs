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
//  - Capture (a normal JIT launch): every patch Harmony builds for the game assembly is baked
//    into a copy of it (StaticPatchBaker). The copy and a manifest are written when asked; the
//    AOT pipeline then compiles that copy.
//  - Native run (the baked copy is loaded): methods whose exact patch set is in the manifest get
//    no runtime detour, because their precompiled bodies already contain the patches.
internal static class NativeImagePatches
{
    private static readonly object Gate = new();
    private static StaticPatchBaker _baker;
    private static int _skippedDetours;
    private static int _staleDetours;

    // Native run so far: detours skipped because compiled in, and patches missing from the image.
    internal static bool NativeRun { get; private set; }
    internal static int SkippedDetours => _skippedDetours;
    internal static int StaleDetours => _staleDetours;

    // Starts baking every Harmony patch on methods of the assembly at assemblyPath.
    internal static void StartCapture(string assemblyPath, Action<string> log)
    {
        lock (Gate)
        {
            _baker = new StaticPatchBaker(assemblyPath);
            var baker = _baker;
            StaticPatching.ReplacementBuilt = (original, key, body) =>
            {
                if (original.Module.Assembly.GetName().Name != baker.AssemblyName)
                    return;
                lock (Gate)
                {
                    if (!baker.TryBake(original, key, (MethodDefinition)body, out var reason))
                        log?.Invoke($"[Native] not baked: {StaticPatchBaker.Describe(original)}: {reason}");
                }
            };
        }
    }

    // Writes the baked assembly and its manifest; capture stays on for later patches (they are
    // reported as missing from the image by the native run).
    internal static NativeImageManifest WriteCapture(string outputAssemblyPath, string manifestPath)
    {
        lock (Gate)
        {
            if (_baker is null)
                throw new InvalidOperationException("Static patch capture was not started.");
            var patchedMvid = _baker.Write(outputAssemblyPath);
            var manifest = new NativeImageManifest
            {
                AssemblyName = _baker.AssemblyName,
                SourceMvid = _baker.SourceMvid.ToString("N"),
                PatchedMvid = patchedMvid.ToString("N"),
                SpirelinkMvid = NativeImageManifest.CurrentSpirelinkMvid,
                HarmonyMvid = NativeImageManifest.CurrentHarmonyMvid,
                Baked = _baker.Baked.Select(m => new NativeImageManifest.Method { Token = m.Token, Name = m.Name, PatchKey = m.PatchKey }).ToList(),
                Skipped = _baker.Skipped.ToList(),
            };
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
            return manifest;
        }
    }

    // For a run on the baked assembly: skip detours whose patches are compiled in.
    internal static void EnableBakedSkip(NativeImageManifest manifest, Guid loadedMvid, Action<string> log, Action onStale = null)
    {
        if (!string.Equals(manifest.PatchedMvid, loadedMvid.ToString("N"), StringComparison.OrdinalIgnoreCase))
        {
            log?.Invoke("[Native] loaded game assembly is not the baked one; runtime patching as usual.");
            return;
        }

        // Each baked method's patch set, as the set of its key's parts without assembly MVIDs:
        // baked code calls the patch methods by name, so after a Spirelink update (until the
        // image is rebuilt, from the next start) it already runs their new code, and detouring
        // on top would apply the same patches twice.
        // Keyed by method signature (StaticPatchBaker.MethodId), not by token.
        NativeRun = true;
        var baked = manifest.Baked.ToDictionary(m => m.Name, m => new HashSet<string>(KeyParts(m.PatchKey), StringComparer.Ordinal), StringComparer.Ordinal);
        StaticPatching.SkipDetour = (original, key) =>
        {
            if (original.Module.ModuleVersionId != loadedMvid)
                return false;
            if (baked.TryGetValue(StaticPatchBaker.MethodId(original), out var parts) && KeyParts(key).All(parts.Contains))
            {
                Interlocked.Increment(ref _skippedDetours);
                return true; // all of these patches (maybe more, still to come) are compiled in
            }
            if (parts is not null || IsGameMethod(original, manifest))
            {
                Interlocked.Increment(ref _staleDetours);
                // Precompiled callers won't see this patch: the image must be rebuilt.
                var missing = parts is null ? "method not baked" : "missing " + string.Join(" | ", KeyParts(key).Where(part => !parts.Contains(part)));
                log?.Invoke($"[Native] STALE: {StaticPatchBaker.Describe(original)} has a patch that isn't compiled in ({missing}); the image is rebuilt from the next start.");
                onStale?.Invoke();
            }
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
            _baker = null;
        }
    }

    private static bool IsGameMethod(MethodBase method, NativeImageManifest manifest) =>
        method.Module.Assembly.GetName().Name == manifest.AssemblyName;
}

// What a native image was built from: the patched assembly's MVID and every baked method.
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

    internal static string CurrentSpirelinkMvid => typeof(NativeImageManifest).Assembly.ManifestModule.ModuleVersionId.ToString("N");
    internal static string CurrentHarmonyMvid => typeof(HarmonyLib.Harmony).Assembly.ManifestModule.ModuleVersionId.ToString("N");

    // Made by this Spirelink + Harmony, from the game assembly with this MVID.
    internal bool MatchesCurrentBuild(string sourceMvid) =>
        string.Equals(SourceMvid, sourceMvid, StringComparison.OrdinalIgnoreCase)
        && SpirelinkMvid == CurrentSpirelinkMvid
        && HarmonyMvid == CurrentHarmonyMvid;
    public List<string> Skipped { get; set; } = new();

    internal static NativeImageManifest Read(string path) =>
        JsonSerializer.Deserialize<NativeImageManifest>(File.ReadAllText(path));

    public sealed class Method
    {
        public int Token { get; set; }
        public string Name { get; set; }
        public string PatchKey { get; set; }
    }
}
