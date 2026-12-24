using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Tests.Analysis;

public class AnalysisBugFixTests
{
    private static MethodAnalysisContext CreateMethod(ISILControlFlowGraph graph, params LocalVariable[] locals)
    {
        var method = (MethodAnalysisContext)RuntimeHelpers.GetUninitializedObject(typeof(MethodAnalysisContext));
        method.ControlFlowGraph = graph;
        method.Locals = locals.ToList();
        method.ParameterLocals = [];
        return method;
    }

    private static void ResolveJumps(IReadOnlyList<Instruction> instructions)
    {
        foreach (var instruction in instructions)
        {
            if (instruction.OpCode is OpCode.Jump or OpCode.ConditionalJump)
                instruction.SetOperand(0, instructions[(int)((Immediate)instruction.Operands[0]).Value]);
        }
    }

    [Test]
    public void SsaRemove_SplitsCriticalEdges()
    {
        // cond ? (x = 1) : fallthrough straight to join; join has phi(x_entry, x_then)
        // entry -> join is a critical edge (entry has 2 successors, join has 2 predecessors)
        var xEntry = new LocalVariable("x0", new Register(1, "x", 1));
        var xThen = new LocalVariable("x1", new Register(1, "x", 2));
        var xJoin = new LocalVariable("x2", new Register(1, "x", 3));
        var cond = new LocalVariable("cond", new Register(2, "c", 1));

        var instructions = new List<Instruction>
        {
            new(0, OpCode.Move, xEntry, Imm(10)),
            new(1, OpCode.ConditionalJump, Imm(4), cond), // jumps directly to join (critical edge)
            new(2, OpCode.Move, xThen, Imm(20)),
            new(3, OpCode.Jump, Imm(4)),
            new(4, OpCode.Return, xJoin),
        };
        ResolveJumps(instructions);

        var cfg = new ISILControlFlowGraph(instructions);
        var entry = cfg.Blocks.First(b => b.Instructions.Any(i => i.OpCode == OpCode.ConditionalJump));
        var join = cfg.Blocks.First(b => b.Instructions.Any(i => i.OpCode == OpCode.Return));

        var phiOperands = new List<IOperand> { xJoin };
        foreach (var pred in join.Predecessors)
            phiOperands.Add(pred == entry ? xEntry : xThen);
        join.Instructions.Insert(0, new Instruction(-1, OpCode.Phi, phiOperands));

        var method = CreateMethod(cfg, xEntry, xThen, xJoin, cond);
        SsaForm.Remove(method);

        // entry must NOT receive Move xJoin, xEntry (which would also execute on the non-critical then branch)
        Assert.That(entry.Instructions.Any(i => i.OpCode == OpCode.Move && ReferenceEquals(i.Destination, xJoin)), Is.False);
        // the critical edge was split into a dedicated trampoline block holding the copy
        var splitBlock = entry.Successors.First(s => s.Instructions.Any(i => i.OpCode == OpCode.Move && ReferenceEquals(i.Destination, xJoin)));
        Assert.That(splitBlock.Successors, Is.EqualTo(new[] { join }));
    }

    [Test]
    public void SsaRemove_SequentializesCyclicPhiCopiesWithoutClobbering()
    {
        // loop swapping a and b each iteration: a_phi = phi(a0, b_phi); b_phi = phi(b0, a_phi)
        var a0 = new LocalVariable("a0", new Register(1, "a", 1));
        var b0 = new LocalVariable("b0", new Register(2, "b", 1));
        var aPhi = new LocalVariable("aPhi", new Register(1, "a", 2));
        var bPhi = new LocalVariable("bPhi", new Register(2, "b", 2));
        var cond = new LocalVariable("cond", new Register(3, "c", 1));

        var instructions = new List<Instruction>
        {
            new(0, OpCode.Move, a0, Imm(1)),
            new(1, OpCode.Move, b0, Imm(2)),
            new(2, OpCode.ConditionalJump, Imm(4), cond), // header
            new(3, OpCode.Jump, Imm(2)),                  // latch back to header
            new(4, OpCode.Return, aPhi),
        };
        ResolveJumps(instructions);

        var cfg = new ISILControlFlowGraph(instructions);
        var header = cfg.Blocks.First(b => b.Instructions.Any(i => i.OpCode == OpCode.ConditionalJump));
        var latch = cfg.Blocks.First(b => b.Instructions.Count == 1 && b.Instructions[0].OpCode == OpCode.Jump);

        var aPhiOps = new List<IOperand> { aPhi };
        var bPhiOps = new List<IOperand> { bPhi };
        foreach (var pred in header.Predecessors)
        {
            aPhiOps.Add(pred == latch ? bPhi : a0);
            bPhiOps.Add(pred == latch ? aPhi : b0);
        }
        header.Instructions.Insert(0, new Instruction(-1, OpCode.Phi, bPhiOps));
        header.Instructions.Insert(0, new Instruction(-1, OpCode.Phi, aPhiOps));

        var method = CreateMethod(cfg, a0, b0, aPhi, bPhi, cond);
        SsaForm.Remove(method);

        // simulate the moves in latch: starting from aPhi=1, bPhi=2, after latch moves we must have aPhi=2, bPhi=1
        var state = new Dictionary<LocalVariable, int> { [aPhi] = 1, [bPhi] = 2 };
        foreach (var instr in latch.Instructions.Where(i => i.OpCode == OpCode.Move))
            state[(LocalVariable)instr.Operands[0]] = state[(LocalVariable)instr.Operands[1]];

        Assert.That(state[aPhi], Is.EqualTo(2));
        Assert.That(state[bPhi], Is.EqualTo(1));
    }

