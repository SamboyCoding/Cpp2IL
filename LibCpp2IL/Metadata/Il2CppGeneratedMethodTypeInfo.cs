namespace LibCpp2IL.Metadata;

/// <summary>
/// v112+: one entry per type that has methods injected by IL2CPP. The injected methods sit after all original methods in the global method table.
/// libil2cpp binary-searches this section as raw structs, so its fields are fixed 32-bit values, not variable-width indices.
/// </summary>
public class Il2CppGeneratedMethodTypeInfo : ReadableClass
{
    public int typeIndex;
    public int generatedMethodStart;
    public uint generatedMethodCount;

    public override void Read(ClassReadingBinaryReader reader)
    {
        typeIndex = reader.ReadInt32();
        generatedMethodStart = reader.ReadInt32();
        generatedMethodCount = reader.ReadUInt32();
    }
}
