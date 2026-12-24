using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

// Cytron et al. minimal SSA construction and destruction
public class SsaForm
{
    private readonly Dictionary<int, Stack<Register>> _stacks = new();
    private readonly Dictionary<int, int> _counter = new();
    private readonly Dictionary<int, Register> _repr = new();

    public static void Build(MethodAnalysisContext method)
        => Build(method.ControlFlowGraph!, method.DominatorInfo!);

    public static void Build(ISILControlFlowGraph graph, DominatorInfo dominatorInfo)
    {
        var ssa = new SsaForm();
        ssa.FindClobberingAddressTakes(graph);

        var defSites = ssa.CollectRegistersAndDefSites(graph);
        ssa.InsertPhiFunctions(defSites, dominatorInfo);
        ssa.Rename(graph.EntryBlock, dominatorInfo);
    }

    private readonly HashSet<Instruction> _clobbering = [];

    private void FindClobberingAddressTakes(ISILControlFlowGraph graph)
    {
        var visited = new HashSet<Block>();
        var queue = new Queue<Block>();

        foreach (var block in graph.Blocks)
        {
            var instructions = block.Instructions;
            for (var i = 0; i < instructions.Count; i++)
            {
                var instruction = instructions[i];
                var operands = instruction.Operands;

                for (var op = 0; op < operands.Count; op++)
                {
                    if (operands[op] is AddressOf { Target: Register addressed } && IsReadAfter(block, i, addressed, visited, queue))
                    {
                        _clobbering.Add(instruction);
                        break;
                    }
                }
            }
        }
    }

    private static bool IsReadAfter(Block block, int index, Register register, HashSet<Block> visited, Queue<Block> queue)
    {
        if (ScanForRead(block, index + 1, register, out var continuePastBlock))
            return true;

        if (!continuePastBlock)
            return false;

        visited.Clear();
        queue.Clear();
        foreach (var succ in block.Successors)
            queue.Enqueue(succ);

        while (queue.Count > 0)
        {
            var reachable = queue.Dequeue();

            if (!visited.Add(reachable))
                continue;

            if (ScanForRead(reachable, 0, register, out var keepGoing))
                return true;

            if (!keepGoing)
                continue;

            foreach (var successor in reachable.Successors)
                queue.Enqueue(successor);
        }

        return false;
    }

    // Scans a block from an index. Reports whether the register is read, and whether the paths beyond
    // this block are still worth following (they aren't once something has reassigned it).
    private static bool ScanForRead(Block block, int from, Register register, out bool continuePastBlock)
    {
        continuePastBlock = true;

        for (var i = from; i < block.Instructions.Count; i++)
        {
            var instruction = block.Instructions[i];

            if (Reads(instruction, register))
                return true;

            if (instruction.Destination is Register defined && defined.Number == register.Number)
            {
                continuePastBlock = false;
                return false;
            }
        }

        return false;
    }

    // A plain read of the register's value. The address-takes themselves don't count.
    private static bool Reads(Instruction instruction, Register register)
    {
        var destIndex = instruction.Destination is Register ? instruction.DestinationOperandIndex : -1;

        for (var i = 0; i < instruction.Operands.Count; i++)
        {
            if (i == destIndex)
                continue;

            var reads = instruction.Operands[i] switch
            {
                Register other => other.Number == register.Number,
                MemoryOperand memory => (memory.Base as Register?)?.Number == register.Number
                    || (memory.Index as Register?)?.Number == register.Number,
                _ => false
            };

            if (reads)
                return true;
        }

        return false;
    }

