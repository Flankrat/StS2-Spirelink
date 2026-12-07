using System.Linq;
using Mono.Cecil;

namespace STS2Mobile.GameIdentityTests;

internal static partial class Program
{
    // STS2Mobile is built without Godot's C# source generators, so Godot never calls overrides of
    // its virtual callbacks (_Ready, _Process, _Input, _Draw, _Notification, _EnterTree, ...) on
    // our node classes: they compile but silently never run (found on a phone, Dec 7 2026: the
    // performance overlay, phone controls, warmup background and lifecycle monitor were all dead).
    // Use the signals/events instead (Ready, TreeEntered/TreeExiting, SceneTree.ProcessFrame,
    // Draw, GuiInput, Window.FocusEntered/FocusExited). This reads STS2Mobile.dll's metadata with
    // Cecil (no game types are loaded) and fails on any override of an underscore-named virtual,
    // which in this code base only happens with Godot callbacks.
    private static void NoGodotCallbackOverrides()
    {
        var path = typeof(STS2Mobile.PatchHelper).Assembly.Location;
        using var module = ModuleDefinition.ReadModule(path);
        var found = module.GetTypes()
            .SelectMany(type => type.Methods.Select(method => (type, method)))
            .Where(pair => pair.method.IsVirtual && !pair.method.IsNewSlot && pair.method.Name.StartsWith("_"))
            .Select(pair => pair.type.FullName + "." + pair.method.Name)
            .ToList();
        True(found.Count == 0, "Godot callback overrides never run in STS2Mobile (no source generators); use signals: " + string.Join(", ", found));
    }
}
