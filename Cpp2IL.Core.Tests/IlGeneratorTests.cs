using System;
using System.Collections.Generic;
using System.Linq;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils.AsmResolver;
using ReflectionFieldAttributes = System.Reflection.FieldAttributes;
using ReflectionMethodAttributes = System.Reflection.MethodAttributes;

namespace Cpp2IL.Core.Tests;

public class IlGeneratorTests
{
    [SetUp]
    public void Setup()
    {
        Cpp2IlApi.ResetInternalState();
        TestGameLoader.LoadSimple2019Game();
    }

    [Test]
    public void StaticCall_DoesNotLoadMethodInfoOperand()
    {
        var appContext = Cpp2IlApi.CurrentAppContext!;
        var systemObject = appContext.SystemTypes.SystemObjectType;
        var systemVoid = appContext.SystemTypes.SystemVoidType;
        var systemInt = appContext.SystemTypes.SystemInt32Type;

        var callerContext = new InjectedMethodAnalysisContext(
            systemObject,
            "Caller",
            systemVoid,
            ReflectionMethodAttributes.Public | ReflectionMethodAttributes.Static,
            []);

        var targetContext = new InjectedMethodAnalysisContext(
            systemObject,
            "TargetStatic",
            systemVoid,
            ReflectionMethodAttributes.Public | ReflectionMethodAttributes.Static,
            [systemInt, systemInt]);

        var x = new LocalVariable("x", new Register(null, "x"));
        var y = new LocalVariable("y", new Register(null, "y"));

        var instructions = new List<Instruction>
        {
            
            new(0, OpCode.Move, x, Imm(5)),
            new(1, OpCode.Move, y, Imm(10)),
            // Operand layout: target, arg0, arg1, trailing-non-parameter.
            new(2, OpCode.CallVoid, targetContext, x, y, Imm(999)),
            new(3, OpCode.Return),
        };

        callerContext.ControlFlowGraph = new ISILControlFlowGraph(instructions);
        callerContext.Locals = [x, y];
        callerContext.ParameterLocals = [];
        callerContext.AnalysisWarnings = [];

        var module = new ModuleDefinition("Test.dll", new AssemblyReference("mscorlib", new Version(4, 0, 0, 0)));
        var typeDef = new TypeDefinition("Cpp2IL.Core.Tests", "IlGeneratorTestType", TypeAttributes.Class | TypeAttributes.Public);
        module.TopLevelTypes.Add(typeDef);

        var callerMethodDef = new MethodDefinition("Caller", MethodAttributes.Public | MethodAttributes.Static,
            MethodSignature.CreateStatic(module.CorLibTypeFactory.Void));
        typeDef.Methods.Add(callerMethodDef);

        var targetMethodDef = new MethodDefinition("TargetStatic", MethodAttributes.Public | MethodAttributes.Static,
            MethodSignature.CreateStatic(module.CorLibTypeFactory.Void,
                [module.CorLibTypeFactory.Int32, module.CorLibTypeFactory.Int32]));
        typeDef.Methods.Add(targetMethodDef);
        targetContext.PutExtraData("AsmResolverMethod", targetMethodDef);

        IlGenerator.GenerateIl(callerContext, callerMethodDef);

        var il = callerMethodDef.CilMethodBody!.Instructions;

        Assert.That(il.Any(i => i.OpCode == CilOpCodes.Call), Is.True, "expected generated method to contain a call");
        Assert.That(il.Any(i => i.Operand is int intOperand && intOperand == 999), Is.False,
            "trailing non-parameter operand must not be emitted as a call argument");
        Assert.That(il.Count(i => i.OpCode == CilOpCodes.Ldloc), Is.EqualTo(2),
            "expected exactly two Ldloc instructions for the two parameters of the target method");
    }

    [Test]
    public void FloatComparison_WidensOnlyIntegerSide()
    {
        var appContext = Cpp2IlApi.CurrentAppContext!;
        var (caller, callerDef, module) = CreateCallerMethod(appContext, "CompareFloatToInt");

        var floatLocal = new LocalVariable("f", new Register(null, "f"), appContext.SystemTypes.SystemSingleType);
        var uintLocal = new LocalVariable("u", new Register(null, "u"), appContext.SystemTypes.SystemUInt32Type);
        var floatLocal2 = new LocalVariable("f2", new Register(null, "f2"), appContext.SystemTypes.SystemSingleType);
        var untypedLocal = new LocalVariable("o", new Register(null, "o"));
        var res = new LocalVariable("r", new Register(null, "r"), appContext.SystemTypes.SystemBooleanType);

        var intField = new InjectedFieldAnalysisContext("count", appContext.SystemTypes.SystemInt32Type,
            ReflectionFieldAttributes.Public, appContext.SystemTypes.SystemObjectType);
        intField.PutExtraData("AsmResolverField", new FieldDefinition("count", FieldAttributes.Public, module.CorLibTypeFactory.Int32));

        var instructions = new List<Instruction>
        {
            new(0, OpCode.CheckLess, res, floatLocal, Imm(0)),
            new(1, OpCode.CheckGreater, res, new FloatLiteral(1.5f), new FieldReference(intField, untypedLocal, 0)),
            new(2, OpCode.CheckEqual, res, floatLocal, uintLocal),
            new(3, OpCode.CheckLess, res, floatLocal, floatLocal2),
            new(4, OpCode.CheckEqual, res, floatLocal, untypedLocal),
            new(5, OpCode.Return),
        };

        caller.ControlFlowGraph = new ISILControlFlowGraph(instructions);
        caller.Locals = [floatLocal, uintLocal, floatLocal2, untypedLocal, res];
        caller.ParameterLocals = [];
        caller.AnalysisWarnings = [];

        IlGenerator.GenerateIl(caller, callerDef);
        var il = callerDef.CilMethodBody!.Instructions.ToList();

        Assert.That(il.Count(i => i.OpCode == CilOpCodes.Conv_R4), Is.EqualTo(2), "only the int literal and int field should emit conv.r4");
        Assert.That(il.Count(i => i.OpCode == CilOpCodes.Conv_R_Un), Is.EqualTo(1), "unsigned int comparison should emit conv.r.un");

        var firstClt = il.FindIndex(i => i.OpCode == CilOpCodes.Clt);
        Assert.That(firstClt, Is.GreaterThanOrEqualTo(3));
        Assert.That(il[firstClt - 1].OpCode, Is.EqualTo(CilOpCodes.Conv_R4));
        Assert.That(il[firstClt - 3].OpCode, Is.Not.EqualTo(CilOpCodes.Conv_R4), "float side must not get a redundant conv.r4");
    }

