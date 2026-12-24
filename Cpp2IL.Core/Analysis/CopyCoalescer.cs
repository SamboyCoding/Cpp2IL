using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

// Merge the copies left behind by SSA destruction.
public static class CopyCoalescer
{
    public static void Run(MethodAnalysisContext method)
        => Run(method.ControlFlowGraph!, new HashSet<LocalVariable>(method.ParameterLocals));

    public static void Run(ISILControlFlowGraph cfg) => Run(cfg, []);

    public static void Run(ISILControlFlowGraph cfg, HashSet<LocalVariable> parameterLocals)
    {
        var copies = FindSameSlotCopies(cfg);
        var escapedSlots = FindEscapedSlotGroups(cfg);

        if (copies.Count == 0 && escapedSlots.Count == 0)
            return;

        var candidates = new HashSet<LocalVariable>();
        foreach (var (destination, source, _) in copies)
        {
            candidates.Add(destination);
            candidates.Add(source);
        }
        foreach (var group in escapedSlots)
            candidates.UnionWith(group);

        var interference = BuildInterference(cfg, candidates);
        var groups = new DisjointSet(candidates, parameterLocals);

        foreach (var group in escapedSlots)
        {
            for (var i = 1; i < group.Count; i++)
            {
                var a = groups.Find(group[0]);
                var b = groups.Find(group[i]);

                if (a == b || (a.Type != null && b.Type != null && !ReferenceEquals(a.Type, b.Type)))
                    continue;

                if (groups.HasParameter(a) && groups.HasParameter(b))
                    continue;

                groups.Union(a, b);
            }
        }

        foreach (var (destination, source, _) in copies)
        {
            var a = groups.Find(destination);
            var b = groups.Find(source);

            // different types would need a cast at every use, so do this only when the types agree, or one side is null
            if (a.Type != null && b.Type != null && !ReferenceEquals(a.Type, b.Type))
                continue;

            if (groups.HasParameter(a) && groups.HasParameter(b))
                continue;

            if (a == b || Interferes(interference, groups, a, b))
                continue;

            groups.Union(a, b);
        }

        Rewrite(cfg, groups);
    }

    private static List<(LocalVariable Destination, LocalVariable Source, Instruction Instruction)> FindSameSlotCopies(ISILControlFlowGraph cfg)
    {
        var copies = new List<(LocalVariable, LocalVariable, Instruction)>();

        foreach (var block in cfg.Blocks)
        {
            var instructions = block.Instructions;
            for (var i = 0; i < instructions.Count; i++)
            {
                var instruction = instructions[i];
                if (instruction.OpCode == OpCode.Move
                    && instruction.Operands[0] is LocalVariable destination
                    && instruction.Operands[1] is LocalVariable source
                    && !ReferenceEquals(destination, source)
                    && destination.Register.Number == source.Register.Number)
                    copies.Add((destination, source, instruction));
            }
        }

        return copies;
    }

    private static List<List<LocalVariable>> FindEscapedSlotGroups(ISILControlFlowGraph cfg)
    {
        var escapedSlotNumbers = new HashSet<int>();
        foreach (var block in cfg.Blocks)
        {
            var instructions = block.Instructions;
            for (var i = 0; i < instructions.Count; i++)
            {
                var operands = instructions[i].Operands;
                for (var j = 0; j < operands.Count; j++)
                    if (operands[j] is AddressOf { Target: LocalVariable addressed })
                        escapedSlotNumbers.Add(addressed.Register.Number);
            }
        }

        if (escapedSlotNumbers.Count == 0)
            return [];

        var bySlot = new Dictionary<int, List<LocalVariable>>();
        var seen = new HashSet<LocalVariable>();
        var state = (escapedSlotNumbers, bySlot, seen);

        foreach (var block in cfg.Blocks)
        {
            var instructions = block.Instructions;
            for (var i = 0; i < instructions.Count; i++)
            {
                instructions[i].ForEachAllLocal(state, static (local, s) =>
                {
                    if (s.escapedSlotNumbers.Contains(local.Register.Number) && s.seen.Add(local))
                    {
                        if (!s.bySlot.TryGetValue(local.Register.Number, out var versions))
                            s.bySlot[local.Register.Number] = versions = [];
                        versions.Add(local);
                    }
                });
            }
        }

        return bySlot.Values.Where(versions => versions.Count > 1).ToList();
    }

