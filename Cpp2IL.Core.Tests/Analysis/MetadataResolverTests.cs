using System.Linq;
using System.Runtime.CompilerServices;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Tests.Analysis;

public class MetadataResolverTests
{
    private static MethodAnalysisContext CreateMethod(params Instruction[] instructions)
    {
        var method = (MethodAnalysisContext)RuntimeHelpers.GetUninitializedObject(typeof(MethodAnalysisContext));
        method.ControlFlowGraph = new ISILControlFlowGraph([..instructions]);
        return method;
    }

    [Test]
    public void ResolveFieldOffsets_ResolvesThroughByRefValueType()
    {
        var appContext = TestGameLoader.LoadSimple2019Game();
        var structType = appContext.AllTypes.First(t => t.IsValueType && t.Fields.Any(f => !f.IsStatic && f.BackingData is { FieldOffset: > 0 }));
        var expectedField = structType.Fields.First(f => !f.IsStatic && f.BackingData is { FieldOffset: > 0 });

        var receiver = new LocalVariable("s", new Register(null, "rcx")) { Type = structType.MakeByReferenceType() };
        var dest = new LocalVariable("v", new Register(null, "rax"));
        var load = new Instruction(0, OpCode.Move, dest, new MemoryOperand(receiver, addend: expectedField.Offset));
        var method = CreateMethod(load, new Instruction(1, OpCode.Return, dest));

        Assert.That(MetadataResolver.ResolveFieldOffsets(method), Is.True);
        Assert.That(load.Operands[1], Is.TypeOf<FieldReference>());
        var fieldRef = (FieldReference)load.Operands[1];
        Assert.That(fieldRef.Field, Is.SameAs(expectedField));
        Assert.That(fieldRef.Local, Is.SameAs(receiver));
    }

    [Test]
    public void ResolveFieldOffsets_DoesNotUnwrapByRefReferenceType()
    {
        var appContext = TestGameLoader.LoadSimple2019Game();
        var refType = appContext.AllTypes.First(t => !t.IsValueType && t.Fields.Any(f => !f.IsStatic && f.BackingData is { FieldOffset: > 0 }));
        var field = refType.Fields.First(f => !f.IsStatic && f.BackingData is { FieldOffset: > 0 });

        var receiver = new LocalVariable("r", new Register(null, "rcx")) { Type = refType.MakeByReferenceType() };
        var dest = new LocalVariable("v", new Register(null, "rax"));
        var load = new Instruction(0, OpCode.Move, dest, new MemoryOperand(receiver, addend: field.Offset));
        var method = CreateMethod(load, new Instruction(1, OpCode.Return, dest));

        Assert.That(MetadataResolver.ResolveFieldOffsets(method), Is.False);
        Assert.That(load.Operands[1], Is.TypeOf<MemoryOperand>());
    }
}
