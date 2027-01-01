using System;
using System.Collections.Generic;
using System.Globalization;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

public static class SsaSimplifier
{
    public static void Run(MethodAnalysisContext method) => Run(method.ControlFlowGraph!, method.ParameterLocals);

    public static void Run(ISILControlFlowGraph cfg, List<LocalVariable> parameterLocals)
    {
        SimplifyTrivialPhis(cfg);

        // dest -> value for every forwardable copy/constant
        var addressed = CollectAddressedLocals(cfg);
        var forwarded = new Dictionary<LocalVariable, IOperand>();

        foreach (var block in cfg.Blocks)
            foreach (var instruction in block.Instructions)
                if (instruction.OpCode == OpCode.Move
                    && instruction.Operands[0] is LocalVariable dest
                    && !parameterLocals.Contains(dest)
                    && !addressed.Contains(dest)
                    && IsForwardable(instruction.Operands[1], addressed))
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
        {
            var instructions = block.Instructions;
            for (var i = 0; i < instructions.Count; i++)
                instructions[i].ForEachReadLocal(reads, static (local, set) => set.Add(local));
        }

        return reads;
    }

    // Locals whose address is taken may be mutated indirectly through a callee or pointer store.
    // For multi-word value types on the stack (e.g. Vector3/Rect/Matrix4x4), taking the address
    // of the base slot also aliases overlapping sub-slots at positive offsets within the struct.
    private static HashSet<LocalVariable> CollectAddressedLocals(ISILControlFlowGraph cfg)
    {
        var addressed = new HashSet<LocalVariable>();
        var addressedStackOffsets = new List<int>();

        foreach (var block in cfg.Blocks)
            foreach (var instruction in block.Instructions)
                foreach (var operand in instruction.Operands)
                    if (operand is AddressOf { Target: LocalVariable target })
                    {
                        addressed.Add(target);
                        if (TryParseStackSlotOffset(target.Register.Name, out var offset))
                            addressedStackOffsets.Add(offset);
                    }

        if (addressedStackOffsets.Count > 0)
        {
            foreach (var block in cfg.Blocks)
                foreach (var instruction in block.Instructions)
                    foreach (var operand in instruction.Operands)
                        if (operand is LocalVariable local
                            && TryParseStackSlotOffset(local.Register.Name, out var localOffset))
                        {
                            foreach (var baseOffset in addressedStackOffsets)
                            {
                                if (localOffset >= baseOffset && localOffset < baseOffset + 64)
                                {
                                    addressed.Add(local);
                                    break;
                                }
                            }
                        }
        }

        return addressed;
    }

    internal static bool TryParseStackSlotOffset(string? registerName, out int offset)
    {
        offset = 0;
        if (string.IsNullOrEmpty(registerName) || !registerName.StartsWith("stack_"))
            return false;

        var span = registerName.AsSpan(6);
        var negative = span.Length > 0 && span[0] == '-';
        if (negative)
            span = span[1..];

        if (!int.TryParse(span, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var mag))
            return false;

        offset = negative ? -mag : mag;
        return true;
    }

    // Strict whitelist of pure values safe to forward unconditionally in SSA.
    // Excludes MemoryOperand, FieldReference, ArrayAccess, ArrayLength, and AddressOf so
    // mutable loads/addresses are never duplicated or reordered across intervening stores/calls.
    private static bool IsForwardable(IOperand value, HashSet<LocalVariable> addressed) =>
        value switch
        {
            LocalVariable local => !addressed.Contains(local),
            Immediate => true,
            FloatLiteral => true,
            DoubleLiteral => true,
            StringLiteral => true,
            TypeAnalysisContext => true,
            MethodAnalysisContext => true,
            _ => false
        };
}
