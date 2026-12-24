using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

internal static class AnalysisHelpers
{
    public static Dictionary<LocalVariable, Instruction> BuildDefMap(ISILControlFlowGraph cfg)
    {
        var defs = new Dictionary<LocalVariable, Instruction>();

        foreach (var block in cfg.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction.Destination is LocalVariable destination)
                    defs[destination] = instruction;
            }
        }

        return defs;
    }

    public static bool IsPureOpCode(OpCode opCode) =>
        opCode switch
        {
            OpCode.Move or OpCode.Phi
                or OpCode.Add or OpCode.Subtract or OpCode.Multiply or OpCode.Divide or OpCode.Modulo
                or OpCode.ShiftLeft or OpCode.ShiftRight
                or OpCode.And or OpCode.Or or OpCode.Xor
                or OpCode.Not or OpCode.BitwiseNot or OpCode.Negate => true,
            >= OpCode.CheckEqual and <= OpCode.CheckLessOrEqual => true,
            _ => false
        };

    public static bool IsZero(IOperand operand) => operand is Immediate { Value: 0 };

    public static bool SameParameterTypes(MethodAnalysisContext a, MethodAnalysisContext b)
    {
        for (var i = 0; i < a.Parameters.Count; i++)
        {
            if (!ReferenceEquals(a.Parameters[i].ParameterType, b.Parameters[i].ParameterType))
                return false;
        }

        return true;
    }

    public static (long Size, long Alignment)? PrimitiveSizeAndAlignment(TypeAnalysisContext type, int pointerSize)
    {
        if (type is GenericParameterTypeAnalysisContext or PointerTypeAnalysisContext || !type.IsValueType)
            return (pointerSize, pointerSize);

        if (type.IsEnumType && type.Fields.FirstOrDefault(f => !f.IsStatic) is { } underlying)
            return PrimitiveSizeAndAlignment(underlying.FieldType, pointerSize);

        return type.FullName switch
        {
            "System.Boolean" or "System.Byte" or "System.SByte" => (1, 1),
            "System.Int16" or "System.UInt16" or "System.Char" => (2, 2),
            "System.Int32" or "System.UInt32" or "System.Single" => (4, 4),
            "System.Int64" or "System.UInt64" or "System.Double" => (8, 8),
            "System.IntPtr" or "System.UIntPtr" => (pointerSize, pointerSize),
            _ => null
        };
    }

    public static void ExciseRegion(ISILControlFlowGraph cfg, Block guard, Block entry, Block merge, HashSet<Block> region) =>
        ExciseRegions(cfg, [(guard, entry, merge)], region);

    public static void ExciseRegions(ISILControlFlowGraph cfg, IEnumerable<(Block Guard, Block Entry, Block Merge)> guards, HashSet<Block> region)
    {
        var guardList = guards as IList<(Block Guard, Block Entry, Block Merge)> ?? guards.ToList();

        foreach (var merge in guardList.Select(g => g.Merge).Distinct())
        {
            for (var i = merge.Predecessors.Count - 1; i >= 0; i--)
            {
                if (!region.Contains(merge.Predecessors[i]))
                    continue;

                foreach (var phi in merge.Instructions)
                {
                    if (phi.OpCode == OpCode.Phi && 1 + i < phi.Operands.Count)
                        phi.RemoveOperandAt(1 + i);
                }

                merge.Predecessors.RemoveAt(i);
            }
        }

        foreach (var (guard, entry, merge) in guardList)
        {
            guard.Successors.Remove(entry);
            entry.Predecessors.Remove(guard);

            var terminator = guard.Instructions[^1];
            terminator.OpCode = OpCode.Jump;
            terminator.SetOperands(merge);
            guard.CalculateBlockType();
        }

        DetachAndRemoveBlocks(cfg, region);
    }

    public static void DetachAndRemoveBlocks(ISILControlFlowGraph cfg, HashSet<Block> blocks)
    {
        foreach (var block in blocks)
        {
            foreach (var successor in block.Successors)
                successor.Predecessors.Remove(block);
            foreach (var predecessor in block.Predecessors)
                predecessor.Successors.Remove(block);

            block.Successors.Clear();
            block.Predecessors.Clear();
            cfg.Blocks.Remove(block);
        }
    }
}
