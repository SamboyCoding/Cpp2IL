using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.Analysis;

public static class LocalVariables
{
    public static int MaxTypePropagationLoopCount = 5000;

    public static void CreateAll(MethodAnalysisContext method)
    {
        var cfg = method.ControlFlowGraph!;
        var blocks = cfg.Blocks;
        var locals = new Dictionary<Register, LocalVariable>();
        var entryLocalsByRegNum = new Dictionary<int, LocalVariable>();
        var localList = new List<LocalVariable>();

        LocalVariable GetOrCreate(Register reg)
        {
            if (locals.TryGetValue(reg, out var existing))
                return existing;

            var created = new LocalVariable($"v{localList.Count}", reg);
            locals.Add(reg, created);
            localList.Add(created);
            if (reg.Version == -1)
                entryLocalsByRegNum[reg.Number] = created;
            return created;
        }

        // Map and replace registers with locals in one pass
        var retValIndex = 0;
        for (var b = 0; b < blocks.Count; b++)
        {
            var instructions = blocks[b].Instructions;
            for (var ii = 0; ii < instructions.Count; ii++)
            {
                var instruction = instructions[ii];
                var operands = instruction.Operands;
                for (var i = 0; i < operands.Count; i++)
                {
                    var operand = operands[i];

                    if (operand is Register register)
                        instruction.SetOperand(i, GetOrCreate(register));
                    else if (operand is AddressOf { Target: Register addressed })
                        instruction.SetOperand(i, new AddressOf(GetOrCreate(addressed)));
                    else if (operand is MemoryOperand memory)
                    {
                        var modified = false;
                        if (memory.Base is Register baseRegister)
                        {
                            memory.Base = GetOrCreate(baseRegister);
                            modified = true;
                        }

                        if (memory.Index is Register indexRegister)
                        {
                            memory.Index = GetOrCreate(indexRegister);
                            modified = true;
                        }

                        if (modified)
                            instruction.SetOperand(i, memory);
                    }
                }

                if (instruction.OpCode == OpCode.Return && instruction.Operands.Count == 1
                    && instruction.Operands[0] is LocalVariable returnLocal)
                {
                    returnLocal.Name = $"returnVal{retValIndex + 1}";
                    returnLocal.IsReturn = true;
                    retValIndex++;
                }
            }
        }

        method.Locals = localList;

        // Add parameter names
        var paramLocals = new List<LocalVariable>();
        var operandOffset = method.IsStatic ? 0 : 1;

        if (!method.IsStatic && method.Locals.Count > 0 && method.ParameterOperands.Count > 0)
        {
            var thisOperand = (Register)method.ParameterOperands[0];
            if (entryLocalsByRegNum.TryGetValue(thisOperand.Number, out var thisLocal))
            {
                thisLocal.Name = "this";
                thisLocal.IsThis = true;
                paramLocals.Add(thisLocal);
            }
            else
            {
                method.AddWarning($"'this' local not found (operand: {thisOperand})");
            }
        }

        var hasMethodInfo = (method.ParameterOperands.Count - operandOffset) > method.Parameters.Count;
        var methodInfoIndex = method.ParameterOperands.Count - 1;

        for (var i = 0; i < method.Parameters.Count; i++)
        {
            var operandIndex = i + operandOffset;
            if (hasMethodInfo && operandIndex == methodInfoIndex)
                break;

            if (operandIndex >= method.ParameterOperands.Count)
                break;

            if (method.ParameterOperands[operandIndex] is not Register reg)
                continue;

            if (!entryLocalsByRegNum.TryGetValue(reg.Number, out var local))
                continue;

            local.Name = method.Parameters[i].ParameterName;
            local.ParameterIndex = i;
            paramLocals.Add(local);
        }

        if (hasMethodInfo)
        {
            var methodInfoOperand = (Register)method.ParameterOperands[methodInfoIndex];
            if (entryLocalsByRegNum.TryGetValue(methodInfoOperand.Number, out var methodInfoLocal))
            {
                methodInfoLocal.Name = "methodInfo";
                methodInfoLocal.IsMethodInfo = true;
                paramLocals.Add(methodInfoLocal);
            }
        }

        method.ParameterLocals = paramLocals;

        if (method.AppContext.Binary.PointerSizeBytes == 8
            && method.AppContext.InstructionSet.CallingConventionResolver?.HiddenReturnBufferRegister(method) is { } bufferRegister
            && entryLocalsByRegNum.TryGetValue(bufferRegister.Number, out var bufferLocal))
        {
            bufferLocal.Name = "returnBuffer";
            bufferLocal.Type = method.ReturnType;
        }
    }

