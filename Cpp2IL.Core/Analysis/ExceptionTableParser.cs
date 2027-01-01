using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;
using LibCpp2IL;
using LibCpp2IL.Elf;
using LibCpp2IL.PE;

namespace Cpp2IL.Core.Analysis;

public sealed record NativeExceptionRegion(
    ulong TryStartVa,
    ulong TryEndVa,
    ulong HandlerContinuationVa,
    ulong CatchFuncletVa,
    int CatchObjectStackOffset,
    bool IsFinallyHint);

public sealed class ResolvedExceptionRegion
{
    public required NativeExceptionRegion Native { get; init; }
    public required Instruction TryStartInsn { get; set; }
    public required Instruction TryEndInsn { get; set; }
    public required Instruction HandlerStartInsn { get; set; }
    public Instruction? HandlerEndInsn { get; set; }
}

/// <summary>
/// Parses native exception tables from PE x64 (.pdata / UNWIND_INFO: MSVC FH4, FH3, SEH C_SCOPE_TABLE)
/// and ELF (.eh_frame CIE/FDE + .gcc_except_table LSDA) binaries, caching the result per binary.
/// </summary>
public static class ExceptionTableParser
{
    private static readonly ConditionalWeakTable<Il2CppBinary, Dictionary<ulong, List<NativeExceptionRegion>>> Cache = new();

    public static List<NativeExceptionRegion>? GetRegionsForMethod(MethodAnalysisContext context)
    {
        if (context.UnderlyingPointer == 0)
            return null;

        var table = Cache.GetValue(context.AppContext.Binary, ParseBinaryExceptionTable);
        return table.TryGetValue(context.UnderlyingPointer, out var regions) && regions.Count > 0
            ? regions
            : null;
    }

    /// <summary>
    /// Resolves native exception regions against the method's linear ISIL instructions before CFG construction.
    /// Only keeps regions whose try range and handler continuation address map cleanly inside this method.
    /// </summary>
    public static List<ResolvedExceptionRegion>? ResolveRegionsForMethod(MethodAnalysisContext context)
    {
        var nativeRegions = GetRegionsForMethod(context);
        var instructions = context.ConvertedIsil;
        if (nativeRegions == null || instructions == null || instructions.Count == 0)
            return null;

        return ResolveNativeRegions(instructions, nativeRegions);
    }

    public static List<ResolvedExceptionRegion>? ResolveNativeRegions(
        List<Instruction> instructions,
        List<NativeExceptionRegion> nativeRegions)
    {
        if (nativeRegions.Count == 0 || instructions.Count == 0)
            return null;

        var addrToFirstInsn = new Dictionary<ulong, Instruction>(instructions.Count);
        for (var i = 0; i < instructions.Count; i++)
        {
            var addr = instructions[i].MemoryAddress;
            if (addr != 0 && !addrToFirstInsn.ContainsKey(addr))
                addrToFirstInsn[addr] = instructions[i];
        }

        if (addrToFirstInsn.Count == 0)
            return null;

        var resolved = new List<ResolvedExceptionRegion>();
        foreach (var nr in nativeRegions)
        {
            if (nr.HandlerContinuationVa == 0 || !addrToFirstInsn.TryGetValue(nr.HandlerContinuationVa, out var handlerStart))
                continue;

            Instruction? tryStart = null;
            Instruction? tryEnd = null;
            for (var i = 0; i < instructions.Count; i++)
            {
                var addr = instructions[i].MemoryAddress;
                if (addr == 0)
                    continue;

                if (tryStart == null && addr >= nr.TryStartVa && addr < nr.TryEndVa)
                    tryStart = instructions[i];

                if (tryStart != null && addr >= nr.TryEndVa)
                {
                    tryEnd = instructions[i];
                    break;
                }
            }

            if (tryStart == null || tryEnd == null)
                continue;

            if (tryStart.Index >= tryEnd.Index)
                continue;

            resolved.Add(new ResolvedExceptionRegion
            {
                Native = nr,
                TryStartInsn = tryStart,
                TryEndInsn = tryEnd,
                HandlerStartInsn = handlerStart
            });
        }

        return resolved.Count > 0 ? resolved : null;
    }

