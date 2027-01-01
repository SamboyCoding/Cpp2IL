using System;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.ISIL;

namespace Cpp2IL.Core.Graphs;

public class ISILControlFlowGraph
{
    public Block EntryBlock;
    public Block ExitBlock;
    public int Count => Blocks.Count;
    public List<Block> Blocks;

    public List<Instruction> Instructions
    {
        get
        {
            // BFS search
            var visited = new HashSet<Block>();
            var queue = new Queue<Block>();
            var result = new List<Instruction>();

            queue.Enqueue(EntryBlock);

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();

                if (!visited.Add(current))
                    continue;

                result.AddRange(current.Instructions);

                foreach (var successor in current.Successors)
                {
                    if (!visited.Contains(successor))
                        queue.Enqueue(successor);
                }
            }

            return result; // Should this be cached?
        }
    }

    private int idCounter;

    public ISILControlFlowGraph(List<Instruction> instructions, List<ResolvedExceptionRegion>? exceptionRegions = null)
    {
        EntryBlock = new Block
        {
            ID = idCounter++,
            BlockType = BlockType.Entry
        };

        ExitBlock = new Block
        {
            ID = idCounter++,
            BlockType = BlockType.Exit
        };

        Blocks =
        [
            EntryBlock,
            ExitBlock
        ];

        Build(instructions, exceptionRegions);
    }

    private bool TryGetTargetJumpInstructionIndex(Instruction instruction, out int jumpInstructionIndex)
    {
        jumpInstructionIndex = 0;
        try
        {
            jumpInstructionIndex = ((Instruction)instruction.Operands[0]).Index;
            return true;
        }
        catch
        {
            // ignore
        }

        return false;
    }

    public void RemoveEdge(Block from, Block to)
    {
        from.Successors.Remove(to);
        DetachPredecessor(to, from);
    }

    public static void DetachPredecessor(Block successor, Block predecessor)
    {
        for (var i = successor.Predecessors.Count - 1; i >= 0; i--)
        {
            if (successor.Predecessors[i] != predecessor)
                continue;

            foreach (var phi in successor.Instructions)
            {
                if (phi.OpCode == OpCode.Phi && 1 + i < phi.Operands.Count)
                    phi.RemoveOperandAt(1 + i);
            }

            successor.Predecessors.RemoveAt(i);
        }
    }

    public void RemoveUnreachableBlocks()
    {
        if (Blocks.Count == 0)
            return;

        var visited = new HashSet<Block> { EntryBlock };
        var queue = new Queue<Block>();
        queue.Enqueue(EntryBlock);

        while (queue.Count > 0)
        {
            var block = queue.Dequeue();

            foreach (var successor in block.Successors)
            {
                if (visited.Add(successor))
                    queue.Enqueue(successor);
            }
        }

        var unreachable = Blocks.Where(block => !visited.Contains(block)).ToList();

        foreach (var block in unreachable)
        {
            if (block == EntryBlock || block == ExitBlock)
                continue;

            foreach (var successor in block.Successors)
                DetachPredecessor(successor, block);
            foreach (var predecessor in block.Predecessors)
                predecessor.Successors.Remove(block);

            block.Successors.Clear();
            block.Predecessors.Clear();
            Blocks.Remove(block);
        }
    }

    public void RemoveNops()
    {
        var usedAsTarget = (HashSet<Instruction>?)null;

        for (var b = 0; b < Blocks.Count; b++)
        {
            var instructions = Blocks[b].Instructions;
            for (var i = 0; i < instructions.Count; i++)
            {
                var operands = instructions[i].Operands;
                for (var j = 0; j < operands.Count; j++)
                {
                    if (operands[j] is Instruction target)
                    {
                        usedAsTarget ??= [];
                        usedAsTarget.Add(target);
                    }
                }
            }
        }

        if (usedAsTarget == null)
        {
            for (var b = 0; b < Blocks.Count; b++)
            {
                var instructions = Blocks[b].Instructions;
                var write = 0;
                for (var read = 0; read < instructions.Count; read++)
                {
                    var instr = instructions[read];
                    if (instr.OpCode != OpCode.Nop)
                        instructions[write++] = instr;
                }

                if (write < instructions.Count)
                    instructions.RemoveRange(write, instructions.Count - write);
            }

            return;
        }

        var instructionReplacement = new Dictionary<Instruction, Instruction>();
        for (var b = 0; b < Blocks.Count; b++)
        {
            var instructions = Blocks[b].Instructions;
            var replacement = (Instruction?)null;
            for (var i = instructions.Count - 1; i >= 0; i--)
            {
                var instr = instructions[i];
                if (instr.OpCode == OpCode.Nop)
                {
                    if (replacement != null && !usedAsTarget.Contains(instr))
                        instructionReplacement[instr] = replacement;
                }
                else
                {
                    replacement = instr;
                }
            }
        }

        if (instructionReplacement.Count > 0)
        {
            for (var b = 0; b < Blocks.Count; b++)
            {
                var instructions = Blocks[b].Instructions;
                for (var i = 0; i < instructions.Count; i++)
                {
                    var instr = instructions[i];
                    var operands = instr.Operands;
                    for (var j = 0; j < operands.Count; j++)
                    {
                        if (operands[j] is Instruction target && instructionReplacement.TryGetValue(target, out var newTarget))
                            instr.SetOperand(j, newTarget);
                    }
                }
            }
        }

        for (var b = 0; b < Blocks.Count; b++)
        {
            var instructions = Blocks[b].Instructions;
            var write = 0;
            for (var read = 0; read < instructions.Count; read++)
            {
                var instr = instructions[read];
                if (instr.OpCode != OpCode.Nop || usedAsTarget.Contains(instr))
                    instructions[write++] = instr;
            }

            if (write < instructions.Count)
                instructions.RemoveRange(write, instructions.Count - write);
        }
    }

    public void RemoveEmptyBlocks()
    {
        var toRemove = new List<Block>();

        foreach (var block in Blocks)
        {
            if (block == EntryBlock || block == ExitBlock)
                continue;

            if (block.Instructions.Count == 0)
            {
                // jumps into the removed block must be retargeted, which needs an unambiguous successor
                if (block.Successors.Count != 1 && HasJumpOperandTo(block))
                    continue;

                var jumpTarget = block.Successors.Count == 1 ? block.Successors[0] : null;

                // Redirect predecessors to successors
                foreach (var pred in block.Predecessors)
                {
                    if (pred.Instructions.Count > 0)
                    {
                        var predLast = pred.Instructions[^1];
                        if (predLast is { OpCode: OpCode.Jump or OpCode.ConditionalJump } jump
                            && ReferenceEquals(jump.Operands[0], block))
                        {
                            jump.SetOperand(0, jumpTarget!);
                        }
                        else if (predLast.OpCode == OpCode.Switch)
                        {
                            for (var oi = 1; oi < predLast.Operands.Count; oi++)
                            {
                                if (ReferenceEquals(predLast.Operands[oi], block))
                                    predLast.SetOperand(oi, jumpTarget!);
                            }
                        }
                    }

                    pred.Successors.Remove(block);
                    foreach (var succ in block.Successors)
                    {
                        if (!pred.Successors.Contains(succ))
                            pred.Successors.Add(succ);
                    }
                }

                // Redirect successors to predecessors
                foreach (var succ in block.Successors)
                {
                    succ.Predecessors.Remove(block);
                    foreach (var pred in block.Predecessors)
                    {
                        if (!succ.Predecessors.Contains(pred))
                            succ.Predecessors.Add(pred);
                    }
                }

                toRemove.Add(block);
            }
        }

        foreach (var block in toRemove)
            Blocks.Remove(block);
    }

    private bool HasJumpOperandTo(Block block) =>
        block.Predecessors.Any(pred => pred.Instructions.Count > 0
            && ((pred.Instructions[^1] is { OpCode: OpCode.Jump or OpCode.ConditionalJump } jump
                    && ReferenceEquals(jump.Operands[0], block))
                || (pred.Instructions[^1] is { OpCode: OpCode.Switch } sw
                    && sw.Operands.Skip(1).Any(op => ReferenceEquals(op, block)))));

    public void BuildUseDefLists(HashSet<Instruction>? clobberingAddressTakes = null)
    {
        foreach (var block in Blocks)
        {
            var use = new List<IOperand>();
            var def = new List<IOperand>();

            foreach (var instruction in block.Instructions)
            {
                foreach (var operand in instruction.Sources.Where(operand => !use.Contains(operand)))
                    use.Add(operand);

                if (instruction.Destination != null && !def.Contains(instruction.Destination))
                    def.Add(instruction.Destination);

                if (instruction.ImplicitDefinition is { } clobbered && !def.Contains(clobbered))
                    def.Add(clobbered);

                if (clobberingAddressTakes?.Contains(instruction) == true)
                {
                    foreach (var operand in instruction.Operands)
                        if (operand is AddressOf { Target: { } addressed } && !def.Contains(addressed))
                            def.Add(addressed);
                }
            }

            block.Use = use;
            block.Def = def;
        }
    }

    public void MergeCallBlocks()
    {
        var toRemove = new List<Block>();

        for (var i = 0; i < Blocks.Count; i++)
        {
            var block = Blocks[i];
            if (block.BlockType != BlockType.Call) continue;

            if (block.Successors.Count != 1)
                continue;

            var nextBlock = block.Successors[0];

            // make sure that the next block only has one predecessor (this)
            if (nextBlock.Predecessors.Count != 1 || nextBlock.Predecessors[0] != block)
                continue;

            // merge instructions
            block.Instructions.AddRange(nextBlock.Instructions);
            block.Successors = nextBlock.Successors;

            // fix up successors predecessors
            foreach (var successor in nextBlock.Successors)
            {
                for (var j = 0; j < successor.Predecessors.Count; j++)
                {
                    if (successor.Predecessors[j] == nextBlock)
                        successor.Predecessors[j] = block;
                }
            }

            toRemove.Add(nextBlock);
        }

        // Remove all merged blocks
        foreach (var removed in toRemove)
            Blocks.Remove(removed);

        foreach (var block in Blocks)
            block.CalculateBlockType();
    }

    private void Build(List<Instruction> instructions, List<ResolvedExceptionRegion>? exceptionRegions = null)
    {
        if (instructions == null)
            throw new ArgumentNullException(nameof(instructions));

        var currentBlock = new Block() { ID = idCounter++ };
        AddBlock(currentBlock);
        AddDirectedEdge(EntryBlock, currentBlock);

        for (var i = 0; i < instructions.Count; i++)
        {
            var isLast = i == instructions.Count - 1;
            Block newBlock;

            switch (instructions[i].OpCode)
            {
                case OpCode.Switch:
                    currentBlock.AddInstruction(instructions[i]);
                    currentBlock.Dirty = true;
                    currentBlock.CalculateBlockType();
                    if (!isLast)
                    {
                        newBlock = new Block() { ID = idCounter++ };
                        AddBlock(newBlock);
                        currentBlock = newBlock;
                    }
                    break;

                case OpCode.Jump:
                case OpCode.ConditionalJump:
                case OpCode.IndirectJump:
                    currentBlock.AddInstruction(instructions[i]);

                    if (!isLast)
                    {
                        newBlock = new Block() { ID = idCounter++ };
                        AddBlock(newBlock);

                        if (instructions[i].OpCode is OpCode.Jump or OpCode.IndirectJump)
                        {
                            if (TryGetTargetJumpInstructionIndex(instructions[i], out int jumpTargetIndex))
                                currentBlock.Dirty = true;
                            else
                                AddDirectedEdge(currentBlock, ExitBlock);
                        }
                        else
                        {
                            AddDirectedEdge(currentBlock, newBlock);
                            currentBlock.Dirty = true;
                        }

                        currentBlock.CalculateBlockType();
                        currentBlock = newBlock;
                    }
                    else
                    {
                        AddDirectedEdge(currentBlock, ExitBlock);

                        if (instructions[i].OpCode == OpCode.Jump)
                            currentBlock.Dirty = true;
                    }

                    break;

                case OpCode.Call:
                case OpCode.CallVoid:
                case OpCode.Return:
                    var isReturn = instructions[i].OpCode == OpCode.Return;

                    currentBlock.AddInstruction(instructions[i]);

                    if (!isLast)
                    {
                        newBlock = new Block() { ID = idCounter++ };
                        AddBlock(newBlock);
                        AddDirectedEdge(currentBlock, isReturn ? ExitBlock : newBlock);
                        currentBlock.CalculateBlockType();
                        currentBlock = newBlock;
                    }
                    else
                    {
                        AddDirectedEdge(currentBlock, ExitBlock);
                        currentBlock.CalculateBlockType();
                    }

                    break;

                default:
                    currentBlock.AddInstruction(instructions[i]);
                    if (isLast)
                    {
                        AddDirectedEdge(currentBlock, ExitBlock);
                        currentBlock.CalculateBlockType();
                    }
                    break;
            }
        }

        for (var index = 0; index < Blocks.Count; index++)
        {
            var node = Blocks[index];
            if (node.Dirty)
                FixBlock(node);
        }

        // Connect blocks without successors to exit
        foreach (var block in Blocks)
        {
            if (block.Successors.Count == 0 && block != EntryBlock && block != ExitBlock)
                AddDirectedEdge(block, ExitBlock);
        }

        // Preserve native exception handler regions (split at TryStart/TryEnd/HandlerStart and keep handler blocks reachable)
        if (exceptionRegions is { Count: > 0 })
        {
            foreach (var region in exceptionRegions)
            {
                var tryStartBlk = FindBlockByInstruction(region.TryStartInsn);
                if (tryStartBlk != null)
                {
                    int idx = tryStartBlk.Instructions.IndexOf(region.TryStartInsn);
                    if (idx > 0)
                        tryStartBlk = SplitAndCreate(tryStartBlk, idx);
                }

                var tryEndBlk = FindBlockByInstruction(region.TryEndInsn);
                if (tryEndBlk != null)
                {
                    int idx = tryEndBlk.Instructions.IndexOf(region.TryEndInsn);
                    if (idx > 0)
                        SplitAndCreate(tryEndBlk, idx);
                }

                var handlerBlk = FindBlockByInstruction(region.HandlerStartInsn);
                if (handlerBlk != null)
                {
                    int idx = handlerBlk.Instructions.IndexOf(region.HandlerStartInsn);
                    if (idx > 0)
                        handlerBlk = SplitAndCreate(handlerBlk, idx);

                    handlerBlk.IsExceptionHandlerEntry = true;

                    if (handlerBlk.Predecessors.Count == 0)
                    {
                        var anchor = tryStartBlk ?? EntryBlock;
                        if (!anchor.Successors.Contains(handlerBlk))
                            AddDirectedEdge(anchor, handlerBlk);
                    }
                }
            }
        }

        // Change branch targets to blocks
        foreach (var instruction in Blocks.SelectMany(block => block.Instructions))
        {
            if (instruction.OpCode == OpCode.Switch)
            {
                for (var oi = 1; oi < instruction.Operands.Count; oi++)
                {
                    if (instruction.Operands[oi] is Instruction swTarget)
                        instruction.SetOperand(oi, FindBlockByInstruction(swTarget)!);
                }
            }
            else if (instruction.Operands.Count > 0 && instruction.Operands[0] is Instruction target)
                instruction.SetOperand(0, FindBlockByInstruction(target)!);
        }
    }

    private void FixBlock(Block block, bool removeJmp = false)
    {
        if (block.BlockType is BlockType.Fall)
            return;

        var jump = block.Instructions.Last();

        if (jump.OpCode == OpCode.Switch)
        {
            for (var oi = 1; oi < jump.Operands.Count; oi++)
            {
                if (jump.Operands[oi] is not Instruction swTargetInsn)
                    continue;
                var swDest = FindBlockByInstruction(swTargetInsn);
                if (swDest == null)
                    continue;
                int swIdx = swDest.Instructions.FindIndex(instruction => instruction == swTargetInsn);
                var swNode = SplitAndCreate(swDest, swIdx);
                if (!block.Successors.Contains(swNode))
                    AddDirectedEdge(block, swNode);
            }
            block.Dirty = false;
            return;
        }

        var targetInstruction = jump.Operands[0] as Instruction;

        var destination = FindBlockByInstruction(targetInstruction);

        if (destination == null)
        {
            //We assume that we're tail calling another method somewhere. Need to verify if this breaks anywhere but it shouldn't in general
            block.BlockType = BlockType.TailCall;
            return;
        }


        int index = destination.Instructions.FindIndex(instruction => instruction == targetInstruction);

        var targetNode = SplitAndCreate(destination, index);

        AddDirectedEdge(block, targetNode);
        block.Dirty = false;

        if (removeJmp)
            block.Instructions.Remove(jump);
    }

    public Block? FindBlockByInstruction(Instruction? instruction)
    {
        if (instruction == null)
            return null;

        for (var i = 0; i < Blocks.Count; i++)
        {
            var block = Blocks[i];
            for (var j = 0; j < block.Instructions.Count; j++)
            {
                var instr = block.Instructions[j];
                if (instr == instruction)
                {
                    return block;
                }
            }
        }

        return null;
    }

    private Block SplitAndCreate(Block target, int index)
    {
        if (index < 0 || index >= target.Instructions.Count)
            throw new ArgumentOutOfRangeException(nameof(index));

        // Don't need to split...
        if (index == 0)
            return target;

        var newBlock = new Block() { ID = idCounter++ };

        // target split in two
        // targetFirstPart -> targetSecondPart aka newNode

        // Take the instructions for the secondPart
        var instructions = target.Instructions.GetRange(index, target.Instructions.Count - index);
        target.Instructions.RemoveRange(index, target.Instructions.Count - index);

        // Add those to the newNode
        newBlock.Instructions.AddRange(instructions);
        // Transfer control flow
        newBlock.BlockType = target.BlockType;
        target.BlockType = BlockType.Fall;

        // Transfer successors
        newBlock.Successors = target.Successors;
        if (target.Dirty)
            newBlock.Dirty = true;
        target.Dirty = false;
        target.Successors = [];

        // Correct the predecessors for all the successors
        foreach (var successor in newBlock.Successors)
        {
            for (int i = 0; i < successor.Predecessors.Count; i++)
            {
                if (successor.Predecessors[i].ID == target.ID)
                    successor.Predecessors[i] = newBlock;
            }
        }

        // Add newNode and connect it
        AddBlock(newBlock);
        AddDirectedEdge(target, newBlock);

        return newBlock;
    }

    private void AddDirectedEdge(Block from, Block to)
    {
        from.Successors.Add(to);
        to.Predecessors.Add(from);
    }

    public Block CreateBlock()
    {
        var block = new Block { ID = idCounter++ };
        Blocks.Add(block);
        return block;
    }

    protected void AddBlock(Block block) => Blocks.Add(block);
}
