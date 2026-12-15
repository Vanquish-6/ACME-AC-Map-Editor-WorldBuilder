using Acme.Dat;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.Tests;

public sealed class PortalRootComparisonTests : IDisposable {
    const string Portal = "client_portal.dat";
    readonly DirectoryInfo work = Directory.CreateTempSubdirectory("acme-portal-root-");
    readonly RetailClientDatSpec spec = RetailClientDatSpec.LoadEmbedded();
    readonly List<string> errors = [];
    readonly List<string> warnings = [];
    readonly int original;
    readonly int stock;

    public PortalRootComparisonTests() {
        using (var writer = DefaultDatReaderWriter.CreateEmpty(work.FullName)) {
            Assert.True(writer.TryWriteFileBytes(DatArchive.Portal, 0x06000001, [1, 2, 3, 4], 1));
            writer.Flush();
        }
        original = LegacyDatClientExportFixer.ReadBtreeRoot(Path.Combine(work.FullName, Portal));
        stock = (int)RetailClientDatSpec.ParseHexId(spec.ReferenceSeed!.Fingerprints[Portal].BtreeRoot);
        Assert.True(original > 0);
        Assert.NotEqual(stock, original);
    }

    [Fact]
    public void UnchangedCustomPortalHasNoRootWarning() {
        using var source = new DefaultDatReaderWriter(work.FullName, DatAccessType.Read);
        RetailClientDatExportValidator.ValidatePortalRoot(original, spec, new() { ProjectSource = source }, errors, warnings);
        Assert.Empty(errors);
        Assert.Empty(warnings);
    }

    [Fact]
    public void MovingToStockOffsetStillReportsChangeFromProjectSource() {
        using var source = new DefaultDatReaderWriter(work.FullName, DatAccessType.Read);
        RetailClientDatExportValidator.ValidatePortalRoot(stock, spec, new() { ProjectSource = source }, errors, warnings);
        Assert.Empty(errors);
        string warning = Assert.Single(warnings);
        Assert.Contains($"0x{original:X}", warning);
        Assert.Contains($"0x{stock:X}", warning);
        Assert.Contains("project source", warning);
    }

    [Fact]
    public void StrictOverlayCannotUseProjectSourceToBypassSeed() {
        using var source = new DefaultDatReaderWriter(work.FullName, DatAccessType.Read);
        RetailClientDatExportValidator.ValidatePortalRoot(original, spec,
            new() { ProjectSource = source, RequireOverlayPortalRoot = true }, errors, warnings);
        Assert.Contains("reference seed", Assert.Single(errors));
        Assert.Empty(warnings);
    }

    [Fact]
    public void StandaloneValidationStillReportsNonstandardRoot() {
        RetailClientDatExportValidator.ValidatePortalRoot(original, spec, new(), errors, warnings);
        Assert.Empty(errors);
        Assert.Contains("reference seed", Assert.Single(warnings));
    }

    public void Dispose() => work.Delete(recursive: true);
}
