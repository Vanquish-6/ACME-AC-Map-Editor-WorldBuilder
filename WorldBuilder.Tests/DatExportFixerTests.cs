using System.Buffers.Binary;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.Tests;

public sealed class DatExportFixerTests : IDisposable {
    const int Sector = 256;
    const int Root = Sector * 4;
    const int Left = Root + Sector * 7;
    const int Right = Left + Sector * 7;
    const int Sentinel = unchecked((int)0xCDCDCDCD);
    readonly string _path = Path.GetTempFileName();

    [Fact]
    public void UnusedLeafAndInternalSlotsDoNotReachPayloadOrModifyValidFiles() {
        var bytes = Catalog();
        // A plausible stale child leads to user data containing a bad continuation pointer.
        int payload = Right + Sector * 7;
        Put(bytes, Root + 4 + 8, payload);
        Put(bytes, Left + 4 + 4, payload);
        Put(bytes, Left + 4 + 8, Sentinel);
        Put(bytes, Right + 4 + 4, Sentinel);
        Put(bytes, payload, 0x6C045800);
        Put(bytes, payload + 4, Sentinel);
        File.WriteAllBytes(_path, bytes);

        Assert.False(DatExportFixer.InspectReadCompatibility(_path).HasIssues);
        Assert.Equal(0, DatExportFixer.CountLeafBranchSentinels(_path));
        DatExportFixer.FixLeafBranchSentinels(_path);
        Assert.Equal(bytes, File.ReadAllBytes(_path));
    }

    [Fact]
    public void RepairsOnlyTheFourByteLeafMarkerOnce() {
        var bytes = Catalog();
        Put(bytes, Left + 4, Sentinel);
        Put(bytes, Left + 8, Sentinel);
        Put(bytes, Left + 12, 0x12345678);
        File.WriteAllBytes(_path, bytes);
        Assert.Equal(1, DatExportFixer.CountLeafBranchSentinels(_path));
        DatExportFixer.FixLeafBranchSentinels(_path);
        Put(bytes, Left + 4, 0);
        Assert.Equal(bytes, File.ReadAllBytes(_path));
        Assert.False(DatExportFixer.InspectReadCompatibility(_path).HasIssues);
        DatExportFixer.FixLeafBranchSentinels(_path);
        Assert.Equal(bytes, File.ReadAllBytes(_path));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(Sentinel)]
    [InlineData(Root)]
    [InlineData(Left)]
    [InlineData(Right + 1)]
    [InlineData(0x6C045800)]
    public void InvalidActiveBranchPreventsAnyRepair(int child) {
        var bytes = Catalog();
        Put(bytes, Root + 8, child);
        Put(bytes, Left + 4, Sentinel);
        AssertRejectedUnchanged(bytes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(Right)]
    [InlineData(Right + 1)]
    [InlineData(Left + Sector)]
    [InlineData(0x6C045800)]
    public void InvalidNodeContinuationCannotExtendFileOrLeavePartialRepair(int continuation) {
        var bytes = Catalog();
        Put(bytes, Left + 4, Sentinel);
        Put(bytes, Right + 4, Sentinel);
        Put(bytes, Right + Sector * 4, continuation);
        AssertRejectedUnchanged(bytes);
    }

    [Fact]
    public void SentinelInFirstSlotOfAnInternalNodeIsAmbiguous() {
        var bytes = Catalog();
        Put(bytes, Root + 4, Sentinel);
        AssertRejectedUnchanged(bytes);
    }

    void AssertRejectedUnchanged(byte[] bytes) {
        File.WriteAllBytes(_path, bytes);
        Assert.True(DatExportFixer.InspectReadCompatibility(_path).HasIssues);
        Assert.Throws<InvalidDataException>(() => DatExportFixer.FixLeafBranchSentinels(_path));
        Assert.Equal(bytes.Length, new FileInfo(_path).Length);
        Assert.Equal(bytes, File.ReadAllBytes(_path));
    }

    static byte[] Catalog() {
        var bytes = new byte[Right + Sector * 8];
        Put(bytes, 320, 0x5442);
        Put(bytes, 324, Sector);
        Put(bytes, 328, bytes.Length);
        Put(bytes, 352, Root);
        foreach (int node in new[] { Root, Left, Right }) {
            for (int i = 0; i < 6; i++) Put(bytes, node + i * Sector, node + (i + 1) * Sector);
            Put(bytes, node + 4 + 62 * 4, 1);
        }
        Put(bytes, Root + 4, Left);
        Put(bytes, Root + 8, Right);
        return bytes;
    }

    static void Put(byte[] bytes, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);
    public void Dispose() => File.Delete(_path);
}
