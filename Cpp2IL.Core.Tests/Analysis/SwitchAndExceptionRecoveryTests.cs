using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Analysis;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;

namespace Cpp2IL.Core.Tests.Analysis;

public class SwitchAndExceptionRecoveryTests
{
    [Test]
    public void SwitchTableRecovery_RecoversX64Relative4ByteJumpTable()
    {
        // Synthetic x86_64 MSVC 4-byte RVA switch table (3 cases: 0, 1, 2):
        //   0x1000: CheckLess CF, eax, 2
        //   0x1004: Subtract TEMP1, eax, 2
        //   0x1004: CheckEqual ZF, TEMP1, 0
        //   0x1008: ConditionalJump defaultInsn, !...  (ja default -> JumpIfGreater / CheckLess+CheckEqual)
        //   0x1010: Move rdx, 0x10000000 (image base / anchor)
        //   0x1018: Move ecx, [rdx + rax*4 + 0x2000]  (table at VA 0x10002000)
        //   0x1020: Add rcx, rcx, rdx
        //   0x1024: IndirectJump rcx
        //   0x1030: case0 (Return 10)
        //   0x1040: case1 (Return 20)
        //   0x1050: case2 (Return 30)
        //   0x1060: default (Return -1)
        const ulong anchor = 0x1000_0000UL;
        const ulong tableVa = 0x1000_2000UL;

        var raw = new byte[64];
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(0, 4), 0x1030);
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(4, 4), 0x1040);
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(8, 4), 0x1050);

        var idxReg = new Register(null, "rax");
        var anchorReg = new Register(null, "rdx");
        var jumpReg = new Register(null, "rcx");
        var cf = new Register(null, "CF");
        var zf = new Register(null, "ZF");
        var temp1 = new Register(null, "TEMP1");

        var case0 = new Instruction(10, OpCode.Return, Imm(10)) { MemoryAddress = anchor + 0x1030 };
        var case1 = new Instruction(11, OpCode.Return, Imm(20)) { MemoryAddress = anchor + 0x1040 };
        var case2 = new Instruction(12, OpCode.Return, Imm(30)) { MemoryAddress = anchor + 0x1050 };
        var defInsn = new Instruction(13, OpCode.Return, Imm(-1)) { MemoryAddress = anchor + 0x1060 };

        var instructions = new List<Instruction>
        {
            new(0, OpCode.CheckLess, cf, idxReg, Imm(3)) { MemoryAddress = anchor + 0x1000 },
            new(1, OpCode.Subtract, temp1, idxReg, Imm(3)) { MemoryAddress = anchor + 0x1000 },
            new(2, OpCode.CheckEqual, zf, temp1, Imm(0)) { MemoryAddress = anchor + 0x1000 },
            new(3, OpCode.ConditionalJump, defInsn, cf) { MemoryAddress = anchor + 0x1008 },
            new(4, OpCode.Move, anchorReg, Imm((long)anchor)) { MemoryAddress = anchor + 0x1010 },
            new(5, OpCode.Move, jumpReg, new MemoryOperand(anchorReg, idxReg, 0x2000, 4)) { MemoryAddress = anchor + 0x1018 },
            new(6, OpCode.Add, jumpReg, jumpReg, anchorReg) { MemoryAddress = anchor + 0x1020 },
            new(7, OpCode.IndirectJump, jumpReg) { MemoryAddress = anchor + 0x1024 },
            case0,
            case1,
            case2,
            defInsn,
        };

        var ok = SwitchTableRecovery.TryRecoverOnInstructions(
            instructions,
            va => va == tableVa ? (true, 0L) : (false, 0L),
            raw);

        Assert.That(ok, Is.True, "x86_64 4-byte RVA switch table should be recovered");
        var sw = instructions[7];
        Assert.That(sw.OpCode, Is.EqualTo(OpCode.Switch));
        Assert.That(sw.Operands.Count, Is.EqualTo(5)); // idx, default, case0, case1, case2
        Assert.That(ReferenceEquals(sw.Operands[1], defInsn), Is.True);
        Assert.That(ReferenceEquals(sw.Operands[2], case0), Is.True);
        Assert.That(ReferenceEquals(sw.Operands[3], case1), Is.True);
        Assert.That(ReferenceEquals(sw.Operands[4], case2), Is.True);
    }

    [Test]
    public void SwitchTableRecovery_RecoversArm64AdrpAddLdrbLsl2JumpTable()
    {
        // Synthetic ARM64 Clang 1-byte unsigned jump table with ADRP+ADD, ADR anchor, LDRB, ADD LSL #2, BR:
        //   CMP W22, 3; B.HI default (4 cases: 0..3)
        //   ADRP X9, 0x228F000; MOV W8, W22; ADD X9, X9, 0x358; ADR X10, anchor; LDRB W11, [X9, X8]; ADD X10, X10, X11, LSL #2; BR X10
        const ulong pageVa = 0x0228_F000UL;
        const ulong tableVa = pageVa + 0x358UL;
        const ulong anchor = 0x04A9_63F4UL;

        var raw = new byte[16];
        raw[0] = 0;  // anchor + 0
        raw[1] = 4;  // anchor + 16
        raw[2] = 8;  // anchor + 32
        raw[3] = 12; // anchor + 48

        var x22 = new Register(null, "X22");
        var x8 = new Register(null, "X8");
        var x9 = new Register(null, "X9");
        var x10 = new Register(null, "X10");
        var x11 = new Register(null, "X11");
        var temp = new Register(null, "TEMP");
        var temp1 = new Register(null, "TEMP1");
        var tempCond = new Register(null, "TEMPCOND");
        var flagC = new Register(null, "C");
        var flagZ = new Register(null, "Z");

        var case0 = new Instruction(20, OpCode.Return, Imm(0)) { MemoryAddress = anchor };
        var case1 = new Instruction(21, OpCode.Return, Imm(1)) { MemoryAddress = anchor + 16 };
        var case2 = new Instruction(22, OpCode.Return, Imm(2)) { MemoryAddress = anchor + 32 };
        var case3 = new Instruction(23, OpCode.Return, Imm(3)) { MemoryAddress = anchor + 48 };
        var defInsn = new Instruction(24, OpCode.Return, Imm(-1)) { MemoryAddress = anchor + 64 };

        var instructions = new List<Instruction>
        {
            new(0, OpCode.CheckLess, flagC, x22, Imm(3)) { MemoryAddress = anchor - 36 },
            new(1, OpCode.Not, flagC, flagC) { MemoryAddress = anchor - 36 },
            new(2, OpCode.Subtract, temp1, x22, Imm(3)) { MemoryAddress = anchor - 36 },
            new(3, OpCode.CheckEqual, flagZ, temp1, Imm(0)) { MemoryAddress = anchor - 36 },
            new(4, OpCode.Not, tempCond, flagZ) { MemoryAddress = anchor - 32 },
            new(5, OpCode.And, tempCond, flagC, tempCond) { MemoryAddress = anchor - 32 },
            new(6, OpCode.ConditionalJump, defInsn, tempCond) { MemoryAddress = anchor - 32 },
            new(7, OpCode.Move, x9, Imm((long)pageVa)) { MemoryAddress = anchor - 28 },
            new(8, OpCode.Move, x8, x22) { MemoryAddress = anchor - 24 },
            new(9, OpCode.Add, x9, x9, Imm(0x358)) { MemoryAddress = anchor - 20 },
            new(10, OpCode.Move, x10, Imm((long)anchor)) { MemoryAddress = anchor - 16 },
            new(11, OpCode.Move, x11, new MemoryOperand(x9, x8, 0, 0)) { MemoryAddress = anchor - 12 },
            new(12, OpCode.ShiftLeft, temp, x11, Imm(2)) { MemoryAddress = anchor - 8 },
            new(13, OpCode.Add, x10, x10, temp) { MemoryAddress = anchor - 8 },
            new(14, OpCode.IndirectJump, x10) { MemoryAddress = anchor - 4 },
            case0,
            case1,
            case2,
            case3,
            defInsn,
        };

        var ok = SwitchTableRecovery.TryRecoverOnInstructions(
            instructions,
            va => va == tableVa ? (true, 0L) : (false, 0L),
            raw);

        Assert.That(ok, Is.True, "ARM64 Clang ADRP+ADD+LDRB+LSL#2 switch table should be recovered");
        var sw = instructions[14];
        Assert.That(sw.OpCode, Is.EqualTo(OpCode.Switch));
        Assert.That(sw.Operands.Count, Is.EqualTo(6)); // X22, default, case0..case3
        Assert.That(((Register)sw.Operands[0]).Name, Is.EqualTo("X22"));
        Assert.That(ReferenceEquals(sw.Operands[1], defInsn), Is.True);
        Assert.That(ReferenceEquals(sw.Operands[2], case0), Is.True);
        Assert.That(ReferenceEquals(sw.Operands[3], case1), Is.True);
        Assert.That(ReferenceEquals(sw.Operands[4], case2), Is.True);
        Assert.That(ReferenceEquals(sw.Operands[5], case3), Is.True);
    }

    [Test]
    public void SwitchTableRecovery_FailsClosedWhenCaseTargetOutsideMethod()
    {
        const ulong anchor = 0x1000_0000UL;
        const ulong tableVa = 0x1000_2000UL;

        var raw = new byte[64];
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(0, 4), 0x1030);
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(4, 4), 0x9999); // outside method!
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(8, 4), 0x1050);

        var idxReg = new Register(null, "rax");
        var anchorReg = new Register(null, "rdx");
        var jumpReg = new Register(null, "rcx");
        var cf = new Register(null, "CF");

        var case0 = new Instruction(10, OpCode.Return, Imm(10)) { MemoryAddress = anchor + 0x1030 };
        var case2 = new Instruction(12, OpCode.Return, Imm(30)) { MemoryAddress = anchor + 0x1050 };
        var defInsn = new Instruction(13, OpCode.Return, Imm(-1)) { MemoryAddress = anchor + 0x1060 };

        var instructions = new List<Instruction>
        {
            new(0, OpCode.CheckLess, cf, idxReg, Imm(2)) { MemoryAddress = anchor + 0x1000 },
            new(1, OpCode.ConditionalJump, defInsn, cf) { MemoryAddress = anchor + 0x1008 },
            new(2, OpCode.Move, anchorReg, Imm((long)anchor)) { MemoryAddress = anchor + 0x1010 },
            new(3, OpCode.Move, jumpReg, new MemoryOperand(anchorReg, idxReg, 0x2000, 4)) { MemoryAddress = anchor + 0x1018 },
            new(4, OpCode.Add, jumpReg, jumpReg, anchorReg) { MemoryAddress = anchor + 0x1020 },
            new(5, OpCode.IndirectJump, jumpReg) { MemoryAddress = anchor + 0x1024 },
            case0,
            case2,
            defInsn,
        };

        var ok = SwitchTableRecovery.TryRecoverOnInstructions(
            instructions,
            va => va == tableVa ? (true, 0L) : (false, 0L),
            raw);

        Assert.That(ok, Is.False, "must Fail-Closed when any case target falls outside the method");
        Assert.That(instructions[5].OpCode, Is.EqualTo(OpCode.IndirectJump));
    }

    [Test]
    public void ExceptionTableParser_ResolvesRegionsAndPreservesHandlerBlockInCfg()
    {
        var r0 = new LocalVariable("r0", new Register(null, "rax"));
        var i0 = new Instruction(0, OpCode.Move, r0, Imm(1)) { MemoryAddress = 0x1000 };
        var i1 = new Instruction(1, OpCode.CallVoid, Str("MightThrow")) { MemoryAddress = 0x1004 };
        var i2 = new Instruction(2, OpCode.Return) { MemoryAddress = 0x1008 };
        // Catch continuation block (no normal predecessor edges!)
        var i3 = new Instruction(3, OpCode.CallVoid, Str("HandleError")) { MemoryAddress = 0x1010 };
        var i4 = new Instruction(4, OpCode.Return) { MemoryAddress = 0x1014 };

        var instructions = new List<Instruction> { i0, i1, i2, i3, i4 };
        var nativeRegions = new List<NativeExceptionRegion>
        {
            new(TryStartVa: 0x1004, TryEndVa: 0x1008, HandlerContinuationVa: 0x1010, CatchFuncletVa: 0, CatchObjectStackOffset: 0, IsFinallyHint: false),
        };

        var resolved = ExceptionTableParser.ResolveNativeRegions(instructions, nativeRegions);
        Assert.That(resolved, Is.Not.Null);
        Assert.That(resolved!.Count, Is.EqualTo(1));
        Assert.That(ReferenceEquals(resolved[0].TryStartInsn, i1), Is.True);
        Assert.That(ReferenceEquals(resolved[0].TryEndInsn, i2), Is.True);
        Assert.That(ReferenceEquals(resolved[0].HandlerStartInsn, i3), Is.True);

        // Verify ISILControlFlowGraph keeps the handler entry block reachable (doesn't drop it as unreachable).
        var cfg = new ISILControlFlowGraph(instructions, resolved);
        var handlerBlock = cfg.Blocks.FirstOrDefault(b => b.IsExceptionHandlerEntry);
        Assert.That(handlerBlock, Is.Not.Null, "CFG must preserve exception handler entry block");
        Assert.That(handlerBlock!.Instructions.Any(i => i.OpCode == OpCode.CallVoid && i.Operands[0] is StringLiteral { Value: "HandleError" }), Is.True);
    }
}