    [Test]
    public void CopyCoalescer_PreservesParameterNameAndNeverMergesDistinctParameters()
    {
        var paramA = new LocalVariable("paramA", new Register(1, "rcx", -1)) { ParameterIndex = 0 };
        var tempA = new LocalVariable("v5", new Register(1, "rcx", 2));
        var ret = new LocalVariable("ret", new Register(2, "rax", 1));

        var cfg = new ISILControlFlowGraph([
            new(0, OpCode.Move, tempA, paramA),
            new(1, OpCode.Move, ret, tempA),
            new(2, OpCode.Return, ret),
        ]);

        var method = CreateMethod(cfg, paramA, tempA, ret);
        method.ParameterLocals = [paramA];

        CopyCoalescer.Run(method);

        var retMove = cfg.Instructions.First(i => i.OpCode == OpCode.Move && ReferenceEquals(i.Destination, ret));
        Assert.That(retMove.Operands[1], Is.SameAs(paramA));
        Assert.That(((LocalVariable)retMove.Operands[1]).Name, Is.EqualTo("paramA"));
        Assert.That(((LocalVariable)retMove.Operands[1]).ParameterIndex, Is.EqualTo(0));
    }

    [Test]
    public void DeadCodeEliminator_KeepsDefinitionWhenCallUsesSameLocalAsDestAndArg()
    {
        var v0 = new LocalVariable("v0", new Register(1, "rax"));
        var cfg = new ISILControlFlowGraph([
            new(0, OpCode.Move, v0, Imm(42)),
            new(1, OpCode.Call, Str("Foo"), v0, v0),
            new(2, OpCode.Return),
        ]);

        DeadCodeEliminator.Run(cfg);

        Assert.That(cfg.Instructions.Any(i => i.OpCode == OpCode.Move && ReferenceEquals(i.Destination, v0)), Is.True);
    }

    [Test]
    public void ConstantFolder_LogicalNotAndBitwiseNotAreDistinct()
    {
        var b = new LocalVariable("b", new Register(1, "b"));
        var m = new LocalVariable("m", new Register(2, "m"));

        var logNot = new Instruction(0, OpCode.Not, b, Imm(1));
        var bitNot = new Instruction(1, OpCode.BitwiseNot, m, Imm(1));
        var cfg = new ISILControlFlowGraph([logNot, bitNot, new(2, OpCode.Return, b)]);

        Assert.That(ConstantFolder.Run(cfg), Is.True);
        Assert.That(logNot.Operands[1], Is.EqualTo(Imm(0)));
        Assert.That(bitNot.Operands[1], Is.EqualTo(Imm(~1L)));
    }

    [Test]
    public void SsaSimplifier_DoesNotDeleteInitOfAddressedLocal()
    {
        var slot = new LocalVariable("slot", new Register(1, "stack_10", 1));
        var cfg = new ISILControlFlowGraph([
            new(0, OpCode.Move, slot, Imm(0)),
            new(1, OpCode.CallVoid, Str("InitOut"), new AddressOf(slot)),
            new(2, OpCode.Return),
        ]);

        SsaSimplifier.Run(cfg, []);

        Assert.That(cfg.Instructions.Any(i => i.OpCode == OpCode.Move && ReferenceEquals(i.Destination, slot)), Is.True);
    }