    private static bool Interferes(Dictionary<LocalVariable, HashSet<LocalVariable>> interference, DisjointSet groups, LocalVariable a, LocalVariable b)
    {
        foreach (var member in groups.Members(a))
        {
            if (!interference.TryGetValue(member, out var edges))
                continue;

            foreach (var edge in edges)
                if (groups.Find(edge) == b)
                    return true;
        }

        return false;
    }

    
    private static Dictionary<LocalVariable, HashSet<LocalVariable>> BuildInterference(ISILControlFlowGraph cfg, HashSet<LocalVariable> candidates)
    {
        var interference = new Dictionary<LocalVariable, HashSet<LocalVariable>>();
        var blocks = cfg.Blocks;
        var blockCount = blocks.Count;
        if (blockCount == 0)
            return interference;

        var candidateList = new List<LocalVariable>(candidates.Count);
        var candidateToId = new Dictionary<LocalVariable, int>(candidates.Count);
        foreach (var c in candidates)
        {
            candidateToId[c] = candidateList.Count;
            candidateList.Add(c);
        }

        var wordCount = (candidateList.Count + 63) >> 6;
        var blockToIndex = new Dictionary<Block, int>(blockCount);
        for (var i = 0; i < blockCount; i++)
            blockToIndex[blocks[i]] = i;

        var gen = new ulong[blockCount][];
        var kill = new ulong[blockCount][];
        var liveIn = new ulong[blockCount][];
        var liveOut = new ulong[blockCount][];

        for (var b = 0; b < blockCount; b++)
        {
            var g = new ulong[wordCount];
            var k = new ulong[wordCount];
            gen[b] = g;
            kill[b] = k;
            liveIn[b] = new ulong[wordCount];
            liveOut[b] = new ulong[wordCount];

            var instructions = blocks[b].Instructions;
            var gkState = (candidateToId, g, k);
            for (var i = instructions.Count - 1; i >= 0; i--)
            {
                var instr = instructions[i];
                if (instr.Destination is LocalVariable def && candidateToId.TryGetValue(def, out var defId))
                {
                    var w = defId >> 6;
                    var bit = 1UL << (defId & 63);
                    g[w] &= ~bit;
                    k[w] |= bit;
                }

                instr.ForEachReadLocal(gkState, static (local, s) =>
                {
                    if (!s.candidateToId.TryGetValue(local, out var id))
                        return;
                    s.g[id >> 6] |= 1UL << (id & 63);
                });
            }
        }

        var worklist = new Stack<int>(blockCount);
        var inWorklist = new bool[blockCount];
        for (var b = 0; b < blockCount; b++)
        {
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

        void Connect(LocalVariable a, LocalVariable b)
        {
            if (ReferenceEquals(a, b))
                return;

            if (!interference.TryGetValue(a, out var edges))
                interference[a] = edges = [];
            edges.Add(b);

            if (!interference.TryGetValue(b, out var otherEdges))
                interference[b] = otherEdges = [];
            otherEdges.Add(a);
        }

        var live = new ulong[wordCount];
        var liveState = (candidateToId, live);

        for (var b = 0; b < blockCount; b++)
        {
            System.Array.Copy(liveOut[b], live, wordCount);
            var instructions = blocks[b].Instructions;

            for (var i = instructions.Count - 1; i >= 0; i--)
            {
                var instruction = instructions[i];
                var defined = instruction.Destination as LocalVariable;

                if (defined != null && candidateToId.TryGetValue(defined, out var defId))
                {
                    var copySource = instruction.OpCode == OpCode.Move ? instruction.Operands[1] as LocalVariable : null;
                    var copySourceId = copySource != null && candidateToId.TryGetValue(copySource, out var cId) ? cId : -1;

                    for (var w = 0; w < wordCount; w++)
                    {
                        var bits = live[w];
                        while (bits != 0)
                        {
                            var tz = TrailingZeroCount(bits);
                            var otherId = (w << 6) + tz;
                            if (otherId != defId && otherId != copySourceId)
                                Connect(defined, candidateList[otherId]);
                            bits &= bits - 1;
                        }
                    }

                    live[defId >> 6] &= ~(1UL << (defId & 63));
                }

                instruction.ForEachReadLocal(liveState, static (local, s) =>
                {
                    if (s.candidateToId.TryGetValue(local, out var id))
                        s.live[id >> 6] |= 1UL << (id & 63);
                });
            }
        }

        return interference;
    }

    private static int TrailingZeroCount(ulong value)
    {
#if NET5_0_OR_GREATER
        return System.Numerics.BitOperations.TrailingZeroCount(value);
#else
        var count = 0;
        while ((value & 1UL) == 0)
        {
            value >>= 1;
            count++;
        }
        return count;
#endif
    }

    private static void Rewrite(ISILControlFlowGraph cfg, DisjointSet groups)
    {
        foreach (var block in cfg.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                for (var i = 0; i < instruction.Operands.Count; i++)
                {
                    switch (instruction.Operands[i])
                    {
                        case LocalVariable local:
                            instruction.SetOperand(i, groups.Find(local));
                            break;
                        case MemoryOperand memory:
                            if (memory.Base is LocalVariable memoryBase)
                                memory.Base = groups.Find(memoryBase);
                            if (memory.Index is LocalVariable memoryIndex)
                                memory.Index = groups.Find(memoryIndex);
                            instruction.SetOperand(i, memory); // MemoryOperand is a struct, write the copy back
                            break;
                        case FieldReference field:
                            field.Local = groups.Find(field.Local);
                            break;
                        case ArrayAccess array:
                            array.Array = groups.Find(array.Array);
                            if (array.Index is LocalVariable arrayIndex)
                                array.Index = groups.Find(arrayIndex);
                            break;
                        case ArrayLength length:
                            length.Array = groups.Find(length.Array);
                            break;
                        case AddressOf { Target: LocalVariable addressed } addressOf:
                            addressOf.Target = groups.Find(addressed);
                            break;
                        case AddressOf { Target: ArrayAccess addressedArray }:
                            addressedArray.Array = groups.Find(addressedArray.Array);
                            if (addressedArray.Index is LocalVariable addressedIndex)
                                addressedArray.Index = groups.Find(addressedIndex);
                            break;
                    }
                }
            }

            // the copies that have become self-assignments are why we did this, they're now noise
            foreach (var instruction in block.Instructions)
            {
                if (instruction.OpCode == OpCode.Move
                    && instruction.Operands[0] is LocalVariable destination
                    && instruction.Operands[1] is LocalVariable source
                    && ReferenceEquals(destination, source))
                {
                    instruction.OpCode = OpCode.Nop;
                    instruction.SetOperands();
                }
            }
        }
    }