    private Dictionary<int, HashSet<Block>> CollectRegistersAndDefSites(ISILControlFlowGraph graph)
    {
        var defSites = new Dictionary<int, HashSet<Block>>();

        void AddRepr(Register reg)
        {
            if (!_repr.ContainsKey(reg.Number))
                _repr[reg.Number] = reg.Copy();
        }

        void AddDef(int regNumber, Block block)
        {
            if (!defSites.TryGetValue(regNumber, out var sites))
                defSites[regNumber] = sites = [];
            sites.Add(block);
        }

        foreach (var block in graph.Blocks)
        {
            var instructions = block.Instructions;
            for (var i = 0; i < instructions.Count; i++)
            {
                var instruction = instructions[i];

                if (instruction.Destination is Register destReg)
                {
                    AddRepr(destReg);
                    AddDef(destReg.Number, block);
                }

                if (instruction.ImplicitDefinition is { } clobbered)
                {
                    AddRepr(clobbered);
                    AddDef(clobbered.Number, block);
                }

                var isClobbering = _clobbering.Count > 0 && _clobbering.Contains(instruction);
                var operands = instruction.Operands;
                for (var op = 0; op < operands.Count; op++)
                {
                    switch (operands[op])
                    {
                        case Register register:
                            AddRepr(register);
                            break;
                        case AddressOf { Target: Register addressed }:
                            AddRepr(addressed);
                            if (isClobbering)
                                AddDef(addressed.Number, block);
                            break;
                        case MemoryOperand memory:
                            if (memory.Base is Register baseRegister)
                                AddRepr(baseRegister);
                            if (memory.Index is Register indexRegister)
                                AddRepr(indexRegister);
                            break;
                    }
                }
            }
        }

        return defSites;
    }

    private void InsertPhiFunctions(Dictionary<int, HashSet<Block>> defSites, DominatorInfo dominance)
    {
        var workList = new Queue<Block>();
        var onWorkList = new HashSet<Block>();
        var hasPhi = new HashSet<Block>();

        foreach (var kvp in defSites)
        {
            var regNumber = kvp.Key;
            var sites = kvp.Value;
            if (sites.Count == 1)
            {
                using var enumerator = sites.GetEnumerator();
                enumerator.MoveNext();
                if (!dominance.DominanceFrontier.TryGetValue(enumerator.Current, out var singleFrontier) || singleFrontier.Count == 0)
                    continue;
            }

            workList.Clear();
            onWorkList.Clear();
            hasPhi.Clear();

            foreach (var site in sites)
            {
                workList.Enqueue(site);
                onWorkList.Add(site);
            }

            while (workList.Count > 0)
            {
                var block = workList.Dequeue();

                if (!dominance.DominanceFrontier.TryGetValue(block, out var frontier))
                    continue;

                foreach (var frontierBlock in frontier)
                {
                    if (!hasPhi.Add(frontierBlock))
                        continue;

                    InsertPhiSkeleton(frontierBlock, regNumber);

                    if (onWorkList.Add(frontierBlock))
                        workList.Enqueue(frontierBlock);
                }
            }
        }
    }

    private void InsertPhiSkeleton(Block block, int regNumber)
    {
        var register = _repr[regNumber];

        var operands = new List<IOperand>(1 + block.Predecessors.Count) { register }; // destination first
        for (var i = 0; i < block.Predecessors.Count; i++)
            operands.Add(register); // one source per predecessor, filled in during renaming

        block.Instructions.Insert(0, new Instruction(-1, OpCode.Phi, operands));
    }

    private void Rename(Block initialBlock, DominatorInfo dominance)
    {
        var definedStack = new List<int>();
        var frames = new Stack<(Block Block, List<Block>? Children, int ChildIndex, int SavedDefCount)>();
        EnterBlock(initialBlock, dominance, definedStack, frames);

        while (frames.Count > 0)
        {
            var (block, children, childIndex, savedDefCount) = frames.Pop();
            if (children != null && childIndex < children.Count)
            {
                frames.Push((block, children, childIndex + 1, savedDefCount));
                EnterBlock(children[childIndex], dominance, definedStack, frames);
                continue;
            }

            for (var i = definedStack.Count - 1; i >= savedDefCount; i--)
                _stacks[definedStack[i]].Pop();
            if (definedStack.Count > savedDefCount)
                definedStack.RemoveRange(savedDefCount, definedStack.Count - savedDefCount);
        }
    }

