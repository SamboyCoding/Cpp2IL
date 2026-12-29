using System.Linq;
using System.Reflection;
using LibCpp2IL.BinaryStructures;
using LibCpp2IL.Logging;
using LibCpp2IL.Reflection;

namespace LibCpp2IL.Metadata;

public class Il2CppMethodDefinition : ReadableClass
{
    public int nameIndex;
    public Il2CppVariableWidthIndex<Il2CppTypeDefinition> declaringTypeIdx;
    public Il2CppVariableWidthIndex<Il2CppType> returnTypeIdx; //Not stored from v112, read from the signature blob by Il2CppMetadata
    [Version(Min = 31)] public uint returnParameterToken; //Not stored from v112, computed by Il2CppMetadata
    public Il2CppVariableWidthIndex<Il2CppParameterDefinition> parameterStart;
    [Version(Max = 24)] public int customAttributeIndex;
    public Il2CppVariableWidthIndex<Il2CppGenericContainer> genericContainerIndex;
    [Version(Max = 24.15f)] public int methodIndex;
    [Version(Max = 24.15f)] public int invokerIndex;
    [Version(Max = 24.15f)] public int delegateWrapperIndex;
    [Version(Max = 24.15f)] public int rgctxStartIndex;
    [Version(Max = 24.15f)] public int rgctxCount;
    public uint token; //Not stored from v112, computed by Il2CppMetadata
    public ushort flags;
    public ushort iflags;
    public ushort slot;
    public ushort parameterCount; //Not stored from v112, read from the signature blob by Il2CppMetadata
    [Version(Min = 112)] public int methodSigOffset;

    /// <summary>
    /// v112 marks a method whose return parameter has a parameter definition (at parameterStart - 1) with this iflags bit. It is stripped from <see cref="iflags"/>.
    /// </summary>
    internal const ushort HasReturnParameterDefFlag = 0x4000;

    /// <summary>
    /// v112+: the parameters with the types and tokens from the method signature. Set by Il2CppMetadata.
    /// </summary>
    internal Il2CppParameterDefinition[]? ParametersFromSignature;

    public MethodAttributes Attributes => (MethodAttributes)flags;

    public bool IsStatic => (Attributes & MethodAttributes.Static) != 0;

    public Il2CppVariableWidthIndex<Il2CppMethodDefinition> MethodIndex => OwningContext.ReflectionCache.GetMethodIndexFromMethod(this);

    public string? Name { get; private set; }

    public string? GlobalKey => DeclaringType == null ? null : DeclaringType.Name + "." + Name + "()";

    public Il2CppType? RawReturnType => OwningContext.Binary.GetType(returnTypeIdx);

    public Il2CppTypeReflectionData? ReturnType => LibCpp2ILUtils.GetTypeReflectionData(OwningContext.Binary.GetType(returnTypeIdx));

    public Il2CppTypeDefinition? DeclaringType => OwningContext.Metadata.GetTypeDefinitionFromIndex(declaringTypeIdx);

    private ulong? _methodPointer = null;

    public ulong MethodPointer
    {
        get
        {
            if (!_methodPointer.HasValue)
            {
                if (DeclaringType == null)
                {
                    LibLogger.WarnNewline($"Couldn't get method pointer for {Name}. DeclaringType is null");
                    return 0;
                }

                var asmIdx = 0; //Not needed pre-24.2
                if (MetadataVersion >= 27)
                {
                    asmIdx = OwningContext.Binary.GetCodegenModuleIndexByName(DeclaringType!.DeclaringAssembly!.Name!);
                }
                else if (MetadataVersion >= 24.2f)
                {
                    asmIdx = DeclaringType!.DeclaringAssembly!.assemblyIndex;
                }

                _methodPointer = OwningContext.Binary.GetMethodPointer(methodIndex, MethodIndex, asmIdx, token);
            }

            return _methodPointer.Value;
        }
    }

