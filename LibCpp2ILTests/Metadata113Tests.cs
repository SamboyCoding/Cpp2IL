using System;
using System.IO;
using AssetRipper.Primitives;
using LibCpp2IL.Metadata;
using Xunit;

namespace LibCpp2ILTests;

public class Metadata113Tests
{
    // An index with all bits set means null. From Unity 7000.0.0a21 a method's parameterStart can be one past the
    // last parameter, so the index gets wider one parameter earlier. a21 to a23 still write version 112, like 6000.7.
    [Theory]
    [InlineData(112, "6000.7.0f1", 254, 1)]
    [InlineData(112, "6000.7.0f1", 255, 1)]
    [InlineData(112, "6000.7.0f1", 256, 2)]
    [InlineData(112, "6000.7.0f1", 65534, 2)]
    [InlineData(112, "6000.7.0f1", 65535, 2)]
    [InlineData(112, "6000.7.0f1", 65536, 4)]
    [InlineData(112, "6000.7.1f1", 255, 1)]
    [InlineData(112, "7000.0.0a21", 254, 1)]
    [InlineData(112, "7000.0.0a21", 255, 2)]
    [InlineData(112, "7000.0.0a23", 65535, 4)]
    [InlineData(113, "7000.0.0b1", 254, 1)]
    [InlineData(113, "7000.0.0b1", 255, 2)]
    [InlineData(113, "7000.0.0b1", 256, 2)]
    [InlineData(113, "7000.0.0b1", 65534, 2)]
    [InlineData(113, "7000.0.0b1", 65535, 4)]
    [InlineData(113, "7000.0.0b1", 65536, 4)]
    public void ReadsParameterIndicesWithTheRightWidth(int version, string unityVersion, int count, int width)
    {
        var unity = UnityVersion.Parse(unityVersion);
        var start = unity.Major >= 7000 ? count : count - 1;
        var bytes = BuildMetadata(version, count, start, width);
        using var metadata = Il2CppMetadata.ReadFrom(bytes, unity);

        var method = Assert.Single(metadata.methodDefs);
        Assert.Equal(start, method.parameterStart.Value);
        Assert.Equal(ushort.MaxValue, method.slot);

        var lastParameter = Il2CppVariableWidthIndex<Il2CppParameterDefinition>.MakeTemporaryForFixedWidthUsage(count - 1);
        var parameterDefault = metadata.GetParameterDefaultValueFromIndex(lastParameter);
        Assert.NotNull(parameterDefault);
        Assert.Equal(count - 1, parameterDefault.parameterIndex.Value);
        Assert.Equal(0x1234, parameterDefault.typeIndex.Value);
        Assert.Equal(1, parameterDefault.dataIndex.Value);
    }

    // One image with one type and one method without parameters. The parameter rows belong to no method.
    private static byte[] BuildMetadata(int version, int count, int start, int width)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(0xFAB11BAFu);
        writer.Write(version);
        const int sections = 45;
        for (var i = 0; i < sections; i++)
        {
            writer.Write(8 + sections * 12); // empty sections point to the zeros after the header
            writer.Write(0L);
        }
        writer.Write(new byte[256]);

        void Add(int section, int rows, byte[] data)
        {
            var offset = (int)stream.Position;
            stream.Position = 8 + section * 12;
            writer.Write(offset);
            writer.Write(data.Length);
            writer.Write(rows);
            stream.Position = offset;
            writer.Write(data);
        }

        Add(2, 1, [0]); // empty name
        Add(5, 1, [0, 0, 0]); // two-byte return type, zero parameters
        var method = new byte[16 + width];
        var parameterDefault = new byte[width + 3];
        for (var i = 0; i < width; i++)
        {
            method[5 + i] = (byte)(start >> (8 * i));
            parameterDefault[i] = (byte)((count - 1) >> (8 * i));
        }
        method[5 + width] = 0xFF; // no generic container
        method[10 + width] = method[11 + width] = 0xFF; // slot
        Add(6, 1, method);

        parameterDefault[width] = 0x34; // type index
        parameterDefault[width + 1] = 0x12;
        parameterDefault[width + 2] = 1; // data index
        Add(7, 1, parameterDefault);
        Add(9, 2, [0, 42]);

        var parameters = new byte[count * 4];
        Array.Fill(parameters, (byte)0xFF); // no parameter names
        Add(11, count, parameters);
        Add(19, 1, new byte[6]); // four-byte offset and a type index, which makes type indices two bytes wide
        var type = new byte[50];
        type[30] = 1; // method count
        Add(20, 1, type);
        var image = new byte[61];
        image[9] = 1; // type count
        Add(23, 1, image);
        return stream.ToArray();
    }
}
