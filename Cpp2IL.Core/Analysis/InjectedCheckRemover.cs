using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

// Remove null and bounds checks which are explicit in il2cpp but implicit in IL
public static class InjectedCheckRemover
{
    public static void Run(MethodAnalysisContext method) => Run(method.ControlFlowGraph!);

    public static void Run(ISILControlFlowGraph cfg)
    {
        var defOf = BuildDefMap(cfg);
        var removedAny = false;

        foreach (var block in cfg.Blocks)
        {
            if (block.BlockType != BlockType.TwoWay || block.Instructions.Count == 0)
                continue;

            var terminator = block.Instructions[^1];

            if (terminator.OpCode != OpCode.ConditionalJump)
                continue;

            if (terminator.Operands[0] is not Block taken || terminator.Operands[1] is not LocalVariable condition
                || !defOf.TryGetValue(condition, out var definition))
                continue;

            var fallthrough = block.Successors.FirstOrDefault(s => s != taken);

            if (GetInjectedThrowType(taken) is { } takenThrow && IsInjectedCheck(definition, takenThrow, inverted: false))
            {
                terminator.OpCode = OpCode.Nop;
                terminator.SetOperands();
                cfg.RemoveEdge(block, taken);
                block.CalculateBlockType();
                removedAny = true;
            }
            else if (fallthrough != null && GetInjectedThrowType(fallthrough) is { } fallthroughThrow
                     && IsInjectedCheck(definition, fallthroughThrow, inverted: true))
            {
                terminator.OpCode = OpCode.Jump;
                terminator.SetOperands(taken);
                cfg.RemoveEdge(block, fallthrough);
                block.CalculateBlockType();
                removedAny = true;
            }
        }

        if (!removedAny)
            return;

        cfg.RemoveUnreachableBlocks();
        DeadCodeEliminator.Run(cfg);
    }

    private static bool IsInjectedCheck(Instruction definition, string thrownType, bool inverted) =>
        thrownType switch
        {
            "System.NullReferenceException" =>
                definition.OpCode == (inverted ? OpCode.CheckNotEqual : OpCode.CheckEqual)
                && (definition.Operands[1] is Immediate { Value: 0 } || definition.Operands[2] is Immediate { Value: 0 }),
            "System.IndexOutOfRangeException" =>
                definition.OpCode is >= OpCode.CheckEqual and <= OpCode.CheckLessOrEqual,
            _ => false
        };

    // The full name of the exception if this block does nothing but throw an injected check's exception, else null.
    private static string? GetInjectedThrowType(Block block)
    {
        string? thrown = null;

        foreach (var instruction in block.Instructions)
        {
            switch (instruction.OpCode)
            {
                case OpCode.Nop or OpCode.Interrupt:
                case OpCode.Return when thrown != null:
                    continue;

                case OpCode.Throw when thrown == null
                    && instruction.Operands is [TypeAnalysisContext { FullName: "System.NullReferenceException" or "System.IndexOutOfRangeException" } exception]:
                    thrown = exception.FullName;
                    continue;

                default:
                    return null;
            }
        }

        return thrown;
    }

    private static Dictionary<LocalVariable, Instruction> BuildDefMap(ISILControlFlowGraph cfg)
    {
        var defs = new Dictionary<LocalVariable, Instruction>();

        foreach (var instruction in cfg.Instructions)
            if (instruction.Destination is LocalVariable local)
                defs[local] = instruction;

        return defs;
    }
}
