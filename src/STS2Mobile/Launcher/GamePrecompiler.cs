using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;

namespace STS2Mobile.Launcher;

// Compiles the game's C# code to machine code on the phone, in the background, while the game
// starts and runs.
//
// Why: Mono normally compiles each method the first time it is called (JIT). That first call
// pauses the game for a moment, which shows up as a stutter whenever something new happens.
// Asking for every method's entry point up front makes Mono compile it now, on a spare CPU
// core, so the pause has already happened by the time the game needs the method.
//
// Why this is safe: in this project's patched Mono, RuntimeMethodHandle.GetFunctionPointer only
// prepares a method (compiles it) and does not run static constructors or the method itself
// (see patches/mono/android-net9.patch, get_ftnptr_for_method).
//
// Limits: the compiled code lives in memory only, so this runs again on every game start, and
// generic code (List<T> style methods) cannot be compiled before its real types are known.
internal static class GamePrecompiler
{
    private const BindingFlags AllDeclared =
        BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic
        | BindingFlags.Instance | BindingFlags.Static;

    // How often to write a progress line to the log.
    private const int LogEveryMethods = 5000;
    // How many different failure messages to log before going quiet.
    private const int MaxLoggedFailures = 5;

    private static int _started;

    // Starts the background compile once per process. Does nothing off Android.
    internal static void StartInBackground(params Assembly[] assemblies)
    {
        if (!OperatingSystem.IsAndroid())
            return;
        if (Interlocked.Exchange(ref _started, 1) != 0)
            return;

        var thread = new Thread(() => Run(assemblies))
        {
            IsBackground = true, // never keeps the app alive on exit
            Name = "GamePrecompile",
            Priority = ThreadPriority.Lowest, // the game's own threads go first
        };
        thread.Start();
    }

    private static void Run(Assembly[] assemblies)
    {
        try
        {
            foreach (var assembly in assemblies)
            {
                if (assembly != null)
                    CompileAssembly(assembly);
            }
        }
        catch (Exception ex)
        {
            // Precompiling is an optimisation; the game works without it.
            PatchHelper.Log($"[Precompile] Stopped early: {ex.GetBaseException().Message}");
        }
    }

    private static void CompileAssembly(Assembly assembly)
    {
        var name = assembly.GetName().Name;
        // Native mode: this assembly's code is already compiled ahead of time on this phone, so
        // walking it here would only cost CPU during startup.
        if (Native.NativeImagePatches.IsNative(name))
        {
            PatchHelper.Log($"[Precompile] {name}: skipped, running on the native image");
            return;
        }

        var clock = Stopwatch.StartNew();
        int compiled = 0, skipped = 0, failed = 0;
        PatchHelper.Log($"[Precompile] {name}: starting");

        foreach (var type in LoadableTypes(assembly))
        {
            // Open generic types (Foo<T>) have no machine code until T is known.
            if (type == null || type.ContainsGenericParameters)
                continue;

            foreach (var method in DeclaredMethods(type))
            {
                if (!HasCompilableBody(method))
                {
                    skipped++;
                    continue;
                }

                try
                {
                    // Asking for the entry point is what makes Mono compile the method.
                    _ = method.MethodHandle.GetFunctionPointer();
                    compiled++;
                }
                catch (Exception ex)
                {
                    // Expected for a few methods, e.g. ones that use Windows-only libraries.
                    if (++failed <= MaxLoggedFailures)
                        PatchHelper.Log($"[Precompile] {name}: could not compile {type.FullName}.{method.Name}: {ex.GetBaseException().Message}");
                }

                if ((compiled + failed) % LogEveryMethods == 0)
                    PatchHelper.Log($"[Precompile] {name}: {compiled} methods after {clock.ElapsedMilliseconds} ms");
            }

            // Give the game's threads a chance between types.
            Thread.Yield();
        }

        PatchHelper.Log($"[Precompile] {name}: done, {compiled} compiled, {skipped} skipped, {failed} failed in {clock.ElapsedMilliseconds} ms");
    }

    // All types of the assembly; if some cannot load (missing optional libraries), the rest.
    private static Type[] LoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types ?? Array.Empty<Type>();
        }
    }

    // Methods, constructors and the static constructor declared directly on the type.
    private static MethodBase[] DeclaredMethods(Type type)
    {
        try
        {
            var methods = type.GetMethods(AllDeclared);
            var constructors = type.GetConstructors(AllDeclared);
            var all = new MethodBase[methods.Length + constructors.Length];
            methods.CopyTo(all, 0);
            constructors.CopyTo(all, methods.Length);
            return all;
        }
        catch (Exception)
        {
            return Array.Empty<MethodBase>();
        }
    }

    // True for ordinary C# methods; false for abstract, generic, native and runtime-provided ones.
    private static bool HasCompilableBody(MethodBase method)
    {
        if (method.IsAbstract || method.ContainsGenericParameters)
            return false;
        // PinvokeImpl = a call into a native library; nothing to compile, and preparing it
        // would try to load that library.
        if ((method.Attributes & MethodAttributes.PinvokeImpl) != 0)
            return false;
        var impl = method.GetMethodImplementationFlags();
        if ((impl & MethodImplAttributes.InternalCall) != 0)
            return false;
        // Only plain IL has a body the JIT can compile (delegate Invoke methods are "Runtime").
        return (impl & MethodImplAttributes.CodeTypeMask) == MethodImplAttributes.IL;
    }
}