    public static void RemoveUnused(MethodAnalysisContext method)
    {
        var cfg = method.ControlFlowGraph!;
        var usedLocals = new HashSet<LocalVariable>();

        foreach (var block in cfg.Blocks)
        {
            var instructions = block.Instructions;
            for (var i = 0; i < instructions.Count; i++)
                instructions[i].ForEachAllLocal(usedLocals, static (local, set) => set.Add(local));
        }

        method.Locals.RemoveAll(x => !usedLocals.Contains(x));
    }

    public static void ResolveTypesAndFields(MethodAnalysisContext method)
    {
        PropagateFromParameters(method);
        SeedRuntimeClassTypes(method);
        SeedNewobjResults(method);
        SeedMethodInfoTypes(method);
        SeedComparisonResults(method);
        SeedFloatLiterals(method);

        MetadataResolver.ResolveConstructorCalls(method);

        var buckets = CollectFixpointBuckets(method.ControlFlowGraph!);

        RunFixpoint(method, buckets);

        // seed return type only after concrete derived types have settled so returning a subtype as object does not lock it to object
        if (PropagateFromReturn(method))
            RunFixpoint(method, buckets);
    }

    private sealed class FixpointBuckets
    {
        public readonly List<Instruction> Calls = [];
        public readonly List<Instruction> IndirectCalls = [];
        public readonly List<Instruction> MemInstructions = [];
        public readonly List<Instruction> PropInstructions = [];
        public Dictionary<LocalVariable, LocalVariable>? AddressesOf;
    }

    private static FixpointBuckets CollectFixpointBuckets(ISILControlFlowGraph cfg)
    {
        var buckets = new FixpointBuckets();
        var blocks = cfg.Blocks;

        for (var b = 0; b < blocks.Count; b++)
        {
            var instructions = blocks[b].Instructions;
            for (var i = 0; i < instructions.Count; i++)
            {
                var instr = instructions[i];
                var op = instr.OpCode;
                if (op == OpCode.Nop)
                    continue;

                if (op is OpCode.Call or OpCode.CallVoid)
                    buckets.Calls.Add(instr);
                else if (op == OpCode.IndirectCall)
                    buckets.IndirectCalls.Add(instr);
                else if (op is OpCode.Move or OpCode.Phi
                         or OpCode.Add or OpCode.Subtract or OpCode.Multiply or OpCode.Divide or OpCode.Modulo
                         or OpCode.And or OpCode.Or or OpCode.Xor or OpCode.Not or OpCode.BitwiseNot or OpCode.Negate
                         or OpCode.ShiftLeft or OpCode.ShiftRight)
                {
                    buckets.PropInstructions.Add(instr);

                    if (op == OpCode.Move
                        && instr.Operands[0] is LocalVariable pointer
                        && instr.Operands[1] is AddressOf { Target: LocalVariable pointee })
                    {
                        buckets.AddressesOf ??= new Dictionary<LocalVariable, LocalVariable>();
                        buckets.AddressesOf[pointer] = pointee;
                    }
                }

                var operands = instr.Operands;
                for (var j = 0; j < operands.Count; j++)
                {
                    if (operands[j] is MemoryOperand { Index: null, Scale: 0, Base: LocalVariable })
                    {
                        buckets.MemInstructions.Add(instr);
                        break;
                    }
                }
            }
        }

        return buckets;
    }