    [Test]
    public void Simplifier_DoesNotForwardAcrossSourceReassignmentOrFieldMutation()
    {
        var appContext = TestGameLoader.LoadSimple2019Game();
        var refType = appContext.AllTypes.First(t => !t.IsValueType && t.Fields.Any(f => !f.IsStatic));
        var field = refType.Fields.First(f => !f.IsStatic);

        var obj = new LocalVariable("obj", new Register(1, "rcx")) { Type = refType };
        var oldVal = new LocalVariable("oldVal", new Register(2, "rax"));
        var copy = new LocalVariable("copy", new Register(3, "rdx"));
        var src = new LocalVariable("src", new Register(4, "r8"));

        // oldVal = obj.field; obj.field = 99; Call(oldVal)
        // copy = src; src = 123; Call(copy)
        var cfg = new ISILControlFlowGraph([
            new(0, OpCode.Move, oldVal, new FieldReference(field, obj, field.Offset)),
            new(1, OpCode.Move, new FieldReference(field, obj, field.Offset), Imm(99)),
            new(2, OpCode.CallVoid, Str("UseOld"), oldVal),
            new(3, OpCode.Move, copy, src),
            new(4, OpCode.Move, src, Imm(123)),
            new(5, OpCode.CallVoid, Str("UseCopy"), copy),
            new(6, OpCode.Return),
        ]);

        var method = CreateMethod(cfg, obj, oldVal, copy, src);
        Simplifier.Simplify(method);

        var live = cfg.Instructions;
        var useOld = live.Single(i => i.OpCode == OpCode.CallVoid && i.Operands[0] is StringLiteral { Value: "UseOld" });
        Assert.That(useOld.Operands[1], Is.SameAs(oldVal));

        var useCopy = live.Single(i => i.OpCode == OpCode.CallVoid && i.Operands[0] is StringLiteral { Value: "UseCopy" });
        Assert.That(useCopy.Operands[1], Is.SameAs(copy));
    }

    [Test]
    public void LocalVariables_UnusedEarlierParameterDoesNotShiftLaterParameterTypes()
    {
        var appContext = TestGameLoader.LoadSimple2019Game();
        var intType = appContext.SystemTypes.SystemInt32Type;
        var strType = appContext.SystemTypes.SystemStringType;

        var param1Reg = new Register(2, "rdx", -1);
        var method = new InjectedMethodAnalysisContext(
            appContext.SystemTypes.SystemObjectType,
            "UnusedFirstParam",
            appContext.SystemTypes.SystemVoidType,
            MethodAttributes.Public | MethodAttributes.Static,
            [intType, strType],
            ["unusedInt", "usedStr"])
        {
            ParameterOperands = [new Register(1, "rcx", -1), param1Reg],
            ControlFlowGraph = new ISILControlFlowGraph([
                new(0, OpCode.CallVoid, Str("Consume"), param1Reg),
                new(1, OpCode.Return),
            ]),
        };

        LocalVariables.CreateAll(method);
        LocalVariables.ResolveTypesAndFields(method);

        var usedLocal = method.ParameterLocals.Single();
        Assert.That(usedLocal.Name, Is.EqualTo("usedStr"));
        Assert.That(usedLocal.Type, Is.SameAs(strType));
    }

    [Test]
    public void StackAnalyzer_FrameAliasSurvivesEpiloguePop()
    {
        var rbp = new Register(null, "rbp");
        var rsp = new Register(null, "rsp");
        var rax = new Register(null, "rax");

        var cfg = new ISILControlFlowGraph([
            new(0, OpCode.ShiftStack, Imm(-8)),                          // push rbp
            new(1, OpCode.Move, rbp, rsp),                               // mov rbp, rsp
            new(2, OpCode.ShiftStack, Imm(-0x20)),                       // sub rsp, 0x20
            new(3, OpCode.Move, rax, new MemoryOperand(rbp, addend: -8)),// mov rax, [rbp - 8]
            new(4, OpCode.ShiftStack, Imm(0x20)),                        // add rsp, 0x20
            new(5, OpCode.Move, rbp, new StackOffset(0)),                // pop rbp
            new(6, OpCode.ShiftStack, Imm(8)),
            new(7, OpCode.Return, rax),
        ]);

        var method = CreateMethod(cfg);
        method.ParameterOperands = [];
        StackAnalyzer.Analyze(method);

        var load = cfg.Instructions.First(i => i.OpCode == OpCode.Move && i.Operands[0] is Register { Name: "rax" });
        Assert.That(load.Operands[1], Is.TypeOf<Register>());
        Assert.That(((Register)load.Operands[1]).Name, Is.EqualTo("stack_-10"));
    }