    private void EnterBlock(Block block, DominatorInfo dominance, List<int> definedStack,
        Stack<(Block Block, List<Block>? Children, int ChildIndex, int SavedDefCount)> frames)
    {
        var savedDefCount = definedStack.Count;
        var instructions = block.Instructions;

        for (var ii = 0; ii < instructions.Count; ii++)
        {
            var instruction = instructions[ii];

            if (instruction.OpCode != OpCode.Phi)
                RewriteUses(instruction);

            if (instruction.Destination is Register definition)
                instruction.Destination = NewName(definition, definedStack);

            if (instruction.ImplicitDefinition is { } clobbered)
                instruction.ImplicitDefinition = NewName(clobbered, definedStack);

            var hasClobber = _clobbering.Count > 0 && _clobbering.Contains(instruction);
            var operands = instruction.Operands;
            for (var i = 0; i < operands.Count; i++)
            {
                if (operands[i] is AddressOf { Target: Register addressed })
                    instruction.SetOperand(i, new AddressOf(hasClobber
                        ? NewName(addressed, definedStack)
                        : CurrentVersion(addressed.Number)));
            }
        }

        var succs = block.Successors;
        for (var s = 0; s < succs.Count; s++)
        {
            var successor = succs[s];
            var duplicate = false;
            for (var prev = 0; prev < s; prev++)
            {
                if (succs[prev] == successor)
                {
                    duplicate = true;
                    break;
                }
            }
            if (duplicate)
                continue;

            var succInstructions = successor.Instructions;
            if (succInstructions.Count == 0 || succInstructions[0].OpCode != OpCode.Phi)
                continue;

            var preds = successor.Predecessors;
            for (var predIndex = 0; predIndex < preds.Count; predIndex++)
            {
                if (preds[predIndex] != block)
                    continue;

                for (var pi = 0; pi < succInstructions.Count; pi++)
                {
                    var phi = succInstructions[pi];
                    if (phi.OpCode != OpCode.Phi)
                        break;

                    var regNumber = ((Register)phi.Operands[0]).Number;
                    phi.SetOperand(1 + predIndex, CurrentVersion(regNumber));
                }
            }
        }

        dominance.DominanceTree.TryGetValue(block, out var children);
        frames.Push((block, children, 0, savedDefCount));
    }

    private void RewriteUses(Instruction instruction)
    {
        for (var i = 0; i < instruction.Operands.Count; i++)
        {
            var operand = instruction.Operands[i];

            if (operand is Register register)
            {
                instruction.SetOperand(i, CurrentVersion(register.Number));
            }
            else if (operand is MemoryOperand memory)
            {
                if (memory.Base is Register baseRegister)
                    memory.Base = CurrentVersion(baseRegister.Number);
                if (memory.Index is Register indexRegister)
                    memory.Index = CurrentVersion(indexRegister.Number);

                instruction.SetOperand(i, memory); // MemoryOperand is a struct, write the copy back
            }
        }
    }

    private Register CurrentVersion(int regNumber)
    {
        if (_stacks.TryGetValue(regNumber, out var stack) && stack.Count > 0)
            return stack.Peek();

        return _repr.TryGetValue(regNumber, out var register) ? register : new Register(regNumber, null);
    }

    private Register NewName(Register register, List<int> definedHere)
    {
        var regNumber = register.Number;

        var version = _counter.TryGetValue(regNumber, out var current) ? current + 1 : 1;
        _counter[regNumber] = version;

        var versioned = register.Copy(version);

        if (!_stacks.TryGetValue(regNumber, out var stack))
            _stacks[regNumber] = stack = new Stack<Register>();

        stack.Push(versioned);
        definedHere.Add(regNumber);

        return versioned;
    }

