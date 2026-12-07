using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;

namespace STS2Mobile.GameIdentityTests;

internal static partial class Program
{
    // The launcher starts with no game installed (the APK carries no game code), so the types it
    // loads before a game exists must not be tied to the game's sts2 assembly. A base type,
    // interface, field type or method signature from sts2 makes the runtime load sts2.dll as soon
    // as the type loads, which crashed the first no-game-files build (SaveSyncService held the
    // save store as the game's ISaveStore). Method bodies are allowed: they only need sts2 when
    // the method runs, which launcher-only code paths avoid.
    private static void LauncherAndCloudTypesHaveNoGameTypeLinks()
    {
        var launcherNamespaces = new[] { "STS2Mobile.Steam", "STS2Mobile.Launcher" };
        // Known launcher types that only run with a game loaded; keep this list short.
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "STS2Mobile.Launcher.LauncherModNativeError",
        };

        var path = typeof(STS2Mobile.Steam.SaveSyncService).Assembly.Location;
        using var module = ModuleDefinition.ReadModule(path);
        var problems = new List<string>();
        foreach (var type in AllTypes(module.Types))
        {
            if (!launcherNamespaces.Any(ns => type.FullName.StartsWith(ns + ".", StringComparison.Ordinal)))
                continue;
            // Steam multiplayer is the game's own network client and only ever runs inside the
            // game, after sts2.dll is loaded.
            if (type.FullName.StartsWith("STS2Mobile.Steam.Multiplayer.", StringComparison.Ordinal))
                continue;
            var owner = type.DeclaringType == null ? type.FullName : OuterMost(type).FullName;
            if (allowed.Contains(owner))
                continue;
            if (IsGameType(type.BaseType))
                problems.Add($"{type.FullName}: base {type.BaseType.FullName}");
            foreach (var i in type.Interfaces.Where(i => IsGameType(i.InterfaceType)))
                problems.Add($"{type.FullName}: implements {i.InterfaceType.FullName}");
            foreach (var f in type.Fields.Where(f => IsGameType(f.FieldType)))
                problems.Add($"{type.FullName}: field {f.Name}");
            foreach (var m in type.Methods.Where(m => IsGameType(m.ReturnType) || m.Parameters.Any(p => IsGameType(p.ParameterType))))
                problems.Add($"{type.FullName}: signature {m.Name}");
        }

        Equal(0, problems.Count,
            "Launcher/cloud types must not hold game types (they load sts2.dll before any game is installed): "
                + string.Join("; ", problems.Take(10)));
    }

    private static IEnumerable<TypeDefinition> AllTypes(IEnumerable<TypeDefinition> types)
    {
        foreach (var type in types)
        {
            yield return type;
            foreach (var nested in AllTypes(type.NestedTypes))
                yield return nested;
        }
    }

    private static TypeDefinition OuterMost(TypeDefinition type)
    {
        while (type.DeclaringType != null)
            type = type.DeclaringType;
        return type;
    }

    // True for a reference into the game's sts2 assembly, including generic arguments and arrays.
    private static bool IsGameType(TypeReference type)
    {
        switch (type)
        {
            case null:
                return false;
            case GenericInstanceType generic:
                return IsGameType(generic.ElementType) || generic.GenericArguments.Any(IsGameType);
            case TypeSpecification spec:
                return IsGameType(spec.ElementType);
            case GenericParameter:
                return false;
        }
        return type.Scope is AssemblyNameReference scope
            && string.Equals(scope.Name, "sts2", StringComparison.OrdinalIgnoreCase);
    }
}
