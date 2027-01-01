using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// Recovers x86_64 (MSVC / Clang / GCC) and ARM64 (Clang / GCC) switch jump tables from
/// <see cref="OpCode.IndirectJump"/> before CFG construction, replacing them with
/// <see cref="OpCode.Switch"/> so the CFG includes all case blocks and ILSpy can reconstruct
/// switch statements and coroutine state machines.
/// Strictly fail-closed: every resolved case address must land on a valid instruction inside
/// the current method, otherwise the IndirectJump is left untouched.
/// </summary>
public static class SwitchTableRecovery
{
    private const int MinCases = 2;
    private const int MaxCases = 1024;
    private const int SearchWindow = 40;

    public static void Run(MethodAnalysisContext context)
    {
        var instructions = context.ConvertedIsil;
        if (instructions is null || instructions.Count == 0)
            return;

        var hasIndirectJump = false;
        for (var i = 0; i < instructions.Count; i++)
        {
            if (instructions[i].OpCode == OpCode.IndirectJump)
            {
                hasIndirectJump = true;
                break;
            }
        }

        if (!hasIndirectJump)
            return;

        var binary = context.AppContext.Binary;
        var rawBytes = binary.GetRawBinaryContent();

        TryRecoverOnInstructions(
            instructions,
            va => binary.TryMapVirtualAddressToRaw(va, out var raw) ? (true, raw) : (false, 0L),
            rawBytes);
    }

    public static bool TryRecoverOnInstructions(
        List<Instruction> instructions,
        Func<ulong, (bool Ok, long RawOffset)> mapVaToRaw,
        ReadOnlySpan<byte> rawBytes)
    {
        var addrToInsn = new Dictionary<ulong, Instruction>(instructions.Count);
        for (var i = 0; i < instructions.Count; i++)
        {
            var addr = instructions[i].MemoryAddress;
            if (addr != 0 && !addrToInsn.ContainsKey(addr))
                addrToInsn[addr] = instructions[i];
        }

        if (addrToInsn.Count == 0)
            return false;

        var anyRecovered = false;
        for (var i = 0; i < instructions.Count; i++)
        {
            if (instructions[i].OpCode != OpCode.IndirectJump)
                continue;

            TryRecoverSwitchAt(instructions, i, addrToInsn, mapVaToRaw, rawBytes);
            if (instructions[i].OpCode == OpCode.Switch)
                anyRecovered = true;
        }

        return anyRecovered;
    }