    [Test]
    public void ConstantBranchFolder_UpdatesEdgesAndPrunesDeadBranchAndPhis()
    {
        var xLive = new LocalVariable("xLive", new Register(1, "x", 1));
        var xDead = new LocalVariable("xDead", new Register(1, "x", 2));
        var xPhi = new LocalVariable("xPhi", new Register(1, "x", 3));

        var instructions = new List<Instruction>
        {
            new(0, OpCode.ConditionalJump, Imm(3), Imm(1)), // always taken
            new(1, OpCode.Move, xDead, Imm(99)),            // unreachable
            new(2, OpCode.Jump, Imm(5)),
            new(3, OpCode.Move, xLive, Imm(7)),             // taken
            new(4, OpCode.Jump, Imm(5)),
            new(5, OpCode.Return, xPhi),                    // join
        };
        ResolveJumps(instructions);

        var cfg = new ISILControlFlowGraph(instructions);
        var branch = cfg.Blocks.First(b => b.Instructions.Any(i => i.OpCode == OpCode.ConditionalJump));
        var deadBlock = cfg.Blocks.First(b => b.Instructions.Any(i => ReferenceEquals(i.Destination, xDead)));
        var liveBlock = cfg.Blocks.First(b => b.Instructions.Any(i => ReferenceEquals(i.Destination, xLive)));
        var join = cfg.Blocks.First(b => b.Instructions.Any(i => i.OpCode == OpCode.Return));

        var phiOps = new List<IOperand> { xPhi };
        foreach (var pred in join.Predecessors)
            phiOps.Add(pred == liveBlock ? xLive : xDead);
        var phi = new Instruction(-1, OpCode.Phi, phiOps);
        join.Instructions.Insert(0, phi);

        Assert.That(ConstantBranchFolder.Run(cfg), Is.True);
        Assert.That(branch.BlockType, Is.EqualTo(BlockType.OneWay));
        Assert.That(branch.Successors, Is.EqualTo(new[] { liveBlock }));
        Assert.That(cfg.Blocks, Does.Not.Contain(deadBlock));
        Assert.That(join.Predecessors, Is.EqualTo(new[] { liveBlock }));
        Assert.That(phi.Operands.Count, Is.EqualTo(2));
        Assert.That(phi.Operands[1], Is.SameAs(xLive));
    }

    [Test]
    public void InstructionMetadata_HandlesNewArrThrowShiftStackAndRemoveUnusedPreservesNestedLocals()
    {
        var arr = new LocalVariable("arr", new Register(1, "rax"));
        var len = new LocalVariable("len", new Register(2, "rdx"));
        var ex = new LocalVariable("ex", new Register(3, "rcx"));
        var idx = new LocalVariable("idx", new Register(4, "r8"));
        var unused = new LocalVariable("unused", new Register(5, "r9"));

        var newArr = new Instruction(0, OpCode.NewArr, arr, Str("int[]"), len);
        var throwInstr = new Instruction(1, OpCode.Throw, ex);
        var shift = new Instruction(2, OpCode.ShiftStack, Imm(-16));
        var store = new Instruction(3, OpCode.Move, new ArrayAccess(arr, idx), Imm(1));

        Assert.That(newArr.Destination, Is.SameAs(arr));
        Assert.That(newArr.Sources, Does.Contain(len));
        Assert.That(throwInstr.Sources, Does.Contain(ex));
        Assert.DoesNotThrow(() => _ = shift.Sources);

        var cfg = new ISILControlFlowGraph([newArr, store, throwInstr]);
        var method = CreateMethod(cfg, arr, len, ex, idx, unused);
        LocalVariables.RemoveUnused(method);

        Assert.That(method.Locals, Does.Contain(arr));
        Assert.That(method.Locals, Does.Contain(len));
        Assert.That(method.Locals, Does.Contain(ex));
        Assert.That(method.Locals, Does.Contain(idx));
        Assert.That(method.Locals, Does.Not.Contain(unused));
    }