    // The method-level runtime generic context entries (for generic methods), analogous to Il2CppTypeDefinition.RgctXs
    public Il2CppRGCTXDefinition[] RgctXs
    {
        get
        {
            if (MetadataVersion < 24.2f)
                return OwningContext.Metadata.RgctxDefinitions!.Skip(rgctxStartIndex).Take(rgctxCount).ToArray();

            if (MetadataVersion >= 108)
            {
                var metadata = OwningContext.Metadata;
                var image = DeclaringType?.DeclaringAssembly;

                if (image == null)
                    return [];

                var range = metadata.RgctxRanges!.Skip(image.rgctxRangesStart).Take((int)image.rgctxRangesCount).FirstOrDefault(r => r.token == token);

                if (range == null)
                    return [];

                return metadata.RgctxValues!.SubArray(range.start, range.length);
            }

            var cgm = DeclaringType?.CodeGenModule;

            if (cgm == null)
                return [];

            var rangePair = cgm.RGCTXRanges.FirstOrDefault(r => r.token == token);

            if (rangePair == null)
                return [];

            return OwningContext.Binary.GetRgctxDataForPair(cgm, rangePair);
        }
    }

    public long MethodOffsetInFile => MethodPointer == 0 ? 0 : OwningContext.Binary.TryMapVirtualAddressToRaw(MethodPointer, out var ret) ? ret : 0;

    public ulong Rva => MethodPointer == 0 ? 0 : OwningContext.Binary.GetRva(MethodPointer);

    public string? HumanReadableSignature => ReturnType == null || Parameters == null || Name == null ? null : $"{ReturnType} {Name}({string.Join(", ", Parameters.AsEnumerable())})";

    public Il2CppParameterDefinition[]? InternalParameterData
    {
        get
        {
            if (ParametersFromSignature != null)
                return ParametersFromSignature;

            if (parameterStart.IsNull || parameterCount == 0)
                return [];

            var ret = new Il2CppParameterDefinition[parameterCount];

            for (var i = 0; i < parameterCount; i++)
            {
                ret[i] = OwningContext.Metadata.GetParameterDefinitionFromIndex(Il2CppVariableWidthIndex<Il2CppParameterDefinition>.MakeTemporaryForFixedWidthUsage(parameterStart.Value + i));
            }

            return ret;
        }
    }

    public Il2CppType[]? InternalParameterTypes => InternalParameterData == null
        ? null
        : InternalParameterData.Select(paramDef => OwningContext.Binary.GetType(paramDef.typeIndex))
            .ToArray();

    private Il2CppParameterReflectionData[]? _cachedParameters;

    public Il2CppParameterReflectionData[]? Parameters
    {
        get
        {
            if (_cachedParameters == null && InternalParameterData != null)
            {
                _cachedParameters = InternalParameterData
                    .Select((paramDef, idx) =>
                    {
                        var paramType = OwningContext.Binary.GetType(paramDef.typeIndex);
                        var paramFlags = (ParameterAttributes)paramType.Attrs;
                        var paramDefaultData = (paramFlags & ParameterAttributes.HasDefault) != 0 && parameterStart.IsNonNull
                            ? OwningContext.Metadata.GetParameterDefaultValueFromIndex(Il2CppVariableWidthIndex<Il2CppParameterDefinition>.MakeTemporaryForFixedWidthUsage(parameterStart.Value + idx)) //DynamicWidth: value is computed so temp usage is ok
                            : null;
                        return new Il2CppParameterReflectionData
                        {
                            Type = LibCpp2ILUtils.GetTypeReflectionData(paramType)!,
                            ParameterName = paramDef.nameIndex < 0 ? string.Empty : OwningContext.Metadata.GetStringFromIndex(paramDef.nameIndex),
                            Attributes = paramFlags,
                            RawType = paramType,
                            DefaultValue = paramDefaultData == null ? null : LibCpp2ILUtils.GetDefaultValue(paramDefaultData.dataIndex, paramDefaultData.typeIndex, OwningContext),
                            ParameterIndex = idx,
                        };
                    }).ToArray();
            }

            return _cachedParameters;
        }
    }

