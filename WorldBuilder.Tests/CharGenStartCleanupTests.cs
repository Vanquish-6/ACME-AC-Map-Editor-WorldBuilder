using System.Numerics;
using Acme.Dat;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.Tests;

public sealed class CharGenStartCleanupTests : IDisposable {
    const uint Outdoor = 0x40800001, Indoor = 0x40810100, Missing = 0x40810101;
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("acme-start-cleanup-");
    readonly DefaultDatReaderWriter dats;

    public CharGenStartCleanupTests() {
        using (var writer = DefaultDatReaderWriter.CreateEmpty(root.FullName)) {
            foreach (uint block in new uint[] { 0x4080, 0x4081 }) {
                Assert.True(writer.TrySaveLandblock(new LandBlock {
                    Id = (block << 16) | 0xFFFF, HasObjects = block == 0x4081,
                    Height = new byte[81], Terrain = new ushort[81]
                }));
            }
            Assert.True(writer.TrySave(new LandBlockInfo { Id = 0x4081FFFE, NumCells = 2 }));
            Assert.True(writer.TrySave(new EnvCell { Id = Indoor, IdEcho = Indoor, EnvironmentId = 1 }));
            // An existing cell outside the LBI's declared range cannot be used as a replacement.
            Assert.True(writer.TrySave(new EnvCell { Id = Missing + 1, IdEcho = Missing + 1, EnvironmentId = 1 }));
            writer.Flush();
        }
        dats = new DefaultDatReaderWriter(root.FullName, DatAccessType.Read);
    }

    [Fact]
    public void OutdoorCellsUseLocalCoordinatesAndDoNotRequireStaticObjects() {
        Assert.Null(CharGenStartCleanup.Validate(dats, Outdoor, new(0, 23.999f, -1)));
        Assert.Null(CharGenStartCleanup.Validate(dats, 0x4080000A, new(24, 24, 0)));
        Assert.Null(CharGenStartCleanup.Validate(dats, 0x40800040, new(191.9f, 191.9f, 0)));
        Assert.Contains("0x40800009", CharGenStartCleanup.Validate(dats, Outdoor, new(24, 0, 0)));
        Assert.NotNull(CharGenStartCleanup.Validate(dats, Outdoor, new(-0.01f, 1, 0)));
        Assert.NotNull(CharGenStartCleanup.Validate(dats, Outdoor, new(192, 1, 0)));
        Assert.NotNull(CharGenStartCleanup.Validate(dats, Outdoor, new(1, 1, float.NaN)));
    }

    [Fact]
    public void InteriorRequiresReadableTerrainInfoAndCellWithinDeclaredRange() {
        Assert.Null(CharGenStartCleanup.Validate(dats, Indoor, new(12.3199f, -28.482f, 0.005f)));
        Assert.Contains("Landblock", CharGenStartCleanup.Validate(dats, 0x40820100, Vector3.Zero));
        Assert.Contains("LandBlockInfo", CharGenStartCleanup.Validate(dats, 0x40800100, Vector3.Zero));
        Assert.Contains("EnvCell", CharGenStartCleanup.Validate(dats, Missing, Vector3.Zero));
        Assert.Contains("range", CharGenStartCleanup.Validate(dats, Missing + 1, Vector3.Zero));
        Assert.NotNull(CharGenStartCleanup.Validate(dats, Indoor, new(1, float.PositiveInfinity, 0)));
        foreach (uint id in new uint[] { 0x0364, 0x40810000, 0x40810041, 0x4081FFFE, 0x4081FFFF })
            Assert.NotNull(CharGenStartCleanup.Validate(dats, id, Vector3.Zero));
    }

    static CharGen Example(params uint[] cells) => new() {
        StartingAreas = [
            new StartArea { Name = "Keep", Locations = [new() { CellId = Indoor }] },
            new StartArea { Name = "Review", Locations = cells.Select(id => new Position { CellId = id }).ToList() }
        ],
        HeritageGroups = new() {
            [1] = new() { Name = "First", PrimaryStartAreas = [0], SecondaryStartAreas = [1] },
            [2] = new() { Name = "Second", PrimaryStartAreas = [1] }
        }
    };

