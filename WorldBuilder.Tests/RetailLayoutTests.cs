using Acme.Dat;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.Tests;

public sealed class RetailLayoutTests {
    [Fact]
    public void TruncatedElementTreeRemainsOpaqueAndUnchanged() {
        var original = new LayoutDesc { Id = 0x21000001, Width = 800, Height = 600, ElementsBlob = [1, 1, 2] };
        var copy = LayoutDescBinary.Clone(original, original.Id);
        Assert.Empty(copy.Elements);
        Assert.Equal(original.ElementsBlob, copy.ElementsBlob);
    }

    [ClientDatRoundTripTests.Fixture("ACME_EOR_DAT")]
    public void AllRetailLayoutsPreserveOpaqueFieldsAcrossGeometryEdits() {
        string source = System.Environment.GetEnvironmentVariable("ACME_EOR_DAT")!;
        using var reader = new DefaultDatReaderWriter(source, DatAccessType.Read);
        var ids = reader.GetAllIdsOfType<LayoutDesc>().ToArray();
        Assert.NotEmpty(ids);
        foreach (uint id in ids) {
            Assert.True(reader.TryGetFileBytes(DatArchive.Local, id, out var bytes));
            Assert.True(reader.TryGet<LayoutDesc>(id, out var layout));
            Assert.NotEmpty(layout.Elements);
            Assert.Equal(bytes, LayoutDescBinary.Encode(layout));
            var element = layout.Elements.First().Value;
            var flags = element.StateDesc.IncorporationFlags;
            element.StateDesc.IncorporationFlags |= IncorporationFlags.X | IncorporationFlags.ZLevel;
            element.X ^= 1;
            element.ZLevel ^= 1;
            var edited = LayoutDescBinary.Clone(layout, id);
            var saved = edited.Elements[element.ElementId];
            Assert.Equal(element.X, saved.X);
            Assert.Equal(element.ZLevel, saved.ZLevel);
            saved.StateDesc.IncorporationFlags = flags;
            saved.X ^= 1;
            saved.ZLevel ^= 1;
            Assert.Equal(bytes, LayoutDescBinary.Encode(edited));
            int previousCount = saved.StateDesc.Media.Count;
            saved.StateDesc.Media.Add(new MediaDescImage { File = 0x06000001 });
            var appended = LayoutDescBinary.Clone(edited, id);
            var media = appended.Elements[element.ElementId].StateDesc.Media;
            Assert.Equal(previousCount + 1, media.Count);
            var image = Assert.IsType<MediaDescImage>(media[^1]);
            Assert.Equal(0x06000001u, image.File);
            image.File = 0x06000002;
            var changed = LayoutDescBinary.Clone(appended, id);
            Assert.Equal(0x06000002u, Assert.IsType<MediaDescImage>(changed.Elements[element.ElementId].StateDesc.Media[^1]).File);
        }
    }
}
