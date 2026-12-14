using System.Numerics;
using Acme.Dat;
using WorldBuilder.Shared.Lib;

namespace WorldBuilder.Tests;

public class SetupFrameValidationTests {
    // Frame::IsValid (00465bc0) and AFrame::IsValid (00589240)
    // require a unit quaternion within F_EPSILON * 5, rather than merely
    // nonzero components. All four Setup frame-bearing sections use these.
    [Theory]
    [InlineData("holding")]
    [InlineData("connection")]
    [InlineData("placement")]
    [InlineData("light")]
    public void Setup_RejectsNonUnitFrameWithoutChangingSource(string section) {
        foreach (float w in new[] { 0f, .5f, 2f, float.MaxValue, .999f, 1.001f }) {
            var frame = new Frame { Orientation = new Quaternion(0, 0, 0, w) };
            var setup = SetupWithFrame(section, frame);

            Assert.False(LegacyModelWriter.TryEncodeSetup(setup, out var bytes, out var error));
            Assert.Empty(bytes);
            Assert.Contains("quaternion", error, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(w, frame.Orientation.W);
        }
    }

    [Theory]
    [InlineData("holding")]
    [InlineData("connection")]
    [InlineData("placement")]
    [InlineData("light")]
    public void Setup_PreservesClientToleratedRoundingWithoutNormalizing(string section) {
        foreach (float w in new[] { 1f, -1f, .9996f, 1.0004f }) {
            var frame = new Frame {
                Origin = new Vector3(1, -2, 3), Orientation = new Quaternion(0, 0, 0, w),
            };
            var setup = SetupWithFrame(section, frame);

            Assert.True(LegacyModelWriter.TryEncodeSetup(setup, out var bytes, out var error), error);
            Assert.True(DatNativeRecords.TryUnpack<Setup>(bytes, out var decoded));
            var result = section switch {
                "holding" => decoded.HoldingLocations[12].Frame,
                "connection" => decoded.ConnectionPoints[12].Frame,
                "placement" => decoded.PlacementFrames[Placement.Resting].PartFrames[0],
                _ => decoded.Lights[12].ViewSpaceLocation,
            };
            Assert.Equal(frame.Origin, result.Origin);
            Assert.Equal(frame.Orientation, result.Orientation);
            Assert.Equal(w, frame.Orientation.W);
        }
    }

    static Setup SetupWithFrame(string section, Frame frame) {
        var setup = new Setup { Id = 0x02FF1234, NumParts = 1, Parts = [0x01FF1234] };
        switch (section) {
            case "holding":
                setup.HoldingLocations[12] = new SetupLocation { PartId = 0, Frame = frame };
                break;
            case "connection":
                setup.ConnectionPoints[12] = new SetupLocation { PartId = 0, Frame = frame };
                break;
            case "placement":
                setup.PlacementFrames[Placement.Resting] = new SetupPlacement { PartFrames = [frame] };
                break;
            case "light":
                setup.Lights[12] = new LightInfo { ViewSpaceLocation = frame };
                break;
        }
        return setup;
    }
}
