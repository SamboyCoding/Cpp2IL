using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Cpp2IL.Core.Extensions;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.Il2CppApiFunctions;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;
using LibCpp2IL;

namespace Cpp2IL.Core.Analysis;

public static class MetadataResolver
{
    public static void ResolveAll(MethodAnalysisContext method)
    {
        ResolveStringLiteralAccessors(method);
        ResolveCalls(method);
        ResolveGetter(method);
        ResolveMetadataUsages(method);
    }

    private static void ResolveStringLiteralAccessors(MethodAnalysisContext method)
    {
        var libContext = method.AppContext.LibCpp2IlContext;
        var cfg = method.ControlFlowGraph!;
        var definitions = AnalysisHelpers.BuildDefMap(cfg);

        foreach (var block in cfg.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction.OpCode != OpCode.Call || instruction.Operands[1] is not LocalVariable result)
                    continue;

                for (var i = 2; i < instruction.Operands.Count; i++)
                {
                    if (LiteralSlotAddress(instruction.Operands[i], definitions) is not { } address
                        || libContext.GetLiteralByAddress(address) is not { } literal)
                        continue;

                    instruction.OpCode = OpCode.Move;
                    instruction.SetOperands(result, new StringLiteral(literal));
                    break;
                }
            }
        }
    }

    private static ulong? LiteralSlotAddress(IOperand operand, Dictionary<LocalVariable, Instruction> definitions) =>
        operand switch
        {
            Immediate immediate => immediate.UnsignedValue,
            LocalVariable local when definitions.TryGetValue(local, out var definition)
                && definition is { OpCode: OpCode.Move, Operands: [_, Immediate immediate] } => immediate.UnsignedValue,
            _ => null,
        };

    private static void ResolveMetadataUsages(MethodAnalysisContext method)
    {
        var libContext = method.AppContext.LibCpp2IlContext;
        var blocks = method.ControlFlowGraph!.Blocks;
        var numericLocals = CollectNumericUseLocals(blocks);

        foreach (var block in blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction.OpCode != OpCode.Move)
                    continue;

                if (instruction.Operands[0] is not LocalVariable destination)
                    continue;

                var address = instruction.Operands[1] switch
                {
                    MemoryOperand { Base: null, Index: null, Scale: 0 } memory => (ulong)memory.Addend,
                    Immediate immediate when !numericLocals.Contains(destination) => immediate.UnsignedValue,
                    _ => 0ul,
                };

                if (address == 0)
                    continue;

                var stringLiteral = libContext.GetLiteralByAddress(address);
                if (stringLiteral != null)
                {
                    instruction.SetOperand(1, new StringLiteral(stringLiteral));
                    continue;
                }

                if (method.DeclaringType is { } declaringType)
                {
                    var typeGlobal = libContext.GetTypeGlobalByAddress(address);
                    if (typeGlobal != null)
                    {
                        instruction.SetOperand(1, declaringType.AppContext.ResolveIl2CppType(typeGlobal));
                        continue;
                    }
                }

                var methodUsage = libContext.GetMethodGlobalByAddress(address);
                if (methodUsage?.Type is MetadataUsageType.MethodDef or MetadataUsageType.MethodRef
                    && method.AppContext.ResolveContextForMethod(methodUsage) is { DeclaringType: { } methodDeclaringType } methodContext)
                {
                    instruction.SetOperand(1, new RuntimeMethodInfoAnalysisContext(methodContext, methodDeclaringType.DeclaringAssembly));
                    continue;
                }

                if (libContext.GetRawFieldGlobalByAddress(address) is { Type: MetadataUsageType.FieldInfo } fieldUsage
                    && method.AppContext.ResolveContextForField(fieldUsage.AsField()) is { DeclaringType.DeclaringAssembly: { } fieldAssembly } fieldContext)
                    instruction.SetOperand(1, new RuntimeFieldInfoAnalysisContext(fieldContext, fieldAssembly));
            }
        }
    }

    private static HashSet<LocalVariable> CollectNumericUseLocals(List<Block> blocks)
    {
        var numeric = new HashSet<LocalVariable>();
        foreach (var block in blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction.OpCode is not (OpCode.Add or OpCode.Subtract or OpCode.Multiply or OpCode.Divide
                    or OpCode.Modulo or OpCode.ShiftLeft or OpCode.ShiftRight or OpCode.And or OpCode.Or
                    or OpCode.Xor or OpCode.Negate))
                    continue;

                for (var i = 1; i < instruction.Operands.Count; i++)
                    if (instruction.Operands[i] is LocalVariable local)
                        numeric.Add(local);
            }
        }

        if (numeric.Count == 0)
            return numeric;

        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var block in blocks)
            {
                foreach (var instruction in block.Instructions)
                {
                    if (instruction.OpCode is not (OpCode.Move or OpCode.Phi)
                        || instruction.Destination is not LocalVariable dst
                        || !numeric.Contains(dst))
                        continue;

                    for (var i = 1; i < instruction.Operands.Count; i++)
                        if (instruction.Operands[i] is LocalVariable src)
                            changed |= numeric.Add(src);
                }
            }
        }

        return numeric;
    }

    public static bool ResolveFieldOffsets(MethodAnalysisContext method)
    {
        var changed = false;

        foreach (var block in method.ControlFlowGraph!.Blocks)
            changed |= ResolveFieldOffsets(method, block.Instructions);

        return changed;
    }

    internal static bool ResolveFieldOffsets(MethodAnalysisContext method, List<Instruction> instructions)
    {
        var changed = false;

        for (var ii = 0; ii < instructions.Count; ii++)
        {
            var instruction = instructions[ii];
            var operands = instruction.Operands;
            for (var i = 0; i < operands.Count; i++)
            {
                if (operands[i] is not MemoryOperand { Index: null, Scale: 0, Base: LocalVariable { Type: { } localType } local } memory)
                    continue;

                var baseType = localType is ByRefTypeAnalysisContext { ElementType: { IsValueType: true } referent }
                    ? referent
                    : localType;

                var staticOwner = (baseType as StaticFieldStorageTypeAnalysisContext)?.OwnerType;
                if (staticOwner == null && baseType is RuntimeClassTypeAnalysisContext or RgctxTableTypeAnalysisContext
                    or MethodRgctxTableTypeAnalysisContext or RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext
                    or SzArrayTypeAnalysisContext or ByRefTypeAnalysisContext)
                    continue;

                var owner = staticOwner ?? baseType;
                var genericOwner = owner as GenericInstanceTypeAnalysisContext;

                var field = (FieldAnalysisContext?)null;
                if (genericOwner != null && staticOwner == null)
                {
                    if (genericOwner.GenericArguments.Any(a => a.IsValueType))
                        continue;

                    field = GenericInstanceFieldLayout.FindFieldAtOffset(genericOwner, memory.Addend);
                }
                else if (staticOwner == null && owner.GenericParameters.Count > 0)
                {
                    field = GenericInstanceFieldLayout.FindFieldAtOffset(owner, memory.Addend);
                }
                else
                {
                    var wantStatic = staticOwner != null;
                    field = null;
                    for (var candidateOwner = genericOwner?.GenericType ?? owner; candidateOwner != null && field == null; candidateOwner = candidateOwner.BaseType)
                    {
                        if (!wantStatic && candidateOwner is GenericInstanceTypeAnalysisContext)
                        {
                            field = GenericInstanceFieldLayout.FindFieldAtOffset(candidateOwner, memory.Addend);
                            if (field != null)
                                break;
                            continue;
                        }

                        var fields = candidateOwner.Fields;
                        for (var fIdx = 0; fIdx < fields.Count; fIdx++)
                        {
                            var f = fields[fIdx];
                            if (f.IsStatic == wantStatic
                                && (f.Attributes & FieldAttributes.Literal) == 0
                                && f.Offset >= 0
                                && f.Offset == memory.Addend)
                            {
                                field = f;
                                break;
                            }
                        }
                    }
                }

                if (field == null)
                    continue;

                if (genericOwner != null && staticOwner != null)
                    field = new ConcreteGenericFieldAnalysisContext(field, genericOwner);

                instruction.SetOperand(i, new FieldReference(field, local, (int)memory.Addend));
                changed = true;
            }
        }

        return changed;
    }

    private static void ResolveCalls(MethodAnalysisContext method)
    {
        foreach (var block in method.ControlFlowGraph!.Blocks)
        {
            if (block.BlockType != BlockType.Call && block.BlockType != BlockType.TailCall)
                continue;

            var callInstruction = block.Instructions[^1];
            if (callInstruction.Operands[0] is not Immediate dest)
                continue;

            var target = dest.UnsignedValue;

            var keyFunctionAddresses = method.AppContext.GetOrCreateKeyFunctionAddresses();

            if (keyFunctionAddresses.IsKeyFunctionAddress(target))
            {
                HandleKeyFunction(method.AppContext, callInstruction, target, keyFunctionAddresses);

                if (target == keyFunctionAddresses.il2cpp_codegen_initialize_runtime_metadata_inline
                    && callInstruction is { OpCode: OpCode.Call, Operands: [_, var initResult, var handle, ..] })
                {
                    callInstruction.OpCode = OpCode.Move;
                    callInstruction.SetOperands(initResult, handle);
                }

                continue;
            }

            //Non-key function call. Try to find a single match
            if (!method.AppContext.MethodsByAddress.TryGetValue(target, out var targetMethods))
            {
                // Not a managed method at all. It may be one of the runtime helpers built around an exception
                // type, which either throw it themselves or build it and hand it back for the caller to raise.
                if (ThrowHelperRecovery.GetThrownException(method.AppContext, target) is { } thrown)
                {
                    var isRaiser = ThrowHelperRecovery.IsExceptionRaiser(method.AppContext, target);
                    var hasFactoryConsumer = !isRaiser
                        && callInstruction.Destination is LocalVariable produced
                        && method.ControlFlowGraph!.Instructions.Any(i =>
                            i.OpCode != OpCode.Return
                            && i.Sources.Any(s => ReferenceEquals(s, produced)));

                    if (hasFactoryConsumer)
                    {
                        callInstruction.OpCode = OpCode.Newobj;
                        callInstruction.SetOperands(callInstruction.Destination!, thrown);
                    }
                    else
                    {
                        callInstruction.OpCode = OpCode.Throw;
                        callInstruction.SetOperands(thrown);
                    }

                    continue;
                }

                // Otherwise it may be one of the raisers, which throw the exception they are given
                var raisedIndex = callInstruction.OpCode == OpCode.CallVoid ? 1 : 2;

                if (callInstruction.Operands.Count > raisedIndex && ThrowHelperRecovery.IsExceptionRaiser(method.AppContext, target))
                {
                    var raised = callInstruction.Operands[raisedIndex];

                    callInstruction.OpCode = OpCode.Throw;
                    callInstruction.SetOperands(raised);
                }

                continue;
            }

            // Duplicated/Shared method bodies are resolved later in ResolveCallsViaMethodInfo/ResolveAmbiguousCalls.
            if (targetMethods is not [{ } singleTargetMethod])
                continue;

            callInstruction.SetOperand(0, singleTargetMethod);
            singleTargetMethod.AppContext.InstructionSet.CallingConventionResolver?.RemapRawArguments(callInstruction, singleTargetMethod);
        }

        method.ControlFlowGraph.MergeCallBlocks();
    }

    public static bool ResolveAmbiguousCalls(MethodAnalysisContext method)
    {
        var changed = false;

        foreach (var block in method.ControlFlowGraph!.Blocks)
            changed |= ResolveAmbiguousCalls(method, block.Instructions);

        return changed;
    }

    internal static bool ResolveAmbiguousCalls(MethodAnalysisContext method, List<Instruction> instructions)
    {
        var changed = false;

        for (var ii = 0; ii < instructions.Count; ii++)
        {
            var instruction = instructions[ii];
            if (!instruction.IsCall)
                continue;

            if (instruction.Operands[0] is not Immediate target)
                continue;

            if (!method.AppContext.MethodsByAddress.TryGetValue(target.UnsignedValue, out var candidates) || candidates.Count < 2)
                continue;

            // e.g. string.Equals and string.op_Equality, identical params, instance type, and bodies are shared
            // we can't differentiate which is being called but it doesn't matter
            if (AreInterchangeable(candidates))
            {
                var preferred = PreferredOf(candidates);
                instruction.SetOperand(0, preferred);
                preferred.AppContext.InstructionSet.CallingConventionResolver?.RemapRawArguments(instruction, preferred);
                changed = true;
                continue;
            }

            if (GetReceiver(instruction) is not { Type: { } receiverType } receiver)
                continue;

            // Prefer picking base ctor if we are a ctor
            var callerIsCtor = method.Name == ".ctor" && receiver.IsThis;

            // Handle methods with shared bodies
            var match = default(MethodAnalysisContext);

            for (var type = receiverType; type != null && match == null; type = BaseTypeOf(type))
            {
                var single = (MethodAnalysisContext?)null;
                var multiple = false;
                var singleCtor = (MethodAnalysisContext?)null;
                var multipleCtors = false;

                for (var cIdx = 0; cIdx < candidates.Count; cIdx++)
                {
                    var c = candidates[cIdx];
                    if (c.IsStatic || !IsSameType(c.DeclaringType, type))
                        continue;

                    if (single == null)
                        single = c;
                    else
                        multiple = true;

                    if (callerIsCtor && c.Name == ".ctor")
                    {
                        if (singleCtor == null)
                            singleCtor = c;
                        else
                            multipleCtors = true;
                    }
                }

                if (!multiple)
                    match = single;
                else if (callerIsCtor && singleCtor != null && !multipleCtors)
                    match = singleCtor;
                else
                    break;
            }

            if (match == null)
                continue;

            instruction.SetOperand(0, match);
            match.AppContext.InstructionSet.CallingConventionResolver?.RemapRawArguments(instruction, match);
            changed = true;
        }

        return changed;
    }

    private static bool AreInterchangeable(List<MethodAnalysisContext> candidates)
    {
        var first = candidates[0];

        return candidates.All(c => c.IsStatic == first.IsStatic
            && ReferenceEquals(c.DeclaringType, first.DeclaringType)
            && ReferenceEquals(c.ReturnType, first.ReturnType)
            && c.Parameters.Count == first.Parameters.Count
            && AnalysisHelpers.SameParameterTypes(c, first));
    }

    private static MethodAnalysisContext PreferredOf(List<MethodAnalysisContext> candidates) =>
        candidates.FirstOrDefault(c => c.Name.StartsWith("op_")) ?? candidates[0];

    // The receiver ('this') of a call is the first integer-slot argument: operand 1 for CallVoid
    // (after the target), operand 2 for Call (after the target and the return value).
    // A value type receiver is passed byref, so it arrives as an AddressOf over the local.
    private static LocalVariable? GetReceiver(Instruction call)
    {
        var index = call.OpCode == OpCode.CallVoid ? 1 : 2;

        return index < call.Operands.Count
            ? call.Operands[index] switch
            {
                LocalVariable local => local,
                AddressOf { Target: LocalVariable addressed } => addressed,
                _ => null
            }
            : null;
    }

    // Concrete generic method contexts build their declaring type fresh rather than via the
    // GetOrCreate cache, so generic instances also need comparing structurally.
    // TODO Fix this, concrete generic methods should use GetOrCreate
    private static bool IsSameType(TypeAnalysisContext? a, TypeAnalysisContext? b)
    {
        if (ReferenceEquals(a, b))
            return true;

        if (a is not GenericInstanceTypeAnalysisContext leftInstance
            || b is not GenericInstanceTypeAnalysisContext rightInstance
            || !ReferenceEquals(leftInstance.GenericType, rightInstance.GenericType)
            || leftInstance.GenericArguments.Count != rightInstance.GenericArguments.Count)
            return false;

        for (var i = 0; i < leftInstance.GenericArguments.Count; i++)
        {
            if (!IsSameType(leftInstance.GenericArguments[i], rightInstance.GenericArguments[i]))
                return false;
        }

        return true;
    }

    public static bool ResolveConstructorCalls(MethodAnalysisContext method)
    {
        var cfg = method.ControlFlowGraph!;
        var definitions = AnalysisHelpers.BuildDefMap(cfg);

        var changed = false;

        foreach (var block in cfg.Blocks)
        foreach (var instruction in block.Instructions)
        {
            if (!instruction.IsCall || instruction.Operands[0] is not Immediate callTarget)
                continue;

            if (!method.AppContext.MethodsByAddress.TryGetValue(callTarget.UnsignedValue, out var candidates))
                continue;

            if (GetReceiver(instruction) is not { } receiver || AllocatedType(receiver, definitions) is not { } allocatedType)
                continue;

            var constructor = candidates.FirstOrDefault(c => !c.IsStatic && c.Name == ".ctor" && ReferenceEquals(c.DeclaringType, allocatedType))
                              ?? FindConstructorForSharedBody(allocatedType, candidates);
            if (constructor == null)
                continue;

            instruction.SetOperand(0, constructor);
            constructor.AppContext.InstructionSet.CallingConventionResolver?.RemapRawArguments(instruction, constructor);
            changed = true;
        }

        return changed;
    }

    private static MethodAnalysisContext? FindConstructorForSharedBody(TypeAnalysisContext allocatedType, List<MethodAnalysisContext> candidates)
    {
        var candidateParamCounts = new HashSet<int>(candidates
            .Where(c => c is { IsStatic: false, Name: ".ctor" })
            .Select(c => c.Parameters.Count));

        if (candidateParamCounts.Count == 0)
            return null;

        var definition = allocatedType is GenericInstanceTypeAnalysisContext genericInstance ? genericInstance.GenericType : allocatedType;
        var matches = definition.Methods
            .Where(m => m is { IsStatic: false, Name: ".ctor" } && candidateParamCounts.Contains(m.Parameters.Count))
            .ToList();

        if (matches is not [{ } match])
            return null;

        return allocatedType is GenericInstanceTypeAnalysisContext instance
            ? new ConcreteGenericMethodAnalysisContext(match, instance.GenericArguments, [])
            : match;
    }

    // Follow SSA copies from a local back to the Newobj that produced the value
    private static TypeAnalysisContext? AllocatedType(LocalVariable local, Dictionary<LocalVariable, Instruction> definitions)
    {
        var visited = new HashSet<LocalVariable>();

        while (visited.Add(local) && definitions.TryGetValue(local, out var definition))
        {
            switch (definition.OpCode)
            {
                case OpCode.Newobj:
                    return (definition.Operands[0] as LocalVariable)?.Type;
                case OpCode.Move when definition.Operands[1] is LocalVariable source:
                    local = source;
                    continue;
            }

            break;
        }

        return null;
    }

    public static bool ResolveCallsViaMethodInfo(MethodAnalysisContext method)
    {
        var changed = false;

        foreach (var block in method.ControlFlowGraph!.Blocks)
            changed |= ResolveCallsViaMethodInfo(method, block.Instructions);

        return changed;
    }

    internal static bool ResolveCallsViaMethodInfo(MethodAnalysisContext method, List<Instruction> instructions)
    {
        var changed = false;

        for (var ii = 0; ii < instructions.Count; ii++)
        {
            var instruction = instructions[ii];
            if (!instruction.IsCall)
                continue;

            if (instruction.Operands[0] is not Immediate target)
                continue;

            if (GetMethodInfoArgument(instruction) is not { RepresentedMethod: { } representedMethod })
                //No MethodInfo to work with
                continue;

            if (!method.AppContext.MethodsByAddress.TryGetValue(target.UnsignedValue, out var candidates))
            {
                // Some shared generic bodies aren't in the address map at all (todo investigate?).
                // Il2cpp still passes the concrete MethodInfo as the hidden final parameter, so we can use a methodof there if we have one.
                // However, make sure it isn't our OWN hidden MethodInfo arg, because that would turn all unknown calls into recursion
                if (ReferenceEquals(representedMethod, method))
                    continue;

                var firstArg = instruction.OpCode == OpCode.CallVoid ? 1 : 2;
                var hiddenParamIndex = firstArg
                    + (representedMethod.AppContext.InstructionSet.CallingConventionResolver?.ReturnsViaHiddenBuffer(representedMethod) == true ? 1 : 0)
                    + (representedMethod.IsStatic ? 0 : 1) + representedMethod.Parameters.Count;

                if (hiddenParamIndex >= instruction.Operands.Count
                    || AsMethodInfo(instruction.Operands[hiddenParamIndex]) == null)
                    continue;

                instruction.SetOperand(0, representedMethod);
                representedMethod.AppContext.InstructionSet.CallingConventionResolver?.RemapRawArguments(instruction, representedMethod);
                changed = true;
                continue;
            }

            if (candidates.Count < 2)
                continue;

            //Try to actually match on the method name so we don't just replace a call with something else.
            var representedBase = BaseMethodOf(representedMethod);
            if (!candidates.Any(candidate => ReferenceEquals(BaseMethodOf(candidate), representedBase)))
                continue;

            instruction.SetOperand(0, representedMethod);
            representedMethod.AppContext.InstructionSet.CallingConventionResolver?.RemapRawArguments(instruction, representedMethod);
            changed = true;
        }

        return changed;
    }

    public static bool ResolveVirtualCalls(MethodAnalysisContext method)
    {
        var blocks = method.ControlFlowGraph!.Blocks;
        var indirectCalls = new List<Instruction>();
        var memMoves = new List<Instruction>();

        for (var b = 0; b < blocks.Count; b++)
        {
            var instructions = blocks[b].Instructions;
            for (var i = 0; i < instructions.Count; i++)
            {
                var instr = instructions[i];
                if (instr.OpCode == OpCode.IndirectCall)
                    indirectCalls.Add(instr);
                else if (instr.OpCode == OpCode.Move && instr.Operands[0] is LocalVariable && instr.Operands[1] is MemoryOperand { Index: null, Scale: 0 })
                    memMoves.Add(instr);
            }
        }

        return indirectCalls.Count > 0 && ResolveVirtualCalls(method, indirectCalls, memMoves, null);
    }

    internal static bool ResolveVirtualCalls(MethodAnalysisContext method, List<Instruction> indirectCalls, List<Instruction> memInstructions, List<Instruction>? resolvedCallsSink)
    {
        var pointerSize = method.AppContext.Binary.PointerSizeBytes;
        var vtableOffset = Il2CppRuntimeOffsets.ClassVTable(method.AppContext);
        var invokeDataSize = 2L * pointerSize;
        var changed = false;

        var loads = new Dictionary<LocalVariable, MemoryOperand>();
        for (var i = 0; i < memInstructions.Count; i++)
        {
            var instruction = memInstructions[i];
            if (instruction.OpCode == OpCode.Move
                && instruction.Operands[0] is LocalVariable destination
                && instruction.Operands[1] is MemoryOperand { Index: null, Scale: 0 } load)
                loads[destination] = load;
        }

        for (var ii = 0; ii < indirectCalls.Count; ii++)
        {
            var instruction = indirectCalls[ii];
            if (instruction.OpCode != OpCode.IndirectCall)
                continue;

            if (SlotLoad(instruction.Operands[0]) is not { } target
                || target.Base is not LocalVariable { Type: RuntimeClassTypeAnalysisContext { RepresentedType: { } receiverType } } klassLocal)
                continue;

            var offset = target.Addend - vtableOffset;
            if (offset < 0 || offset % invokeDataSize != 0)
                continue;

            var slot = (int)(offset / invokeDataSize);
            if (ResolveVTableSlot(method.AppContext, receiverType, slot) is not { } resolved)
                continue;

            var assembly = resolved.DeclaringType?.DeclaringAssembly ?? method.DeclaringType?.DeclaringAssembly;

            instruction.OpCode = OpCode.Call;
            instruction.SetOperand(0, resolved);
            resolved.AppContext.InstructionSet.CallingConventionResolver?.RemapRawArguments(instruction, resolved);
            resolvedCallsSink?.Add(instruction);

            for (var i = 1; i < instruction.Operands.Count && assembly != null; i++)
            {
                if (SlotLoad(instruction.Operands[i]) is { } methodInfoLoad
                    && ReferenceEquals(methodInfoLoad.Base, klassLocal)
                    && methodInfoLoad.Addend == target.Addend + pointerSize)
                    instruction.SetOperand(i, new RuntimeMethodInfoAnalysisContext(resolved, assembly));
            }

            changed = true;
        }

        return changed;

        MemoryOperand? SlotLoad(IOperand operand) => operand switch
        {
            MemoryOperand { Index: null, Scale: 0 } inlined => inlined,
            LocalVariable local when loads.TryGetValue(local, out var load) => load,
            _ => null
        };
    }

    private static MethodAnalysisContext? ResolveVTableSlot(ApplicationAnalysisContext appContext, TypeAnalysisContext type, int slot)
    {
        var definition = (type as GenericInstanceTypeAnalysisContext)?.GenericType.Definition ?? type.Definition;

        if (definition == null || slot >= definition.VtableCount)
            return null;

        if (appContext.ResolveContextForMethod(definition.VTable[slot]) is { } implementation)
            return implementation;

        // an abstract method has no implementation, try to resolve it
        for (var declarer = type; declarer != null; declarer = BaseTypeOf(declarer))
        {
            if (declarer is GenericInstanceTypeAnalysisContext genericDeclarer)
            {
                if (genericDeclarer.GenericType.Methods.FirstOrDefault(m => m.Definition?.slot == slot) is { } genericDecl)
                    return new ConcreteGenericMethodAnalysisContext(genericDecl, genericDeclarer.GenericArguments, []);
                continue;
            }

            if (declarer.Methods.FirstOrDefault(m => m.Definition?.slot == slot) is { } declaration)
                return declaration;
        }

        return null;
    }

    private static TypeAnalysisContext? BaseTypeOf(TypeAnalysisContext type) =>
        type is GenericInstanceTypeAnalysisContext generic
            ? generic.BaseType ?? generic.GenericType.BaseType
            : type.BaseType;

    private static MethodAnalysisContext BaseMethodOf(MethodAnalysisContext method) =>
        method is ConcreteGenericMethodAnalysisContext { BaseMethodContext: { } baseMethod } ? baseMethod : method;

    private static RuntimeMethodInfoAnalysisContext? GetMethodInfoArgument(Instruction call)
    {
        var firstArg = call.OpCode == OpCode.CallVoid ? 1 : 2;

        for (var i = call.Operands.Count - 1; i >= firstArg; i--)
        {
            if (AsMethodInfo(call.Operands[i]) is { } methodInfo)
                return methodInfo;
        }

        return null;
    }

    private static RuntimeMethodInfoAnalysisContext? AsMethodInfo(IOperand operand) =>
        operand switch
        {
            RuntimeMethodInfoAnalysisContext methodInfo => methodInfo,
            LocalVariable { Type: RuntimeMethodInfoAnalysisContext methodInfoLocal } => methodInfoLocal,
            _ => null
        };

    private static void HandleKeyFunction(ApplicationAnalysisContext appContext, Instruction instruction, ulong target, BaseKeyFunctionAddresses kFA)
    {
        var method = "";
        if (target == kFA.il2cpp_codegen_initialize_method || target == kFA.il2cpp_codegen_initialize_runtime_metadata)
        {
            method = appContext.MetadataVersion < 27
                ? nameof(kFA.il2cpp_codegen_initialize_method)
                : nameof(kFA.il2cpp_codegen_initialize_runtime_metadata);
        }
        else if (!kFA.TryGetKeyFunctionName(target, out var key))
        {
            return;
        }
        else
        {
            method = key;
        }

        instruction.SetOperand(0, new StringLiteral(method));
    }

    // Because of il2cpp fields (like cctor_finished_or_no_cctor) [local @ reg+offset] sometimes can't be resolved, but this works for now
    private static void ResolveGetter(MethodAnalysisContext method)
    {
        if (!method.Name.StartsWith("get_"))
            return;

        // Default get: Return [this @ reg+offset]
        var instructions = method.ControlFlowGraph!.Instructions;
        if (instructions.Count == 1)
        {
            var instr = instructions[0];

            if (instr.OpCode != OpCode.Return
                || instr.Operands.Count < 1
                || instr.Operands[0] is not MemoryOperand memory
                || memory.Index != null || memory.Scale != 0
                || memory.Base is not LocalVariable local)
                return;

            var fieldName = $"<{method.Name[4..]}>k__BackingField";

            var field = method.DeclaringType!.Fields.Find(f => f.Name == fieldName);
            if (field == null)
                return;

            instr.SetOperand(0, new FieldReference(field, local, (int)memory.Addend));
        }
    }
}
