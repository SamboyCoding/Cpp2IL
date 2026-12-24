using System.Collections.Generic;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

public static class DeadCodeEliminator
{
    public static void Run(MethodAnalysisContext method) => Run(method.ControlFlowGraph!);

    public static void Run(ISILControlFlowGraph cfg)
    {
        var changed = true;
        while (changed)
        {
            changed = false;

            var useCounts = CountUses(cfg);

            foreach (var block in cfg.Blocks)
            {
                foreach (var instruction in block.Instructions)
                {
                    if (!AnalysisHelpers.IsPureOpCode(instruction.OpCode))
                        continue;

                    if (instruction.Destination is not LocalVariable destination)
                        continue;

                    if (useCounts.TryGetValue(destination, out var count) && count > 0)
                        continue;

                    instruction.OpCode = OpCode.Nop;
                    instruction.SetOperands();
                    changed = true;
                }
            }
        }
    }

    public static void RunPostSsa(MethodAnalysisContext method) => RunPostSsa(method.ControlFlowGraph!);

    public static void RunPostSsa(ISILControlFlowGraph cfg)
    {
        var changed = true;
        while (changed)
        {
            changed = false;
            var liveOut = ComputeLiveOut(cfg);

            foreach (var block in cfg.Blocks)
            {
                var live = new HashSet<LocalVariable>(liveOut[block]);

                for (var i = block.Instructions.Count - 1; i >= 0; i--)
                {
                    var instruction = block.Instructions[i];
                    var destination = instruction.Destination as LocalVariable;

                    if (destination != null && AnalysisHelpers.IsPureOpCode(instruction.OpCode) && !live.Contains(destination))
                    {
                        instruction.OpCode = OpCode.Nop;
                        instruction.SetOperands();
                        changed = true;
                        continue;
                    }

                    if (destination != null)
                        live.Remove(destination);

                    foreach (var used in instruction.EnumerateReadLocals(includeStaticFieldLocals: false))
                        live.Add(used);
                }
            }
        }
    }

    private static Dictionary<Block, HashSet<LocalVariable>> ComputeLiveOut(ISILControlFlowGraph cfg)
    {
        var liveIn = new Dictionary<Block, HashSet<LocalVariable>>(cfg.Blocks.Count);
        var liveOut = new Dictionary<Block, HashSet<LocalVariable>>(cfg.Blocks.Count);

        foreach (var block in cfg.Blocks)
        {
            liveIn[block] = [];
            liveOut[block] = [];
        }

        var worklist = new Stack<Block>(cfg.Blocks);

        while (worklist.Count > 0)
        {
            var block = worklist.Pop();
            var outSet = new HashSet<LocalVariable>();
            foreach (var succ in block.Successors)
                outSet.UnionWith(liveIn[succ]);

            var inSet = new HashSet<LocalVariable>(outSet);
            for (var i = block.Instructions.Count - 1; i >= 0; i--)
            {
                var instruction = block.Instructions[i];
                if (instruction.Destination is LocalVariable defined)
                    inSet.Remove(defined);

                foreach (var used in instruction.EnumerateReadLocals(includeStaticFieldLocals: false))
                    inSet.Add(used);
            }

            if (!outSet.SetEquals(liveOut[block]) || !inSet.SetEquals(liveIn[block]))
            {
                liveOut[block] = outSet;
                liveIn[block] = inSet;

                foreach (var pred in block.Predecessors)
                    worklist.Push(pred);
            }
        }

        return liveOut;
    }

    private static Dictionary<LocalVariable, int> CountUses(ISILControlFlowGraph cfg)
    {
        var counts = new Dictionary<LocalVariable, int>();

        foreach (var block in cfg.Blocks)
            foreach (var instruction in block.Instructions)
                foreach (var used in instruction.EnumerateReadLocals(includeStaticFieldLocals: false))
                    counts[used] = counts.TryGetValue(used, out var c) ? c + 1 : 1;

        return counts;
    }
}