    private static void TryRecoverSwitchAt(
        List<Instruction> instructions,
        int jumpIdx,
        Dictionary<ulong, Instruction> addrToInsn,
        Func<ulong, (bool Ok, long RawOffset)> mapVaToRaw,
        ReadOnlySpan<byte> rawBytes)
    {
        var jumpInsn = instructions[jumpIdx];
        if (jumpInsn.Operands.Count == 0 || jumpInsn.Operands[0] is not Register jumpReg)
            return;

        var windowStart = Math.Max(0, jumpIdx - SearchWindow);
        var deadIndices = new List<int>();

        // 1. Find how jumpReg is computed.
        // Pattern A (relative table): Add(jumpReg, offReg, anchorReg)  (either operand order)
        // Pattern B (direct pointer table): Move(jumpReg, MemoryOperand(baseReg, idxReg, 8, disp))
        int addIdx = -1;
        Register? offReg = null;
        Register? anchorReg = null;
        ulong anchorAddr = 0;
        int shiftLeftBy = 0;
        int tableLoadIdx = -1;
        MemoryOperand? tableMem = null;

        for (var k = jumpIdx - 1; k >= windowStart; k--)
        {
            var insn = instructions[k];
            if (insn.OpCode is OpCode.Jump or OpCode.Return or OpCode.IndirectJump or OpCode.Switch or OpCode.Call or OpCode.CallVoid)
                break;

            if (insn.OpCode == OpCode.Add
                && insn.Operands.Count >= 3
                && RegEquals(insn.Operands[0], jumpReg)
                && insn.Operands[1] is Register r1
                && insn.Operands[2] is Register r2)
            {
                addIdx = k;
                deadIndices.Add(k);
                // Determine which of r1/r2 is the constant anchor (e.g. imageBase or tableBase) and which is the table-loaded offset
                if (TryFindImmediateLoad(instructions, k - 1, windowStart, r2, out var imm2, out var immIdx2))
                {
                    anchorReg = r2;
                    anchorAddr = imm2;
                    offReg = r1;
                    deadIndices.Add(immIdx2);
                }
                else if (TryFindImmediateLoad(instructions, k - 1, windowStart, r1, out var imm1, out var immIdx1))
                {
                    anchorReg = r1;
                    anchorAddr = imm1;
                    offReg = r2;
                    deadIndices.Add(immIdx1);
                }
                break;
            }

            if (insn.OpCode == OpCode.Move
                && insn.Operands.Count >= 2
                && RegEquals(insn.Operands[0], jumpReg)
                && insn.Operands[1] is MemoryOperand directMem
                && directMem.Scale == 8)
            {
                tableLoadIdx = k;
                tableMem = directMem;
                deadIndices.Add(k);
                break;
            }
        }

        // If relative table (Pattern A), find optional ShiftLeft (ARM64) and MemoryOperand load for offReg
        if (addIdx != -1)
        {
            if (offReg == null || anchorReg == null || anchorAddr == 0)
                return;

            var curReg = offReg.Value;
            for (var k = addIdx - 1; k >= windowStart; k--)
            {
                var insn = instructions[k];
                if (insn.OpCode is OpCode.Jump or OpCode.Return or OpCode.IndirectJump or OpCode.Switch or OpCode.Call or OpCode.CallVoid)
                    break;

                if (insn.OpCode == OpCode.ShiftLeft
                    && insn.Operands.Count >= 3
                    && RegEquals(insn.Operands[0], curReg)
                    && insn.Operands[1] is Register shiftedSrc
                    && insn.Operands[2] is Immediate shiftImm
                    && shiftImm.Value is >= 1 and <= 3)
                {
                    shiftLeftBy = (int)shiftImm.Value;
                    curReg = shiftedSrc;
                    deadIndices.Add(k);
                    continue;
                }

                if (insn.OpCode == OpCode.Move
                    && insn.Operands.Count >= 2
                    && RegEquals(insn.Operands[0], curReg))
                {
                    if (insn.Operands[1] is MemoryOperand mem)
                    {
                        tableLoadIdx = k;
                        tableMem = mem;
                        deadIndices.Add(k);
                        break;
                    }
                    if (insn.Operands[1] is Register copySrc)
                    {
                        curReg = copySrc;
                        deadIndices.Add(k);
                        continue;
                    }
                    break;
                }
            }
        }

        if (tableLoadIdx == -1 || tableMem is not { } tMem)
            return;

        // 2. Resolve table base address and index register from tMem
        if (tMem.Index is not Register idxReg)
            return;

        ulong tableBaseAddr;
        if (tMem.Base is Register memBaseReg)
        {
            if (anchorReg is { } aReg && RegEquals(memBaseReg, aReg))
            {
                tableBaseAddr = (ulong)((long)anchorAddr + tMem.Addend);
            }
            else if (TryFindImmediateLoad(instructions, tableLoadIdx - 1, windowStart, memBaseReg, out var memBaseImm, out var memBaseIdx))
            {
                tableBaseAddr = (ulong)((long)memBaseImm + tMem.Addend);
                deadIndices.Add(memBaseIdx);
            }
            else
            {
                return;
            }
        }
        else if (tMem.Base == null && tMem.Addend != 0)
        {
            tableBaseAddr = (ulong)tMem.Addend;
        }
        else
        {
            return;
        }

        int entrySize = tMem.Scale > 0 ? tMem.Scale : (shiftLeftBy > 0 ? 1 : 4);
        if (entrySize is not (1 or 2 or 4 or 8))
            return;

        // 3. Optional 2-level MSVC byte-index table:
        //    movzx rIdx, byte ptr [rBase + rOrigIdx + byteTableRva]
        //    mov   rOff, dword ptr [rBase + rIdx*4 + jumpTableRva]
        ulong byteIndexTableAddr = 0;
        var switchIdxReg = idxReg;
        for (var k = tableLoadIdx - 1; k >= windowStart; k--)
        {
            var insn = instructions[k];
            if (insn.OpCode is OpCode.ConditionalJump or OpCode.Jump or OpCode.Return or OpCode.Call or OpCode.CallVoid)
                break;

            if (insn.OpCode == OpCode.Move
                && insn.Operands.Count >= 2
                && RegEquals(insn.Operands[0], switchIdxReg))
            {
                if (insn.Operands[1] is Register copyReg)
                {
                    switchIdxReg = copyReg;
                    continue;
                }
                if (insn.Operands[1] is MemoryOperand { Scale: 1, Index: Register origIdx } byteMem)
                {
                    ulong bBase = 0;
                    if (byteMem.Base is Register bBaseReg)
                    {
                        if (anchorReg is { } aReg2 && RegEquals(bBaseReg, aReg2))
                            bBase = (ulong)((long)anchorAddr + byteMem.Addend);
                        else if (TryFindImmediateLoad(instructions, k - 1, windowStart, bBaseReg, out var bImm, out var bImmIdx))
                        {
                            bBase = (ulong)((long)bImm + byteMem.Addend);
                            deadIndices.Add(bImmIdx);
                        }
                    }
                    else if (byteMem.Base == null && byteMem.Addend != 0)
                    {
                        bBase = (ulong)byteMem.Addend;
                    }

                    if (bBase != 0)
                    {
                        byteIndexTableAddr = bBase;
                        switchIdxReg = origIdx;
                        deadIndices.Add(k);
                    }
                }
                break;
            }
        }

        // 4. Find bounds check: cmp switchIdxReg, maxVal; ja/jae defaultTarget
        if (!TryFindBoundsCheck(instructions, tableLoadIdx - 1, windowStart, switchIdxReg, out var caseCount, out var defaultTarget))
            return;

        if (caseCount < MinCases || caseCount > MaxCases)
            return;

        // 5. Read every case target from the binary and strictly validate all targets land in this method
        var (tableOk, tableRaw) = mapVaToRaw(tableBaseAddr);
        if (!tableOk)
            return;

        long byteTableRaw = -1;
        if (byteIndexTableAddr != 0)
        {
            var (byteOk, mappedByteRaw) = mapVaToRaw(byteIndexTableAddr);
            if (!byteOk)
                return;
            byteTableRaw = mappedByteRaw;
            if (byteTableRaw < 0 || byteTableRaw + caseCount > rawBytes.Length)
                return;
        }

        var caseTargets = new List<Instruction>(caseCount);
        for (var c = 0; c < caseCount; c++)
        {
            int tableSlot = byteTableRaw >= 0 ? rawBytes[(int)(byteTableRaw + c)] : c;
            long entryRaw = tableRaw + (long)tableSlot * entrySize;
            if (entryRaw < 0 || entryRaw + entrySize > rawBytes.Length)
                return;

            ulong targetVa;
            if (addIdx == -1 && entrySize == 8)
            {
                targetVa = BinaryPrimitives.ReadUInt64LittleEndian(rawBytes.Slice((int)entryRaw, 8));
            }
            else
            {
                long relOffset = entrySize switch
                {
                    1 => shiftLeftBy > 0 ? rawBytes[(int)entryRaw] : unchecked((sbyte)rawBytes[(int)entryRaw]),
                    2 => shiftLeftBy > 0 ? BinaryPrimitives.ReadUInt16LittleEndian(rawBytes.Slice((int)entryRaw, 2)) : BinaryPrimitives.ReadInt16LittleEndian(rawBytes.Slice((int)entryRaw, 2)),
                    4 => BinaryPrimitives.ReadInt32LittleEndian(rawBytes.Slice((int)entryRaw, 4)),
                    _ => 0
                };
                if (shiftLeftBy > 0)
                    relOffset <<= shiftLeftBy;
                targetVa = (ulong)((long)anchorAddr + relOffset);
            }

            if (!addrToInsn.TryGetValue(targetVa, out var targetInsn))
                return; // Fail-closed: every single case must resolve to a real instruction inside this method

            caseTargets.Add(targetInsn);
        }

        // 6. Rewrite IndirectJump -> OpCode.Switch(switchIdxReg, defaultTarget, case0, case1, ...)
        var switchOperands = new List<IOperand>(caseCount + 2)
        {
            switchIdxReg,
            defaultTarget
        };
        for (var c = 0; c < caseCount; c++)
            switchOperands.Add(caseTargets[c]);

        jumpInsn.OpCode = OpCode.Switch;
        jumpInsn.SetOperands(switchOperands);

        // NOP out dead table-lookup instructions (only those safe to clear, never touching switchIdxReg)
        foreach (var deadIdx in deadIndices)
        {
            var deadInsn = instructions[deadIdx];
            if (deadInsn.Destination is Register destReg && RegEquals(destReg, switchIdxReg))
                continue;
            // Don't NOP anchorReg load if anchorReg might be reused later? Usually it's dead, and DCE cleans unused moves;
            // however, table memory load MUST be NOPed so it doesn't trigger unmanaged memory load!
            if (deadIdx == tableLoadIdx || deadIdx == addIdx || deadInsn.Operands.Count >= 2 && deadInsn.Operands[1] is MemoryOperand)
            {
                deadInsn.OpCode = OpCode.Nop;
                deadInsn.SetOperands();
            }
        }
    }

