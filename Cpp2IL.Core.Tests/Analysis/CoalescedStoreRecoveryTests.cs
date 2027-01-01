using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Tests.Analysis;

public class CoalescedStoreRecoveryTests
{
    private static (TypeAnalysisContext Owner, FieldAnalysisContext First, FieldAnalysisContext Second) FindAdjacent4ByteFields()
    {
        var app = TestGameLoader.LoadSimple2019Game();
        foreach (var t in app.AllTypes)
        {
            var scalars = t.Fields
                .Where(f => !f.IsStatic && f.Offset >= 0 && f.FieldType.FullName is "System.Single" or "System.Int32" or "System.UInt32")
                .OrderBy(f => f.Offset)
                .ToList();

            for (var i = 0; i + 1 < scalars.Count; i++)
            {
                if (scalars[i + 1].Offset == scalars[i].Offset + 4)
                    return (t, scalars[i], scalars[i + 1]);
            }
        }

        throw new System.InvalidOperationException("Expected at least one type with two adjacent 4-byte scalar fields in Simple2019 test game.");
    }

    private static (TypeAnalysisContext Owner, FieldAnalysisContext ByteField) FindPadded1ByteField()
    {
        var app = TestGameLoader.LoadSimple2019Game();
        foreach (var t in app.AllTypes)
        {
            var instanceFields = t.Fields
                .Where(f => !f.IsStatic && f.Offset >= 0)
                .OrderBy(f => f.Offset)
                .ToList();

            for (var i = 0; i < instanceFields.Count; i++)
            {
                var f = instanceFields[i];
                if (f.FieldType.FullName is not ("System.Boolean" or "System.Byte" or "System.SByte"))
                    continue;

                var hasNeighborWithin4 = instanceFields.Any(other => other != f && other.Offset > f.Offset && other.Offset < f.Offset + 4);
                if (!hasNeighborWithin4)
                    return (t, f);
            }
        }

        throw new System.InvalidOperationException("Expected at least one 1-byte field with 3 bytes of trailing padding in Simple2019 test game.");
    }

    [Test]
    public void SplitsWideZeroStoreAcrossAdjacent4ByteFields()
    {
        var (owner, first, second) = FindAdjacent4ByteFields();
        var self = new LocalVariable("this", new Register(null, "rcx"), owner);
        var wideStore = new Instruction(0, OpCode.Move, new FieldReference(first, self, first.Offset), Imm(0))
        {
            MemoryWriteWidth = 8,
        };

        var graph = new ISILControlFlowGraph(new List<Instruction> { wideStore, new(1, OpCode.Return) });
        var method = (MethodAnalysisContext)RuntimeHelpers.GetUninitializedObject(typeof(MethodAnalysisContext));
        method.ControlFlowGraph = graph;
        method.Locals = [self];
        method.ParameterLocals = [self];
        method.AnalysisWarnings = [];

        CoalescedStoreRecovery.Run(method);

        Assert.That(method.AnalysisWarnings, Is.Empty, "cleanly split zero store must not emit warning");
        var moves = graph.Blocks.SelectMany(b => b.Instructions).Where(i => i.OpCode == OpCode.Move).ToList();
        Assert.That(moves.Count, Is.EqualTo(2), "8-byte zero store over two adjacent 4-byte fields must split into 2 moves");
        Assert.That(((FieldReference)moves[0].Operands[0]).Field, Is.SameAs(first));
        Assert.That(((FieldReference)moves[1].Operands[0]).Field, Is.SameAs(second));
        Assert.That(moves[0].Operands[1], Is.EqualTo(Imm(0)));
        Assert.That(moves[1].Operands[1], Is.EqualTo(Imm(0)));
    }

    [Test]
    public void FailsClosedOnNonZeroWideStoreClobberingAdjacentField()
    {
        var (owner, first, _) = FindAdjacent4ByteFields();
        var self = new LocalVariable("this", new Register(null, "rcx"), owner);
        var packedVal = new LocalVariable("packed", new Register(null, "rax"));
        var wideStore = new Instruction(0, OpCode.Move, new FieldReference(first, self, first.Offset), packedVal)
        {
            MemoryWriteWidth = 8,
        };

        var graph = new ISILControlFlowGraph(new List<Instruction> { wideStore, new(1, OpCode.Return) });
        var method = (MethodAnalysisContext)RuntimeHelpers.GetUninitializedObject(typeof(MethodAnalysisContext));
        method.ControlFlowGraph = graph;
        method.Locals = [self, packedVal];
        method.ParameterLocals = [self];
        method.AnalysisWarnings = [];

        CoalescedStoreRecovery.Run(method);

        Assert.That(method.AnalysisWarnings, Has.Some.Contains("wide_field_store_uncovered"),
            "non-zero wide store clobbering an adjacent field must emit a warning");
    }

    [Test]
    public void AllowsWideStoreIntoPaddingWithoutAdjacentField()
    {
        var (owner, byteField) = FindPadded1ByteField();
        var self = new LocalVariable("this", new Register(null, "rcx"), owner);
        var store = new Instruction(0, OpCode.Move, new FieldReference(byteField, self, byteField.Offset), Imm(1))
        {
            MemoryWriteWidth = 4,
        };

        var graph = new ISILControlFlowGraph(new List<Instruction> { store, new(1, OpCode.Return) });
        var method = (MethodAnalysisContext)RuntimeHelpers.GetUninitializedObject(typeof(MethodAnalysisContext));
        method.ControlFlowGraph = graph;
        method.Locals = [self];
        method.ParameterLocals = [self];
        method.AnalysisWarnings = [];

        CoalescedStoreRecovery.Run(method);

        Assert.That(method.AnalysisWarnings, Is.Empty, "wide store covering only alignment padding must not emit warning");
    }
}
