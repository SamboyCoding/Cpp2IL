using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

/// <summary>
/// Detects native wide stores that coalesce writes to multiple adjacent managed fields
/// (e.g. MSVC emitting `mov qword ptr [rcx+0x10], 0` to clear two adjacent 4-byte float fields).
/// Splits it into individual field zero-stores when the stored value is zero and the store cleanly
/// covers adjacent scalar/reference fields. Otherwise, when another declared field falls inside the
/// wide store range, records a warning via <see cref="MethodAnalysisContext.AddWarning"/>.
/// </summary>
public static class CoalescedStoreRecovery
{
    public static void Run(MethodAnalysisContext method)
    {
        if (method.ControlFlowGraph is not { } cfg)
            return;

        int ptrSize = method.AppContext?.Binary?.PointerSizeBytes ?? 8;

        foreach (var block in cfg.Blocks)
        {
            for (var i = 0; i < block.Instructions.Count; i++)
            {
                var insn = block.Instructions[i];
                if (insn.OpCode != OpCode.Move || insn.MemoryWriteWidth <= 1)
                    continue;

                if (insn.Operands is not [FieldReference fieldRef, var value])
                    continue;

                var targetField = fieldRef.Field;
                if (!TryGetFieldSize(targetField.FieldType, ptrSize, out var targetSize))
                    continue;

                if (insn.MemoryWriteWidth <= targetSize)
                    continue;

                // Wide store: check whether any additional declared field lies within (startOffset, endOffset).
                var ownerType = UnwrapOwnerType(fieldRef.Local.Type) ?? fieldRef.Field.DeclaringType;
                if (ownerType == null)
                    continue;

                long startOffset = fieldRef.Offset;
                long endOffset = startOffset + insn.MemoryWriteWidth;
                var covered = CollectCoveredFields(ownerType, fieldRef.Field.IsStatic, startOffset, endOffset);
                if (covered.Count <= 1)
                    continue;

                if (TryBuildSplitZeroStores(insn, value, fieldRef, covered, ptrSize, endOffset, out var split))
                {
                    block.Instructions.RemoveAt(i);
                    block.Instructions.InsertRange(i, split);
                    i += split.Count - 1;
                }
                else
                {
                    method.AddWarning($"wide_field_store_uncovered:{targetField.Name}(width={insn.MemoryWriteWidth},size={targetSize})");
                }
            }
        }
    }

    private static TypeAnalysisContext? UnwrapOwnerType(TypeAnalysisContext? type) =>
        type switch
        {
            ByRefTypeAnalysisContext byRef => byRef.ElementType,
            PointerTypeAnalysisContext ptr => ptr.ElementType,
            GenericInstanceTypeAnalysisContext git => git.GenericType,
            _ => type,
        };

    private static List<FieldAnalysisContext> CollectCoveredFields(
        TypeAnalysisContext owner,
        bool isStatic,
        long startOffset,
        long endOffset)
    {
        var covered = new List<FieldAnalysisContext>();
        var seenOffsets = new HashSet<long>();

        for (var current = owner; current != null; current = current.BaseType)
        {
            foreach (var f in current.Fields)
            {
                if (f.IsStatic != isStatic
                    || (f.Attributes & FieldAttributes.Literal) != 0
                    || f.Offset < startOffset
                    || f.Offset >= endOffset)
                    continue;

                if (seenOffsets.Add(f.Offset))
                    covered.Add(f);
            }
        }

        covered.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        return covered;
    }

    private static bool TryBuildSplitZeroStores(
        Instruction original,
        IOperand value,
        FieldReference originalRef,
        List<FieldAnalysisContext> covered,
        int ptrSize,
        long endOffset,
        out List<Instruction> split)
    {
        split = [];
        if (!IsZeroConstant(value))
            return false;

        foreach (var f in covered)
        {
            // Only auto-split into scalar, enum, or reference fields; nested structs need struct initobj semantics.
            if (f.FieldType.IsValueType && !f.FieldType.IsEnumType && !IsPrimitiveScalar(f.FieldType))
                return false;

            if (!TryGetFieldSize(f.FieldType, ptrSize, out var fSize))
                return false;

            if (f.Offset + fSize > endOffset)
                return false;

            var newRef = new FieldReference(f, originalRef.Local, f.Offset);
            var store = new Instruction(original.Index, OpCode.Move, newRef, new Immediate(0))
            {
                MemoryWriteWidth = (byte)Math.Min(255, fSize),
            };
            split.Add(store);
        }

        return split.Count >= 2;
    }

    private static bool IsZeroConstant(IOperand operand) => operand switch
    {
        Immediate { Value: 0 } => true,
        FloatLiteral { Value: 0f } => true,
        DoubleLiteral { Value: 0.0 } => true,
        _ => false,
    };

    private static bool TryGetFieldSize(TypeAnalysisContext type, int ptrSize, out int size)
    {
        if (!type.IsValueType)
        {
            size = ptrSize;
            return true;
        }

        if (type.IsEnumType && type.EnumUnderlyingType is { } underlying)
            type = underlying;

        size = type.FullName switch
        {
            "System.Boolean" or "System.Byte" or "System.SByte" => 1,
            "System.Int16" or "System.UInt16" or "System.Char" => 2,
            "System.Int32" or "System.UInt32" or "System.Single" => 4,
            "System.Int64" or "System.UInt64" or "System.Double" => 8,
            "System.IntPtr" or "System.UIntPtr" => ptrSize,
            _ => 0,
        };
        return size > 0;
    }

    private static bool IsPrimitiveScalar(TypeAnalysisContext type) => type.FullName is
        "System.Boolean" or "System.Byte" or "System.SByte"
        or "System.Int16" or "System.UInt16" or "System.Char"
        or "System.Int32" or "System.UInt32"
        or "System.Int64" or "System.UInt64"
        or "System.IntPtr" or "System.UIntPtr"
        or "System.Single" or "System.Double";
}