    private static bool TryFindImmediateLoad(
        List<Instruction> instructions,
        int startIdx,
        int minIdx,
        Register targetReg,
        out ulong value,
        out int foundIdx)
    {
        value = 0;
        foundIdx = -1;
        long accumulatedAddend = 0;
        for (var k = startIdx; k >= minIdx; k--)
        {
            var insn = instructions[k];
            if (insn.OpCode is OpCode.Jump or OpCode.Return or OpCode.IndirectJump or OpCode.Switch or OpCode.Call or OpCode.CallVoid)
                break;

            if (insn.OpCode == OpCode.Add
                && insn.Operands.Count >= 3
                && RegEquals(insn.Operands[0], targetReg)
                && insn.Operands[1] is Register addSrc
                && insn.Operands[2] is Immediate addImm)
            {
                accumulatedAddend += addImm.Value;
                targetReg = addSrc;
                continue;
            }

            if (insn.OpCode == OpCode.Move
                && insn.Operands.Count >= 2
                && RegEquals(insn.Operands[0], targetReg))
            {
                if (insn.Operands[1] is Immediate imm)
                {
                    value = (ulong)((long)imm.UnsignedValue + accumulatedAddend);
                    foundIdx = k;
                    return true;
                }
                if (insn.Operands[1] is Register srcReg)
                {
                    targetReg = srcReg;
                    continue;
                }
                return false;
            }

            if (insn.Destination is Register dst && RegEquals(dst, targetReg))
                return false;
        }
        return false;
    }