    public static void Remove(MethodAnalysisContext method)
    {
        var cfg = method.ControlFlowGraph!;
        var tempCounter = 0;

        foreach (var block in cfg.Blocks.ToList())
        {
            var phiInstructions = block.Instructions
                .Where(i => i.OpCode == OpCode.Phi)
                .ToList();

            if (phiInstructions.Count == 0)
                continue;

            for (var predIndex = 0; predIndex < block.Predecessors.Count; predIndex++)
            {
                var predecessor = block.Predecessors[predIndex];
                var pending = new List<(IOperand Dest, IOperand Src)>();

                foreach (var phi in phiInstructions)
                {
                    if (1 + predIndex >= phi.Operands.Count)
                        continue;

                    var destination = phi.Operands[0];
                    var source = phi.Operands[1 + predIndex];

                    if (Equals(destination, source))
                        continue;

                    pending.Add((destination, source));
                }

                if (pending.Count == 0)
                    continue;

                var moves = SequentializeParallelCopies(pending, method, ref tempCounter);

                var targetBlock = predecessor.Successors.Count > 1 && block.Predecessors.Count > 1
                    ? SplitCriticalEdge(cfg, predecessor, block, predIndex)
                    : predecessor;

                InsertBeforeTerminator(targetBlock, moves);
            }

            foreach (var phi in phiInstructions)
            {
                phi.OpCode = OpCode.Nop;
                phi.SetOperands();
            }
        }

        cfg.RemoveNops();
        cfg.RemoveEmptyBlocks();
    }

    private static Block SplitCriticalEdge(ISILControlFlowGraph cfg, Block predecessor, Block target, int predIndex)
    {
        var split = cfg.CreateBlock();
        split.Predecessors.Add(predecessor);
        split.Successors.Add(target);
        split.AddInstruction(new Instruction(-1, OpCode.Jump, target));
        split.CalculateBlockType();

        // count which duplicate edge (if any) this predIndex represents
        var occurrence = 0;
        for (var i = 0; i < predIndex; i++)
            if (target.Predecessors[i] == predecessor)
                occurrence++;

        var seen = 0;
        for (var i = 0; i < predecessor.Successors.Count; i++)
        {
            if (predecessor.Successors[i] != target)
                continue;

            if (seen == occurrence)
            {
                predecessor.Successors[i] = split;
                break;
            }

            seen++;
        }

        target.Predecessors[predIndex] = split;

        if (predecessor.Instructions.Count > 0
            && predecessor.Instructions[^1] is { OpCode: OpCode.Jump or OpCode.ConditionalJump } terminator
            && ReferenceEquals(terminator.Operands[0], target)
            && occurrence == 0)
            terminator.SetOperand(0, split);

        return split;
    }

    private static List<Instruction> SequentializeParallelCopies(List<(IOperand Dest, IOperand Src)> pending, MethodAnalysisContext method, ref int tempCounter)
    {
        var moves = new List<Instruction>(pending.Count);

        while (pending.Count > 0)
        {
            var readyIndex = -1;
            for (var i = 0; i < pending.Count; i++)
            {
                var dest = pending[i].Dest;
                var usedAsSource = false;
                for (var j = 0; j < pending.Count; j++)
                {
                    if (Equals(pending[j].Src, dest))
                    {
                        usedAsSource = true;
                        break;
                    }
                }

                if (!usedAsSource)
                {
                    readyIndex = i;
                    break;
                }
            }

            if (readyIndex >= 0)
            {
                var (dest, src) = pending[readyIndex];
                pending.RemoveAt(readyIndex);
                moves.Add(new Instruction(-1, OpCode.Move, dest, src));
                continue;
            }

            // everything left is in a cycle, break it with a fresh temp
            var (cycleDest, cycleSrc) = pending[0];
            var tempName = $"phiTemp{tempCounter++}";
            var tempType = (cycleSrc as LocalVariable)?.Type ?? (cycleDest as LocalVariable)?.Type;
            var temp = new LocalVariable(tempName, new Register(null, tempName), tempType);
            method.Locals?.Add(temp);

            moves.Add(new Instruction(-1, OpCode.Move, temp, cycleSrc));
            pending[0] = (cycleDest, temp);
        }

        return moves;
    }

    private static void InsertBeforeTerminator(Block block, List<Instruction> moves)
    {
        if (moves.Count == 0)
            return;

        var insertAt = block.Instructions.Count;

        if (insertAt > 0 && !block.Instructions[insertAt - 1].IsFallThrough)
            insertAt--;

        block.Instructions.InsertRange(insertAt, moves);
    }
}