    private static void RunFixpoint(MethodAnalysisContext method, FixpointBuckets buckets)
    {
        var changed = true;
        var loopCount = 0;

        while (changed)
        {
            if (MaxTypePropagationLoopCount != -1 && ++loopCount > MaxTypePropagationLoopCount)
                throw new DecompilerException($"Type and field resolution not settling! (looped {MaxTypePropagationLoopCount} times)");

            changed = false;
            if (buckets.Calls.Count > 0)
            {
                changed |= MetadataResolver.ResolveCallsViaMethodInfo(method, buckets.Calls);
                changed |= MetadataResolver.ResolveAmbiguousCalls(method, buckets.Calls);
            }

            if (buckets.IndirectCalls.Count > 0)
                changed |= MetadataResolver.ResolveVirtualCalls(method, buckets.IndirectCalls, buckets.MemInstructions, buckets.Calls);

            if (buckets.Calls.Count > 0)
                changed |= PropagateFromCallParameters(method, buckets.Calls, buckets.AddressesOf);

            if (buckets.MemInstructions.Count > 0)
            {
                changed |= MetadataResolver.ResolveFieldOffsets(method, buckets.MemInstructions);
                changed |= RgctxResolver.Run(method, buckets.MemInstructions);
                changed |= PropagateStaticFieldStorage(method, buckets.MemInstructions);
            }

            if (buckets.Calls.Count > 0)
                changed |= TypeAddressedLocals(method, buckets.Calls);

            if (buckets.PropInstructions.Count > 0)
                changed |= PropagateTypesOnce(method, buckets.PropInstructions);
        }
    }