    private static bool TryFindBoundsCheck(
        List<Instruction> instructions,
        int startIdx,
        int minIdx,
        Register idxReg,
        out int caseCount,
        out Instruction defaultTarget)
    {
        caseCount = 0;
        defaultTarget = null!;

        // Step A: Find nearest preceding ConditionalJump(defaultTarget, _)
        int condJumpIdx = -1;
        for (var k = startIdx; k >= minIdx; k--)
        {
            var insn = instructions[k];
            if (insn.OpCode is OpCode.Jump or OpCode.Return or OpCode.IndirectJump or OpCode.Switch)
                return false;

            if (insn.OpCode == OpCode.ConditionalJump && insn.Operands.Count >= 2 && insn.Operands[0] is Instruction target)
            {
                condJumpIdx = k;
                defaultTarget = target;
                break;
            }
        }

        if (condJumpIdx == -1)
            return false;

        // Step B: Inspect flag computation between Compare and ConditionalJump.
        // X86 `ja`: CheckEqual(TEMP, SF, OF); Not(TEMP2, ZF); And(TEMP, TEMP, TEMP2); ConditionalJump -> strict greater (N + 1 cases)
        // X86 `jae`: CheckEqual(TEMP, SF, OF); ConditionalJump -> greater or equal (N cases)
        // ARM64 `b.hi`: Not(TEMP, ZF); And(TEMP, CF, TEMP); ConditionalJump -> strict greater (N + 1 cases)
        // ARM64 `b.hs`: ConditionalJump(target, CF) -> greater or equal (N cases)
        bool isStrictGreater = false;
        int cmpSearchMin = Math.Max(0, condJumpIdx - 16);

        for (var k = condJumpIdx - 1; k >= cmpSearchMin; k--)
        {
            var insn = instructions[k];
            if (insn.OpCode == OpCode.Not && insn.Operands.Count >= 2 && insn.Operands[1] is Register { Name: "ZF" or "Z" })
            {
                isStrictGreater = true;
            }
            else if (insn.OpCode == OpCode.CheckGreater && insn.Operands.Count >= 3
                     && insn.Operands[1] is Register gtReg && RegFamilyEquals(gtReg, idxReg)
                     && insn.Operands[2] is Immediate gtImm && gtImm.Value >= 1 && gtImm.Value < MaxCases)
            {
                caseCount = (int)gtImm.Value + 1;
                return true;
            }
            else if (insn.OpCode == OpCode.CheckGreaterOrEqual && insn.Operands.Count >= 3
                     && insn.Operands[1] is Register geReg && RegFamilyEquals(geReg, idxReg)
                     && insn.Operands[2] is Immediate geImm && geImm.Value >= 2 && geImm.Value <= MaxCases)
            {
                caseCount = (int)geImm.Value;
                return true;
            }
            else if (insn.OpCode is OpCode.CheckLess or OpCode.Subtract or OpCode.CheckEqual
                     && insn.Operands.Count >= 3
                     && insn.Operands[1] is Register cmpReg && RegFamilyEquals(cmpReg, idxReg)
                     && insn.Operands[2] is Immediate cmpImm
                     && cmpImm.Value >= 1 && cmpImm.Value < MaxCases)
            {
                // X86 AddCompareInstruction emits:
                //   CheckLess CF, reg, N
                //   Subtract  TEMP1, reg, N
                //   ...
                //   CheckEqual ZF, TEMP1, 0
                // ARM64 CMP emits CheckEqual ZF, reg, N / CheckLess CF, reg, N.
                caseCount = isStrictGreater ? (int)cmpImm.Value + 1 : (int)cmpImm.Value;
                return true;
            }
        }

        return false;
    }

