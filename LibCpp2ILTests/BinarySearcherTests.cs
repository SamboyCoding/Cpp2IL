using System;
using System.Collections.Generic;
using System.IO;
using AssetRipper.Primitives;
using LibCpp2IL;
using LibCpp2IL.Metadata;
using Xunit;

namespace LibCpp2ILTests;

public class BinarySearcherTests
{
    [Theory]
    [InlineData(false, 0xC_0000)]
    [InlineData(false, 865_187)]
    [InlineData(true, 865_187)]
    public void FindMetadataRegistration_AcceptsLargeInBoundsMethodSpecs(bool is32Bit, int count)
    {
        using var fixture = new MetadataRegistrationFixture(39, is32Bit, count, count * 12);
        Assert.Equal(MetadataRegistrationFixture.CandidateVa, fixture.Search());
    }

    [Theory]
    [InlineData(29)]
    [InlineData(106)]
    [InlineData(108)]
    public void FindMetadataRegistration_PreservesVersionLayouts(int version)
    {
        using var fixture = new MetadataRegistrationFixture(version, false, 0xC_0000, 0xC_0000 * 12);
        Assert.Equal(MetadataRegistrationFixture.CandidateVa, fixture.Search());
    }

    [Theory]
    [InlineData(865_187, 865_187 * 12 - 1)]
    [InlineData(1, 0)]
    [InlineData(-1, 12)]
    [InlineData((long)int.MaxValue + 1, 12)]
    public void FindMetadataRegistration_RejectsOutOfBoundsMethodSpecs(long count, int payloadBytes)
    {
        using var fixture = new MetadataRegistrationFixture(39, false, count, payloadBytes);
        Assert.Equal(0ul, fixture.Search());
    }

    private sealed class MetadataRegistrationFixture : IDisposable
    {
        private const ulong ImageBase = 0x1000_0000;
        private const int CandidateOffset = 0x200;
        private const int DummyTargetOffset = 0x800;
        private const int PayloadOffset = 0x1000;

        public const ulong CandidateVa = ImageBase + CandidateOffset;

        private readonly Il2CppMetadata _metadata;
        private readonly StubBinary _binary;

        public MetadataRegistrationFixture(int version, bool is32Bit, long methodSpecsCount, int payloadBytes)
        {
            var metadataBytes = new byte[2048];
            using (var writer = new BinaryWriter(new MemoryStream(metadataBytes)))
            {
                writer.Write(Il2CppMetadata.MetadataMagic);
                writer.Write(version);
                var headerStride = version >= 38 ? 12 : 8;
                for (var section = 0; section < 45; section++)
                {
                    writer.BaseStream.Position = 8 + section * headerStride;
                    writer.Write(1024);
                }

                if (version >= 38)
                {
                    writer.BaseStream.Position = 8 + 18 * 12;
                    writer.Write(1024);
                    writer.Write(5);
                    writer.Write(1);
                }
            }

            _metadata = Il2CppMetadata.ReadFrom(metadataBytes, UnityVersion.Parse("6000.6.0a6"));
            _metadata.typeDefs = new Il2CppTypeDefinition[7];

            var binaryBytes = new byte[PayloadOffset + payloadBytes];
            var ptrSize = is32Bit ? 4 : 8;
            var words = new List<ulong> { 1, ImageBase + DummyTargetOffset, 1, ImageBase + DummyTargetOffset };
            if (version < 108)
                words.AddRange([1, ImageBase + DummyTargetOffset]);
            words.AddRange([8, ImageBase + DummyTargetOffset]);
            if (version < 108)
                words.AddRange([unchecked((ulong)methodSpecsCount), ImageBase + PayloadOffset]);
            words.AddRange([7, ImageBase + DummyTargetOffset, 7, ImageBase + DummyTargetOffset, 0, 0]);
            if (_metadata.MetadataVersion >= 106.1f)
                words.AddRange([0, 0]);

            for (var i = 0; i < words.Count; i++)
            {
                var raw = ptrSize == 4 ? BitConverter.GetBytes(unchecked((uint)words[i])) : BitConverter.GetBytes(words[i]);
                raw.CopyTo(binaryBytes, CandidateOffset + i * ptrSize);
            }

            _binary = new StubBinary(binaryBytes, _metadata.MetadataVersion, is32Bit);
        }

        public ulong Search() => new BinarySearcher(_binary, _metadata, 0, _metadata.TypeDefinitionCount).FindMetadataRegistrationPost24_5();

        public void Dispose()
        {
            _binary.Reader.Dispose();
            _binary.Dispose();
            _metadata.Dispose();
        }
    }

    private sealed class StubReader(Stream stream, float version) : ClassReadingBinaryReader(stream)
    {
        public override float MetadataVersion => version;
    }

    private sealed class StubBinary : Il2CppBinary
    {
        private readonly byte[] _bytes;
        public override ClassReadingBinaryReader Reader { get; }

        public StubBinary(byte[] bytes, float version, bool is32Bit) : base(new MemoryStream())
        {
            _bytes = bytes;
            this.is32Bit = is32Bit;
            Reader = new StubReader(new MemoryStream(bytes), version) { is32Bit = is32Bit };
        }

        public override long RawLength => _bytes.Length;

        public override long MapVirtualAddressToRaw(ulong address, bool throwOnError = true)
            => address >= 0x1000_0000 && address <= 0x1000_0000 + (ulong)_bytes.Length ? (long)(address - 0x1000_0000) : -1;

        public override ulong MapRawAddressToVirtual(uint offset, bool throwOnError = true) => 0x1000_0000 + offset;
        public override byte GetByteAtRawAddress(ulong address) => _bytes[(int)address];
        public override ulong GetRva(ulong pointer) => pointer - 0x1000_0000;
        public override ReadOnlySpan<byte> GetRawBinaryContent() => _bytes;
        public override ulong GetVirtualAddressOfExportedFunctionByName(string name) => 0;
        public override ReadOnlySpan<byte> GetEntirePrimaryExecutableSection() => [];
        public override ulong GetVirtualAddressOfPrimaryExecutableSection() => 0;
    }
}
