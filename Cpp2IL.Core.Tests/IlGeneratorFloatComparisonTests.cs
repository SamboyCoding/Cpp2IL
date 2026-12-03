using System;
using System.Linq;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils.AsmResolver;
using ReflectionMethodAttributes = System.Reflection.MethodAttributes;
using ReflectionFieldAttributes = System.Reflection.FieldAttributes;
using static Cpp2IL.Core.Tests.TestOperands;

namespace Cpp2IL.Core.Tests;

/// <summary>
/// A comparison with a float on one side and an integer on the other has to widen the integer side. The CLR
/// requires both operands of clt/ceq/cgt to agree, and IL2CPP emits exactly this shape for a float tested against
/// zero or against an int field. Without the conversion the body is invalid IL.
/// </summary>
public class IlGeneratorFloatComparisonTests
{
    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        TestGameLoader.LoadSimple2019Game();
    }

    [Test]
    public void ComparisonAgainstIntegerLiteral_ConvertsBeforeComparing()
    {
        var instructions = CompareFloatAgainstIlLiteral();

        Assert.That(instructions.Any(i => i.OpCode == CilOpCodes.Conv_R4), Is.True,
            "the integer side of a float comparison must be converted to float");
    }

    [Test]
    public void ComparisonAgainstIntegerLiteral_DoesNotPushRawInteger()
    {
        var instructions = CompareFloatAgainstIlLiteral();

        var comparisonIndex = instructions.FindIndex(i => i.OpCode == CilOpCodes.Clt);
        Assert.That(comparisonIndex, Is.GreaterThan(0), "expected the comparison to be emitted");

        // The operand immediately before clt must not still be an integer constant: that pairing is exactly
        // what the conversion exists to remove. The short and long encodings are both covered.
        var previous = instructions[comparisonIndex - 1];
        var isIntegerConstant = previous.OpCode.Code is CilCode.Ldc_I4 or CilCode.Ldc_I4_S
            or CilCode.Ldc_I4_0 or CilCode.Ldc_I4_1 or CilCode.Ldc_I4_M1;

        Assert.That(isIntegerConstant, Is.False,
            $"an unconverted integer operand next to clt is what makes the body invalid, got {previous.OpCode}");
    }

    [Test]
    public void ComparisonAgainstIntegerField_ConvertsBeforeComparing()
    {
        var appContext = Cpp2IlApi.CurrentAppContext!;
        var caller = NewCaller(appContext, out var callerMethodDef);

        // The integer side is a field read rather than a literal: the helper has to look through the
        // FieldReference operand to find the declared type, which is a different code path.
        var intField = new InjectedFieldAnalysisContext("count", appContext.SystemTypes.SystemInt32Type,
            ReflectionFieldAttributes.Public, appContext.SystemTypes.SystemObjectType);

        // The emitter resolves a field through its AsmResolver counterpart, so the injected field needs one.
        var fieldDef = new FieldDefinition("count", (FieldAttributes)ReflectionFieldAttributes.Public,
            appContext.SystemTypes.SystemInt32Type.ToTypeSignature());
        intField.PutExtraData("AsmResolverField", fieldDef);

        var instance = new LocalVariable("o", new Register(null, "o"), appContext.SystemTypes.SystemObjectType);
        var f = new LocalVariable("f", new Register(null, "f"), appContext.SystemTypes.SystemSingleType);
        var result = new LocalVariable("r", new Register(null, "r"), appContext.SystemTypes.SystemBooleanType);

        Run(caller, callerMethodDef, [
            new(0, OpCode.Move, f, new FloatLiteral(1.0f)),
            new(1, OpCode.CheckLess, result, f, new FieldReference(intField, instance, 0)),
            new(2, OpCode.Return),
        ], [instance, f]);

        var instructions = callerMethodDef.CilMethodBody!.Instructions;

        Assert.That(instructions.Any(i => i.OpCode == CilOpCodes.Conv_R4), Is.True,
            "an integer field on one side of a float comparison must be widened too");
    }

    [Test]
    public void IntegerComparison_IsNotConverted()
    {
        var appContext = Cpp2IlApi.CurrentAppContext!;
        var caller = NewCaller(appContext, out var callerMethodDef);

        var x = new LocalVariable("x", new Register(null, "x"), appContext.SystemTypes.SystemInt32Type);
        var y = new LocalVariable("y", new Register(null, "y"), appContext.SystemTypes.SystemInt32Type);
        var result = new LocalVariable("r", new Register(null, "r"), appContext.SystemTypes.SystemBooleanType);

        Run(caller, callerMethodDef, [
            new(0, OpCode.Move, x, Imm(5)),
            new(1, OpCode.Move, y, Imm(10)),
            new(2, OpCode.CheckLess, result, x, y),
            new(3, OpCode.Return),
        ], [x, y]);

        var instructions = callerMethodDef.CilMethodBody!.Instructions;

        Assert.That(instructions.Any(i => i.OpCode == CilOpCodes.Conv_R4), Is.False,
            "an integer comparison must not gain a float conversion");
    }

    private static System.Collections.Generic.List<CilInstruction> CompareFloatAgainstIlLiteral()
    {
        var appContext = Cpp2IlApi.CurrentAppContext!;
        var caller = NewCaller(appContext, out var callerMethodDef);

        var f = new LocalVariable("f", new Register(null, "f"), appContext.SystemTypes.SystemSingleType);
        var result = new LocalVariable("r", new Register(null, "r"), appContext.SystemTypes.SystemBooleanType);

        Run(caller, callerMethodDef, [
            new(0, OpCode.Move, f, new FloatLiteral(1.0f)),
            new(1, OpCode.CheckLess, result, f, Imm(0)),
            new(2, OpCode.Return),
        ], [f]);

        return callerMethodDef.CilMethodBody!.Instructions.ToList();
    }

    private static MethodAnalysisContext NewCaller(
        ApplicationAnalysisContext appContext, out MethodDefinition callerMethodDef)
    {
        var caller = new InjectedMethodAnalysisContext(
            appContext.SystemTypes.SystemObjectType,
            "Caller",
            appContext.SystemTypes.SystemVoidType,
            ReflectionMethodAttributes.Public | ReflectionMethodAttributes.Static,
            []);

        var module = new ModuleDefinition("Test.dll", new AssemblyReference("mscorlib", new Version(4, 0, 0, 0)));
        var typeDef = new TypeDefinition("Cpp2IL.Core.Tests", "FloatComparisonType",
            TypeAttributes.Class | TypeAttributes.Public);
        module.TopLevelTypes.Add(typeDef);

        // IlGenerator resolves a type through the AsmResolverType extra data hung on the context; an injected
        // type has none by default, and the float operands need System.Single and System.Boolean to resolve.
        var systemObject = appContext.SystemTypes.SystemObjectType;
        if (systemObject.GetExtraData<TypeDefinition>("AsmResolverType") is null)
            systemObject.PutExtraData("AsmResolverType", typeDef);

        foreach (var systemType in new[]
                 {
                     appContext.SystemTypes.SystemSingleType,
                     appContext.SystemTypes.SystemInt32Type,
                     appContext.SystemTypes.SystemBooleanType,
                     appContext.SystemTypes.SystemVoidType,
                 })
            if (systemType.GetExtraData<TypeDefinition>("AsmResolverType") is null)
                systemType.PutExtraData("AsmResolverType", typeDef);
        callerMethodDef = new MethodDefinition("Caller",
            MethodAttributes.Public | MethodAttributes.Static,
            MethodSignature.CreateStatic(module.CorLibTypeFactory.Void));
        typeDef.Methods.Add(callerMethodDef);

        return caller;
    }

    private static void Run(
        MethodAnalysisContext caller,
        MethodDefinition callerMethodDef,
        System.Collections.Generic.List<Instruction> instructions,
        System.Collections.Generic.List<LocalVariable> locals)
    {
        caller.ControlFlowGraph = new ISILControlFlowGraph(instructions);
        caller.Locals = locals;
        caller.ParameterLocals = [];
        caller.AnalysisWarnings = [];

        IlGenerator.GenerateIl(caller, callerMethodDef);
    }
}
