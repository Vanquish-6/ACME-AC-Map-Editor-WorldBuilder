using Acme.Dat;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.Tests;

public sealed class SpawnValidationTests : IDisposable {
    const uint Terrain = 0x6080FFFF, Info = 0x6080FFFE, Dungeon = 0x608001AD;
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("acme-spawn-validation-");
    readonly List<string> errors = [];
    readonly List<string> warnings = [];
    readonly List<uint> inherited = [];

    [Fact]
    public void StandaloneValidationRejectsAbsentDungeon() {
        Validate([Dungeon], [Terrain], null);
        Assert.Contains(errors, m => m.Contains("LandBlockInfo"));
        Assert.Contains(warnings, m => m.Contains("EnvCell"));
        Assert.Empty(inherited);
    }

    [Fact]
    public void SameGapWithIdenticalCharGenIsReportedByCellId() {
        Validate([Dungeon], [Terrain], [Terrain]);
        Assert.Empty(errors);
        Assert.Equal(Dungeon, Assert.Single(inherited));
        Assert.Contains(Dungeon.ToString("X8"), Assert.Single(warnings));
    }

    [Fact]
    public void ChangedCharGenCannotInheritEvenWithSameStartingCell() {
        Validate([Dungeon], [Terrain], [Terrain], renameArea: true);
        Assert.Contains(errors, m => m.Contains("LandBlockInfo"));
        Assert.Empty(inherited);
    }

    [Fact]
    public void EqualTotalsCannotHideDifferentMissingDungeonIds() {
        const uint otherTerrain = 0x6081FFFF, otherInfo = 0x6081FFFE, otherCell = 0x608101AD;
        Validate([Dungeon, otherCell], [Terrain, otherTerrain, otherInfo, otherCell],
            [Terrain, otherTerrain, Info, Dungeon]);
        Assert.Contains(errors, m => m.Contains(Dungeon.ToString("X8")));
        Assert.Contains(errors, m => m.Contains("LandBlockInfo"));
        Assert.Empty(inherited);
    }

    [Fact]
    public void RemovingOnlyEnvCellIsFatalEvenWhenInfoSurvives() {
        Validate([Dungeon], [Terrain, Info], [Terrain, Info, Dungeon]);
        Assert.Contains(errors, m => m.Contains("EnvCell") && m.Contains(Dungeon.ToString("X8")));
        Assert.Empty(inherited);
    }

    [Fact]
    public void RemovingOnlyInfoIsFatalEvenWhenEnvCellSurvives() {
        Validate([Dungeon], [Terrain, Dungeon], [Terrain, Info, Dungeon]);
        Assert.Contains(errors, m => m.Contains("LandBlockInfo"));
        Assert.Empty(inherited);
    }

    [Fact]
    public void MissingTerrainCannotBeInherited() {
        Validate([Dungeon], [], [Terrain]);
        Assert.Contains(errors, m => m.Contains("landblock(s) missing"));
        Assert.Empty(inherited);
    }

    [Theory]
    [InlineData(0x60800000u)]
    [InlineData(0x60800041u)]
    [InlineData(0x608000FFu)]
    public void ReservedCellCannotBeInherited(uint cell) {
        Validate([cell], [Terrain], [Terrain]);
        Assert.Contains(errors, m => m.Contains("LandBlockInfo"));
        Assert.Empty(inherited);
    }

    [Fact]
    public void OutdoorStartsAllowMissingInfoWithoutInheritance() {
        Validate([0x60800001, 0x60800040], [Terrain], [Terrain]);
        Assert.Empty(errors);
        Assert.Empty(inherited);
        Assert.Contains("2 outdoor", Assert.Single(warnings));
    }

    void Validate(uint[] starts, uint[] exportedIds, uint[]? sourceIds, bool renameArea = false) {
        using var source = sourceIds == null ? null : Open("source", starts, sourceIds, "Start");
        using var reader = Open("export", starts, exportedIds, renameArea ? "Other" : "Start");
        Assert.True(reader.TryGet<CharGen>(LegacyDatCharGenMapper.CharGenId, out var charGen));
        RetailClientDatExportValidator.ValidateCharGenSpawnReadiness(reader, charGen, source, errors, warnings, inherited);
    }

    DefaultDatReaderWriter Open(string name, uint[] starts, uint[] ids, string areaName) {
        string path = root.CreateSubdirectory(name).FullName;
        var area = new StartArea { Name = areaName };
        foreach (uint cell in starts) area.Locations.Add(new() { CellId = cell });
        var charGen = new CharGen { Header = [2, 0, 0, 0x0E, 0, 0, 0, 0], StartingAreas = [area] };
        using (var writer = DefaultDatReaderWriter.CreateEmpty(path)) {
            Assert.True(writer.TryWriteFileBytes(DatArchive.Portal, LegacyDatCharGenMapper.CharGenId, DatNativeRecords.Pack(charGen), 1));
            // The validator checks catalog membership for terrain, info and EnvCell records.
            foreach (uint id in ids)
                Assert.True(writer.TryWriteFileBytes(DatArchive.Cell, id, BitConverter.GetBytes(id), 1));
            writer.Flush();
        }
        return new DefaultDatReaderWriter(path, DatAccessType.Read);
    }

    public void Dispose() => root.Delete(recursive: true);
}
