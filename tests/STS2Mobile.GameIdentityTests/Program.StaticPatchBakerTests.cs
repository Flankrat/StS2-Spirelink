using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using HarmonyLib;
using Mono.Cecil;
using Mono.Cecil.Cil;
using STS2Mobile.Native;

namespace STS2Mobile.GameIdentityTests;

internal static partial class Program
{
    // Bakes real Harmony patches (a prefix and a postfix that reads a private field) into a
    // generated fixture assembly, loads the baked copy unpatched and checks it behaves patched.
    // Then patches the baked copy again with native-run skipping on: the patches must not apply twice.
    private static void StaticPatchBakerBakesHarmonyPatches()
    {
        var directory = Path.Combine(Path.GetTempPath(), "spirelink-bake-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var fixturePath = Path.Combine(directory, "BakeFixture.dll");
        WriteBakeFixture(fixturePath);
        var harmony = new Harmony("spirelink.tests.bake");
        try
        {
            // Capture while patching the original fixture.
            var original = Assembly.LoadFrom(fixturePath);
            NativeImagePatches.StartCapture(directory, new[] { "BakeFixture" }, message => Console.WriteLine(message));
            PatchFixture(harmony, original);
            var files = new NativeModeFiles(Path.Combine(directory, "data"));
            Directory.CreateDirectory(files.CaptureDirectory);
            var bakedPath = files.CaptureAssembly("BakeFixture");
            var manifest = NativeImagePatches.WriteCapture(files).Single();
            Require(manifest.Baked.Count == 2, $"expected 2 baked methods, got {manifest.Baked.Count}: {string.Join("; ", manifest.Skipped)}");
            Require(manifest.Skipped.Count == 0, "skipped: " + string.Join("; ", manifest.Skipped));
            // Stop capturing first: unpatching rebuilds the bodies without patches.
            NativeImagePatches.Reset();
            harmony.UnpatchAll(harmony.Id);

            // The baked copy, with no runtime patches at all, behaves patched.
            var context = new AssemblyLoadContext("baked-fixture", isCollectible: true);
            var baked = context.LoadFromAssemblyPath(bakedPath);
            Require(CallValue(baked) == 502, $"baked Value(1) = {CallValue(baked)}, expected 502");
            Require(CallName(baked) == "patched", $"baked Name() = {CallName(baked)}");

            // Native run: the same patches are recognised as compiled in and not applied again.
            NativeImagePatches.EnableBakedSkip(new[] { NativeImageManifest.Read(files.CaptureManifest("BakeFixture")) },
                message => Console.WriteLine(message));
            Require(NativeImagePatches.IsNative("BakeFixture"), "the baked fixture is not recognised as native");
            PatchFixture(harmony, baked);
            Require(CallValue(baked) == 502, $"re-patched baked Value(1) = {CallValue(baked)}, expected 502 (patch applied twice?)");
            Require(CallName(baked) == "patched", "re-patched baked Name()");
        }
        finally
        {
            harmony.UnpatchAll(harmony.Id);
            NativeImagePatches.Reset();
        }
    }

    private static void PatchFixture(Harmony harmony, Assembly fixture)
    {
        var target = fixture.GetType("BakeFixture.Target", true)!;
        // The finalizer makes Harmony wrap the body in try/catch, so exception handlers get baked too.
        harmony.Patch(target.GetMethod("Value"),
            prefix: new HarmonyMethod(typeof(Program), nameof(BakeValuePrefix)),
            postfix: new HarmonyMethod(typeof(Program), nameof(BakeValuePostfix)),
            finalizer: new HarmonyMethod(typeof(Program), nameof(BakeValueFinalizer)));
        harmony.Patch(target.GetMethod("Name"), prefix: new HarmonyMethod(typeof(Program), nameof(BakeNamePrefix)));
    }

    // Private on purpose: baked code reaches it through IgnoresAccessChecksTo.
    private static void BakeValuePrefix(out System.Collections.Generic.List<int> __state) => __state = new() { 1 };

    private static void BakeValuePostfix(ref int __result, int ___bonus, System.Collections.Generic.List<int> __state) =>
        __result += ___bonus * 100 * __state.Count;

    private static Exception BakeValueFinalizer(Exception __exception) => __exception;

    private static bool BakeNamePrefix(ref string __result)
    {
        __result = "patched";
        return false;
    }

    private static int CallValue(Assembly fixture)
    {
        var target = fixture.GetType("BakeFixture.Target", true)!;
        return (int)target.GetMethod("Value")!.Invoke(Activator.CreateInstance(target), new object[] { 1 })!;
    }

    private static string CallName(Assembly fixture) =>
        (string)fixture.GetType("BakeFixture.Target", true)!.GetMethod("Name")!.Invoke(null, null)!;

    // BakeFixture.Target { private int bonus = 5; public int Value(int x) => x + 1; public static string Name() => "orig"; }
    private static void WriteBakeFixture(string path)
    {
        var assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("BakeFixture", new Version(1, 0)), "BakeFixture", ModuleKind.Dll);
        var module = assembly.MainModule;
        var type = new TypeDefinition("BakeFixture", "Target", Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Class, module.TypeSystem.Object);
        module.Types.Add(type);
        var bonus = new FieldDefinition("bonus", Mono.Cecil.FieldAttributes.Private, module.TypeSystem.Int32);
        type.Fields.Add(bonus);

        var constructor = new MethodDefinition(".ctor", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.HideBySig
            | Mono.Cecil.MethodAttributes.SpecialName | Mono.Cecil.MethodAttributes.RTSpecialName, module.TypeSystem.Void);
        var il = constructor.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_5);
        il.Emit(OpCodes.Stfld, bonus);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, module.ImportReference(typeof(object).GetConstructor(Type.EmptyTypes)));
        il.Emit(OpCodes.Ret);
        type.Methods.Add(constructor);

        // NoInlining keeps the JIT from inlining the tiny bodies into the test's callers.
        var value = new MethodDefinition("Value", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.HideBySig, module.TypeSystem.Int32)
        { ImplAttributes = Mono.Cecil.MethodImplAttributes.NoInlining };
        value.Parameters.Add(new ParameterDefinition("x", Mono.Cecil.ParameterAttributes.None, module.TypeSystem.Int32));
        il = value.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ret);
        type.Methods.Add(value);

        var name = new MethodDefinition("Name", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static | Mono.Cecil.MethodAttributes.HideBySig, module.TypeSystem.String)
        { ImplAttributes = Mono.Cecil.MethodImplAttributes.NoInlining };
        il = name.Body.GetILProcessor();
        il.Emit(OpCodes.Ldstr, "orig");
        il.Emit(OpCodes.Ret);
        type.Methods.Add(name);

        assembly.Write(path);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