    [Test]
    public void NumericOpWithStringLiteral_EmitsDiagnosticInsteadOfLdstr()
    {
        var appContext = Cpp2IlApi.CurrentAppContext!;
        var (caller, callerDef, _) = CreateCallerMethod(appContext, "OrWithString");

        var res = new LocalVariable("r", new Register(null, "r"), appContext.SystemTypes.SystemInt32Type);
        var eq = new LocalVariable("eq", new Register(null, "eq"), appContext.SystemTypes.SystemBooleanType);
        var obj = new LocalVariable("o", new Register(null, "o"), appContext.SystemTypes.SystemObjectType);

        var instructions = new List<Instruction>
        {
            new(0, OpCode.Or, res, Str("bogus"), Imm(0x16090000)),
            new(1, OpCode.CheckEqual, eq, obj, Str("ok")),
            new(2, OpCode.Return),
        };

        caller.ControlFlowGraph = new ISILControlFlowGraph(instructions);
        caller.Locals = [res, eq, obj];
        caller.ParameterLocals = [];
        caller.AnalysisWarnings = [];

        IlGenerator.GenerateIl(caller, callerDef);
        var il = callerDef.CilMethodBody!.Instructions.ToList();

        var orIdx = il.FindIndex(i => i.OpCode == CilOpCodes.Or);
        Assert.That(orIdx, Is.GreaterThan(1));
        Assert.That(il.Any(i => i.OpCode == CilOpCodes.Ldstr && Equals(i.Operand, "bogus")), Is.False);
        Assert.That(il.Any(i => i.OpCode == CilOpCodes.Ldstr && i.Operand is string s && s.Contains("Invalid numeric operand")), Is.True);
        Assert.That(il.Any(i => i.OpCode == CilOpCodes.Ldstr && Equals(i.Operand, "ok")), Is.True, "string equality comparison must still emit ldstr");
    }

    private static (InjectedMethodAnalysisContext Caller, MethodDefinition MethodDef, ModuleDefinition Module) CreateCallerMethod(
        ApplicationAnalysisContext appContext, string name)
    {
        var module = new ModuleDefinition("Test.dll", new AssemblyReference("mscorlib", new Version(4, 0, 0, 0)));
        var typeDef = new TypeDefinition("Cpp2IL.Core.Tests", $"{name}Type", TypeAttributes.Class | TypeAttributes.Public);
        module.TopLevelTypes.Add(typeDef);

        void AttachCoreType(TypeAnalysisContext ctx, string typeName, bool isValueType)
        {
            var baseRef = isValueType ? module.CorLibTypeFactory.CorLibScope.CreateTypeReference("System", "ValueType") : null;
            var td = new TypeDefinition("System", typeName, TypeAttributes.Public, baseRef);
            module.TopLevelTypes.Add(td);
            ctx.PutExtraData("AsmResolverType", td);
        }

        AttachCoreType(appContext.SystemTypes.SystemObjectType, "Object", false);
        AttachCoreType(appContext.SystemTypes.SystemBooleanType, "Boolean", true);
        AttachCoreType(appContext.SystemTypes.SystemSingleType, "Single", true);
        AttachCoreType(appContext.SystemTypes.SystemInt32Type, "Int32", true);
        AttachCoreType(appContext.SystemTypes.SystemUInt32Type, "UInt32", true);

        var caller = new InjectedMethodAnalysisContext(
            appContext.SystemTypes.SystemObjectType,
            name,
            appContext.SystemTypes.SystemVoidType,
            ReflectionMethodAttributes.Public | ReflectionMethodAttributes.Static,
            []);

        var methodDef = new MethodDefinition(name, MethodAttributes.Public | MethodAttributes.Static,
            MethodSignature.CreateStatic(module.CorLibTypeFactory.Void));
        typeDef.Methods.Add(methodDef);
        return (caller, methodDef, module);
    }
}