using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Model.Contexts;
using Cpp2IL.Core.Utils;

namespace Cpp2IL.Core.Analysis;

//Resolves field offsets on generic types, which are all 0 in the metadata.
public static class GenericInstanceFieldLayout
{
    public static FieldAnalysisContext? FindFieldAtOffset(TypeAnalysisContext owner, long targetOffset)
    {
        var pointerSize = owner.AppContext.Binary.PointerSizeBytes;
        var offset = owner.IsValueType ? 0L : 2L * pointerSize;
        return FindField(owner, targetOffset, pointerSize, ref offset, [], out _);
    }

    private static FieldAnalysisContext? FindField(TypeAnalysisContext owner, long targetOffset, int pointerSize,
        ref long offset, HashSet<TypeAnalysisContext> visited, out bool layoutKnown)
    {
        layoutKnown = false;
        var instance = owner as GenericInstanceTypeAnalysisContext;
        var definition = instance?.GenericType ?? owner;
        if (!visited.Add(definition) || instance?.GenericArguments.Any(a => a.IsValueType) == true)
            return null;

        var baseType = definition.BaseType;
        if (baseType != null)
        {
            if (instance != null)
                baseType = GenericInstantiation.Instantiate(baseType, instance.GenericArguments, []);

            var inherited = FindField(baseType, targetOffset, pointerSize, ref offset, visited, out var baseKnown);
            if (inherited != null || !baseKnown)
                return inherited;

            if (offset % pointerSize != 0)
                return null; // avoid guessing base tail padding
        }

        foreach (var declaredField in definition.Fields)
        {
            if (declaredField.IsStatic)
                continue;

            var field = instance == null ? declaredField : new ConcreteGenericFieldAnalysisContext(declaredField, instance);
            if (AnalysisHelpers.PrimitiveSizeAndAlignment(field.FieldType, pointerSize) is not var (size, alignment))
                return null;

            if (instance != null || definition.GenericParameters.Count > 0)
            {
                offset = (offset + alignment - 1) & ~(alignment - 1);
            }
            else
            {
                if (field.Offset < offset)
                    return null;
                offset = field.Offset;
            }

            if (offset == targetOffset)
                return field;

            offset += size;
        }

        layoutKnown = true;
        return null;
    }
}
