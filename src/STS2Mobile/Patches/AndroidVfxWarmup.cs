using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;

namespace STS2Mobile.Patches;

// Draws each preloaded effect's materials once, off-screen, so the GPU builds their pipelines
// before they're needed.
//
// Godot builds the GPU pipeline for a canvas shader, blend mode and draw kind the first time it is
// drawn, and the frame waits for it (renderer_canvas_render_rd: one ubershader pass, so it always
// waits). An effect's first appearance mid-fight (playing a card the first time) stutters by that
// much. Pipelines persist on disk (android-pipeline-cache-save.patch), which makes rebuilding them
// fast, but each start still creates them once.
//
// Running an effect scene could have side effects (its scripts), so the scenes aren't instanced.
// Instead each loaded VFX scene's state (SceneState) is read for the materials, particle process
// materials and textures its nodes use, and plain stand-ins with the same materials (a particle
// emitter for particle nodes, a sprite otherwise) are drawn in a tiny SubViewport for two frames.
// This runs after the game's loads complete (menu, then each run and room), a few scenes per
// frame, and only once per scene and start.
internal static class AndroidVfxWarmup
{
    private const int ScenesPerFrame = 4;
    private const int FramesShown = 2;

    private static readonly ConditionalWeakTable<AssetLoadingSession, object> Seen = new();
    private static readonly HashSet<string> Warmed = new(StringComparer.Ordinal);
    private static readonly Queue<string> Pending = new();
    private static readonly List<(Node node, int frames)> Shown = new();
    private static SubViewport _viewport;
    private static bool _ticking;
    private static int _warmedCount;

    internal static void Apply(Harmony harmony)
    {
        if (!OperatingSystem.IsAndroid())
            return;
        var process = AccessTools.Method(typeof(AssetLoadingSession), nameof(AssetLoadingSession.Process))
            ?? throw new InvalidOperationException("VFX warm-up: AssetLoadingSession.Process changed.");
        harmony.Patch(process, postfix: new HarmonyMethod(PatchHelper.Method(typeof(AndroidVfxWarmup), nameof(ProcessPostfix))));
    }

    // Main thread: a game session finished; queue the VFX scenes it brought in.
    private static void ProcessPostfix(AssetLoadingSession __instance)
    {
        if (!__instance.IsCompleted || !Native.NativeAtlases.Ready || Seen.TryGetValue(__instance, out _))
            return;
        Seen.Add(__instance, null);
        try
        {
            foreach (var path in PreloadManager.Cache.GetLoadedCacheAssets())
                if (path.EndsWith(".tscn", StringComparison.Ordinal) && path.Contains("/vfx/", StringComparison.Ordinal)
                    && Warmed.Add(path))
                    Pending.Enqueue(path);
            if (Pending.Count > 0 && !_ticking && Engine.GetMainLoop() is SceneTree tree)
            {
                _ticking = true;
                tree.ProcessFrame += Tick;
            }
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[VfxWarmup] skipped: {ex.Message}");
        }
    }

    // Each frame: free stand-ins shown long enough, add the next few scenes' stand-ins.
    private static void Tick()
    {
        try
        {
            for (var i = Shown.Count - 1; i >= 0; i--)
            {
                var (node, frames) = Shown[i];
                if (frames + 1 >= FramesShown)
                {
                    node.QueueFree();
                    Shown.RemoveAt(i);
                }
                else
                    Shown[i] = (node, frames + 1);
            }
            for (var n = 0; n < ScenesPerFrame && Pending.TryDequeue(out var path); n++)
                AddStandIns(path);
            if (Pending.Count == 0 && Shown.Count == 0)
                Stop();
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[VfxWarmup] stopped: {ex.Message}");
            Stop();
        }
    }

    private static void Stop()
    {
        if (Engine.GetMainLoop() is SceneTree tree)
            tree.ProcessFrame -= Tick;
        _ticking = false;
        foreach (var (node, _) in Shown)
            node.QueueFree();
        Shown.Clear();
        PatchHelper.Log($"[VfxWarmup] {_warmedCount} effect materials drawn ahead ({Warmed.Count} scenes so far)");
    }

    // A tiny render target with the main window's 2D settings, so the pipelines match.
    private static SubViewport Viewport()
    {
        if (_viewport != null && GodotObject.IsInstanceValid(_viewport))
            return _viewport;
        var tree = (SceneTree)Engine.GetMainLoop();
        var root = tree.Root;
        _viewport = new SubViewport
        {
            Name = "SpirelinkVfxWarmup",
            Size = new Vector2I(8, 8),
            TransparentBg = root.TransparentBg,
            UseHdr2D = root.UseHdr2D,
            Msaa2D = root.Msaa2D,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
        };
        root.AddChild(_viewport);
        return _viewport;
    }

    private static void AddStandIns(string path)
    {
        if (!ResourceLoader.HasCached(path) || PreloadManager.Cache.GetScene(path) is not { } scene)
            return;
        var seenMaterials = new HashSet<ulong>();
        var holder = new Node2D();
        CollectStandIns(scene.GetState(), holder, seenMaterials, 0);
        if (holder.GetChildCount() == 0)
        {
            holder.Free();
            return;
        }
        Viewport().AddChild(holder);
        Shown.Add((holder, 0));
    }

    // One stand-in per distinct material in the scene (and its sub-scenes, a few levels deep).
    private static void CollectStandIns(SceneState state, Node2D holder, HashSet<ulong> seen, int depth)
    {
        for (var i = 0; i < state.GetNodeCount(); i++)
        {
            if (depth < 3 && state.GetNodeInstance(i) is { } sub)
                CollectStandIns(sub.GetState(), holder, seen, depth + 1);
            Material material = null, process = null;
            Texture2D texture = null;
            for (var p = 0; p < state.GetNodePropertyCount(i); p++)
            {
                var name = state.GetNodePropertyName(i, p).ToString();
                var value = state.GetNodePropertyValue(i, p);
                if (value.VariantType != Variant.Type.Object)
                    continue;
                switch (name)
                {
                    case "material": material = value.As<Material>(); break;
                    case "process_material": process = value.As<Material>(); break;
                    case "texture": texture = value.As<Texture2D>(); break;
                }
            }
            var type = state.GetNodeType(i).ToString();
            var key = ((ulong)(material?.GetInstanceId() ?? 0) * 31) ^ (process?.GetInstanceId() ?? 0) ^ (ulong)type.GetHashCode();
            if ((material == null && process == null) || !seen.Add(key))
                continue;
            CanvasItem standIn = type switch
            {
                "GPUParticles2D" => new GpuParticles2D { Amount = 1, Lifetime = 0.1, ProcessMaterial = process, Texture = texture, Emitting = true },
                "CPUParticles2D" => new CpuParticles2D { Amount = 1, Lifetime = 0.1, Texture = texture, Emitting = true },
                _ => new Sprite2D { Texture = texture ?? Placeholder() },
            };
            standIn.Material = material;
            holder.AddChild(standIn);
            _warmedCount++;
        }
    }

    private static Texture2D _placeholder;

    // A 1x1 white texture for materials on nodes without one (ColorRect, Line2D, ...).
    private static Texture2D Placeholder()
    {
        if (_placeholder != null)
            return _placeholder;
        var image = Image.CreateEmpty(1, 1, false, Image.Format.Rgba8);
        image.Fill(Colors.White);
        return _placeholder = ImageTexture.CreateFromImage(image);
    }
}
