using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

//Flip op_Equality to op_Inequality (and vice versa) to make ILSpy decompilation suck less (double negation)
public static class EqualityBranchInverter
{
    public static void Run(MethodAnalysisContext method) => Run(method.ControlFlowGraph!);

    public static void Run(ISILControlFlowGraph cfg)
    {
        var definitions = new Dictionary<LocalVariable, Instruction>();
        var appearances = new Dictionary<LocalVariable, int>();
        var hasEqualityCall = false;

        foreach (var block in cfg.Blocks)
        {
            var instructions = block.Instructions;
            for (var i = 0; i < instructions.Count; i++)
            {
                var instruction = instructions[i];
                if (instruction.Destination is LocalVariable destination)
                    definitions[destination] = instruction;

                if (instruction.IsCall && instruction.Operands[0] is MethodAnalysisContext { Name: "op_Equality" or "op_Inequality" })
                    hasEqualityCall = true;

                instruction.ForEachAllLocal(appearances, static (local, counts) =>
                    counts[local] = counts.TryGetValue(local, out var count) ? count + 1 : 1);
            }
        }

        if (!hasEqualityCall)
            return;

        foreach (var block in cfg.Blocks)
        {
            if (block.Instructions.Count == 0)
                continue;

            var jump = block.Instructions[^1];

            if (jump.OpCode != OpCode.ConditionalJump
                || jump.Operands[0] is not Block taken
                || jump.Operands[1] is not LocalVariable condition)
                continue;

            if (Appearances(appearances, condition) != 2
                || !definitions.TryGetValue(condition, out var definition)
                || !definition.IsCall
                || definition.Operands[0] is not MethodAnalysisContext called
                || InverseOperator(called) is not { } inverse)
                continue;

            if (block.Successors.FirstOrDefault(successor => successor != taken) is not { } fallenThrough
                || taken == cfg.ExitBlock || fallenThrough == cfg.ExitBlock)
                continue;

            if (!ShouldFlip(taken, fallenThrough, block))
                continue;

            definition.SetOperand(0, inverse);
            jump.SetOperand(0, fallenThrough);
        }
    }

    // ILSpy *seems* to put the main body of an if in the taken branch and the early-out in the else. Match that logic for whether we invert
    private static bool ShouldFlip(Block taken, Block fallenThrough, Block branch) =>
        Size(UniquelyReachable(taken, fallenThrough, branch)) < Size(UniquelyReachable(fallenThrough, taken, branch));

    private static int Size(HashSet<Block> region) => region.Sum(block => block.Instructions.Count);

    // The blocks only this branch reaches, i.e. everything up to the continuation after the statement
    private static HashSet<Block> UniquelyReachable(Block from, Block other, Block branch)
    {
        var mine = Reachable(from, branch);
        mine.ExceptWith(Reachable(other, branch));

        return mine;
    }

    private static HashSet<Block> Reachable(Block start, Block branch)
    {
        var visited = new HashSet<Block> { branch };
        var queue = new Queue<Block>();
        queue.Enqueue(start);

        while (queue.Count > 0)
        {
            var block = queue.Dequeue();

            if (!visited.Add(block))
                continue;

            foreach (var successor in block.Successors)
                queue.Enqueue(successor);
        }

        visited.Remove(branch);
        return visited;
    }

    private static int Appearances(Dictionary<LocalVariable, int> appearances, LocalVariable local) =>
        appearances.TryGetValue(local, out var count) ? count : 0;

    private static MethodAnalysisContext? InverseOperator(MethodAnalysisContext method)
    {
        var inverseName = method.Name switch
        {
            "op_Equality" => "op_Inequality",
            "op_Inequality" => "op_Equality",
            _ => null
        };

        if (inverseName == null)
            return null;

        if (method is ConcreteGenericMethodAnalysisContext concrete
            && concrete.BaseMethodContext.DeclaringType is { } genericDeclarer)
        {
            var baseInverse = genericDeclarer.Methods.FirstOrDefault(candidate => candidate.Name == inverseName
                && candidate.IsStatic == concrete.BaseMethodContext.IsStatic
                && ReferenceEquals(candidate.ReturnType, concrete.BaseMethodContext.ReturnType)
                && candidate.Parameters.Count == concrete.BaseMethodContext.Parameters.Count
                && AnalysisHelpers.SameParameterTypes(candidate, concrete.BaseMethodContext));

            return baseInverse == null
                ? null
                : new ConcreteGenericMethodAnalysisContext(baseInverse, concrete.TypeGenericParameters, concrete.MethodGenericParameters);
        }

        if (method.DeclaringType is not { } declaringType)
            return null;

        return declaringType.Methods.FirstOrDefault(candidate => candidate.Name == inverseName
            && candidate.IsStatic == method.IsStatic
            && ReferenceEquals(candidate.ReturnType, method.ReturnType)
            && candidate.Parameters.Count == method.Parameters.Count
            && AnalysisHelpers.SameParameterTypes(candidate, method));
    }
}
