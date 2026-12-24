using System.Collections.Generic;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

public static class DeadCodeEliminator
{
    public static void Run(MethodAnalysisContext method) => Run(method.ControlFlowGraph!);

    // O(N) worklist DCE for SSA form
    public static void Run(ISILControlFlowGraph cfg)
    {
        var defOf = new Dictionary<LocalVariable, Instruction>();
        var useCounts = new Dictionary<LocalVariable, int>();

        foreach (var block in cfg.Blocks)
        {
            var instructions = block.Instructions;
            for (var i = 0; i < instructions.Count; i++)
            {
                var instruction = instructions[i];
                if (instruction.OpCode == OpCode.Nop)
                    continue;

                if (instruction.Destination is LocalVariable destination && AnalysisHelpers.IsPureOpCode(instruction.OpCode))
                    defOf[destination] = instruction;

                instruction.ForEachReadLocal(useCounts, static (local, counts) =>
                    counts[local] = counts.TryGetValue(local, out var c) ? c + 1 : 1,
                    includeStaticFieldLocals: false);
            }
        }

        if (defOf.Count == 0)
            return;

        var worklist = new Queue<Instruction>();
        foreach (var kvp in defOf)
        {
            if (!useCounts.TryGetValue(kvp.Key, out var count) || count == 0)
                worklist.Enqueue(kvp.Value);
        }

        var state = (useCounts, defOf, worklist);
        while (worklist.Count > 0)
        {
            var instruction = worklist.Dequeue();
            if (instruction.OpCode == OpCode.Nop)
                continue;

            instruction.ForEachReadLocal(state, static (local, s) =>
            {
                if (!s.useCounts.TryGetValue(local, out var c))
                    return;

                c--;
                s.useCounts[local] = c;
                if (c == 0 && s.defOf.TryGetValue(local, out var def) && def.OpCode != OpCode.Nop)
                    s.worklist.Enqueue(def);
            }, includeStaticFieldLocals: false);

            instruction.OpCode = OpCode.Nop;
            instruction.SetOperands();
        }
    }

    public static void RunPostSsa(MethodAnalysisContext method) => RunPostSsa(method.ControlFlowGraph!);

    // bitset backward liveness DCE for post-SSA graphs
    public static void RunPostSsa(ISILControlFlowGraph cfg)
    {
        var blocks = cfg.Blocks;
        var blockCount = blocks.Count;
        if (blockCount == 0)
            return;

        var localToId = new Dictionary<LocalVariable, int>();
        foreach (var block in blocks)
        {
            var instructions = block.Instructions;
            for (var i = 0; i < instructions.Count; i++)
            {
                instructions[i].ForEachAllLocal(localToId, static (local, map) =>
                {
                    if (!map.ContainsKey(local))
                        map[local] = map.Count;
                }, includeStaticFieldLocals: false);
            }
        }

        var localCount = localToId.Count;
        if (localCount == 0)
            return;

        var wordCount = (localCount + 63) >> 6;
        var blockToIndex = new Dictionary<Block, int>(blockCount);
        for (var i = 0; i < blockCount; i++)
            blockToIndex[blocks[i]] = i;

        var gen = new ulong[blockCount][];
        var kill = new ulong[blockCount][];
        var liveIn = new ulong[blockCount][];
        var liveOut = new ulong[blockCount][];
        for (var i = 0; i < blockCount; i++)
        {
            gen[i] = new ulong[wordCount];
            kill[i] = new ulong[wordCount];
            liveIn[i] = new ulong[wordCount];
            liveOut[i] = new ulong[wordCount];
        }

        var scratch = new ulong[wordCount];
        var worklist = new Stack<int>(blockCount);
        var inWorklist = new bool[blockCount];

        var changed = true;
        while (changed)
        {
            changed = false;

            for (var b = 0; b < blockCount; b++)
            {
                var g = gen[b];
                var k = kill[b];
                System.Array.Clear(g, 0, wordCount);
                System.Array.Clear(k, 0, wordCount);
                System.Array.Clear(liveIn[b], 0, wordCount);
                System.Array.Clear(liveOut[b], 0, wordCount);

                var instructions = blocks[b].Instructions;
                var genKillState = (localToId, g, k);
                for (var i = instructions.Count - 1; i >= 0; i--)
                {
                    var instr = instructions[i];
                    if (instr.OpCode == OpCode.Nop)
                        continue;

                    if (instr.Destination is LocalVariable def && localToId.TryGetValue(def, out var defId))
                    {
                        var word = defId >> 6;
                        var bit = 1UL << (defId & 63);
                        g[word] &= ~bit;
                        k[word] |= bit;
                    }

                    instr.ForEachReadLocal(genKillState, static (local, s) =>
                    {
                        if (!s.localToId.TryGetValue(local, out var id))
                            return;
                        var word = id >> 6;
                        var bit = 1UL << (id & 63);
                        s.g[word] |= bit;
                    }, includeStaticFieldLocals: false);
                }

                worklist.Push(b);
                inWorklist[b] = true;
            }

            while (worklist.Count > 0)
            {
                var b = worklist.Pop();
                inWorklist[b] = false;

                var outBits = liveOut[b];
                System.Array.Clear(outBits, 0, wordCount);
                var succs = blocks[b].Successors;
                for (var s = 0; s < succs.Count; s++)
                {
                    if (!blockToIndex.TryGetValue(succs[s], out var succIdx))
                        continue;
                    var succIn = liveIn[succIdx];
                    for (var w = 0; w < wordCount; w++)
                        outBits[w] |= succIn[w];
                }

                var inBits = liveIn[b];
                var g = gen[b];
                var k = kill[b];
                var inChanged = false;
                for (var w = 0; w < wordCount; w++)
                {
                    var next = g[w] | (outBits[w] & ~k[w]);
                    if (next != inBits[w])
                    {
                        inBits[w] = next;
                        inChanged = true;
                    }
                }

                if (inChanged)
                {
                    var preds = blocks[b].Predecessors;
                    for (var p = 0; p < preds.Count; p++)
                    {
                        if (blockToIndex.TryGetValue(preds[p], out var predIdx) && !inWorklist[predIdx])
                        {
                            inWorklist[predIdx] = true;
                            worklist.Push(predIdx);
                        }
                    }
                }
            }

            var liveState = (localToId, scratch);
            for (var b = 0; b < blockCount; b++)
            {
                System.Array.Copy(liveOut[b], scratch, wordCount);
                var instructions = blocks[b].Instructions;

                for (var i = instructions.Count - 1; i >= 0; i--)
                {
                    var instruction = instructions[i];
                    if (instruction.OpCode == OpCode.Nop)
                        continue;

                    var destination = instruction.Destination as LocalVariable;
                    if (destination != null && AnalysisHelpers.IsPureOpCode(instruction.OpCode))
                    {
                        var isLive = localToId.TryGetValue(destination, out var destId)
                            && (scratch[destId >> 6] & (1UL << (destId & 63))) != 0;

                        if (!isLive)
                        {
                            instruction.OpCode = OpCode.Nop;
                            instruction.SetOperands();
                            changed = true;
                            continue;
                        }
                    }

                    if (destination != null && localToId.TryGetValue(destination, out var killId))
                        scratch[killId >> 6] &= ~(1UL << (killId & 63));

                    instruction.ForEachReadLocal(liveState, static (local, s) =>
                    {
                        if (s.localToId.TryGetValue(local, out var id))
                            s.scratch[id >> 6] |= 1UL << (id & 63);
                    }, includeStaticFieldLocals: false);
                }
            }
        }
    }
}
