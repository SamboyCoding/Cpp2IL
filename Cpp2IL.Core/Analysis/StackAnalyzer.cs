using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

public class StackAnalyzer
{
    [DebuggerDisplay("Size = {Size}")]
    private class StackState
    {
        public int Size;
        public StackState Copy() => new() { Size = this.Size };
    }

    private Dictionary<Block, StackState> _inComingState = [];
    private Dictionary<Block, StackState> _outGoingState = [];
    private Dictionary<Instruction, StackState> _instructionState = [];

    /// <summary>
    /// Max allowed count of blocks to visit (-1 for no limit).
    /// </summary>
    public static int MaxBlockVisitCount = 500000; //High enough to not be legitimately hit, but still give up if something loops infinitely.

    public static void Analyze(MethodAnalysisContext method)
    {
        var analyzer = new StackAnalyzer();

        var graph = method.ControlFlowGraph!;
        graph.RemoveUnreachableBlocks(); // Without this indirect jumps (in try catch i think) cause some weird stuff

        analyzer._inComingState = new Dictionary<Block, StackState> { { graph.EntryBlock, new StackState() } };

        analyzer.TraverseGraph(graph.EntryBlock);

        // The exit block has no outgoing state if it was never reached (e.g. every path loops or
        // throws). That's fine - just skip the end-of-method stack balance check in that case.
        if (analyzer._outGoingState.TryGetValue(graph.ExitBlock, out var outDelta) && outDelta.Size != 0)
        {
            var outText = outDelta.Size < 0 ? "-" + (-outDelta.Size).ToString("X") : outDelta.Size.ToString("X");
            method.AddWarning($"Method ends with non empty stack ({outText}), the output could be wrong!");
        }

        analyzer.ResolveFrameAliases(graph);
        analyzer.CorrectOffsets(graph);
        ReplaceStackWithRegisters(method);

        graph.RemoveNops();
        graph.RemoveEmptyBlocks();
    }

    private void ResolveFrameAliases(ISILControlFlowGraph graph)
    {
        var aliases = new Dictionary<string, int>();

        foreach (var instruction in graph.EntryBlock.Successors.SelectMany(b => b.Instructions))
        {
            if (!_instructionState.TryGetValue(instruction, out var atCopy))
                continue;

            if (TryGetFrameSetup(instruction, atCopy.Size, out var aliasName, out var frameOffset))
                aliases[aliasName] = frameOffset;
        }

        if (aliases.Count == 0)
            return;

        // ignore epilogue pop restores (Move rbp, StackOffset) in return/tailcall blocks so normal frame pointers survive
        foreach (var block in graph.Blocks)
        {
            var isEpilogueBlock = block.BlockType is BlockType.Return or BlockType.TailCall;

            foreach (var instruction in block.Instructions)
            {
                if (_instructionState.TryGetValue(instruction, out var st) && TryGetFrameSetup(instruction, st.Size, out _, out _))
                    continue;

                if (isEpilogueBlock && instruction is { OpCode: OpCode.Move, Operands: [Register, StackOffset] })
                    continue;

                if (instruction.Destination is Register written)
                    aliases.Remove(written.Name);
            }
        }

        if (aliases.Count == 0)
            return;

        foreach (var block in graph.Blocks)
        {
            var activeAliases = new Dictionary<string, int>(aliases);

            foreach (var instruction in block.Instructions)
            {
                if (!_instructionState.TryGetValue(instruction, out var state))
                    continue;

                for (var i = 0; i < instruction.Operands.Count; i++)
                {
                    var op = instruction.Operands[i];
                    var isAddressOf = op is AddressOf { Target: MemoryOperand };
                    var maybeMem = op switch
                    {
                        MemoryOperand direct => direct,
                        AddressOf { Target: MemoryOperand addressed } => addressed,
                        _ => (MemoryOperand?)null
                    };

                    if (maybeMem is not { Index: null, Scale: 0, Base: Register frameBase } memory)
                        continue;

                    if (!activeAliases.TryGetValue(frameBase.Name, out var frameOffset))
                        continue;

                    var stackOffset = new StackOffset((int)(frameOffset + memory.Addend - state.Size));
                    instruction.SetOperand(i, isAddressOf ? new AddressOf(stackOffset) : stackOffset);
                }

                if (instruction.Destination is Register written
                    && !TryGetFrameSetup(instruction, state.Size, out _, out _))
                    activeAliases.Remove(written.Name);
            }
        }
    }

