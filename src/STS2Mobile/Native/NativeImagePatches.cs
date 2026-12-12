using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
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
                Baked = _baker.Baked.Select(m => new NativeImageManifest.Method { Token = m.Token, Name = m.Name, PatchKey = m.PatchKey }).ToList(),
                Skipped = _baker.Skipped.ToList(),
            };
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
            return manifest;
        }
    }

    // For a run on the baked assembly: skip detours whose patches are compiled in.
    internal static void EnableBakedSkip(NativeImageManifest manifest, Guid loadedMvid, Action<string> log)
    {
        if (!string.Equals(manifest.PatchedMvid, loadedMvid.ToString("N"), StringComparison.OrdinalIgnoreCase))
        {
            log?.Invoke("[Native] loaded game assembly is not the baked one; runtime patching as usual.");
            return;
        }

        // Each baked method's patch set, as the set of its key's parts.
        var baked = manifest.Baked.ToDictionary(m => m.Token, m => new HashSet<string>(m.PatchKey.Split('|'), StringComparer.Ordinal));
        StaticPatching.SkipDetour = (original, key) =>
        {
            if (original.Module.ModuleVersionId != loadedMvid)
                return false;
            if (baked.TryGetValue(original.MetadataToken, out var parts) && key.Split('|').All(parts.Contains))
                return true; // all of these patches (maybe more, still to come) are compiled in
            if (baked.ContainsKey(original.MetadataToken) || IsGameMethod(original, manifest))
                log?.Invoke($"[Native] STALE: {StaticPatchBaker.Describe(original)} has a patch that isn't compiled in; rebuild the native image.");
            return false;
        };
    }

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
    public List<Method> Baked { get; set; } = new();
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
