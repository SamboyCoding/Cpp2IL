using LibCpp2IL.BinaryStructures;

namespace LibCpp2IL.Metadata;

public class Il2CppParameterDefinition : ReadableClass, IIl2CppTokenProvider
{
    public int nameIndex;
    public uint token; //Not stored from v112, computed by Il2CppMetadata
    [Version(Max = 24)] public int customAttributeIndex;
    public Il2CppVariableWidthIndex<Il2CppType> typeIndex; //Not stored from v112, read from the signature blob by Il2CppMetadata

    public uint Token => token;

    public Il2CppType? RawType => OwningContext.Binary.GetType(typeIndex);

    public string? Name { get; private set; }

    /// <summary>
    /// v112+ methods may have parameters without a parameter definition (parameterStart is null). This creates an unnamed stand-in carrying the type and token from the method signature.
    /// </summary>
    internal static Il2CppParameterDefinition CreateUnnamed(float metadataVersion, Il2CppVariableWidthIndex<Il2CppType> typeIndex, uint token) => new()
    {
        MetadataVersion = metadataVersion,
        nameIndex = -1,
        Name = string.Empty,
        typeIndex = typeIndex,
        token = token,
    };

    public override void Read(ClassReadingBinaryReader reader)
    {
        nameIndex = reader.ReadInt32();

        //Cache name now. v112 writes -1 for a parameter without a name.
        if (nameIndex < 0)
        {
            Name = string.Empty;
        }
        else
        {
            var pos = reader.Position;
            Name = ((Il2CppMetadata)reader).ReadStringFromIndexNoReadLock(nameIndex);
            reader.Position = pos;
        }

        if (IsAtLeast(112))
            return;

        token = reader.ReadUInt32();

        if (IsAtMost(24f))
            customAttributeIndex = reader.ReadInt32();

        typeIndex = Il2CppVariableWidthIndex<Il2CppType>.Read(reader);
    }
}
