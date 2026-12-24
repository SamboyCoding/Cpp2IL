using System.Collections.Generic;

namespace Cpp2IL.Core.Graphs;

public class DominatorInfo
{
    public Dictionary<Block, List<Block>> DominanceTree = new();
    public Dictionary<Block, HashSet<Block>> DominanceFrontier = new();
    public Dictionary<Block, Block?> ImmediateDominators = new();
    public Dictionary<Block, Block?> ImmediatePostDominators = new();
    public Dictionary<Block, HashSet<Block>> PostDominators = new();
    public Dictionary<Block, HashSet<Block>> Dominators = new();

    public DominatorInfo(ISILControlFlowGraph graph)
    {
        CalculateImmediateDominators(graph);
        CalculateDominanceFrontiers(graph);
        BuildDominanceTree();
    }

    public bool Dominates(Block a, Block b)
    {
        if (a == b)
            return true;

        if (!ImmediateDominators.ContainsKey(a))
            return false;

        var current = b;
        while (ImmediateDominators.TryGetValue(current, out var idom) && idom != null)
        {
            if (idom == a)
                return true;
            current = idom;
        }

        return false;
    }

    private void BuildDominanceTree()
    {
        foreach (var kvp in ImmediateDominators)
        {
            var block = kvp.Key;
            var immediateDominator = kvp.Value;
            if (immediateDominator == null)
                continue;

            if (!DominanceTree.TryGetValue(immediateDominator, out var children))
                DominanceTree[immediateDominator] = children = [];

            children.Add(block);
        }
    }

    // Cooper, Harvey, Kennedy iterative dominator algorithm
    private void CalculateImmediateDominators(ISILControlFlowGraph graph)
    {
        ImmediateDominators.Clear();
        if (graph.Blocks.Count == 0)
            return;

        // iterative post-order DFS from EntryBlock
        var postOrder = new List<Block>(graph.Blocks.Count);
        var visited = new HashSet<Block> { graph.EntryBlock };
        var dfs = new Stack<(Block Block, int NextSucc)>();
        dfs.Push((graph.EntryBlock, 0));

        while (dfs.Count > 0)
        {
            var (block, nextSucc) = dfs.Pop();
            if (nextSucc < block.Successors.Count)
            {
                dfs.Push((block, nextSucc + 1));
                var succ = block.Successors[nextSucc];
                if (visited.Add(succ))
                    dfs.Push((succ, 0));
            }
            else
            {
                postOrder.Add(block);
            }
        }

        var count = postOrder.Count;
        var postOrderIndex = new Dictionary<Block, int>(count);
        for (var i = 0; i < count; i++)
            postOrderIndex[postOrder[i]] = i;

        var entryIdx = count - 1;
        var idoms = new int[count];
        for (var i = 0; i < count; i++)
            idoms[i] = -1;
        idoms[entryIdx] = entryIdx;

        int Intersect(int b1, int b2)
        {
            var finger1 = b1;
            var finger2 = b2;
            while (finger1 != finger2)
            {
                while (finger1 < finger2)
                    finger1 = idoms[finger1];
                while (finger2 < finger1)
                    finger2 = idoms[finger2];
            }

            return finger1;
        }

        var changed = true;
        while (changed)
        {
            changed = false;

            // reverse post-order, skipping entry
            for (var i = entryIdx - 1; i >= 0; i--)
            {
                var block = postOrder[i];
                var newIdom = -1;
                var preds = block.Predecessors;

                for (var p = 0; p < preds.Count; p++)
                {
                    if (!postOrderIndex.TryGetValue(preds[p], out var predIdx) || idoms[predIdx] == -1)
                        continue;

                    newIdom = newIdom == -1 ? predIdx : Intersect(predIdx, newIdom);
                }

                if (newIdom != -1 && idoms[i] != newIdom)
                {
                    idoms[i] = newIdom;
                    changed = true;
                }
            }
        }

        for (var i = 0; i < count; i++)
        {
            var block = postOrder[i];
            ImmediateDominators[block] = i == entryIdx || idoms[i] == -1 ? null : postOrder[idoms[i]];
        }

        // keep unreachable blocks (e.g. disconnected ExitBlock) in the dictionary with null idom
        foreach (var block in graph.Blocks)
        {
            if (!ImmediateDominators.ContainsKey(block))
                ImmediateDominators[block] = null;
        }
    }

    private void CalculateDominanceFrontiers(ISILControlFlowGraph graph)
    {
        DominanceFrontier.Clear();

        foreach (var block in graph.Blocks)
            DominanceFrontier[block] = [];

        foreach (var block in graph.Blocks)
        {
            if (block.Predecessors.Count < 2)
                continue;

            var blockIdom = ImmediateDominators[block];
            foreach (var predecessor in block.Predecessors)
            {
                var runner = predecessor;

                while (runner != blockIdom && runner != null)
                {
                    DominanceFrontier[runner].Add(block);
                    runner = ImmediateDominators[runner];
                }
            }
        }
    }
}
