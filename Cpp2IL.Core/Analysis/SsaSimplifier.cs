using System.Collections.Generic;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// Copy and constant propagation, performed while the graph is still in SSA form.
/// </summary>
public static class SsaSimplifier
{
    public static void Run(MethodAnalysisContext method) => Run(method.ControlFlowGraph!, method.ParameterLocals);

    public static void Run(ISILControlFlowGraph cfg, List<LocalVariable> parameterLocals)
    {
        SimplifyTrivialPhis(cfg);

        // dest -> value for every forwardable copy/constant
        var forwarded = new Dictionary<LocalVariable, IOperand>();

        foreach (var block in cfg.Blocks)
            foreach (var instruction in block.Instructions)
                if (instruction.OpCode == OpCode.Move
                    && instruction.Operands[0] is LocalVariable dest
                    && !parameterLocals.Contains(dest)
                    && IsForwardable(instruction.Operands[1]))
                    forwarded[dest] = instruction.Operands[1];

        if (forwarded.Count == 0)
            return;

        var resolved = new Dictionary<LocalVariable, IOperand>();
        foreach (var dest in forwarded.Keys)
            resolved[dest] = Resolve(dest, forwarded);

        foreach (var block in cfg.Blocks)
            foreach (var instruction in block.Instructions)
                ReplaceUses(instruction, resolved);

        var reads = CollectReadLocals(cfg);
        foreach (var block in cfg.Blocks)
            foreach (var instruction in block.Instructions)
                if (instruction.OpCode == OpCode.Move
                    && instruction.Operands[0] is LocalVariable dest
                    && forwarded.ContainsKey(dest)
                    && !reads.Contains(dest))
                {
                    instruction.OpCode = OpCode.Nop;
                    instruction.SetOperands();
                }
    }

    private static void SimplifyTrivialPhis(ISILControlFlowGraph cfg)
    {
        foreach (var block in cfg.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction.OpCode != OpCode.Phi || instruction.Operands.Count < 2)
                    continue;

                var dest = instruction.Operands[0];
                var unique = (IOperand?)null;
                var trivial = true;

                for (var i = 1; i < instruction.Operands.Count; i++)
                {
                    var input = instruction.Operands[i];
                    if (Equals(input, dest))
                        continue;

                    if (unique == null)
                        unique = input;
                    else if (!Equals(unique, input))
                    {
                        trivial = false;
                        break;
                    }
                }

                if (trivial && unique != null)
                {
                    instruction.OpCode = OpCode.Move;
                    instruction.SetOperands(dest, unique);
                }
            }
        }
    }

    // Follows local-to-local copies to the end of the chain. The visited set guards against a cycle a
    // malformed graph could present; a well-formed SSA graph (definitions dominate uses) has none.
    private static IOperand Resolve(LocalVariable dest, Dictionary<LocalVariable, IOperand> forwarded)
    {
        var value = forwarded[dest];
        var visited = new HashSet<LocalVariable> { dest };

        while (value is LocalVariable next && forwarded.TryGetValue(next, out var nextValue) && visited.Add(next))
            value = nextValue;

        return value;
    }

    private static void ReplaceUses(Instruction instruction, Dictionary<LocalVariable, IOperand> resolved)
    {
        var destIndex = instruction.Destination is LocalVariable ? instruction.DestinationOperandIndex : -1;

        for (var i = 0; i < instruction.Operands.Count; i++)
        {
            if (i == destIndex)
                continue;

            switch (instruction.Operands[i])
            {
                case LocalVariable local when resolved.TryGetValue(local, out var value):
                    instruction.SetOperand(i, value);
                    break;

                case MemoryOperand memory:
                    if (memory.Base is LocalVariable baseLocal && resolved.TryGetValue(baseLocal, out var baseValue) && baseValue is LocalVariable baseReplacement)
                        memory.Base = baseReplacement;
                    if (memory.Index is LocalVariable indexLocal && resolved.TryGetValue(indexLocal, out var indexValue) && indexValue is LocalVariable indexReplacement)
                        memory.Index = indexReplacement;
                    instruction.SetOperand(i, memory);
                    break;

                case FieldReference { Local: { } fieldLocal } field when resolved.TryGetValue(fieldLocal, out var fieldValue) && fieldValue is LocalVariable fieldReplacement:
                    field.Local = fieldReplacement;
                    break;

                case ArrayAccess array:
                    if (resolved.TryGetValue(array.Array, out var arrVal) && arrVal is LocalVariable arrRepl)
                        array.Array = arrRepl;
                    if (array.Index is LocalVariable idxLocal && resolved.TryGetValue(idxLocal, out var idxVal))
                        array.Index = idxVal;
                    break;

                case ArrayLength length when resolved.TryGetValue(length.Array, out var lenVal) && lenVal is LocalVariable lenRepl:
                    length.Array = lenRepl;
                    break;

                case AddressOf { Target: ArrayAccess addressedArray }:
                    if (resolved.TryGetValue(addressedArray.Array, out var aArrVal) && aArrVal is LocalVariable aArrRepl)
                        addressedArray.Array = aArrRepl;
                    if (addressedArray.Index is LocalVariable aIdxLocal && resolved.TryGetValue(aIdxLocal, out var aIdxVal))
                        addressedArray.Index = aIdxVal;
                    break;
            }
        }
    }

    private static HashSet<LocalVariable> CollectReadLocals(ISILControlFlowGraph cfg)
    {
        var reads = new HashSet<LocalVariable>();

        foreach (var block in cfg.Blocks)
            foreach (var instruction in block.Instructions)
            {
                var destIndex = instruction.Destination is LocalVariable ? instruction.DestinationOperandIndex : -1;

                for (var i = 0; i < instruction.Operands.Count; i++)
                {
                    if (i == destIndex)
                        continue;

                    switch (instruction.Operands[i])
                    {
                        case LocalVariable local:
                            reads.Add(local);
                            break;
                        case MemoryOperand memory:
                            if (memory.Base is LocalVariable baseLocal)
                                reads.Add(baseLocal);
                            if (memory.Index is LocalVariable indexLocal)
                                reads.Add(indexLocal);
                            break;
                        case FieldReference { Local: { } fieldLocal }:
                            reads.Add(fieldLocal);
                            break;
                        case AddressOf { Target: LocalVariable addressed }:
                            reads.Add(addressed);
                            break;
                        case AddressOf { Target: ArrayAccess addressedArray }:
                            reads.Add(addressedArray.Array);
                            if (addressedArray.Index is LocalVariable addressedIndex)
                                reads.Add(addressedIndex);
                            break;
                        case ArrayAccess array:
                            reads.Add(array.Array);
                            if (array.Index is LocalVariable arrayIndex)
                                reads.Add(arrayIndex);
                            break;
                        case ArrayLength length:
                            reads.Add(length.Array);
                            break;
                    }
                }
            }

        return reads;
    }

    // Pure values that are safe to duplicate across uses: other locals (copies) and constants. Memory
    // and field loads are excluded so a load is never re-executed; they are handled post-SSA instead.
    private static bool IsForwardable(IOperand value) =>
        value switch
        {
            LocalVariable => true,
            MemoryOperand => false,
            FieldReference => false,
            _ => true
        };
}