    private static bool RegEquals(IOperand op, Register reg)
        => op is Register r && string.Equals(r.Name, reg.Name, StringComparison.OrdinalIgnoreCase);

    private static bool RegFamilyEquals(Register a, Register b)
    {
        if (string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase))
            return true;
        return NormalizeX86Reg(a.Name) == NormalizeX86Reg(b.Name);
    }

    private static string NormalizeX86Reg(string name) => name.ToLowerInvariant() switch
    {
        "rax" or "eax" or "ax" or "al" => "rax",
        "rbx" or "ebx" or "bx" or "bl" => "rbx",
        "rcx" or "ecx" or "cx" or "cl" => "rcx",
        "rdx" or "edx" or "dx" or "dl" => "rdx",
        "rsi" or "esi" or "si" or "sil" => "rsi",
        "rdi" or "edi" or "di" or "dil" => "rdi",
        "rbp" or "ebp" or "bp" or "bpl" => "rbp",
        "rsp" or "esp" or "sp" or "spl" => "rsp",
        "r8" or "r8d" or "r8w" or "r8b" => "r8",
        "r9" or "r9d" or "r9w" or "r9b" => "r9",
        "r10" or "r10d" or "r10w" or "r10b" => "r10",
        "r11" or "r11d" or "r11w" or "r11b" => "r11",
        "r12" or "r12d" or "r12w" or "r12b" => "r12",
        "r13" or "r13d" or "r13w" or "r13b" => "r13",
        "r14" or "r14d" or "r14w" or "r14b" => "r14",
        "r15" or "r15d" or "r15w" or "r15b" => "r15",
        _ => name.ToLowerInvariant()
    };
}