    [Test]
    public void FlagConditionRecovery_RejectsFakeOverflowAndHandlesDoubleNegation()
    {
        var a = new LocalVariable("a", new Register(1, "a"));
        var b = new LocalVariable("b", new Register(2, "b"));
        var t = new LocalVariable("t", new Register(3, "t"));
        var sf = new LocalVariable("sf", new Register(4, "sf"));
        var otherBool = new LocalVariable("other", new Register(5, "other"));
        var fakeEq = new LocalVariable("fakeEq", new Register(6, "fakeEq"));

        var instrs1 = new List<Instruction>
        {
            new(0, OpCode.Subtract, t, a, b),
            new(1, OpCode.CheckLess, sf, t, Imm(0)),
            new(2, OpCode.CheckEqual, fakeEq, sf, otherBool), // otherBool is NOT an overflow flag
            new(3, OpCode.ConditionalJump, Imm(5), fakeEq),
            new(4, OpCode.Return),
            new(5, OpCode.Return),
        };
        ResolveJumps(instrs1);
        var cfg1 = new ISILControlFlowGraph(instrs1);
        FlagConditionRecovery.Run(cfg1);
        Assert.That(instrs1[2].OpCode, Is.EqualTo(OpCode.CheckEqual));

        // ARM64 EmitConditionalAssign double negation: Not(Not(ZF)) -> CheckEqual(a, b)
        var zf = new LocalVariable("zf", new Register(7, "zf"));
        var ne = new LocalVariable("ne", new Register(8, "ne"));
        var inv = new LocalVariable("inv", new Register(9, "inv"));
        var instrs2 = new List<Instruction>
        {
            new(0, OpCode.Subtract, t, a, b),
            new(1, OpCode.CheckEqual, zf, t, Imm(0)),
            new(2, OpCode.Not, ne, zf),
            new(3, OpCode.Not, inv, ne),
            new(4, OpCode.ConditionalJump, Imm(6), inv),
            new(5, OpCode.Return),
            new(6, OpCode.Return),
        };
        ResolveJumps(instrs2);
        var cfg2 = new ISILControlFlowGraph(instrs2);
        FlagConditionRecovery.Run(cfg2);
        Assert.That(instrs2[3].OpCode, Is.EqualTo(OpCode.CheckEqual));
        Assert.That(instrs2[3].Operands[1], Is.SameAs(a));
        Assert.That(instrs2[3].Operands[2], Is.SameAs(b));
    }

    [Test]
    public void InjectedCheckRemover_HandlesFallthroughNullCheckThrow()
    {
        var appContext = TestGameLoader.LoadSimple2019Game();
        var nreType = appContext.ResolveContextForType(appContext.LibCpp2IlContext.ReflectionCache.GetType("NullReferenceException", "System")!)!;
        var obj = new LocalVariable("obj", new Register(1, "rcx"));
        var cond = new LocalVariable("cond", new Register(2, "zf"));

        // if (obj != null) goto ok; throw NRE; ok: return;
        var instrs = new List<Instruction>
        {
            new(0, OpCode.CheckNotEqual, cond, Imm(0), obj),
            new(1, OpCode.ConditionalJump, Imm(3), cond),
            new(2, OpCode.Throw, nreType),
            new(3, OpCode.Return),
        };
        ResolveJumps(instrs);
        var cfg = new ISILControlFlowGraph(instrs);

        InjectedCheckRemover.Run(cfg);

        Assert.That(cfg.Instructions.Any(i => i.OpCode == OpCode.Throw), Is.False);
        Assert.That(cfg.Instructions.Any(i => i.OpCode == OpCode.ConditionalJump), Is.False);
    }

    [Test]
    public void BooleanFlagSimplifier_HandlesSwappedZeroOperand()
    {
        var appContext = TestGameLoader.LoadSimple2019Game();
        var boolType = appContext.SystemTypes.SystemBooleanType;
        var flag = new LocalVariable("flag", new Register(1, "rax"), boolType);
        var res = new LocalVariable("res", new Register(2, "rcx"), boolType);

        var cmp = new Instruction(0, OpCode.CheckEqual, res, Imm(0), flag);
        var cfg = new ISILControlFlowGraph([cmp, new(1, OpCode.Return, res)]);
        var method = new InjectedMethodAnalysisContext(
            appContext.SystemTypes.SystemObjectType, "TestBool", boolType, MethodAttributes.Public | MethodAttributes.Static, [])
        {
            ControlFlowGraph = cfg,
            Locals = [flag, res],
            ParameterLocals = [],
        };

        BooleanFlagSimplifier.Run(method);

        Assert.That(cmp.OpCode, Is.EqualTo(OpCode.Not));
        Assert.That(cmp.Operands[1], Is.SameAs(flag));
    }

