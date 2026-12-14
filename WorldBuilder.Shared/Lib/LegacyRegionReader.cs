using Acme.Dat;
using System.Text;

namespace WorldBuilder.Shared.Lib;

/// <summary>Bounded decoder for the pre-ToD region layout without a sound section.
/// DM sky objects omit the extra particle emitter ID expected by retail.</summary>
internal static class LegacyRegionReader {
    internal static bool TryRead(byte[] data, out Region? region, out bool handled) {
        region = null;
        handled = false;
        var r = new DatBinReader(data);
        uint U() => r.ReadUInt32();
        int Count(int minimumBytes) {
            uint n = U();
            if (n > 65536 || (long)n * minimumBytes > r.Remaining)
                throw new InvalidDataException("Invalid legacy region array size.");
            return (int)n;
        }
        string Text() {
            string value = Encoding.Latin1.GetString(r.ReadBytes(r.ReadUInt16()));
            r.Align(4);
            return value;
        }
        List<uint> Ids() {
            int n = Count(4);
            var values = new List<uint>(n);
            for (int i = 0; i < n; i++) values.Add(U());
            return values;
        }
        try {
            if (data.Length < 1096 || U() is not (0x13000000 or 0x130F0000)) {
                handled = true;
                return false;
            }
            var value = new Region { Id = 0x13000000, RegionNumber = U(), Version = U(), Name = Text() };
            var land = value.LandDefs;
            land.NumBlockLength = U();
            land.NumBlockWidth = U();
            land.SquareLength = r.ReadSingle();
            land.LblockLength = U();
            land.VertexPerCell = U();
            land.MaxObjHeight = r.ReadSingle();
            land.SkyHeight = r.ReadSingle();
            land.RoadWidth = r.ReadSingle();
            land.LandHeightTable = new float[256];
            for (int i = 0; i < 256; i++) land.LandHeightTable[i] = r.ReadSingle();
            var time = value.GameTime;
            time.ZeroTimeOfYear = r.ReadDouble();
            time.ZeroYear = U();
            time.DayLength = r.ReadSingle();
            time.DaysPerYear = U();
            time.YearSpec = Text();
            int n = Count(12);
            for (int i = 0; i < n; i++)
                time.TimesOfDay.Add(new Acme.Dat.TimeOfDay { Start = r.ReadSingle(), IsNight = U() != 0, Name = Text() });
            n = Count(4);
            for (int i = 0; i < n; i++) time.DaysOfWeek.Add(Text());
            n = Count(8);
            for (int i = 0; i < n; i++) time.Seasons.Add(new Season { StartDay = U(), Name = Text() });
            value.PartsMask = U();
            if ((value.PartsMask & ~(PartsMask.HasSkyInfo | PartsMask.HasSceneInfo)) != 0) return false;
            handled = true;
            if ((value.PartsMask & PartsMask.HasSkyInfo) != 0) {
                int start = r.Offset;
                r.ReadBytes(16);
                n = Count(16);
                for (int i = 0; i < n; i++) {
                    r.ReadSingle();
                    Text();
                    r.ReadBytes(32 * Count(32));
                    int times = Count(48);
                    for (int j = 0; j < times; j++) {
                        r.ReadBytes(44);
                        r.ReadBytes(24 * Count(24));
                    }
                }
                value.SkyDescBytes = data[start..r.Offset];
            }
            if ((value.PartsMask & PartsMask.HasSceneInfo) != 0) {
                n = Count(8);
                for (int i = 0; i < n; i++) value.SceneTypes.Add(new() { AmbientSoundTable = U(), Dids = Ids() });
            }
            n = Count(12);
            for (int i = 0; i < n; i++) value.TerrainTypes.Add(new() { Name = Text(), Colour = U(), SceneTypeIndices = Ids() });
            if (U() != 0) return false;
            var textures = new TexMerge { BaseTexSize = U() };
            value.LandSurf = new LandSurf { TexMerge = textures };
            foreach (var maps in new[] { textures.CornerTerrainMaps, textures.SideTerrainMaps }) {
                n = Count(8);
                for (int i = 0; i < n; i++) maps.Add(new TerrainAlphaMap { Tcode = U(), TextureId = U() });
            }
            n = Count(8);
            for (int i = 0; i < n; i++) textures.RoadMaps.Add(new RoadAlphaMap { Rcode = U(), TextureId = U() });
            n = Count(44);
            for (int i = 0; i < n; i++) textures.TerrainDesc.Add(new TMTerrainDesc {
                TerrainType = (TerrainTextureType)U(),
                TerrainTex = new TerrainTex {
                    TextureId = U(), TexTiling = U(), MaxVertBright = U(), MinVertBright = U(),
                    MaxVertSaturate = U(), MinVertSaturate = U(), MaxVertHue = U(), MinVertHue = U(),
                    DetailTexTiling = U(), DetailTextureId = U()
                }
            });
            value.LandSurfSuffix = r.ReadRemaining();
            region = value;
            return true;
        }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or InvalidDataException or OverflowException) {
            return false;
        }
    }
}