    private static Dictionary<ulong, List<NativeExceptionRegion>> ParseBinaryExceptionTable(Il2CppBinary binary)
    {
        var result = new Dictionary<ulong, List<NativeExceptionRegion>>();
        try
        {
            if (binary is PE pe)
                ParsePeExceptionDirectory(pe, result);
            else if (binary is ElfFile elf)
                ParseElfEhFrame(elf, result);
        }
        catch
        {
            // Never crash decompilation on malformed or stripped exception tables.
        }
        return result;
    }

    #region PE x64 (.pdata + UNWIND_INFO: MSVC FH4 / FH3 / SEH)

    private static void ParsePeExceptionDirectory(PE pe, Dictionary<ulong, List<NativeExceptionRegion>> result)
    {
        if (pe.is32Bit)
            return;

        var raw = pe.GetRawBinaryContent();
        if (raw.Length < 0x100)
            return;

        int peOffset = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(0x3C, 4));
        if (peOffset <= 0 || peOffset + 24 + 112 + 32 > raw.Length)
            return;

        int optOffset = peOffset + 24;
        ushort magic = BinaryPrimitives.ReadUInt16LittleEndian(raw.Slice(optOffset, 2));
        if (magic != 0x20B) // PE32+ (x64)
            return;

        int ddOffset = optOffset + 112;
        uint excRva = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(ddOffset + 3 * 8, 4));
        uint excSize = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(ddOffset + 3 * 8 + 4, 4));
        if (excRva == 0 || excSize < 12)
            return;

        ulong imageBase = unchecked(0UL - pe.GetRva(0UL));
        if (!pe.TryMapVirtualAddressToRaw(imageBase + excRva, out var excRaw) || excRaw < 0)
            return;

        int count = (int)Math.Min(excSize / 12u, (ulong)(raw.Length - excRaw) / 12u);
        for (int i = 0; i < count; i++)
        {
            int off = (int)excRaw + i * 12;
            uint beginRva = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(off, 4));
            uint endRva = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(off + 4, 4));
            uint unwindRva = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(off + 8, 4));
            if (beginRva == 0 || endRva <= beginRva || unwindRva == 0)
                continue;

            // Bit 0 of UnwindInfoAddress means chained RUNTIME_FUNCTION in older PE; skip if odd
            if ((unwindRva & 1u) != 0)
                continue;

            if (!pe.TryMapVirtualAddressToRaw(imageBase + unwindRva, out var uRaw) || uRaw < 0 || uRaw + 12 > raw.Length)
                continue;

            byte verFlags = raw[(int)uRaw];
            byte flags = (byte)((verFlags >> 3) & 0x1F);
            // UNW_FLAG_EHANDLER = 1, UNW_FLAG_UHANDLER = 2
            if ((flags & 0x3) == 0)
                continue;

            int countOfCodes = raw[(int)uRaw + 2];
            int alignedCodes = (countOfCodes & 1) == 1 ? countOfCodes + 1 : countOfCodes;
            int handlerOff = (int)uRaw + 4 + alignedCodes * 2;
            if (handlerOff + 8 > raw.Length)
                continue;

            uint handlerDataRva = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(handlerOff + 4, 4));
            if (handlerDataRva == 0)
                continue;

            if (!pe.TryMapVirtualAddressToRaw(imageBase + handlerDataRva, out var dRaw) || dRaw < 0 || dRaw + 16 > raw.Length)
                continue;

            var regions = new List<NativeExceptionRegion>();
            uint firstU32 = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice((int)dRaw, 4));

            if (firstU32 is 0x19930520u or 0x19930521u or 0x19930522u)
            {
                ParseMsvcFh3(pe, raw, imageBase, beginRva, endRva, (int)dRaw, regions);
            }
            else if (TryParseMsvcFh4(pe, raw, imageBase, beginRva, endRva, (int)dRaw, regions))
            {
                // Parsed FH4
            }
            else
            {
                TryParseSehScopeTable(raw, imageBase, beginRva, endRva, (int)dRaw, regions);
            }

            if (regions.Count > 0)
                result[imageBase + beginRva] = regions;
        }
    }

    private static uint ReadFh4Uint(ReadOnlySpan<byte> raw, ref int off)
    {
        if (off >= raw.Length)
            return 0;

        byte b0 = raw[off];
        int low4 = b0 & 0x0F;
        if ((low4 & 1) == 0)
        {
            off += 1;
            return (uint)(b0 >> 1);
        }
        if ((low4 & 3) == 1)
        {
            if (off + 2 > raw.Length) { off = raw.Length; return 0; }
            uint v = (uint)(b0 | (raw[off + 1] << 8));
            off += 2;
            return v >> 2;
        }
        if ((low4 & 7) == 3)
        {
            if (off + 3 > raw.Length) { off = raw.Length; return 0; }
            uint v = (uint)(b0 | (raw[off + 1] << 8) | (raw[off + 2] << 16));
            off += 3;
            return v >> 3;
        }
        if ((low4 & 15) == 7)
        {
            if (off + 4 > raw.Length) { off = raw.Length; return 0; }
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(off, 4));
            off += 4;
            return v >> 4;
        }
        if (off + 5 > raw.Length) { off = raw.Length; return 0; }
        uint v5 = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(off + 1, 4));
        off += 5;
        return v5;
    }

    private static bool TryParseMsvcFh4(
        PE pe,
        ReadOnlySpan<byte> raw,
        ulong imageBase,
        uint funcRva,
        uint funcEndRva,
        int dRaw,
        List<NativeExceptionRegion> regions)
    {
        int off = dRaw;
        byte header = raw[off++];
        bool isCatch = (header & 0x01) != 0;
        bool isSep = (header & 0x02) != 0;
        bool bbt = (header & 0x04) != 0;
        bool hasUnwind = (header & 0x08) != 0;
        bool hasTry = (header & 0x10) != 0;

        // Only parse main functions with a TryBlockMap
        if (isCatch || !hasTry)
            return false;

        if (bbt)
            _ = ReadFh4Uint(raw, ref off);

        if (hasUnwind)
        {
            if (off + 4 > raw.Length) return false;
            off += 4; // dispUnwindMap
        }

        if (off + 8 > raw.Length)
            return false;

        uint dispTry = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(off, 4));
        off += 4;
        uint dispIp2State = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(off, 4));
        off += 4;

        if (dispTry == 0 || dispIp2State == 0 || isSep)
            return false;

        if (!pe.TryMapVirtualAddressToRaw(imageBase + dispIp2State, out var ipRaw) || ipRaw < 0 || ipRaw >= raw.Length)
            return false;

        // Decode IPtoStateMap into (startRva, endRva, state) intervals
        int ipOff = (int)ipRaw;
        int ipCount = (int)ReadFh4Uint(raw, ref ipOff);
        if (ipCount <= 0 || ipCount > 256)
            return false;

        var ipEntries = new List<(uint Rva, int State)>(ipCount);
        uint curRva = funcRva;
        for (int i = 0; i < ipCount; i++)
        {
            uint delta = ReadFh4Uint(raw, ref ipOff);
            int state = (int)ReadFh4Uint(raw, ref ipOff) - 1;
            curRva += delta;
            if (curRva > funcEndRva + 16)
                return false;
            ipEntries.Add((curRva, state));
        }

        if (!pe.TryMapVirtualAddressToRaw(imageBase + dispTry, out var tryRaw) || tryRaw < 0 || tryRaw >= raw.Length)
            return false;

        int tryOff = (int)tryRaw;
        int numTries = (int)ReadFh4Uint(raw, ref tryOff);
        if (numTries <= 0 || numTries > 64)
            return false;

        for (int t = 0; t < numTries; t++)
        {
            int tryLow = (int)ReadFh4Uint(raw, ref tryOff);
            int tryHigh = (int)ReadFh4Uint(raw, ref tryOff);
            _ = ReadFh4Uint(raw, ref tryOff); // catchHigh
            if (tryOff + 4 > raw.Length)
                return false;
            uint dispHandler = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(tryOff, 4));
            tryOff += 4;

            if (dispHandler == 0 || !pe.TryMapVirtualAddressToRaw(imageBase + dispHandler, out var hRaw) || hRaw < 0 || hRaw >= raw.Length)
                continue;

            int hOff = (int)hRaw;
            int numHandlers = (int)ReadFh4Uint(raw, ref hOff);
            if (numHandlers <= 0 || numHandlers > 32)
                continue;

            for (int h = 0; h < numHandlers; h++)
            {
                if (hOff >= raw.Length)
                    break;

                byte hHdr = raw[hOff++];
                bool hasAdj = (hHdr & 0x01) != 0;
                bool hasDispType = (hHdr & 0x02) != 0;
                bool hasDispCatchObj = (hHdr & 0x04) != 0;
                bool contIsRva = (hHdr & 0x08) != 0;
                int contAddrCount = (hHdr >> 4) & 0x03;

                if (hasAdj)
                    _ = ReadFh4Uint(raw, ref hOff);
                if (hasDispType)
                {
                    if (hOff + 4 > raw.Length) break;
                    hOff += 4;
                }
                int catchObjOffset = hasDispCatchObj ? (int)ReadFh4Uint(raw, ref hOff) : 0;

                if (hOff + 4 > raw.Length)
                    break;
                uint handlerFuncRva = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(hOff, 4));
                hOff += 4;

                uint contRva = 0;
                for (int c = 0; c < contAddrCount; c++)
                {
                    uint val;
                    if (contIsRva)
                    {
                        if (hOff + 4 > raw.Length) break;
                        val = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(hOff, 4));
                        hOff += 4;
                    }
                    else
                    {
                        val = funcRva + ReadFh4Uint(raw, ref hOff);
                    }
                    if (contRva == 0 && val >= funcRva && val < funcEndRva)
                        contRva = val;
                }

                if (contRva == 0)
                    continue;

                // Map IP intervals whose state falls in [tryLow, tryHigh]
                for (int idx = 0; idx < ipEntries.Count; idx++)
                {
                    var (startRva, st) = ipEntries[idx];
                    if (st < tryLow || st > tryHigh)
                        continue;

                    uint intervalEnd = idx + 1 < ipEntries.Count ? ipEntries[idx + 1].Rva : funcEndRva;
                    if (intervalEnd <= startRva)
                        continue;

                    regions.Add(new NativeExceptionRegion(
                        TryStartVa: imageBase + startRva,
                        TryEndVa: imageBase + intervalEnd,
                        HandlerContinuationVa: imageBase + contRva,
                        CatchFuncletVa: handlerFuncRva != 0 ? imageBase + handlerFuncRva : 0,
                        CatchObjectStackOffset: catchObjOffset,
                        IsFinallyHint: false));
                }
            }
        }

        return regions.Count > 0;
    }

    private static void ParseMsvcFh3(
        PE pe,
        ReadOnlySpan<byte> raw,
        ulong imageBase,
        uint funcRva,
        uint funcEndRva,
        int dRaw,
        List<NativeExceptionRegion> regions)
    {
        // FuncInfo3 (36 bytes): magic(0), maxState(4), pUnwindMap(8), nTryBlocks(12), pTryBlockMap(16), nIPMapEntries(20), pIPtoStateMap(24)
        if (dRaw + 28 > raw.Length)
            return;

        int nTryBlocks = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(dRaw + 12, 4));
        uint pTryBlockMap = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(dRaw + 16, 4));
        int nIpMap = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(dRaw + 20, 4));
        uint pIpMap = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(dRaw + 24, 4));

        if (nTryBlocks <= 0 || nTryBlocks > 64 || nIpMap <= 0 || nIpMap > 256)
            return;

        if (!pe.TryMapVirtualAddressToRaw(imageBase + pIpMap, out var ipRaw) || ipRaw < 0 || ipRaw + nIpMap * 8 > raw.Length)
            return;

        var ipEntries = new List<(uint Rva, int State)>(nIpMap);
        for (int i = 0; i < nIpMap; i++)
        {
            uint ip = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice((int)ipRaw + i * 8, 4));
            int st = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice((int)ipRaw + i * 8 + 4, 4));
            ipEntries.Add((ip, st));
        }

        if (!pe.TryMapVirtualAddressToRaw(imageBase + pTryBlockMap, out var tryRaw) || tryRaw < 0 || tryRaw + nTryBlocks * 20 > raw.Length)
            return;

        for (int t = 0; t < nTryBlocks; t++)
        {
            int tOff = (int)tryRaw + t * 20;
            int tryLow = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(tOff, 4));
            int tryHigh = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(tOff + 4, 4));
            int nCatches = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(tOff + 12, 4));
            uint pHandlers = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(tOff + 16, 4));

            if (nCatches <= 0 || nCatches > 32 || !pe.TryMapVirtualAddressToRaw(imageBase + pHandlers, out var hRaw) || hRaw < 0 || hRaw + nCatches * 20 > raw.Length)
                continue;

            for (int h = 0; h < nCatches; h++)
            {
                int hOff = (int)hRaw + h * 20;
                int catchObj = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(hOff + 8, 4));
                uint handlerFuncRva = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(hOff + 12, 4));

                for (int idx = 0; idx < ipEntries.Count; idx++)
                {
                    var (startRva, st) = ipEntries[idx];
                    if (st < tryLow || st > tryHigh)
                        continue;

                    uint intervalEnd = idx + 1 < ipEntries.Count ? ipEntries[idx + 1].Rva : funcEndRva;
                    if (intervalEnd <= startRva)
                        continue;

                    // FH3 handlers are separate funclets without inline continuation RVAs in HandlerType
                    regions.Add(new NativeExceptionRegion(
                        TryStartVa: imageBase + startRva,
                        TryEndVa: imageBase + intervalEnd,
                        HandlerContinuationVa: handlerFuncRva >= funcRva && handlerFuncRva < funcEndRva ? imageBase + handlerFuncRva : 0,
                        CatchFuncletVa: handlerFuncRva != 0 ? imageBase + handlerFuncRva : 0,
                        CatchObjectStackOffset: catchObj,
                        IsFinallyHint: false));
                }
            }
        }
    }

    private static void TryParseSehScopeTable(
        ReadOnlySpan<byte> raw,
        ulong imageBase,
        uint funcRva,
        uint funcEndRva,
        int dRaw,
        List<NativeExceptionRegion> regions)
    {
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(dRaw, 4));
        if (count == 0 || count > 64 || dRaw + 4 + count * 16 > raw.Length)
            return;

        for (uint i = 0; i < count; i++)
        {
            int off = dRaw + 4 + (int)i * 16;
            uint begin = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(off, 4));
            uint end = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(off + 4, 4));
            uint handler = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(off + 8, 4));
            uint target = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(off + 12, 4));

            if (begin < funcRva || end > funcEndRva || end <= begin)
                return;

            ulong contVa = target >= funcRva && target < funcEndRva ? imageBase + target : 0;
            bool isFinally = target == 0 && handler != 0;
            if (contVa != 0)
            {
                regions.Add(new NativeExceptionRegion(
                    TryStartVa: imageBase + begin,
                    TryEndVa: imageBase + end,
                    HandlerContinuationVa: contVa,
                    CatchFuncletVa: handler != 0 ? imageBase + handler : 0,
                    CatchObjectStackOffset: 0,
                    IsFinallyHint: isFinally));
            }
        }
    }

    #endregion

    #region ELF (.eh_frame CIE/FDE + .gcc_except_table LSDA)

    private sealed record CieInfo(byte FdeEncoding, byte LsdaEncoding);

    private static void ParseElfEhFrame(ElfFile elf, Dictionary<ulong, List<NativeExceptionRegion>> result)
    {
        var ehSection = elf.GetSectionByName(".eh_frame");
        if (ehSection == null || ehSection.Size < 16)
            return;

        var raw = elf.GetRawBinaryContent();
        long secRawStart = (long)ehSection.RawAddress;
        long secRawEnd = Math.Min(raw.Length, secRawStart + (long)ehSection.Size);
        ulong secVa = ehSection.VirtualAddress;

        var cies = new Dictionary<long, CieInfo>();
        long pos = secRawStart;

        while (pos + 4 <= secRawEnd)
        {
            long entryStart = pos;
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice((int)pos, 4));
            pos += 4;
            if (len == 0)
                break;

            long nextPos = pos + len;
            if (nextPos > secRawEnd || pos + 4 > nextPos)
                break;

            uint cieId = BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice((int)pos, 4));
            long cieIdPos = pos;
            pos += 4;

            if (cieId == 0)
            {
                // CIE record
                if (pos >= nextPos) { pos = nextPos; continue; }
                byte version = raw[(int)pos++];
                int augStart = (int)pos;
                while (pos < nextPos && raw[(int)pos] != 0) pos++;
                string aug = System.Text.Encoding.ASCII.GetString(raw.Slice(augStart, (int)pos - augStart));
                pos++; // null terminator

                if (version >= 4) pos += 2; // address_size, segment_size
                _ = ReadUleb128(raw, ref pos, nextPos); // code_alignment_factor
                _ = ReadSleb128(raw, ref pos, nextPos); // data_alignment_factor
                _ = version == 1 ? raw[(int)pos++] : ReadUleb128(raw, ref pos, nextPos); // return_address_register

                byte fdeEnc = 0x00;
                byte lsdaEnc = 0xFF;

                if (aug.StartsWith('z'))
                {
                    ulong augLen = ReadUleb128(raw, ref pos, nextPos);
                    long augEnd = Math.Min(nextPos, pos + (long)augLen);
                    for (int a = 1; a < aug.Length && pos < augEnd; a++)
                    {
                        switch (aug[a])
                        {
                            case 'R':
                                fdeEnc = raw[(int)pos++];
                                break;
                            case 'L':
                                lsdaEnc = raw[(int)pos++];
                                break;
                            case 'P':
                                byte pEnc = raw[(int)pos++];
                                _ = ReadDwarfEncodedPointer(raw, ref pos, augEnd, pEnc, secVa + (ulong)(pos - secRawStart));
                                break;
                        }
                    }
                }

                cies[entryStart] = new CieInfo(fdeEnc, lsdaEnc);
            }
            else
            {
                // FDE record
                long cieOffset = cieIdPos - cieId;
                if (cies.TryGetValue(cieOffset, out var cie) && cie.LsdaEncoding != 0xFF)
                {
                    ulong pcBegin = ReadDwarfEncodedPointer(raw, ref pos, nextPos, cie.FdeEncoding, secVa + (ulong)(pos - secRawStart));
                    _ = ReadDwarfEncodedPointer(raw, ref pos, nextPos, (byte)(cie.FdeEncoding & 0x0F), 0); // pcRange
                    ulong augLen = ReadUleb128(raw, ref pos, nextPos);
                    if (augLen > 0 && pos < nextPos)
                    {
                        ulong lsdaVa = ReadDwarfEncodedPointer(raw, ref pos, nextPos, cie.LsdaEncoding, secVa + (ulong)(pos - secRawStart));
                        if (lsdaVa != 0 && pcBegin != 0)
                        {
                            var regions = ParseGccLsda(elf, raw, pcBegin, lsdaVa);
                            if (regions is { Count: > 0 })
                                result[pcBegin] = regions;
                        }
                    }
                }
            }

            pos = nextPos;
        }
    }

    private static List<NativeExceptionRegion>? ParseGccLsda(ElfFile elf, ReadOnlySpan<byte> raw, ulong funcVa, ulong lsdaVa)
    {
        if (!elf.TryMapVirtualAddressToRaw(lsdaVa, out var lsdaRaw) || lsdaRaw < 0 || lsdaRaw + 4 >= raw.Length)
            return null;

        long pos = lsdaRaw;
        long limit = raw.Length;

        byte lpStartEnc = raw[(int)pos++];
        ulong lpStart = lpStartEnc == 0xFF
            ? funcVa
            : ReadDwarfEncodedPointer(raw, ref pos, limit, lpStartEnc, lsdaVa + (ulong)(pos - lsdaRaw));

        byte ttypeEnc = raw[(int)pos++];
        if (ttypeEnc != 0xFF)
            _ = ReadUleb128(raw, ref pos, limit);

        byte csEnc = raw[(int)pos++];
        ulong csTableLen = ReadUleb128(raw, ref pos, limit);
        long csEnd = Math.Min(limit, pos + (long)csTableLen);

        var regions = new List<NativeExceptionRegion>();
        while (pos < csEnd)
        {
            ulong csStart = ReadDwarfEncodedPointer(raw, ref pos, csEnd, csEnc, 0);
            ulong csLen = ReadDwarfEncodedPointer(raw, ref pos, csEnd, csEnc, 0);
            ulong csLp = ReadDwarfEncodedPointer(raw, ref pos, csEnd, csEnc, 0);
            ulong csAction = ReadUleb128(raw, ref pos, csEnd);

            if (csLp != 0 && csLen > 0)
            {
                regions.Add(new NativeExceptionRegion(
                    TryStartVa: lpStart + csStart,
                    TryEndVa: lpStart + csStart + csLen,
                    HandlerContinuationVa: lpStart + csLp,
                    CatchFuncletVa: 0,
                    CatchObjectStackOffset: 0,
                    IsFinallyHint: csAction == 0));
            }
        }

        return regions;
    }

    private static ulong ReadUleb128(ReadOnlySpan<byte> raw, ref long pos, long limit)
    {
        ulong result = 0;
        int shift = 0;
        while (pos < limit)
        {
            byte b = raw[(int)pos++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                break;
            shift += 7;
        }
        return result;
    }

    private static long ReadSleb128(ReadOnlySpan<byte> raw, ref long pos, long limit)
    {
        long result = 0;
        int shift = 0;
        byte b = 0;
        while (pos < limit)
        {
            b = raw[(int)pos++];
            result |= (long)(b & 0x7F) << shift;
            shift += 7;
            if ((b & 0x80) == 0)
                break;
        }
        if (shift < 64 && (b & 0x40) != 0)
            result |= -(1L << shift);
        return result;
    }

    private static ulong ReadDwarfEncodedPointer(ReadOnlySpan<byte> raw, ref long pos, long limit, byte encoding, ulong pcRelBase)
    {
        if (encoding == 0xFF || pos >= limit)
            return 0;

        ulong val = (encoding & 0x0F) switch
        {
            0x01 => ReadUleb128(raw, ref pos, limit),
            0x02 when pos + 2 <= limit => ReadU16(raw, ref pos),
            0x03 when pos + 4 <= limit => ReadU32(raw, ref pos),
            0x04 when pos + 8 <= limit => ReadU64(raw, ref pos),
            0x09 => unchecked((ulong)ReadSleb128(raw, ref pos, limit)),
            0x0A when pos + 2 <= limit => unchecked((ulong)(long)ReadI16(raw, ref pos)),
            0x0B when pos + 4 <= limit => unchecked((ulong)(long)ReadI32(raw, ref pos)),
            0x0C when pos + 8 <= limit => unchecked((ulong)ReadI64(raw, ref pos)),
            0x00 when pos + 8 <= limit => ReadU64(raw, ref pos),
            _ => 0
        };

        if (val == 0)
            return 0;

        return (encoding & 0x70) switch
        {
            0x10 => unchecked(pcRelBase + val), // DW_EH_PE_pcrel
            _ => val
        };
    }

    private static ulong ReadU16(ReadOnlySpan<byte> r, ref long p) { var v = BinaryPrimitives.ReadUInt16LittleEndian(r.Slice((int)p, 2)); p += 2; return v; }
    private static ulong ReadU32(ReadOnlySpan<byte> r, ref long p) { var v = BinaryPrimitives.ReadUInt32LittleEndian(r.Slice((int)p, 4)); p += 4; return v; }
    private static ulong ReadU64(ReadOnlySpan<byte> r, ref long p) { var v = BinaryPrimitives.ReadUInt64LittleEndian(r.Slice((int)p, 8)); p += 8; return v; }
    private static short ReadI16(ReadOnlySpan<byte> r, ref long p) { var v = BinaryPrimitives.ReadInt16LittleEndian(r.Slice((int)p, 2)); p += 2; return v; }
    private static int ReadI32(ReadOnlySpan<byte> r, ref long p) { var v = BinaryPrimitives.ReadInt32LittleEndian(r.Slice((int)p, 4)); p += 4; return v; }
    private static long ReadI64(ReadOnlySpan<byte> r, ref long p) { var v = BinaryPrimitives.ReadInt64LittleEndian(r.Slice((int)p, 8)); p += 8; return v; }

    #endregion
}