    private static void SeedRuntimeClassTypes(MethodAnalysisContext method)
    {
        foreach (var block in method.ControlFlowGraph!.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction.OpCode != OpCode.Move || instruction.Operands.Count < 2)
                    continue;

                if (instruction.Operands[0] is LocalVariable destination
                    && instruction.Operands[1] is TypeAnalysisContext type and not (RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext))
                    destination.Type = new RuntimeClassTypeAnalysisContext(type, type.DeclaringAssembly);
            }
        }
    }

    private static void SeedNewobjResults(MethodAnalysisContext method)
    {
        foreach (var block in method.ControlFlowGraph!.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction.OpCode != OpCode.Newobj || instruction.Operands.Count < 2)
                    continue;

                if (instruction.Operands[0] is LocalVariable destination && InstantiatedType(instruction.Operands[1]) is { } type)
                    destination.Type = type;
            }
        }
    }

    private static TypeAnalysisContext? InstantiatedType(IOperand classOperand) =>
        classOperand switch
        {
            LocalVariable { Type: RuntimeClassTypeAnalysisContext { RepresentedType: var t } } => t,
            RuntimeClassTypeAnalysisContext { RepresentedType: var t } => t,
            TypeAnalysisContext type => type, //not sure this is actually valid but for completeness
            _ => null,
        };

    private static void SeedMethodInfoTypes(MethodAnalysisContext method)
    {
        foreach (var block in method.ControlFlowGraph!.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction.OpCode != OpCode.Move || instruction.Operands.Count < 2)
                    continue;

                if (instruction.Operands[0] is LocalVariable destination
                    && instruction.Operands[1] is RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext)
                    destination.Type = (TypeAnalysisContext)instruction.Operands[1];
            }
        }
    }

    private static void SeedComparisonResults(MethodAnalysisContext method)
    {
        var booleanType = method.AppContext.SystemTypes.SystemBooleanType;

        foreach (var block in method.ControlFlowGraph!.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction.OpCode is < OpCode.CheckEqual or > OpCode.CheckLessOrEqual)
                    continue;

                if (instruction.Destination is LocalVariable destination)
                    destination.Type = booleanType;
            }
        }
    }
    
    public static bool TypeAddressedLocals(MethodAnalysisContext method)
    {
        var changed = false;

        foreach (var block in method.ControlFlowGraph!.Blocks)
            changed |= TypeAddressedLocals(method, block.Instructions);

        return changed;
    }

    private static bool TypeAddressedLocals(MethodAnalysisContext method, List<Instruction> instructions)
    {
        var changed = false;

        for (var ii = 0; ii < instructions.Count; ii++)
        {
            var instruction = instructions[ii];
            if (!instruction.IsCall || instruction.Operands[0] is not MethodAnalysisContext calledMethod)
                continue;

            var firstArg = instruction.OpCode == OpCode.CallVoid ? 1 : 2;

            if (!calledMethod.IsStatic && firstArg < instruction.Operands.Count
                && instruction.Operands[firstArg] is AddressOf { Target: LocalVariable receiver }
                && calledMethod.DeclaringType is { IsValueType: true } declaringType)
                changed |= SetTypeIfUnknown(receiver, declaringType);

            var paramOffset = firstArg + (calledMethod.IsStatic ? 0 : 1);

            for (var i = paramOffset; i < instruction.Operands.Count; i++)
            {
                var parameterIndex = i - paramOffset;
                if (parameterIndex > calledMethod.Parameters.Count - 1)
                    continue;

                if (instruction.Operands[i] is AddressOf { Target: LocalVariable referenced }
                    && calledMethod.Parameters[parameterIndex].ParameterType is ByRefTypeAnalysisContext { ElementType: { } referencedType })
                    changed |= SetTypeIfUnknown(referenced, referencedType);
            }
        }

        return changed;
    }

    private static bool SetTypeIfUnknown(LocalVariable local, TypeAnalysisContext? type)
    {
        if (type == null || local.Type != null)
            return false;

        local.Type = type;
        return true;
    }

    private static bool PropagateStaticFieldStorage(MethodAnalysisContext method, List<Instruction> memInstructions)
    {
        var staticFieldsOffset = Il2CppRuntimeOffsets.ClassStaticFields(method.AppContext);
        var changed = false;

        for (var i = 0; i < memInstructions.Count; i++)
        {
            var instruction = memInstructions[i];
            if (instruction.OpCode != OpCode.Move || instruction.Operands.Count < 2)
                continue;

            if (instruction.Operands[0] is not LocalVariable destination || destination.Type is StaticFieldStorageTypeAnalysisContext)
                continue;

            if (instruction.Operands[1] is not MemoryOperand { Index: null, Scale: 0 } memory || memory.Addend != staticFieldsOffset)
                continue;

            if (memory.Base is not LocalVariable { Type: RuntimeClassTypeAnalysisContext { RepresentedType: var owner } })
                continue;

            destination.Type = new StaticFieldStorageTypeAnalysisContext(owner, owner.DeclaringAssembly);
            changed = true;
        }

        return changed;
    }

    private static bool PropagateTypesOnce(MethodAnalysisContext method, List<Instruction> propInstructions)
    {
        var changed = false;
        var ptrSize = method.AppContext.Binary.PointerSizeBytes;
        var objType = method.AppContext.SystemTypes.SystemObjectType;

        for (var i = 0; i < propInstructions.Count; i++)
        {
            var instruction = propInstructions[i];
            switch (instruction.OpCode)
            {
                case OpCode.Move:
                    changed |= PropagateMove(instruction, ptrSize);
                    break;
                case OpCode.Phi:
                    changed |= PropagatePhi(instruction, objType);
                    break;
                case OpCode.Add or OpCode.Subtract or OpCode.Multiply:
                    changed |= PropagateArithmetic(instruction, method);
                    break;
                case OpCode.Divide or OpCode.Modulo:
                    changed |= PropagateArithmetic(instruction, method) || PropagateIntegerResult(instruction, method);
                    break;
                case OpCode.And or OpCode.Or or OpCode.Xor or OpCode.Not or OpCode.BitwiseNot or OpCode.Negate
                    or OpCode.ShiftLeft or OpCode.ShiftRight:
                    changed |= PropagateIntegerResult(instruction, method);
                    break;
            }
        }

        return changed;
    }

    private static void SeedFloatLiterals(MethodAnalysisContext method)
    {
        foreach (var block in method.ControlFlowGraph!.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction.OpCode != OpCode.Move || instruction.Operands[0] is not LocalVariable destination)
                    continue;

                destination.Type = instruction.Operands[1] switch
                {
                    FloatLiteral => method.AppContext.SystemTypes.SystemSingleType,
                    DoubleLiteral => method.AppContext.SystemTypes.SystemDoubleType,
                    _ => destination.Type,
                };
            }
        }
    }

    // Arithmetic on a float operand is float arithmetic, so the result is that float type.
    private static bool PropagateArithmetic(Instruction instruction, MethodAnalysisContext method)
    {
        if (instruction.Operands is not [LocalVariable { Type: null } destination, var left, var right])
            return false;

        if ((FloatOperandType(left, method) ?? FloatOperandType(right, method)) is not { } floatType)
            return false;

        return SetTypeIfUnknown(destination, floatType);
    }

    // An integer operand makes the result an integer. Excludes bool operands so flag logic stays boolean.
    private static bool PropagateIntegerResult(Instruction instruction, MethodAnalysisContext method)
    {
        if (instruction.Operands[0] is not LocalVariable { Type: null } destination)
            return false;

        for (var i = 1; i < instruction.Operands.Count; i++)
            if (IntegerResultType(instruction.Operands[i], method) is { } integerType)
                return SetTypeIfUnknown(destination, integerType);

        return false;
    }

    private static TypeAnalysisContext? IntegerResultType(IOperand operand, MethodAnalysisContext method)
    {
        var type = operand switch
        {
            LocalVariable { Type: { } localType } => localType,
            FieldReference field => field.Field.FieldType,
            _ => null,
        };

        return type?.FullName switch
        {
            "System.Byte" or "System.SByte" or "System.Int16" or "System.UInt16"
                or "System.Int32" or "System.UInt32" or "System.Char" => method.AppContext.SystemTypes.SystemInt32Type,
            "System.Int64" or "System.UInt64" => method.AppContext.SystemTypes.SystemInt64Type,
            _ => null,
        };
    }

    private static TypeAnalysisContext? FloatOperandType(IOperand operand, MethodAnalysisContext method) =>
        operand switch
        {
            FloatLiteral => method.AppContext.SystemTypes.SystemSingleType,
            DoubleLiteral => method.AppContext.SystemTypes.SystemDoubleType,
            LocalVariable { Type: { FullName: "System.Single" } single } => single,
            LocalVariable { Type: { FullName: "System.Double" } @double } => @double,
            _ => null,
        };

    private static bool PropagateMove(Instruction move, int pointerSize)
    {
        var destination = move.Operands[0];
        var source = move.Operands[1];

        if (destination is LocalVariable destLocal && source is LocalVariable sourceLocal)
        {
            if (SetTypeIfUnknown(destLocal, sourceLocal.Type))
                return true;

            if (destLocal.Type != null && !IsSyntheticHandleOrByRef(destLocal.Type))
                return SetTypeIfUnknown(sourceLocal, destLocal.Type);

            return false;
        }

        // Move local, field: a field load types its result with the field's type. This is the edge
        // that lets the loaded value go on to be the base of a further field access.
        if (destination is LocalVariable loadDest && source is FieldReference loadField)
            return SetTypeIfUnknown(loadDest, loadField.Field.FieldType);

        // Move field, local: a field store types the stored value with the field's type.
        if (destination is FieldReference storeField && source is LocalVariable storeSource)
            return SetTypeIfUnknown(storeSource, storeField.Field.FieldType);

        // An element of T[] is a T, whether we loaded it (reference arrays) or only computed its address
        if (destination is LocalVariable { Type: null } elementDest
            && source is MemoryOperand { Base: LocalVariable { Type: SzArrayTypeAnalysisContext { ElementType: { } elementType } } } elementAccess
            && (elementAccess.Index != null || elementAccess.Addend >= 4L * pointerSize))
            return SetTypeIfUnknown(elementDest, elementType);

        // Move local, [byref]: dereferencing a managed pointer to a reference type yields that referent
        // (a struct byref accesses fields directly with no deref, so this only fires for class referents).
        if (destination is LocalVariable { Type: null } derefDest
            && source is MemoryOperand { Index: null, Scale: 0, Addend: 0, Base: LocalVariable { Type: ByRefTypeAnalysisContext { ElementType: { IsValueType: false } referent } } })
            return SetTypeIfUnknown(derefDest, referent);

        // Move local, [obj]: offset 0 of a reference-typed value is its klass pointer.
        if (destination is LocalVariable { Type: null } klassDest
            && source is MemoryOperand { Index: null, Scale: 0, Addend: 0, Base: LocalVariable { Type: { } baseType } }
            && baseType is not (RuntimeClassTypeAnalysisContext or StaticFieldStorageTypeAnalysisContext or RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext or ByRefTypeAnalysisContext)
            && !baseType.IsValueType)
            return SetTypeIfUnknown(klassDest, new RuntimeClassTypeAnalysisContext(baseType, baseType.DeclaringAssembly));

        return false;
    }

    private static bool IsSyntheticHandleOrByRef(TypeAnalysisContext type) =>
        type is RuntimeClassTypeAnalysisContext or StaticFieldStorageTypeAnalysisContext
            or RgctxTableTypeAnalysisContext or MethodRgctxTableTypeAnalysisContext
            or RuntimeMethodInfoAnalysisContext or RuntimeFieldInfoAnalysisContext
            or ByRefTypeAnalysisContext;

    private static bool PropagatePhi(Instruction phi, TypeAnalysisContext objectType)
    {
        if (phi.Operands[0] is not LocalVariable destination)
            return false;

        var changed = false;

        if (destination.Type == null)
        {
            var joined = (TypeAnalysisContext?)null;
            var allTyped = true;
            var hasSynthetic = false;
            var conflict = false;

            for (var i = 1; i < phi.Operands.Count; i++)
            {
                if (phi.Operands[i] is not LocalVariable { Type: { } inputType })
                {
                    allTyped = false;
                    continue;
                }

                if (IsSyntheticHandleOrByRef(inputType))
                    hasSynthetic = true;

                if (conflict)
                    continue;

                if (joined == null)
                    joined = inputType;
                else if (!ReferenceEquals(joined, inputType))
                {
                    joined = CommonSupertype(joined, inputType, objectType);
                    if (joined == null)
                        conflict = true;
                }
            }

            if (!conflict && joined != null && (!hasSynthetic || (allTyped && AllInputsSameType(phi, joined))))
                changed |= SetTypeIfUnknown(destination, joined);
        }

        if (destination.Type != null && !IsSyntheticHandleOrByRef(destination.Type))
        {
            for (var i = 1; i < phi.Operands.Count; i++)
            {
                if (phi.Operands[i] is LocalVariable input)
                    changed |= SetTypeIfUnknown(input, destination.Type);
            }
        }

        return changed;
    }

    private static bool AllInputsSameType(Instruction phi, TypeAnalysisContext expected)
    {
        for (var i = 1; i < phi.Operands.Count; i++)
        {
            if (phi.Operands[i] is not LocalVariable { Type: { } t } || !ReferenceEquals(t, expected))
                return false;
        }

        return true;
    }

    private static TypeAnalysisContext? CommonSupertype(TypeAnalysisContext a, TypeAnalysisContext b, TypeAnalysisContext objectType)
    {
        if (ReferenceEquals(a, b))
            return a;

        if (IsSyntheticHandleOrByRef(a) || IsSyntheticHandleOrByRef(b) || a.IsValueType || b.IsValueType)
            return null;

        var ancestors = new HashSet<TypeAnalysisContext>();
        for (var cur = a; cur != null && ancestors.Add(cur); cur = cur.BaseType) { }

        for (var cur = b; cur != null; cur = cur.BaseType)
        {
            if (ancestors.Contains(cur))
                return cur;
        }

        return objectType;
    }

    private static bool PropagateFromCallParameters(MethodAnalysisContext method, List<Instruction> calls, Dictionary<LocalVariable, LocalVariable>? addressesOf)
    {
        var changed = false;
        var voidType = method.AppContext.SystemTypes.SystemVoidType;

        LocalVariable? Addressed(IOperand operand) => operand switch
        {
            AddressOf { Target: LocalVariable direct } => direct,
            LocalVariable local when addressesOf != null && addressesOf.TryGetValue(local, out var indirect) => indirect,
            _ => null
        };

        for (var ii = 0; ii < calls.Count; ii++)
        {
            var instruction = calls[ii];
            if (!instruction.IsCall)
                continue;

            if (instruction.Operands[0] is not MethodAnalysisContext calledMethod)
                continue;

            if (instruction.Destination is LocalVariable returnValue)
            {
                var producedType = calledMethod.Name is ".ctor" or ".cctor" ? calledMethod.DeclaringType : calledMethod.ReturnType;

                if (producedType != voidType)
                    changed |= SetTypeIfUnknown(returnValue, producedType);
            }

            var thisParamIndex = instruction.OpCode == OpCode.CallVoid ? 1 : 2;

            if (!calledMethod.IsStatic
                && thisParamIndex < instruction.Operands.Count
                && instruction.Operands[thisParamIndex] is LocalVariable thisParam)
            {
                changed |= SetTypeIfUnknown(thisParam, calledMethod.DeclaringType);
            }

            if (!calledMethod.IsStatic
                && thisParamIndex < instruction.Operands.Count
                && Addressed(instruction.Operands[thisParamIndex]) is { } addressedReceiver
                && calledMethod.DeclaringType is { IsValueType: true } valueType)
            {
                changed |= SetTypeIfUnknown(addressedReceiver, valueType);
            }

            var paramOffset = calledMethod.IsStatic ? 1 : 2;
            if (instruction.OpCode == OpCode.Call)
                paramOffset += 1;

            for (var i = paramOffset; i < instruction.Operands.Count; i++)
            {
                var parameterIndex = i - paramOffset;
                if (parameterIndex > calledMethod.Parameters.Count - 1)
                    continue;

                var parameterType = calledMethod.Parameters[parameterIndex].ParameterType;

                if (parameterType is ByRefTypeAnalysisContext { ElementType: { } referencedType }
                    && Addressed(instruction.Operands[i]) is { } referenced)
                {
                    changed |= SetTypeIfUnknown(referenced, referencedType);
                    continue;
                }

                if (instruction.Operands[i] is LocalVariable local)
                    changed |= SetTypeIfUnknown(local, parameterType);
            }
        }

        return changed;
    }

    private static void PropagateFromParameters(MethodAnalysisContext method)
    {
        // 'this'
        if (!method.IsStatic)
        {
            var thisLocal = method.ParameterLocals.FirstOrDefault(p => p.IsThis);
            if (thisLocal != null)
                thisLocal.Type = method.DeclaringType is { GenericParameters.Count: > 0 } generic
                    ? new GenericInstanceTypeAnalysisContext(generic, generic.GenericParameters)
                    : method.DeclaringType;
        }

        if (method.ParameterLocals.FirstOrDefault(p => p.IsMethodInfo) is { } methodInfoLocal && method.DeclaringType is { } owner)
            methodInfoLocal.Type = new RuntimeMethodInfoAnalysisContext(method, owner.DeclaringAssembly);

        if (method.Parameters.Count == 0)
            return;

        // Normal params
        foreach (var local in method.ParameterLocals)
        {
            if (local.IsThis || local.IsMethodInfo)
                continue;

            if (local.ParameterIndex >= 0 && local.ParameterIndex < method.Parameters.Count)
                local.Type = method.Parameters[local.ParameterIndex].ParameterType;
        }
    }

    private static bool PropagateFromReturn(MethodAnalysisContext method)
    {
        if (method.IsVoid)
            return false;

        var changed = false;

        foreach (var block in method.ControlFlowGraph!.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction.OpCode == OpCode.Return && instruction.Operands.Count == 1 && instruction.Operands[0] is LocalVariable local)
                    changed |= SetTypeIfUnknown(local, method.ReturnType);
            }
        }

        return changed;
    }
}
