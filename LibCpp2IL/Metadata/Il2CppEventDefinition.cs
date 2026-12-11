using System;
using System.Linq;
using System.Reflection;
using LibCpp2IL.BinaryStructures;
using LibCpp2IL.Reflection;

namespace LibCpp2IL.Metadata;

public class Il2CppEventDefinition : ReadableClass
{
    public int nameIndex;
    public Il2CppVariableWidthIndex<Il2CppType> typeIndex;
    public Il2CppVariableWidthIndex<Il2CppMethodDefinition> add;
    public Il2CppVariableWidthIndex<Il2CppMethodDefinition> remove;
    public Il2CppVariableWidthIndex<Il2CppMethodDefinition> raise;
    [Version(Max = 24)] public int customAttributeIndex; //Not in 24.1 or 24.2
    public uint token; //Not stored from v112, computed by Il2CppMetadata

    [NonSerialized] private Il2CppTypeDefinition? _type;

    public Il2CppTypeDefinition? DeclaringType
    {
        get
        {
            if (_type != null) return _type;
            _type = OwningContext.Metadata.typeDefs.FirstOrDefault(t => t.Events!.Contains(this));
            return _type;
        }
        internal set => _type = value;
    }

    public string? Name { get; private set; }

    public Il2CppType? RawType => OwningContext.Binary.GetType(typeIndex);

    public Il2CppTypeReflectionData? EventType => LibCpp2ILUtils.GetTypeReflectionData(RawType!);

    public EventAttributes EventAttributes => (EventAttributes)RawType!.Attrs;

    public Il2CppMethodDefinition? Adder => add.IsNull || DeclaringType == null ? null : DeclaringType.GetMethodAtLocalIndex(add.Value);

    public Il2CppMethodDefinition? Remover => remove.IsNull || DeclaringType == null ? null : DeclaringType.GetMethodAtLocalIndex(remove.Value);

    public Il2CppMethodDefinition? Invoker => raise.IsNull || DeclaringType == null ? null : DeclaringType.GetMethodAtLocalIndex(raise.Value);

    public bool IsStatic
    {
        get
        {
            if (Adder != null)
                return Adder.IsStatic;
            if (Remover != null)
                return Remover.IsStatic;

            return Invoker!.IsStatic;
        }
    }

    public override void Read(ClassReadingBinaryReader reader)
    {
        nameIndex = reader.ReadInt32();

        //Cache name now
        var pos = reader.Position;
        Name = ((Il2CppMetadata)reader).ReadStringFromIndexNoReadLock(nameIndex);
        reader.Position = pos;

        typeIndex = Il2CppVariableWidthIndex<Il2CppType>.Read(reader);
        add = Il2CppVariableWidthIndex<Il2CppMethodDefinition>.Read(reader);
        remove = Il2CppVariableWidthIndex<Il2CppMethodDefinition>.Read(reader);
        raise = Il2CppVariableWidthIndex<Il2CppMethodDefinition>.Read(reader);
        if (IsAtMost(24f))
            customAttributeIndex = reader.ReadInt32();
        if (IsLessThan(112)) //v112+: computed from the image's event start by Il2CppMetadata
            token = reader.ReadUInt32();
    }
}
