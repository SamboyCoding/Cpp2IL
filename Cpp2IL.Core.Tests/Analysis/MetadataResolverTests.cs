using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using LibCpp2IL;
using LibCpp2IL.BinaryStructures;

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

    [Test]
    public void ResolveFieldOffsets_ResolvesInheritedFieldOnGenericBase()
    {
        var appContext = TestGameLoader.LoadSimple2019Game();
        var ptrSize = appContext.Binary.PointerSizeBytes;
        var assembly = new InjectedAssemblyAnalysisContext("Synthetic", appContext);
        var stringType = appContext.SystemTypes.SystemStringType;

        var nativeBase = new InjectedTypeAnalysisContext(assembly, "Synthetic", "NativeBase", appContext.SystemTypes.SystemObjectType, TypeAttributes.Public);
        var nativeField = nativeBase.InjectFieldContext("NativeField", stringType, FieldAttributes.Public);
        nativeField.Offset = 2 * ptrSize;

        var genericBaseDef = new InjectedTypeAnalysisContext(assembly, "Synthetic", "GenericBase`1", nativeBase, TypeAttributes.Public);
        var genericParam = new GenericParameterTypeAnalysisContext("T", 0, Il2CppTypeEnum.IL2CPP_TYPE_VAR, 0, genericBaseDef);
        genericBaseDef.GenericParameters.Add(genericParam);
        var genericField = genericBaseDef.InjectFieldContext("Value", genericParam, FieldAttributes.Public);
        genericField.Offset = 0;

        var middleDef = new InjectedTypeAnalysisContext(assembly, "Synthetic", "Middle`1", null, TypeAttributes.Public);
        var middleParam = new GenericParameterTypeAnalysisContext("U", 0, Il2CppTypeEnum.IL2CPP_TYPE_VAR, 0, middleDef);
        middleDef.GenericParameters.Add(middleParam);
        middleDef.OverrideBaseType = genericBaseDef.MakeGenericInstanceType(middleParam);

        var derived = new InjectedTypeAnalysisContext(assembly, "Synthetic", "Derived", middleDef.MakeGenericInstanceType(stringType), TypeAttributes.Public);

        var receiver = new LocalVariable("this", new Register(null, "rcx")) { Type = derived };
        var dest = new LocalVariable("v", new Register(null, "rax"));
        var loadGeneric = new Instruction(0, OpCode.Move, dest, new MemoryOperand(receiver, addend: 3 * ptrSize));
        var loadAncestor = new Instruction(1, OpCode.Move, dest, new MemoryOperand(receiver, addend: 2 * ptrSize));
        var method = CreateMethod(loadGeneric, loadAncestor, new Instruction(2, OpCode.Return, dest));

        Assert.That(MetadataResolver.ResolveFieldOffsets(method), Is.True);

        var resolvedGeneric = (FieldReference)loadGeneric.Operands[1];
        Assert.That(resolvedGeneric.Field.Name, Is.EqualTo("Value"));
        Assert.That(resolvedGeneric.Field.FieldType, Is.SameAs(stringType));
        Assert.That(((GenericInstanceTypeAnalysisContext)resolvedGeneric.Field.DeclaringType).GenericType, Is.SameAs(genericBaseDef));

        var resolvedAncestor = (FieldReference)loadAncestor.Operands[1];
        Assert.That(resolvedAncestor.Field, Is.SameAs(nativeField));
    }

    [Test]
    public void ResolveFieldOffsets_BailsOnGenericBaseWithSubPointerTailPaddingOrValueTypeArg()
    {
        var appContext = TestGameLoader.LoadSimple2019Game();
        var ptrSize = appContext.Binary.PointerSizeBytes;
        var assembly = new InjectedAssemblyAnalysisContext("Synthetic", appContext);

        var paddedBase = new InjectedTypeAnalysisContext(assembly, "Synthetic", "PaddedBase", appContext.SystemTypes.SystemObjectType, TypeAttributes.Public);
        var byteField = paddedBase.InjectFieldContext("Flag", appContext.SystemTypes.SystemByteType, FieldAttributes.Public);
        byteField.Offset = 2 * ptrSize;

        var genericDef = new InjectedTypeAnalysisContext(assembly, "Synthetic", "GenericChild`1", paddedBase, TypeAttributes.Public);
        var genericParam = new GenericParameterTypeAnalysisContext("T", 0, Il2CppTypeEnum.IL2CPP_TYPE_VAR, 0, genericDef);
        genericDef.GenericParameters.Add(genericParam);
        var childField = genericDef.InjectFieldContext("Item", genericParam, FieldAttributes.Public);
        childField.Offset = 0;

        var derivedPadded = new InjectedTypeAnalysisContext(assembly, "Synthetic", "DerivedPadded", genericDef.MakeGenericInstanceType(appContext.SystemTypes.SystemStringType), TypeAttributes.Public);
        var receiver1 = new LocalVariable("this", new Register(null, "rcx")) { Type = derivedPadded };
        var dest = new LocalVariable("v", new Register(null, "rax"));
        var load1 = new Instruction(0, OpCode.Move, dest, new MemoryOperand(receiver1, addend: 2 * ptrSize + 1));
        Assert.That(MetadataResolver.ResolveFieldOffsets(CreateMethod(load1, new Instruction(1, OpCode.Return, dest))), Is.False);

        var cleanGenericDef = new InjectedTypeAnalysisContext(assembly, "Synthetic", "CleanGeneric`1", appContext.SystemTypes.SystemObjectType, TypeAttributes.Public);
        var cleanParam = new GenericParameterTypeAnalysisContext("T", 0, Il2CppTypeEnum.IL2CPP_TYPE_VAR, 0, cleanGenericDef);
        cleanGenericDef.GenericParameters.Add(cleanParam);
        cleanGenericDef.InjectFieldContext("Item", cleanParam, FieldAttributes.Public).Offset = 0;

        var derivedValueArg = new InjectedTypeAnalysisContext(assembly, "Synthetic", "DerivedValueArg", cleanGenericDef.MakeGenericInstanceType(appContext.SystemTypes.SystemInt32Type), TypeAttributes.Public);
        var receiver2 = new LocalVariable("this", new Register(null, "rcx")) { Type = derivedValueArg };
        var load2 = new Instruction(0, OpCode.Move, dest, new MemoryOperand(receiver2, addend: 2 * ptrSize));
        Assert.That(MetadataResolver.ResolveFieldOffsets(CreateMethod(load2, new Instruction(1, OpCode.Return, dest))), Is.False);
    }

    [Test]
    public void ResolveMetadataUsages_DoesNotResolveImmediateUsedInNumericOpAsStringLiteral()
    {
        var appContext = TestGameLoader.LoadSimple2019Game();
        var literalUsageIdx = appContext.Metadata.metadataUsageDic![(uint)MetadataUsageType.StringLiteral].Keys.First();
        var literalAddr = appContext.Binary.GetRawMetadataUsage(literalUsageIdx);
        var literalVal = appContext.LibCpp2IlContext.GetLiteralByAddress(literalAddr)!;

        var numericBase = new LocalVariable("num", new Register(null, "x0"));
        var numericCopy = new LocalVariable("copy", new Register(null, "x1"));
        var orDest = new LocalVariable("ored", new Register(null, "x2"));
        var strDest = new LocalVariable("str", new Register(null, "x3"));

        var movNum = new Instruction(0, OpCode.Move, numericBase, Imm(unchecked((long)literalAddr)));
        var movCopy = new Instruction(1, OpCode.Move, numericCopy, numericBase);
        var orInst = new Instruction(2, OpCode.Or, orDest, numericCopy, Imm(0x16090000));
        var movMem = new Instruction(3, OpCode.Move, strDest, new MemoryOperand(addend: unchecked((long)literalAddr)));
        var ret = new Instruction(4, OpCode.Return, strDest);

        var method = new InjectedMethodAnalysisContext(
            appContext.SystemTypes.SystemObjectType,
            "TestNumericLiteral",
            appContext.SystemTypes.SystemStringType,
            MethodAttributes.Public | MethodAttributes.Static,
            [])
        {
            ControlFlowGraph = new ISILControlFlowGraph([movNum, movCopy, orInst, movMem, ret]),
            Locals = [numericBase, numericCopy, orDest, strDest],
            ParameterLocals = [],
        };

        MetadataResolver.ResolveAll(method);

        Assert.That(movNum.Operands[1], Is.TypeOf<Immediate>(), "immediate flowing into bitwise or must stay numeric");
        Assert.That(movMem.Operands[1], Is.EqualTo(new StringLiteral(literalVal)), "memory load of literal slot must still resolve");
    }
}
