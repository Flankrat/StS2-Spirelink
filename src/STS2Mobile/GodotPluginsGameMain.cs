using System;
using System.Runtime.InteropServices;
using Godot.NativeInterop;
using STS2Mobile;

namespace GodotPlugins.Game;

// The engine's .NET entry point for the launcher-only start.
//
// Godot starts C# by calling GodotPlugins.Game.Main.InitializeFromGameProject in the assembly
// that project.godot names (dotnet/project/assembly_name). A normal Godot game gets this class
// generated into its own assembly. The launcher's bootstrap project names STS2Mobile instead of
// the game's sts2, so the launcher starts from this class and needs no game code: the APK ships
// none, and sts2.dll is only loaded from the game the player downloaded, when the game runs (the
// game's own .pck names sts2, whose generated class is used then).
public static class Main
{
    [UnmanagedCallersOnly(EntryPoint = "godotsharp_game_main_init")]
    private static godot_bool InitializeFromGameProject(
        IntPtr godotDllHandle,
        IntPtr outManagedCallbacks,
        IntPtr unmanagedCallbacks,
        int unmanagedCallbacksSize
    )
    {
        try
        {
            // Same steps as Godot's generated version: native function table, then callbacks.
            // There are no Godot scripts in this assembly, so no script lookup is needed.
            GodotSharpBootstrap.Initialize(
                godotDllHandle,
                outManagedCallbacks,
                unmanagedCallbacks,
                unmanagedCallbacksSize
            );
            return godot_bool.True;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return godot_bool.False;
        }
    }
}
