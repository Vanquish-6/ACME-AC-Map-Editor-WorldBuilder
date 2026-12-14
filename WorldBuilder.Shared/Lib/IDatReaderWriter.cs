using Acme.Dat;

namespace WorldBuilder.Shared.Lib {
    public interface IDatReaderWriter : IDisposable {
        DatProjectMode Mode { get; }
        bool CanWrite { get; }
        string CacheNamespace { get; }
        string DatDirectory { get; }

        bool ContainsFile(DatArchive archive, uint id);
        uint[] ListFileIds(DatArchive archive);
        bool TryGetFileBytes(DatArchive archive, uint id, out byte[]? bytes);
        bool TryWriteFileBytes(DatArchive archive, uint id, byte[] bytes, int iteration = 0);
        int GetIteration(DatArchive archive);
        void SetIteration(DatArchive archive, int iteration);
        void ResetTree(DatArchive archive);
        LandBlock[] ReadLandblocks();
        void Flush();

        bool TryGetLandblock(uint id, out LandBlock file);
        bool TrySaveLandblock(LandBlock file, int iteration = 0);
        bool TryGet<T>(uint id, out T file) where T : class, IDatRecord, new();
        bool TrySave<T>(T file, int? iteration = 0) where T : class, IDatRecord, new();
        IEnumerable<uint> GetAllIdsOfType<T>() where T : class, IDatRecord, new();

        /// <summary>Former DatCollection; this reader itself.</summary>
        IDatReaderWriter Dats { get; }

        DatCatalogTree Tree { get; }
        DatIterationInfo Iteration { get; }

        bool TryGetFileBytes(DatArchive archive, uint id, out byte[]? bytes, bool autoDecompress) {
            _ = autoDecompress;
            return TryGetFileBytes(archive, id, out bytes);
        }

        bool TryGetFileBytes(uint id, out byte[]? bytes, bool autoDecompress = false) =>
            DatByteAccess.Read(this, id, out bytes);

        bool TryWriteFileBytes(DatArchive archive, uint id, byte[] bytes, int length, int iteration) =>
            DatByteAccess.Write(this, archive, id, bytes, length, iteration);

        bool TryWriteFileBytes(uint id, byte[] bytes, int length, int iteration) =>
            DatByteAccess.Write(this, null, id, bytes, length, iteration);
    }

    // A cast to IDatReaderWriter on a concrete implementation dispatches back
    // to that implementation. Keep shared overload logic outside the interface.
    internal static class DatByteAccess {
        static readonly DatArchive[] Archives = [DatArchive.Portal, DatArchive.Cell, DatArchive.Local, DatArchive.Highres];

        internal static bool Read(IDatReaderWriter dats, uint id, out byte[]? bytes) {
            foreach (var archive in Archives)
                if (dats.TryGetFileBytes(archive, id, out bytes) && bytes != null) return true;
            bytes = null;
            return false;
        }

        internal static bool Write(IDatReaderWriter dats, DatArchive? archive, uint id, byte[] bytes, int length, int iteration) {
            if ((uint)length > (uint)bytes.Length) return false;
            if (archive == null) {
                // Numerical IDs overlap between archives. Do not guess when
                // updating an existing item that occurs in multiple catalogs.
                foreach (var candidate in Archives) {
                    if (!dats.ContainsFile(candidate, id)) continue;
                    if (archive.HasValue) return false;
                    archive = candidate;
                }
                archive ??= (id >> 24) switch {
                    0x21 or 0x23 or 0x24 => DatArchive.Local,
                    0x01 or 0x02 or 0x03 or 0x04 or 0x05 or 0x06 or 0x08 or 0x09 or 0x0D or 0x0E
                        or 0x0F or 0x10 or 0x12 or 0x13 or 0x15 or 0x32 => DatArchive.Portal,
                    _ when (id & 0xFFFF) >= 0x100 => DatArchive.Cell,
                    _ => DatArchive.Portal
                };
            }
            return dats.TryWriteFileBytes(archive.Value, id, length == bytes.Length ? bytes : bytes[..length], iteration);
        }
    }
}
