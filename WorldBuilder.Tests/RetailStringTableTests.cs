using Acme.Dat;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.Tests;

public sealed class RetailStringTableTests {
    const uint Id = 0x23000010;

    // Two rows in file order, including an empty template slot, a surrogate
    // pair, a variable ID and the one-byte variable-name flag.
    static readonly byte[] Fixture = Convert.FromHexString((
        "10000023 01000000 01 02 " +
        "DDCCBBAA 00000000 01000000 03 410042004300 00000000 00 " +
        "07000000 02000023 02000000 00 03 D4003DD80ADE 01000000 01EFCDAB 01")
        .Replace(" ", ""));

    [Fact]
    public void PreservesWireOrderAndTemplateSlotsAcrossEdits() {
        string root = Directory.CreateTempSubdirectory("acme-strings-").FullName;
        try {
            string edited = new('é', 128);
            using (var writer = DefaultDatReaderWriter.CreateEmpty(root)) {
                Assert.True(writer.TryWriteFileBytes(DatArchive.Local, Id, Fixture));
                Assert.True(writer.TryGet<StringTable>(Id, out var table));
                Assert.Equal(Fixture, RetailStringTableCodec.Encode(table));
                Assert.Equal("ABC", table.Strings[0xAABBCCDD].Value);
                Assert.Equal(new[] { "", "Ô\U0001F60A" }, table.Strings[7].Strings);
                table.Strings[7].Strings[1] = edited;
                Assert.True(writer.TrySave(table));
                writer.Flush();
            }
            using var reader = new DefaultDatReaderWriter(root, DatAccessType.Read);
            Assert.True(reader.TryGet<StringTable>(Id, out var saved));
            Assert.Equal(new uint[] { 0xAABBCCDD, 7 }, saved.EntryOrder);
            Assert.Equal(0x23000002u, saved.Strings[7].DataId);
            Assert.Equal(new[] { "", edited }, saved.Strings[7].Strings);
            Assert.Equal(0xABCDEF01u, Assert.Single(saved.Strings[7].Variables));
            Assert.True(saved.Strings[7].IsVarNameTableWorthPacking);
        }
        finally {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(9)]  // entry count
    [InlineData(18)] // string count
    [InlineData(22)] // UTF-16 length
    [InlineData(29)] // variable count
    public void RejectsCountsLargerThanThePayload(int offset) {
        byte[] corrupt = Fixture.ToArray();
        Array.Fill(corrupt, (byte)0xFF, offset, 4);
        Assert.Throws<InvalidDataException>(() => RetailStringTableCodec.Decode(corrupt, Id));
    }

    [ClientDatRoundTripTests.Fixture("ACME_EOR_DAT")]
    public void AllLocalStringTablesRoundTripExactly() {
        string source = System.Environment.GetEnvironmentVariable("ACME_EOR_DAT")!;
        using var reader = new DefaultDatReaderWriter(source, DatAccessType.Read);
        var ids = reader.GetAllIdsOfType<StringTable>().ToArray();
        Assert.Contains(Id, ids);
        foreach (uint id in ids) {
            Assert.True(reader.TryGetFileBytes(DatArchive.Local, id, out var bytes));
            Assert.True(reader.TryGet<StringTable>(id, out var table));
            Assert.True(RetailStringTableCodec.Encode(table).AsSpan().SequenceEqual(bytes),
                $"String table 0x{id:X8} changed.");
        }
    }
}