    private static bool TryGetFrameSetup(Instruction instruction, int currentStackSize, out string aliasName, out int frameOffset)
    {
        aliasName = "";
        frameOffset = 0;

        switch (instruction)
        {
            case { OpCode: OpCode.Move, Operands: [Register destination, Register { Name: "rsp" or "esp" or "SP" }] }:
                aliasName = destination.Name;
                frameOffset = currentStackSize;
                return true;
            case { OpCode: OpCode.Move, Operands: [Register { Name: "rbp" or "ebp" or "X29" or "FP" } destination, AddressOf { Target: StackOffset slot }] }:
                aliasName = destination.Name;
                frameOffset = currentStackSize + slot.Offset;
                return true;
            case { OpCode: OpCode.Add, Operands: [Register { Name: "rbp" or "ebp" or "X29" or "FP" } destination, Register { Name: "rsp" or "esp" or "SP" }, Immediate delta] }:
                aliasName = destination.Name;
                frameOffset = currentStackSize + (int)delta.Value;
                return true;
            case { OpCode: OpCode.Subtract, Operands: [Register { Name: "rbp" or "ebp" or "X29" or "FP" } destination, Register { Name: "rsp" or "esp" or "SP" }, Immediate delta] }:
                aliasName = destination.Name;
                frameOffset = currentStackSize - (int)delta.Value;
                return true;
            default:
                return false;
        }
    }

    private void CorrectOffsets(ISILControlFlowGraph graph)
    {
        foreach (var block in graph.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                if (instruction is { OpCode: OpCode.ShiftStack })
                {
                    // Nop the shift stack instruction
                    instruction.OpCode = OpCode.Nop;
                    instruction.SetOperands();
                    continue;
                }

                int? state = null;

                // Correct offset for stack operands.
                for (var i = 0; i < instruction.Operands.Count; i++)
                {
                    var op = instruction.Operands[i];

                    var slot = op switch
                    {
                        StackOffset direct => direct,
                        AddressOf { Target: StackOffset addressed } => addressed,
                        _ => (StackOffset?)null
                    };

                    if (slot is { } offset)
                    {
                        // This can only be done before modifying any of the instruction operands,
                        // as doing so will make the dictionary lookup impossible.
                        state ??= _instructionState[instruction].Size;

                        var actual = new StackOffset(state.Value + offset.Offset);
                        instruction.SetOperand(i, op is AddressOf ? new AddressOf(actual) : actual);
                    }
                }
            }
        }
    }

    private void TraverseGraph(Block initialBlock)
    {
        var worklist = new Stack<Block>();
        worklist.Push(initialBlock);
        var totalVisits = 0;

        while (worklist.Count > 0)
        {
            var block = worklist.Pop();

            var incomingState = _inComingState[block];
            var currentState = incomingState.Copy();

            foreach (var instruction in block.Instructions)
            {
                _instructionState[instruction] = currentState;

                if (instruction.OpCode == OpCode.ShiftStack)
                {
                    var offset = (int)((Immediate)instruction.Operands[0]).Value;
                    currentState = currentState.Copy();
                    currentState.Size += offset;
                }
                else if (block.Instructions[^1] == instruction && block.BlockType == BlockType.TailCall)
                {
                    currentState = currentState.Copy();
                    currentState.Size = 0;
                }
            }

            if (block.BlockType == BlockType.TailCall)
                currentState.Size = 0;

            _outGoingState[block] = currentState;

            if (MaxBlockVisitCount != -1 && ++totalVisits > MaxBlockVisitCount)
                throw new DecompilerException($"Stack state not settling! ({totalVisits} blocks already visited)");

            foreach (var successor in block.Successors)
            {
                if (_inComingState.TryGetValue(successor, out var existingState))
                {
                    if (existingState.Size != currentState.Size)
                    {
                        _inComingState[successor] = currentState.Copy();
                        worklist.Push(successor);
                    }
                }
                else
                {
                    _inComingState[successor] = currentState.Copy();
                    worklist.Push(successor);
                }
            }
        }
    }

    private static void ReplaceStackWithRegisters(MethodAnalysisContext method)
    {
        var instructions = method.ControlFlowGraph!.Instructions;

        // Replace stack offset operands
        foreach (var instruction in instructions)
        {
            for (var i = 0; i < instruction.Operands.Count; i++)
            {
                var operand = instruction.Operands[i];

                if (operand is StackOffset offset)
                    instruction.SetOperand(i, new Register(null, NameForSlot(offset)));

                if (operand is AddressOf { Target: StackOffset addressed })
                    instruction.SetOperand(i, new AddressOf(new Register(null, NameForSlot(addressed))));
            }
        }

        // Replace params
        for (var i = 0; i < method.ParameterOperands.Count; i++)
        {
            var parameter = method.ParameterOperands[i];

            if (parameter is StackOffset offset)
                method.ParameterOperands[i] = new Register(null, NameForSlot(offset));
        }
    }

    private static string NameForSlot(StackOffset offset) => offset.Offset < 0 ? $"stack_-{-offset.Offset:X}" : $"stack_{offset.Offset:X}";
}