    private class DisjointSet(IEnumerable<LocalVariable> locals, HashSet<LocalVariable> parameterLocals)
    {
        private readonly Dictionary<LocalVariable, LocalVariable> _parent = locals.ToDictionary(l => l, l => l);
        private readonly Dictionary<LocalVariable, List<LocalVariable>> _members = locals.ToDictionary(l => l, l => new List<LocalVariable> { l });
        private readonly HashSet<LocalVariable> _hasParameter = new(locals.Where(l => IsParameter(l, parameterLocals)));

        private static bool IsParameter(LocalVariable local, HashSet<LocalVariable> parameterLocals) =>
            local.IsThis || local.IsMethodInfo || local.ParameterIndex >= 0 || parameterLocals.Contains(local);

        public bool HasParameter(LocalVariable representative) => _hasParameter.Contains(representative);

        public LocalVariable Find(LocalVariable local)
        {
            if (!_parent.TryGetValue(local, out var parent))
                return local;

            while (!ReferenceEquals(parent, _parent[parent]))
                parent = _parent[parent];

            _parent[local] = parent;
            return parent;
        }

        public IEnumerable<LocalVariable> Members(LocalVariable representative) => _members[representative];

        public void Union(LocalVariable a, LocalVariable b)
        {
            // parameter representative always wins so IlGenerator keeps emitting ldarg
            var (keep, drop) = _hasParameter.Contains(b) && !_hasParameter.Contains(a)
                ? (b, a)
                : _hasParameter.Contains(a) || a.Type != null || b.Type == null
                    ? (a, b)
                    : (b, a);

            _parent[drop] = keep;
            _members[keep].AddRange(_members[drop]);
            _members.Remove(drop);

            if (_hasParameter.Remove(drop))
                _hasParameter.Add(keep);

            keep.Type ??= drop.Type;
            keep.IsThis |= drop.IsThis;
            keep.IsReturn |= drop.IsReturn;
            keep.IsMethodInfo |= drop.IsMethodInfo;
            if (keep.ParameterIndex < 0)
                keep.ParameterIndex = drop.ParameterIndex;
        }
    }
}
