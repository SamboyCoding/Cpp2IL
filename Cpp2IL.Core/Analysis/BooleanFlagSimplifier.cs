using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

public static class BooleanFlagSimplifier
{
    public static void Run(MethodAnalysisContext method)
    {
        var booleanType = method.AppContext.SystemTypes.SystemBooleanType;

        foreach (var block in method.ControlFlowGraph!.Blocks)
        foreach (var instruction in block.Instructions)
        {
            if (instruction.OpCode is not (OpCode.CheckEqual or OpCode.CheckNotEqual) || instruction.Operands.Count < 3)
                continue;

            var boolLocal = AnalysisHelpers.IsZero(instruction.Operands[2]) && instruction.Operands[1] is LocalVariable { Type: { } t1 } l1 && t1 == booleanType
                ? l1
                : AnalysisHelpers.IsZero(instruction.Operands[1]) && instruction.Operands[2] is LocalVariable { Type: { } t2 } l2 && t2 == booleanType
                    ? l2
                    : null;

            if (boolLocal == null)
                continue;

            instruction.OpCode = instruction.OpCode == OpCode.CheckNotEqual ? OpCode.Move : OpCode.Not;
            instruction.SetOperands(instruction.Operands[0], boolLocal);
        }
    }
}