    public Il2CppGenericContainer? GenericContainer => genericContainerIndex.IsNull ? null : OwningContext.Metadata.GetGenericContainerFromIndex(genericContainerIndex);
    
    //libil2cpp's kFlagIsUnmanagedCallersOnly. 0x1000 is MethodImplAttributes.InternalCall.
    public bool IsUnmanagedCallersOnly => (iflags & 0x8000) != 0;
    
    public MethodImplAttributes MethodImplAttributes => (MethodImplAttributes)(iflags & ~0xF000);

    public override string? ToString()
    {
        return $"Il2CppMethodDefinition[Name='{Name}', ReturnType={ReturnType}, DeclaringType={DeclaringType}]";
    }

    public override void Read(ClassReadingBinaryReader reader)
    {
        nameIndex = reader.ReadInt32();

        //Cache name now
        var pos = reader.Position;
        Name = ((Il2CppMetadata)reader).ReadStringFromIndexNoReadLock(nameIndex);
        reader.Position = pos;

        declaringTypeIdx = Il2CppVariableWidthIndex<Il2CppTypeDefinition>.Read(reader);

        if (IsLessThan(112))
        {
            returnTypeIdx = Il2CppVariableWidthIndex<Il2CppType>.Read(reader);

            if (IsAtLeast(31))
                returnParameterToken = reader.ReadUInt32();
        }

        parameterStart = Il2CppVariableWidthIndex<Il2CppParameterDefinition>.Read(reader);

        if (IsAtMost(24))
            customAttributeIndex = reader.ReadInt32();

        genericContainerIndex = Il2CppVariableWidthIndex<Il2CppGenericContainer>.Read(reader);

        if (IsAtMost(24.15f))
        {
            methodIndex = reader.ReadInt32();
            invokerIndex = reader.ReadInt32();
            delegateWrapperIndex = reader.ReadInt32();
            rgctxStartIndex = reader.ReadInt32();
            rgctxCount = reader.ReadInt32();
        }

        if (IsLessThan(112))
            token = reader.ReadUInt32();

        flags = reader.ReadUInt16();
        iflags = reader.ReadUInt16();
        slot = reader.ReadUInt16();

        if (IsLessThan(112))
            parameterCount = reader.ReadUInt16();
        else
            methodSigOffset = reader.ReadInt32();
    }

    /// <summary>
    /// v112+: fills the fields that the metadata no longer stores per method, from the signature blob and the method's global position.
    /// </summary>
    internal void ApplySignature(Il2CppVariableWidthIndex<Il2CppType> returnType, Il2CppVariableWidthIndex<Il2CppType>[] parameterTypes, uint methodToken, Il2CppParameterDefinition[] parameterDefs)
    {
        returnTypeIdx = returnType;
        parameterCount = (ushort)parameterTypes.Length;
        token = methodToken;

        const uint paramDefTokenType = 0x08000000;
        var hasReturnParameterDef = (iflags & HasReturnParameterDefFlag) != 0;
        iflags = (ushort)(iflags & ~HasReturnParameterDefFlag);
        returnParameterToken = hasReturnParameterDef && parameterStart.IsNonNull
            ? paramDefTokenType | (uint)parameterStart.Value
            : paramDefTokenType;

        var parameters = new Il2CppParameterDefinition[parameterTypes.Length];
        for (var i = 0; i < parameterTypes.Length; i++)
        {
            if (parameterStart.IsNull)
            {
                parameters[i] = Il2CppParameterDefinition.CreateUnnamed(MetadataVersion, parameterTypes[i], paramDefTokenType);
                continue;
            }

            var definition = parameterDefs[parameterStart.Value + i];
            definition.typeIndex = parameterTypes[i];
            definition.token = paramDefTokenType | (uint)(parameterStart.Value + i + 1);
            parameters[i] = definition;
        }

        ParametersFromSignature = parameters;
    }
}
