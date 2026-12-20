using System;
using System.Linq;
using LibCpp2IL.BinaryStructures;
using LibCpp2IL.Reflection;

namespace LibCpp2IL.Metadata;

public class Il2CppPropertyDefinition : ReadableClass, IIl2CppTokenProvider
{
    public int nameIndex;
    public Il2CppVariableWidthIndex<Il2CppMethodDefinition> get;
    public Il2CppVariableWidthIndex<Il2CppMethodDefinition> set;
    public uint attrs;
    [Version(Max = 24)] public int customAttributeIndex;
    public uint token; //Not stored from v112, computed by Il2CppMetadata

    [NonSerialized] private Il2CppTypeDefinition? _type;

    public int PropertyIndex => OwningContext.ReflectionCache.GetPropertyIndexFromProperty(this);

    public Il2CppTypeDefinition? DeclaringType
    {
        get
        {
            if (_type != null)
                return _type;

            _type = OwningContext.Metadata.typeDefs.FirstOrDefault(t => t.Properties!.Contains(this));
            return _type;
        }
        internal set => _type = value;
    }

    public string? Name { get; private set; }

    public Il2CppMethodDefinition? Getter => get.IsNull || DeclaringType == null ? null : DeclaringType.GetMethodAtLocalIndex(get.Value);

    public Il2CppMethodDefinition? Setter => set.IsNull || DeclaringType == null ? null : DeclaringType.GetMethodAtLocalIndex(set.Value);

    public Il2CppTypeReflectionData? PropertyType => Getter != null
        ? Getter.ReturnType
        : Setter?.Parameters is { Length: > 0 } parameters ? parameters[0].Type : null;

    //nb this can be null if both the getter and setter are stripped
    public Il2CppType? RawPropertyType => Getter != null
        ? Getter.RawReturnType
        : Setter?.Parameters is { Length: > 0 } parameters ? parameters[0].RawType : null;

    public bool IsStatic => Getter?.IsStatic ?? Setter?.IsStatic ?? false;
    public uint Token => token;

    public override void Read(ClassReadingBinaryReader reader)
    {
        nameIndex = reader.ReadInt32();

        //Cache name now
        var pos = reader.Position;
        Name = ((Il2CppMetadata)reader).ReadStringFromIndexNoReadLock(nameIndex);
        reader.Position = pos;

        get = Il2CppVariableWidthIndex<Il2CppMethodDefinition>.Read(reader);
        set = Il2CppVariableWidthIndex<Il2CppMethodDefinition>.Read(reader);
        attrs = reader.ReadUInt32();

        if (IsAtMost(24f))
            customAttributeIndex = reader.ReadInt32();

        if (IsLessThan(112)) //v112+: computed from the image's property start by Il2CppMetadata
            token = reader.ReadUInt32();
    }
}
