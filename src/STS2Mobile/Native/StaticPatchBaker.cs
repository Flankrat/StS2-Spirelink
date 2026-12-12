using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MethodBody = Mono.Cecil.Cil.MethodBody;

namespace STS2Mobile.Native;

// Writes Harmony patches into a copy of a game assembly, so the patched code can be compiled to
// native code ahead of time (AOT).
//
// Why: precompiled code calls a method's precompiled body directly, so Harmony's runtime detour
// never reaches those callers. Harmony already builds a complete replacement body for every
// patched method (original IL + prefix/postfix calls + transpiler output). This class copies that
// finished body over the original method in a Cecil copy of the assembly. The copy is then
// compiled by Mono's AOT compiler, and at run time Harmony skips the detour for baked methods.
//
// The baked IL may call private patch methods in other assemblies (Spirelink's own patches), so
// the assembly gets [IgnoresAccessChecksTo("<that assembly>")], which Mono and CoreCLR honour.
internal sealed class StaticPatchBaker
{
    private const string AccessAttributeNamespace = "System.Runtime.CompilerServices";
    private const string AccessAttributeName = "IgnoresAccessChecksToAttribute";

    private readonly ModuleDefinition _target;
    private readonly string _targetName;
    // Baked methods by metadata token, with Harmony's key for the exact patch set.
    private readonly Dictionary<int, BakedMethod> _baked = new();
    // Assemblies whose members baked code uses: each gets an IgnoresAccessChecksTo entry.
    private readonly HashSet<string> _accessedAssemblies = new(StringComparer.Ordinal);
    private readonly List<string> _skipped = new();

