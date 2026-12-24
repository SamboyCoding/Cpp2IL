using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.Analysis;

//Recovers IndirectCall (call reg) for delegate invoke back to actual calls on Invoke
public static class DelegateInvokeRecovery
{
    public static void Run(MethodAnalysisContext method)
    {
        var cfg = method.ControlFlowGraph!;
        var invokeImplOffset = Il2CppRuntimeOffsets.DelegateInvokeImpl(method.AppContext);

        var definitions = new Dictionary<LocalVariable, Instruction>();
        foreach (var block in cfg.Blocks)
            foreach (var instruction in block.Instructions)
                if (instruction.Destination is LocalVariable dst)
                    definitions[dst] = instruction;

        foreach (var block in cfg.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction.OpCode != OpCode.IndirectCall)
                    continue;

                if (GetInvokeImplLoad(instruction, definitions) is not { } memory)
                    continue;

                if (memory.Addend != invokeImplOffset || memory.Index != null || memory.Scale != 0)
                    continue;

                if (memory.Base is not LocalVariable { Type: { } delegateType } delegateLocal || !IsDelegateType(delegateType))
                    continue;

                if (ResolveInvokeMethod(delegateType) is not { } invoke)
                    continue;

                RewriteAsInvoke(instruction, delegateLocal, invoke);
            }
        }
    }

    private static bool IsDelegateType(TypeAnalysisContext type) =>
        type is GenericInstanceTypeAnalysisContext genericInstance ? genericInstance.GenericType.IsDelegate : type.IsDelegate;

    private static MethodAnalysisContext? ResolveInvokeMethod(TypeAnalysisContext delegateType)
    {
        if (delegateType is GenericInstanceTypeAnalysisContext genericInstance)
        {
            var baseInvoke = genericInstance.GenericType.Methods.FirstOrDefault(m => m.Name == "Invoke");
            return baseInvoke == null ? null : new ConcreteGenericMethodAnalysisContext(baseInvoke, genericInstance.GenericArguments, []);
        }

        return delegateType.Methods.FirstOrDefault(m => m.Name == "Invoke");
    }

    private static MemoryOperand? GetInvokeImplLoad(Instruction call, Dictionary<LocalVariable, Instruction> definitions)
    {
        if (call.Operands.Count == 0)
            return null;

        if (call.Operands[0] is MemoryOperand folded)
            return folded;

        if (call.Operands[0] is not LocalVariable target)
            return null;

        var visited = new HashSet<LocalVariable>();
        while (visited.Add(target) && definitions.TryGetValue(target, out var definition))
        {
            if (definition is { OpCode: OpCode.Move, Operands: [_, MemoryOperand loaded] })
                return loaded;

            if (definition is { OpCode: OpCode.Move, Operands: [_, LocalVariable source] })
            {
                target = source;
                continue;
            }

            break;
        }

        return null;
    }

    private static void RewriteAsInvoke(Instruction call, LocalVariable delegateLocal, MethodAnalysisContext invoke)
    {
        if (invoke.AppContext.InstructionSet.CallingConventionResolver is not { } callingConventions
            || !callingConventions.HasRawArgumentLayout(call, invoke.AppContext))
            return;

        if (invoke.IsVoid)
            call.RemoveOperandAt(1);

        call.OpCode = invoke.IsVoid ? OpCode.CallVoid : OpCode.Call;
        call.SetOperand(0, invoke);

        // the receiver register holds invoke_impl_this rather than the delegate itself
        call.SetOperand(invoke.IsVoid ? 1 : 2, delegateLocal);

        callingConventions.RemapRawArguments(call, invoke);
    }
}