    [Fact]
    public void RemovalKeepsValidRowsAreaOrderAndHeritageMappings() {
        var cg = Example(Missing, Outdoor, Missing, Indoor);
        var area = cg.StartingAreas[1];
        var keep = new[] { area.Locations[1], area.Locations[3] };
        var preview = CharGenStartCleanup.Inspect(dats, cg, 1);
        Assert.Equal(new[] { "First", "Second" }, preview.Heritages);
        Assert.Equal(new[] { 0, 2 }, preview.Issues.Select(i => i.Index));
        Assert.True(preview.CanRemove);
        Assert.Equal(2, preview.ValidCount);
        Assert.Equal(2, CharGenStartCleanup.Remove(dats, cg, preview));
        Assert.Equal(keep, area.Locations);
        Assert.Equal(new[] { "Keep", "Review" }, cg.StartingAreas.Select(a => a.Name));
        Assert.Equal(1, Assert.Single(cg.HeritageGroups[1].SecondaryStartAreas));
        Assert.Equal(1, Assert.Single(cg.HeritageGroups[2].PrimaryStartAreas));
    }

    [Fact]
    public void EmptyingAnAreaIsBlockedAndReplacementPreservesIndividualHeadings() {
        var cg = Example(Missing, Missing);
        var area = cg.StartingAreas[1];
        area.Locations[1].OrientationArray = [0, 0, 1, 0];
        var preview = CharGenStartCleanup.Inspect(dats, cg, 1);
        Assert.False(preview.CanRemove);
        Assert.Throws<InvalidOperationException>(() => CharGenStartCleanup.Remove(dats, cg, preview));
        Assert.Throws<InvalidOperationException>(() =>
            CharGenStartCleanup.Replace(dats, cg, preview, Missing, Vector3.Zero));
        Assert.All(area.Locations, p => Assert.Equal(Missing, p.CellId));
        var origin = new Vector3(12.3199f, -28.482f, 0.005f);
        Assert.Equal(2, CharGenStartCleanup.Replace(dats, cg, preview, Indoor, origin));
        Assert.All(area.Locations, p => {
            Assert.Equal(Indoor, p.CellId);
            Assert.Equal(origin, p.Frame.Origin);
        });
        Assert.Equal(Quaternion.Identity, area.Locations[0].Frame.Orientation);
        Assert.Equal(new Quaternion(0, 0, 1, 0), area.Locations[1].Frame.Orientation);
        Assert.NotSame(area.Locations[0].OriginArray, area.Locations[1].OriginArray);
        Assert.Empty(CharGenStartCleanup.Inspect(dats, cg, 1).Issues);
    }

    [Fact]
    public void ChangedRowsCannotBeRemovedUsingAnOldPreviewEvenWithTheSameIssueCount() {
        var cg = Example(Outdoor, Missing);
        var preview = CharGenStartCleanup.Inspect(dats, cg, 1);
        cg.StartingAreas[1].Locations[1].OriginArray[1] = 15;
        Assert.Throws<InvalidOperationException>(() => CharGenStartCleanup.Remove(dats, cg, preview));
        Assert.Throws<InvalidOperationException>(() =>
            CharGenStartCleanup.Replace(dats, cg, preview, Indoor, Vector3.Zero));
        Assert.Equal(2, cg.StartingAreas[1].Locations.Count);
        Assert.Equal(Missing, cg.StartingAreas[1].Locations[1].CellId);
    }

    [Fact]
    public void FinalValidationChecksReferencesAndTheStagedWorld() {
        var cg = Example(Indoor);
        Assert.Null(CharGenStartCleanup.CheckForSave(dats, cg));
        var group = cg.HeritageGroups.Values.First();
        group.SecondaryStartAreas.Add(2);
        Assert.Contains("does not exist", CharGenStartCleanup.CheckForSave(dats, cg));
        group.SecondaryStartAreas.RemoveAt(group.SecondaryStartAreas.Count - 1);
        cg.StartingAreas[1].Locations.Clear();
        Assert.Contains("no starting locations", CharGenStartCleanup.CheckForSave(dats, cg));
        cg.StartingAreas[1].Locations.Add(new Position { CellId = Missing });
        Assert.Contains("40810101", CharGenStartCleanup.CheckForSave(dats, cg));
    }

    public void Dispose() {
        dats.Dispose();
        root.Delete(recursive: true);
    }
}
