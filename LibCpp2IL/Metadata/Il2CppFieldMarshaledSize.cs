using LibCpp2IL.BinaryStructures;

namespace LibCpp2IL.Metadata;

public class Il2CppFieldMarshaledSize : ReadableClass
{
    public Il2CppVariableWidthIndex<Il2CppFieldDefinition> fieldIndex;
    // v113 inline arrays store the element type here.
    public Il2CppVariableWidthIndex<Il2CppType> typeIndex;
    public int size;
    [Version(Min = 113)] public int inlineArrayLength;

    public override void Read(ClassReadingBinaryReader reader)
    {
        fieldIndex = Il2CppVariableWidthIndex<Il2CppFieldDefinition>.Read(reader);
        typeIndex = Il2CppVariableWidthIndex<Il2CppType>.Read(reader);
        size = reader.ReadInt32();
        if (IsAtLeast(113))
            inlineArrayLength = reader.ReadInt32();
    }
}