    internal StaticPatchBaker(string assemblyPath)
    {
        // Cecil resolves referenced assemblies (System.Runtime and friends) while reading and
        // writing; on the phone they sit next to the game assembly, not in a framework folder.
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(assemblyPath)));
        // Read everything into memory so the source file can be replaced or deleted later.
        _target = ModuleDefinition.ReadModule(
            assemblyPath,
            new ReaderParameters { ReadingMode = ReadingMode.Immediate, InMemory = true, AssemblyResolver = resolver }
        );
        _targetName = _target.Assembly.Name.Name;
        SourceMvid = _target.Mvid;
    }

    internal Guid SourceMvid { get; }
    internal string AssemblyName => _targetName;
    internal IReadOnlyCollection<BakedMethod> Baked => _baked.Values;
    internal IReadOnlyList<string> Skipped => _skipped;

    // Copies one replacement body over its original. Returns false (with a reason) when the body
    // can't be baked; Harmony's runtime detour still covers such methods for JIT-compiled callers.
    internal bool TryBake(MethodBase original, string patchKey, MethodDefinition replacement, out string reason)
    {
        reason = Check(original, replacement);
        if (reason is null)
        {
            var target = _target.LookupToken(original.MetadataToken) as MethodDefinition;
            if (target is null)
                reason = "method token not found in the assembly copy";
            else
            {
                try
                {
                    // Clone into a fresh body first, so a failure leaves the original untouched.
                    target.Body = CloneBody(target, replacement);
                    _baked[original.MetadataToken] = new BakedMethod(original.MetadataToken, MethodId(original), patchKey);
                    return true;
                }
                catch (Exception ex)
                {
                    reason = $"{ex.GetType().Name}: {ex.Message}";
                }
            }
        }

        _skipped.Add($"{Describe(original)}: {reason}");
        return false;
    }

    // Writes the patched assembly with a new MVID (Mono ties an AOT image to the exact assembly
    // it was built from, so the copy must never look like the original) and returns that MVID.
    internal Guid Write(string outputPath)
    {
        AddAccessAttribute();
        _target.Mvid = Guid.NewGuid();
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var temp = outputPath + ".tmp";
        _target.Write(temp);
        File.Move(temp, outputPath, overwrite: true);
        return _target.Mvid;
    }

    private string Check(MethodBase original, MethodDefinition replacement)
    {
        if (original.Module.ModuleVersionId != SourceMvid)
            return "the loaded assembly is not the one being patched (MVID differs)";
        if (original.IsGenericMethodDefinition || original.ContainsGenericParameters
            || original.DeclaringType is { IsGenericType: true })
            return "generic methods are not baked";
        if (replacement?.Body is null)
            return "replacement has no body";
        var expectedParameters = original.GetParameters().Length + (original.IsStatic ? 0 : 1);
        if (replacement.Parameters.Count != expectedParameters)
            return $"replacement has {replacement.Parameters.Count} parameters, expected {expectedParameters}";
        return null;
    }

    // Builds a copy of the replacement body for the target method, with every type, method and
    // field reference re-pointed into the target module.
    private MethodBody CloneBody(MethodDefinition target, MethodDefinition replacement)
    {
        var source = replacement.Body;
        var body = new MethodBody(target) { InitLocals = source.InitLocals };

        foreach (var variable in source.Variables)
            body.Variables.Add(new VariableDefinition(MapType(variable.VariableType)));

        // Pass 1 copies opcodes; pass 2 fills operands (branches need the copied instructions).
        var map = new Dictionary<Instruction, Instruction>();
        foreach (var instruction in source.Instructions)
        {
            var copy = Instruction.Create(OpCodes.Nop);
            copy.OpCode = instruction.OpCode;
            map[instruction] = copy;
            body.Instructions.Add(copy);
        }

        foreach (var instruction in source.Instructions)
        {
            var operand = instruction.Operand;
            // Some emitters store ldarg/ldloc operands as plain numbers; turn them into the
            // parameter/variable objects Cecil writes.
            if (operand is IConvertible and not string)
            {
                operand = instruction.OpCode.OperandType switch
                {
                    OperandType.InlineArg or OperandType.ShortInlineArg => source.Method.Parameters[Convert.ToInt32(operand)],
                    OperandType.InlineVar or OperandType.ShortInlineVar => source.Variables[Convert.ToInt32(operand)],
                    _ => operand,
                };
            }

            map[instruction].Operand = MapOperand(operand, target, body, map);
        }

        foreach (var handler in source.ExceptionHandlers)
        {
            body.ExceptionHandlers.Add(new ExceptionHandler(handler.HandlerType)
            {
                TryStart = MapInstruction(handler.TryStart, map),
                TryEnd = MapInstruction(handler.TryEnd, map),
                HandlerStart = MapInstruction(handler.HandlerStart, map),
                HandlerEnd = MapInstruction(handler.HandlerEnd, map),
                FilterStart = MapInstruction(handler.FilterStart, map),
                CatchType = handler.CatchType is null ? null : MapType(handler.CatchType),
            });
        }

        return body;
    }

    private static Instruction MapInstruction(Instruction instruction, Dictionary<Instruction, Instruction> map) =>
        instruction is null ? null : map[instruction];

    private object MapOperand(object operand, MethodDefinition target, MethodBody body, Dictionary<Instruction, Instruction> map)
    {
        switch (operand)
        {
            case null:
                return null;
            case Instruction instruction:
                return map[instruction];
            case Instruction[] instructions:
                return instructions.Select(i => map[i]).ToArray();
            case VariableDefinition variable:
                return body.Variables[variable.Index];
            case ParameterDefinition parameter:
                // The replacement is static with "this" as parameter 0; the target is the real method.
                if (target.HasThis)
                    return parameter.Index == 0 ? body.ThisParameter : target.Parameters[parameter.Index - 1];
                return target.Parameters[parameter.Index];
            case TypeReference type:
                return MapType(type);
            case MethodReference method:
                return MapMethod(method);
            case FieldReference field:
                return MapField(field);
            case CallSite site:
                var copy = new CallSite(MapType(site.ReturnType))
                {
                    HasThis = site.HasThis,
                    ExplicitThis = site.ExplicitThis,
                    CallingConvention = site.CallingConvention,
                };
                foreach (var parameter in site.Parameters)
                    copy.Parameters.Add(new ParameterDefinition(MapType(parameter.ParameterType)));
                return copy;
            default:
                return operand; // strings and numbers
        }
    }

    private TypeReference MapType(TypeReference type)
    {
        switch (type)
        {
            case GenericParameter parameter:
                return PositionalGenericParameter(parameter.Position, parameter.Type);
            case ArrayType array:
                return array.IsVector ? new ArrayType(MapType(array.ElementType)) : new ArrayType(MapType(array.ElementType), array.Rank);
            case ByReferenceType byRef:
                return new ByReferenceType(MapType(byRef.ElementType));
            case PointerType pointer:
                return new PointerType(MapType(pointer.ElementType));
            case PinnedType pinned:
                return new PinnedType(MapType(pinned.ElementType));
            case SentinelType sentinel:
                return new SentinelType(MapType(sentinel.ElementType));
            case RequiredModifierType required:
                return new RequiredModifierType(MapType(required.ModifierType), MapType(required.ElementType));
            case OptionalModifierType optional:
                return new OptionalModifierType(MapType(optional.ModifierType), MapType(optional.ElementType));
            case GenericInstanceType generic:
                var instance = new GenericInstanceType(MapType(generic.ElementType));
                foreach (var argument in generic.GenericArguments)
                    instance.GenericArguments.Add(MapType(argument));
                return instance;
            case TypeSpecification other:
                throw new NotSupportedException($"type form {other.GetType().Name} ({other.FullName})");
        }

        var scope = ScopeName(type);
        if (scope == _targetName)
            return FindOwnType(type);
        RequireStaticScope(scope, type.FullName);
        return _target.ImportReference(type);
    }

    // Signatures only need a generic parameter's kind and position (!0 / !!0), not its owner.
    // Cecil can't make an ownerless one, so these come from placeholder owners that are never
    // written themselves.
    private TypeReference _typeParameterOwner;
    private MethodReference _methodParameterOwner;

    private GenericParameter PositionalGenericParameter(int position, GenericParameterType kind)
    {
        IGenericParameterProvider owner = kind == GenericParameterType.Method
            ? _methodParameterOwner ??= new MethodReference("<positional>", _target.TypeSystem.Void, _target.TypeSystem.Object)
            : _typeParameterOwner ??= new TypeReference(string.Empty, "<positional>", _target, null);
        while (owner.GenericParameters.Count <= position)
            owner.GenericParameters.Add(new GenericParameter(owner));
        return owner.GenericParameters[position];
    }

    private MethodReference MapMethod(MethodReference method)
    {
        if (method is GenericInstanceMethod generic)
        {
            var instance = new GenericInstanceMethod(MapMethod(generic.ElementMethod));
            foreach (var argument in generic.GenericArguments)
                instance.GenericArguments.Add(MapType(argument));
            return instance;
        }

        var declaring = MapType(method.DeclaringType);
        NoteAccess(declaring);
        if (declaring is TypeDefinition own && own.Module == _target)
        {
            // A method of the target assembly itself: use its definition.
            return own.Methods.FirstOrDefault(candidate => SameSignature(candidate, method))
                ?? throw new MissingMethodException($"{own.FullName}::{method.Name} not found");
        }

        var copy = new MethodReference(method.Name, _target.TypeSystem.Void, declaring)
        {
            HasThis = method.HasThis,
            ExplicitThis = method.ExplicitThis,
            CallingConvention = method.CallingConvention,
        };
        // Generic parameters first: the return and parameter types may refer to them (!!0).
        foreach (var parameter in method.GenericParameters)
            copy.GenericParameters.Add(new GenericParameter(parameter.Name, copy));
        copy.ReturnType = MapType(method.ReturnType);
        foreach (var parameter in method.Parameters)
            copy.Parameters.Add(new ParameterDefinition(MapType(parameter.ParameterType)));
        return copy;
    }

    private FieldReference MapField(FieldReference field)
    {
        var declaring = MapType(field.DeclaringType);
        NoteAccess(declaring);
        if (declaring is TypeDefinition own && own.Module == _target)
            return own.Fields.FirstOrDefault(candidate => candidate.Name == field.Name)
                ?? throw new MissingFieldException(own.FullName, field.Name);
        return new FieldReference(field.Name, MapType(field.FieldType), declaring);
    }

    // Finds a type of the target assembly by name (nested types through their declaring type).
    private TypeDefinition FindOwnType(TypeReference type)
    {
        if (type.DeclaringType is not null)
        {
            var outer = FindOwnType(type.DeclaringType);
            return outer.NestedTypes.FirstOrDefault(nested => nested.Name == type.Name)
                ?? throw new TypeLoadException($"{outer.FullName}/{type.Name} not found");
        }

        return _target.GetType(type.Namespace, type.Name)
            ?? throw new TypeLoadException($"{type.FullName} not found in {_targetName}");
    }

    // Records which assemblies baked code reaches into, for IgnoresAccessChecksTo.
    private void NoteAccess(TypeReference declaring)
    {
        var element = declaring;
        while (element is TypeSpecification specification)
            element = specification.ElementType;
        var scope = ScopeName(element);
        if (scope is not null && scope != _targetName)
            _accessedAssemblies.Add(scope);
    }

    private static string ScopeName(TypeReference type)
    {
        while (type.DeclaringType is not null)
            type = type.DeclaringType;
        return type.Scope switch
        {
            AssemblyNameReference assembly => assembly.Name,
            ModuleDefinition module => module.Assembly?.Name.Name,
            _ => type.Scope?.Name,
        };
    }

    // Code from runtime-generated assemblies (Harmony/MonoMod helpers, dynamic methods) can't be
    // written into a file; refuse such bodies rather than bake a broken reference.
    private static void RequireStaticScope(string scope, string what)
    {
        if (string.IsNullOrEmpty(scope) || scope.StartsWith("DMD", StringComparison.Ordinal)
            || scope.StartsWith("HarmonySharedState", StringComparison.Ordinal)
            || scope.Contains('<'))
            throw new NotSupportedException($"{what} lives in a runtime-generated assembly ({scope ?? "<none>"})");
    }

    private bool SameSignature(MethodDefinition candidate, MethodReference wanted)
    {
        if (candidate.Name != wanted.Name || candidate.HasThis != wanted.HasThis
            || candidate.Parameters.Count != wanted.Parameters.Count
            || candidate.GenericParameters.Count != wanted.GenericParameters.Count)
            return false;
        if (SignatureName(candidate.ReturnType) != SignatureName(MapType(wanted.ReturnType)))
            return false;
        for (var i = 0; i < candidate.Parameters.Count; i++)
        {
            if (SignatureName(candidate.Parameters[i].ParameterType) != SignatureName(MapType(wanted.Parameters[i].ParameterType)))
                return false;
        }

        return true;
    }

    // A type name for signature comparison: generic parameters by position, not by name.
    private static string SignatureName(TypeReference type)
    {
        switch (type)
        {
            case GenericParameter parameter:
                return (parameter.Type == GenericParameterType.Method ? "!!" : "!") + parameter.Position;
            case GenericInstanceType generic:
                return SignatureName(generic.ElementType) + "<" + string.Join(",", generic.GenericArguments.Select(SignatureName)) + ">";
            case ArrayType array:
                return SignatureName(array.ElementType) + "[" + new string(',', array.Rank - 1) + "]";
            case ByReferenceType byRef:
                return SignatureName(byRef.ElementType) + "&";
            case PointerType pointer:
                return SignatureName(pointer.ElementType) + "*";
            case IModifierType modified:
                return SignatureName(modified.ElementType);
            default:
                return type.FullName;
        }
    }

    // [assembly: IgnoresAccessChecksTo("X")] for every assembly the baked code reaches into, so
    // calls to private patch methods (and private fields Harmony injects) pass access checks.
    private void AddAccessAttribute()
    {
        if (_accessedAssemblies.Count == 0)
            return;
        var constructor = FindOrCreateAccessAttribute();
        var existing = _target.Assembly.CustomAttributes
            .Where(attribute => attribute.AttributeType.FullName == $"{AccessAttributeNamespace}.{AccessAttributeName}")
            .Select(attribute => attribute.ConstructorArguments.FirstOrDefault().Value as string)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var assembly in _accessedAssemblies.OrderBy(name => name, StringComparer.Ordinal))
        {
            if (existing.Contains(assembly))
                continue;
            var attribute = new CustomAttribute(constructor);
            attribute.ConstructorArguments.Add(new CustomAttributeArgument(_target.TypeSystem.String, assembly));
            _target.Assembly.CustomAttributes.Add(attribute);
        }
    }

    // The attribute isn't in the BCL's public surface, so define it locally (runtimes match it by name).
    private MethodReference FindOrCreateAccessAttribute()
    {
        var type = _target.GetType(AccessAttributeNamespace, AccessAttributeName);
        if (type is null)
        {
            var attributeBase = _target.ImportReference(typeof(Attribute));
            type = new TypeDefinition(
                AccessAttributeNamespace,
                AccessAttributeName,
                Mono.Cecil.TypeAttributes.NotPublic | Mono.Cecil.TypeAttributes.Sealed | Mono.Cecil.TypeAttributes.BeforeFieldInit,
                attributeBase
            );
            var constructor = new MethodDefinition(
                ".ctor",
                Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.HideBySig
                    | Mono.Cecil.MethodAttributes.SpecialName | Mono.Cecil.MethodAttributes.RTSpecialName,
                _target.TypeSystem.Void
            );
            constructor.Parameters.Add(new ParameterDefinition("assemblyName", Mono.Cecil.ParameterAttributes.None, _target.TypeSystem.String));
            var il = constructor.Body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, new MethodReference(".ctor", _target.TypeSystem.Void, attributeBase) { HasThis = true });
            il.Emit(OpCodes.Ret);
            type.Methods.Add(constructor);
            _target.Types.Add(type);
        }

        return type.Methods.First(method => method.IsConstructor && !method.IsStatic && method.Parameters.Count == 1);
    }

    internal static string Describe(MethodBase method) =>
        $"{method.DeclaringType?.FullName}::{method.Name}({string.Join(",", method.GetParameters().Select(p => p.ParameterType.Name))})";

    // A method's identity across the original and the baked assembly: declaring type, name,
    // parameter and return types. (Metadata tokens are not used: writing the assembly back out
    // can renumber them.)
    internal static string MethodId(MethodBase method) =>
        $"{(method as MethodInfo)?.ReturnType.FullName ?? "void"} {method.DeclaringType?.FullName}::{method.Name}"
        + $"({string.Join(",", method.GetParameters().Select(p => p.ParameterType.FullName ?? p.ParameterType.Name))})";

    internal sealed record BakedMethod(int Token, string Name, string PatchKey);
}
