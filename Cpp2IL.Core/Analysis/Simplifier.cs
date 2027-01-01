using System.Collections.Generic;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

public static class Simplifier
{
    public static void Simplify(MethodAnalysisContext method)
    {
        new SimplifierContext(method).Process();
    }

    private readonly ref struct SimplifierContext(MethodAnalysisContext method)
    {
        private readonly ISILControlFlowGraph _graph = method.ControlFlowGraph!;
        private readonly HashSet<Block> _visited = [];
        private readonly Stack<(Block, int)> _workStack = [];
        private readonly HashSet<Block> _bfsVisited = [];
        private readonly Queue<Block> _bfsQueue = [];

        public void Process()
        {
            InlineLocals();

            var constantsChanged = false;
            while (InlineConstantsSinglePass())
                constantsChanged = true;

            if (constantsChanged)
                InlineLocals();

            _graph.RemoveNops();
            _graph.RemoveEmptyBlocks();
        }

        private bool InlineConstantsSinglePass()
        {
            var changed = false;
            var (definitionCounts, useCounts, usedByMemoryLocals) = AnalyzeLocals();

            _bfsVisited.Clear();
            _bfsQueue.Clear();
            _bfsQueue.Enqueue(_graph.EntryBlock);
            _bfsVisited.Add(_graph.EntryBlock);

            while (_bfsQueue.Count > 0)
            {
                var block = _bfsQueue.Dequeue();
                var instructions = block.Instructions;

                for (var i = 0; i < instructions.Count; i++)
                {
                    var instruction = instructions[i];

                    if (instruction.OpCode == OpCode.Move && instruction.Operands[0] is LocalVariable local)
                    {
                        if (!useCounts.TryGetValue(local, out var totalUses) || totalUses == 0)
                            continue;

                        var isSingleDef = !definitionCounts.TryGetValue(local, out var defs) || defs <= 1;

                        // if single-def and used as a memory/field/array/address base anywhere, constants can never inline into it
                        if (isSingleDef && usedByMemoryLocals.Contains(local))
                            continue;

                        if (!isSingleDef)
                        {
                            if (!IsLocalUsedAfterInstruction(block, i + 1, local, out var usedByMemory) || usedByMemory)
                                continue;
                        }

                        var replaced = ReplaceLocalsUntilReassignment(block, i + 1, local, instruction.Operands[1], stopAtJoins: !isSingleDef, isSingleDef ? totalUses : int.MaxValue, useCounts);

                        if (replaced == 0)
                            continue;

                        if (!isSingleDef || replaced < totalUses)
                        {
                            if (IsLocalUsedAfterInstruction(block, i + 1, local, out _))
                                continue;
                        }

                        instruction.OpCode = OpCode.Nop;
                        instruction.SetOperands();
                        changed = true;
                    }
                }

                var succs = block.Successors;
                for (var s = 0; s < succs.Count; s++)
                {
                    if (_bfsVisited.Add(succs[s]))
                        _bfsQueue.Enqueue(succs[s]);
                }
            }

            return changed;
        }

        private void InlineLocals()
        {
            var (definitionCounts, useCounts, _) = AnalyzeLocals();

            _bfsVisited.Clear();
            _bfsQueue.Clear();
            _bfsQueue.Enqueue(_graph.EntryBlock);
            _bfsVisited.Add(_graph.EntryBlock);

            while (_bfsQueue.Count > 0)
            {
                var block = _bfsQueue.Dequeue();
                var instructions = block.Instructions;

                for (var i = 0; i < instructions.Count; i++)
                {
                    var instruction = instructions[i];

                    if (instruction is { OpCode: OpCode.Move, Operands: [LocalVariable local, LocalVariable source] })
                    {
                        if (!useCounts.TryGetValue(local, out var totalUses) || totalUses == 0)
                        {
                            instruction.OpCode = OpCode.Nop;
                            instruction.SetOperands();
                            continue;
                        }

                        var isSingleDef = !definitionCounts.TryGetValue(local, out var defs) || defs <= 1;
                        var sourceMultiDef = definitionCounts.TryGetValue(source, out var srcDefs) && srcDefs > 1;

                        var replaced = ReplaceLocalsUntilReassignment(block, i + 1, local, source, stopAtJoins: !isSingleDef || sourceMultiDef, isSingleDef ? totalUses : int.MaxValue, useCounts);

                        if (!isSingleDef || replaced < totalUses)
                        {
                            if (IsLocalUsedAfterInstruction(block, i + 1, local, out _))
                                continue;
                        }

                        instruction.OpCode = OpCode.Nop;
                        instruction.SetOperands();
                    }
                }

                var succs = block.Successors;
                for (var s = 0; s < succs.Count; s++)
                {
                    if (_bfsVisited.Add(succs[s]))
                        _bfsQueue.Enqueue(succs[s]);
                }
            }
        }

        private (Dictionary<LocalVariable, int> Defs, Dictionary<LocalVariable, int> Uses, HashSet<LocalVariable> UsedByMemory) AnalyzeLocals()
        {
            var defs = new Dictionary<LocalVariable, int>();
            var uses = new Dictionary<LocalVariable, int>();
            var usedByMemory = new HashSet<LocalVariable>();
            var blocks = _graph.Blocks;

            for (var b = 0; b < blocks.Count; b++)
            {
                var instructions = blocks[b].Instructions;
                for (var i = 0; i < instructions.Count; i++)
                {
                    var instr = instructions[i];
                    if (instr.OpCode == OpCode.Nop)
                        continue;

                    var destIndex = -1;
                    if (instr.Destination is LocalVariable defLocal)
                    {
                        destIndex = instr.DestinationOperandIndex;
                        defs[defLocal] = defs.TryGetValue(defLocal, out var dc) ? dc + 1 : 1;
                    }

                    var operands = instr.Operands;
                    for (var j = 0; j < operands.Count; j++)
                    {
                        var operand = operands[j];
                        if (j != destIndex && operand is LocalVariable direct)
                        {
                            uses[direct] = uses.TryGetValue(direct, out var uc) ? uc + 1 : 1;
                            continue;
                        }

                        switch (operand)
                        {
                            case MemoryOperand memory:
                                if (memory.Base is LocalVariable memBase)
                                {
                                    uses[memBase] = uses.TryGetValue(memBase, out var c) ? c + 1 : 1;
                                    usedByMemory.Add(memBase);
                                }
                                if (memory.Index is LocalVariable memIndex)
                                {
                                    uses[memIndex] = uses.TryGetValue(memIndex, out var c) ? c + 1 : 1;
                                    usedByMemory.Add(memIndex);
                                }
                                break;
                            case FieldReference { Local: { } fieldLocal }:
                                uses[fieldLocal] = uses.TryGetValue(fieldLocal, out var fc) ? fc + 1 : 1;
                                usedByMemory.Add(fieldLocal);
                                break;
                            case ArrayAccess array:
                                uses[array.Array] = uses.TryGetValue(array.Array, out var ac) ? ac + 1 : 1;
                                usedByMemory.Add(array.Array);
                                if (array.Index is LocalVariable idxLocal)
                                {
                                    uses[idxLocal] = uses.TryGetValue(idxLocal, out var ic) ? ic + 1 : 1;
                                    usedByMemory.Add(idxLocal);
                                }
                                break;
                            case ArrayLength length:
                                uses[length.Array] = uses.TryGetValue(length.Array, out var lc) ? lc + 1 : 1;
                                usedByMemory.Add(length.Array);
                                break;
                            case AddressOf { Target: LocalVariable addressed }:
                                uses[addressed] = uses.TryGetValue(addressed, out var adc) ? adc + 1 : 1;
                                usedByMemory.Add(addressed);
                                break;
                            case AddressOf { Target: ArrayAccess addressedArr }:
                                uses[addressedArr.Array] = uses.TryGetValue(addressedArr.Array, out var aac) ? aac + 1 : 1;
                                usedByMemory.Add(addressedArr.Array);
                                if (addressedArr.Index is LocalVariable aIdxLocal)
                                {
                                    uses[aIdxLocal] = uses.TryGetValue(aIdxLocal, out var aic) ? aic + 1 : 1;
                                    usedByMemory.Add(aIdxLocal);
                                }
                                break;
                        }
                    }
                }
            }

            return (defs, uses, usedByMemory);
        }

        private int ReplaceLocalsUntilReassignment(Block startBlock, int startIndex, LocalVariable local,
            IOperand replacement, bool stopAtJoins, int maxReplacements, Dictionary<LocalVariable, int> useCounts)
        {
            var readsMutableMemory = IsMutableMemoryRead(replacement);
            var replacementLocal = replacement as LocalVariable;
            var replacedCount = 0;

            _visited.Clear();
            _workStack.Clear();
            _visited.Add(startBlock);
            _workStack.Push((startBlock, startIndex));

            while (_workStack.Count > 0)
            {
                var (currentBlock, index) = _workStack.Pop();
                var stopped = false;
                var instructions = currentBlock.Instructions;

                for (var i = index; i < instructions.Count; i++)
                {
                    var instruction = instructions[i];
                    if (instruction.OpCode == OpCode.Nop)
                        continue;

                    var destIndex = instruction.Destination is LocalVariable ? instruction.DestinationOperandIndex : -1;
                    var operands = instruction.Operands;

                    for (var j = 0; j < operands.Count; j++)
                    {
                        if (j == destIndex)
                            continue;

                        var operand = operands[j];

                        if (ReferenceEquals(operand, local))
                        {
                            instruction.SetOperand(j, replacement);
                            replacedCount++;
                        }
                        else if (replacementLocal != null && operand is MemoryOperand memory)
                        {
                            var modified = false;
                            if (ReferenceEquals(memory.Base, local))
                            {
                                memory.Base = replacementLocal;
                                modified = true;
                                replacedCount++;
                            }

                            if (ReferenceEquals(memory.Index, local))
                            {
                                memory.Index = replacementLocal;
                                modified = true;
                                replacedCount++;
                            }

                            if (modified)
                                instruction.SetOperand(j, memory);
                        }
                        else if (replacementLocal != null && operand is FieldReference field && ReferenceEquals(field.Local, local))
                        {
                            field.Local = replacementLocal;
                            replacedCount++;
                        }
                    }

                    // all known uses of this single-def local are replaced, no need to scan further
                    if (replacedCount >= maxReplacements)
                        goto Done;

                    if (instruction.Destination is LocalVariable destLocal
                        && (ReferenceEquals(destLocal, local) || OperandReferencesLocal(replacement, destLocal)))
                    {
                        stopped = true;
                        break;
                    }

                    if (readsMutableMemory && MayMutateMemory(instruction))
                    {
                        stopped = true;
                        break;
                    }
                }

                if (stopped)
                    continue;

                var succs = currentBlock.Successors;
                for (var s = 0; s < succs.Count; s++)
                {
                    var successor = succs[s];
                    if (stopAtJoins && successor.Predecessors.Count > 1)
                        continue;

                    if (_visited.Add(successor))
                        _workStack.Push((successor, 0));
                }
            }

        Done:
            if (replacedCount > 0)
            {
                if (useCounts.TryGetValue(local, out var cur))
                    useCounts[local] = cur > replacedCount ? cur - replacedCount : 0;

                if (replacementLocal != null)
                    useCounts[replacementLocal] = (useCounts.TryGetValue(replacementLocal, out var rc) ? rc : 0) + replacedCount;
            }

            return replacedCount;
        }

        private static bool IsMutableMemoryRead(IOperand operand) =>
            operand is FieldReference or ArrayAccess or ArrayLength
            || (operand is MemoryOperand mem && !mem.IsConstant);

        private static bool MayMutateMemory(Instruction instruction)
        {
            if (instruction.OpCode is OpCode.Call or OpCode.CallVoid or OpCode.IndirectCall or OpCode.IndirectJump)
                return true;

            var operands = instruction.Operands;
            if (instruction.OpCode == OpCode.Move && operands.Count > 0
                && operands[0] is FieldReference or MemoryOperand or ArrayAccess)
                return true;

            for (var i = 0; i < operands.Count; i++)
                if (operands[i] is AddressOf)
                    return true;

            return false;
        }

        private static bool OperandReferencesLocal(IOperand operand, LocalVariable target) =>
            operand switch
            {
                LocalVariable l => ReferenceEquals(l, target),
                FieldReference f => ReferenceEquals(f.Local, target),
                MemoryOperand m => ReferenceEquals(m.Base, target) || ReferenceEquals(m.Index, target),
                ArrayAccess a => ReferenceEquals(a.Array, target) || ReferenceEquals(a.Index, target),
                ArrayLength l => ReferenceEquals(l.Array, target),
                AddressOf { Target: { } t } => OperandReferencesLocal(t, target),
                _ => false,
            };

        private bool IsLocalUsedAfterInstruction(Block startBlock, int startIndex, LocalVariable local, out bool usedByMemory)
        {
            _visited.Clear();
            _workStack.Clear();
            _visited.Add(startBlock);
            _workStack.Push((startBlock, startIndex));

            usedByMemory = false;

            while (_workStack.Count > 0)
            {
                var (currentBlock, index) = _workStack.Pop();
                var redefined = false;
                var instructions = currentBlock.Instructions;

                for (var i = index; i < instructions.Count; i++)
                {
                    var instruction = instructions[i];
                    if (instruction.OpCode == OpCode.Nop)
                        continue;

                    var destIndex = instruction.Destination is LocalVariable ? instruction.DestinationOperandIndex : -1;
                    var operands = instruction.Operands;

                    for (var j = 0; j < operands.Count; j++)
                    {
                        var operand = operands[j];

                        if (j != destIndex && ReferenceEquals(operand, local))
                            return true;

                        switch (operand)
                        {
                            case FieldReference field when ReferenceEquals(field.Local, local):
                                usedByMemory = true;
                                return true;
                            case MemoryOperand memory when ReferenceEquals(memory.Base, local) || ReferenceEquals(memory.Index, local):
                                usedByMemory = true;
                                return true;
                            case ArrayAccess array when ReferenceEquals(array.Array, local) || ReferenceEquals(array.Index, local):
                                usedByMemory = true;
                                return true;
                            case ArrayLength length when ReferenceEquals(length.Array, local):
                                usedByMemory = true;
                                return true;
                            case AddressOf { Target: LocalVariable addressed } when ReferenceEquals(addressed, local):
                                usedByMemory = true;
                                return true;
                            case AddressOf { Target: ArrayAccess addressedArr } when ReferenceEquals(addressedArr.Array, local) || ReferenceEquals(addressedArr.Index, local):
                                usedByMemory = true;
                                return true;
                        }
                    }

                    if (instruction.Destination is LocalVariable destLocal && ReferenceEquals(destLocal, local))
                    {
                        redefined = true;
                        break;
                    }
                }

                if (redefined)
                    continue;

                var succs = currentBlock.Successors;
                for (var s = 0; s < succs.Count; s++)
                {
                    if (_visited.Add(succs[s]))
                        _workStack.Push((succs[s], 0));
                }
            }

            return false;
        }
    }
}