    [Test]
    public void SsaSimplifier_FoldsTrivialPhis()
    {
        var x = new LocalVariable("x", new Register(1, "x", 1));
        var p1 = new LocalVariable("p1", new Register(1, "x", 2));
        var p2 = new LocalVariable("p2", new Register(1, "x", 3));

        var cfg = new ISILControlFlowGraph([
            new(0, OpCode.Move, x, Imm(123)),
            new(1, OpCode.Phi, p1, x),          // 1-input trivial phi
            new(2, OpCode.Phi, p2, p2, p1),     // self-referencing trivial phi
            new(3, OpCode.Return, p2),
        ]);

        SsaSimplifier.Run(cfg, []);

        var ret = cfg.Instructions.Single(i => i.OpCode == OpCode.Return);
        Assert.That(ret.Operands[0], Is.EqualTo(Imm(123)));
    }

    [Test]
    public void LocalVariables_DoesNotPolluteUntypedPhiArmsWithByRefOrLockReturnToObject()
    {
        var appContext = TestGameLoader.LoadSimple2019Game();
        var refType = appContext.AllTypes.First(t => !t.IsValueType && t.Fields.Any(f => !f.IsStatic && f.Offset > 0));
        var field = refType.Fields.First(f => !f.IsStatic && f.Offset > 0);

        // Method returns System.Object, creates new refType, accesses its field, then returns it
        var obj = new LocalVariable("obj", new Register(1, "rax", 1));
        var loaded = new LocalVariable("loaded", new Register(2, "rcx", 1));
        var byRefArm = new LocalVariable("byRefArm", new Register(3, "rdx", 1)) { Type = refType.MakeByReferenceType() };
        var untypedArm = new LocalVariable("untypedArm", new Register(3, "rdx", 2));
        var phiDest = new LocalVariable("phiDest", new Register(3, "rdx", 3));

        var loadField = new Instruction(1, OpCode.Move, loaded, new MemoryOperand(obj, addend: field.Offset));
        var cfg = new ISILControlFlowGraph([
            new(0, OpCode.Newobj, obj, refType),
            loadField,
            new(2, OpCode.Phi, phiDest, byRefArm, untypedArm),
            new(3, OpCode.Return, obj),
        ]);

        var method = new InjectedMethodAnalysisContext(
            appContext.SystemTypes.SystemObjectType, "ReturnsObj", appContext.SystemTypes.SystemObjectType, MethodAttributes.Public | MethodAttributes.Static, [])
        {
            ControlFlowGraph = cfg,
            Locals = [obj, loaded, byRefArm, untypedArm, phiDest],
            ParameterLocals = [],
        };

        LocalVariables.ResolveTypesAndFields(method);

        Assert.That(obj.Type, Is.SameAs(refType), "concrete subtype must not be overwritten by System.Object return type");
        Assert.That(loadField.Operands[1], Is.TypeOf<FieldReference>(), "derived field must still resolve");
        Assert.That(phiDest.Type, Is.Null, "ByRef must not propagate across untyped phi arm");
        Assert.That(untypedArm.Type, Is.Null, "untyped phi arm must not be polluted with ByRef");
    }

    [Test]
    public void DeadCodeEliminator_RunPostSsaRemovesOverwrittenDeadDefAndKeepsLiveSelfUse()
    {
        var v0 = new LocalVariable("v0", new Register(1, "rax"));
        var cfg = new ISILControlFlowGraph([
            new(0, OpCode.Move, v0, Imm(1)),       // dead: overwritten before any read
            new(1, OpCode.Move, v0, Imm(2)),       // live: read by Call(v0, v0)
            new(2, OpCode.Call, Str("Foo"), v0, v0),
            new(3, OpCode.Move, v0, Imm(3)),       // dead: never read after
            new(4, OpCode.Return),
        ]);

        DeadCodeEliminator.RunPostSsa(cfg);

        var liveMoves = cfg.Instructions.Where(i => i.OpCode == OpCode.Move).ToList();
        Assert.That(liveMoves.Count, Is.EqualTo(1));
        Assert.That(liveMoves[0].Operands[1], Is.EqualTo(Imm(2)));
    }
}
