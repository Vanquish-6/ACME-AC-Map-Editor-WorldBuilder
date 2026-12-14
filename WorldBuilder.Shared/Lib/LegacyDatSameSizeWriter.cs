using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Acme.Dat;

namespace WorldBuilder.Shared.Lib;

/// <summary>
/// Writes legacy export copies. DM portal and cell edits are staged until
/// <see cref="Flush"/>. Older directory layouts only support same-size edits.
/// </summary>
public sealed class LegacyDatSameSizeWriter : IDatReaderWriter {
    readonly Dictionary<DatArchive, LegacyDatDatabase> _databases = new();
    readonly List<string> _failures = new();
    readonly Dictionary<DatArchive, Dictionary<uint, byte[]>> _patches = new();

    public DatProjectMode Mode => DatProjectMode.LegacyPreTod;
    public bool CanWrite => true;
    public string CacheNamespace { get; }
    public string DatDirectory { get; }
    public DatCatalogTree Tree => new DatArchiveSession(this, DatArchive.Portal).Tree;
    public DatIterationInfo Iteration => new DatArchiveSession(this, DatArchive.Portal).Iteration;
    public IDatReaderWriter Dats => this;
    public IReadOnlyList<string> Failures => _failures;

    public LegacyDatSameSizeWriter(string datDirectory) {
        ArgumentException.ThrowIfNullOrWhiteSpace(datDirectory);
        DatDirectory = Path.GetFullPath(datDirectory);
        CacheNamespace = DatCacheNamespace.FromDatDirectory(DatDirectory, Mode);
        try {
            Open(DatArchive.Cell, "cell.dat", isCellDatabase: true);
            Open(DatArchive.Portal, "portal.dat", isCellDatabase: false);
            string language = Path.Combine(DatDirectory, "language.dat");
            if (File.Exists(language)) {
                Open(DatArchive.Local, "language.dat", isCellDatabase: false);
            }
        }
        catch {
            Dispose();
            throw;
        }
    }

    public bool ContainsFile(DatArchive archive, uint id) =>
        (_patches.TryGetValue(archive, out var patches) && patches.ContainsKey(id))
        || (_databases.TryGetValue(archive, out var database) && database.FileIds.Contains(id));

    public uint[] ListFileIds(DatArchive archive) =>
        _databases.TryGetValue(archive, out var database)
            ? _patches.TryGetValue(archive, out var patches)
                ? database.FileIds.Union(patches.Keys).ToArray()
                : database.FileIds.ToArray()
            : Array.Empty<uint>();

    public bool TryGetFileBytes(DatArchive archive, uint id, out byte[]? bytes) {
        if (_patches.TryGetValue(archive, out var patches) && patches.TryGetValue(id, out var pending)) {
            bytes = (byte[])pending.Clone();
            return true;
        }
        bytes = null;
        return _databases.TryGetValue(archive, out var database) && database.TryReadFileBytes(id, out bytes);
    }

    public bool TryWriteFileBytes(DatArchive archive, uint id, byte[] bytes, int iteration = 0) {
        _ = iteration;
        if (!_databases.TryGetValue(archive, out var database)) {
            Fail($"0x{id:X8} cannot be written. This legacy export has no {ArchiveFileName(archive)}.");
            return false;
        }

        if (database.Version != LegacyDatVersion.DarkMajesty) {
            Fail($"0x{id:X8} cannot be written. {ArchiveFileName(archive)} is not a Dark Majesty archive.");
            return false;
        }
        if (_patches.TryGetValue(archive, out var patches)) {
            patches[id] = (byte[])bytes.Clone();
            return true;
        }

        if (!database.TryOverwriteSameSize(id, bytes)) {
            Fail($"0x{id:X8} was not replaced in {ArchiveFileName(archive)}. Legacy export only replaces an existing record of the same size ({bytes.Length} bytes).");
            return false;
        }

        return true;
    }

    public int GetIteration(DatArchive archive) =>
        _databases.TryGetValue(archive, out var database) ? database.Iteration : 0;

    public void SetIteration(DatArchive archive, int iteration) {
        _ = archive;
        _ = iteration;
    }

    public void ResetTree(DatArchive archive) {
        _ = archive;
    }

    public LandBlock[] ReadLandblocks() {
        var blocks = new List<LandBlock>();
        foreach (uint id in ListFileIds(DatArchive.Cell)) {
            if ((id & 0xFFFF) == 0xFFFF && TryGetLandblock(id, out var block)) {
                blocks.Add(block);
            }
        }

        return blocks.ToArray();
    }

    public void Flush() {
        foreach (var (archive, patches) in _patches) {
            if (patches.Count > 0) Commit(archive, patches);
        }
    }

    void Commit(DatArchive archive, Dictionary<uint, byte[]> patches) {
        string name = ArchiveFileName(archive);
        _databases[archive].Dispose();
        _databases.Remove(archive);
        try {
            LegacyDatArchiveRewriter.Apply(Path.Combine(DatDirectory, name), patches);
            patches.Clear();
        }
        catch (Exception ex) {
            Fail($"{name} records could not be committed: {ex.Message}");
            throw;
        }
        finally {
            Open(archive, name, isCellDatabase: archive == DatArchive.Cell);
        }
    }

    public bool TryGetLandblock(uint id, out LandBlock file) {
        file = null!;
        if (!TryGetFileBytes(DatArchive.Cell, id, out byte[]? bytes) || bytes == null) {
            return false;
        }

        return LegacyDatDecoders.TryDecodeLandBlock(bytes, LegacyDatVersion.DarkMajesty, 0, out file!) && file != null;
    }

    public bool TrySaveLandblock(LandBlock file, int iteration = 0) {
        _ = iteration;
        if (!DatRecordTable.LandBlock.Matches(file.Id)) {
            Fail($"LandBlock 0x{file.Id:X8} must end in FFFF.");
            return false;
        }
        if (!TryGetFileBytes(DatArchive.Cell, file.Id, out byte[]? original) || original == null) {
            if (!_patches.ContainsKey(DatArchive.Cell)) {
                Fail($"LandBlock 0x{file.Id:X8} cannot be added in this older cell.dat format.");
                return false;
            }
            original = new byte[252];
            BinaryPrimitives.WriteUInt32LittleEndian(original, file.Id);
            original[251] = file.Padding;
            // The dungeon editor supplies an empty terrain stub for indoor-only blocks.
            if (file.Terrain.Length == 0 && file.Height.Length == 0) {
                file = new LandBlock { Id = file.Id, HasObjects = file.HasObjects, Terrain = new ushort[81], Height = new byte[81] };
            }
        }

        if (!LegacyLandBlockPatch.TryApply(original, file, out byte[]? patched) || patched == null) {
            Fail($"LandBlock 0x{file.Id:X8} could not be updated in place.");
            return false;
        }

        return TryWriteFileBytes(DatArchive.Cell, file.Id, patched);
    }

    public bool TryGet<T>(uint id, [MaybeNullWhen(false)] out T file) where T : class, IDatRecord, new() {
        file = default;
        if (typeof(T) == typeof(Region)) {
            uint actualId = LegacyDatDecoders.ResolveRegionFileId(id);
            if (TryDecodeRecord(actualId, out file) && file is Region region) {
                region.Id = id;
                return true;
            }

            file = (T)(object)LegacyDatDecoders.CreateFallbackRegion(id);
            return true;
        }

        if (typeof(T) == typeof(Surface)
            && TryGetFileBytes(DatArchive.Portal, id, out byte[]? surfaceBytes)
            && surfaceBytes != null
            && LegacyDatDecoders.TryDecodeLegacySurface(surfaceBytes, out Surface? legacySurface)
            && legacySurface != null) {
            file = (T)(object)legacySurface;
            return true;
        }

        if (typeof(T) == typeof(GfxObj)
            && TryGetFileBytes(DatArchive.Portal, id, out var meshBytes)
            && meshBytes != null
            && LegacyDatDecoders.TryDecodeGfxObj(meshBytes, LegacyDatVersion.DarkMajesty, out var mesh)) {
            file = (T)(object)mesh;
            return true;
        }

        if (typeof(T) == typeof(Palette)
            && TryGetFileBytes(DatArchive.Portal, id, out byte[]? paletteBytes)
            && paletteBytes != null
            && LegacyDatDecoders.TryDecodeLegacyPalette(paletteBytes, out Palette? legacyPalette)
            && legacyPalette != null) {
            file = (T)(object)legacyPalette;
            return true;
        }

        if (typeof(T) == typeof(EnvCell)) {
            if (!TryGetFileBytes(DatArchive.Cell, id, out byte[]? cellBytes) || cellBytes == null
                || !LegacyDatDecoders.TryDecodeCellById(id, cellBytes, out var legacyCell)) return false;
            file = (T)(object)legacyCell;
            return true;
        }

        return TryDecodeRecord(id, out file);
    }

    public bool TrySave<T>(T file, int? iteration = 0) where T : class, IDatRecord, new() {
        _ = iteration;
        if (file is LandBlock landBlock) {
            return TrySaveLandblock(landBlock);
        }

        if (file is EnvCell or LandBlockInfo && _patches.ContainsKey(DatArchive.Cell)) {
            return TrySaveCellRecord(file);
        }

        if (file is GfxObj gfx) {
            TryGetFileBytes(DatArchive.Portal, gfx.Id, out var existing);
            if (!LegacyModelWriter.TryEncodeGfxObj(gfx, out var bytes, out var error)) {
                // A malformed donor may remain untouched. Never publish newly
                // encoded invalid data or silently ignore a change to it.
                if (existing != null && LegacyModelWriter.IsUneditedDonor(existing, gfx)) return true;
                Fail($"GfxObj 0x{gfx.Id:X8} could not be encoded: {error}");
                return false;
            }
            // Imported geometry needs a new drawing tree. Repainting an
            // existing mesh must leave its original DM trees and ordering intact.
            if (existing != null && LegacyModelWriter.TryPatchSurfaceIds(existing, gfx, bytes)) {
                bytes = existing;
            }
            return TryWriteFileBytes(DatArchive.Portal, gfx.Id, bytes);
        }
        if (file is Setup setup) {
            if (!LegacyModelWriter.TryEncodeSetup(setup, out var bytes, out var error)) {
                Fail($"Setup 0x{setup.Id:X8} could not be encoded: {error}");
                return false;
            }
            return TryWriteFileBytes(DatArchive.Portal, setup.Id, bytes);
        }

        // Animation (0x03) and MotionTable (0x09) use the shared native DM
        // grammar and can be authored as new portal records. The portal writer
        // batches these bytes into LegacyDatArchiveRewriter on Flush(), so no
        // same-size/source-record requirement applies to custom IDs.
        if (file is Animation animation) {
            if (!DatRecordTable.Animation.Matches(animation.Id)) {
                Fail($"Animation 0x{animation.Id:X8} requires a 0x03 record ID.");
                return false;
            }
            try {
                return TryWriteFileBytes(DatArchive.Portal, animation.Id, DatNativeRecords.Pack(animation));
            }
            catch (Exception ex) {
                Fail($"Animation 0x{animation.Id:X8} could not be encoded: {ex.Message}");
                return false;
            }
        }
        if (file is MotionTable motionTable) {
            if (!DatRecordTable.MotionTable.Matches(motionTable.Id)) {
                Fail($"MotionTable 0x{motionTable.Id:X8} requires a 0x09 record ID.");
                return false;
            }
            try {
                var motionBytes = DatNativeRecords.Pack(motionTable);
                if (TryGetFileBytes(DatArchive.Portal, motionTable.Id, out var source) && source != null)
                    motionBytes = MotionTableExport.PreserveOrder(source, motionTable, motionBytes);
                return TryWriteFileBytes(DatArchive.Portal, motionTable.Id, motionBytes);
            }
            catch (Exception ex) {
                Fail($"MotionTable 0x{motionTable.Id:X8} could not be encoded: {ex.Message}");
                return false;
            }
        }

        if (!DatRecordTable.TryGet(typeof(T), out var info)) {
            Fail($"{typeof(T).Name} cannot be written into a legacy DAT.");
            return false;
        }

        uint id = GetRecordId(file);
        if (!TryGetFileBytes(info.Archive, id, out byte[]? original) || original == null) {
            Fail($"{typeof(T).Name} 0x{id:X8} is not in {ArchiveFileName(info.Archive)}. Legacy export cannot add a new record.");
            return false;
        }

        byte[] encoded;
        try {
            if (CodecRoundTrips<T>(info.Kind, original)) {
                encoded = AethDatNative.EncodeStatic((uint)info.Kind, file);
            }
            else if (file is EnvCell envCell
                && LegacyDatDecoders.TryDecodeLegacyEnvCell(original, out _)
                && LegacyEnvCellRoundTrips(original)) {
                encoded = LegacyDatDecoders.EncodeLegacyEnvCell(envCell);
            }
            else {
                Fail($"{typeof(T).Name} 0x{id:X8} is stored in legacy format and was left unchanged.");
                return false;
            }
        }
        catch (Exception ex) {
            Fail($"{typeof(T).Name} 0x{id:X8} could not be encoded: {ex.Message}");
            return false;
        }

        if (encoded.Length != original.Length) {
            Fail($"{typeof(T).Name} 0x{id:X8} would change from {original.Length} bytes to {encoded.Length}. Legacy export keeps each record's original size.");
            return false;
        }

        return TryWriteFileBytes(info.Archive, id, encoded);
    }

    public IEnumerable<uint> GetAllIdsOfType<T>() where T : class, IDatRecord, new() {
        if (!DatRecordTable.TryGet(typeof(T), out var info)) {
            return Array.Empty<uint>();
        }

        return DatRecordTable.FilterIds(typeof(T), ListFileIds(info.Archive));
    }

    public void Dispose() {
        foreach (var database in _databases.Values) {
            database.Dispose();
        }

        _databases.Clear();
        _patches.Clear();
    }

    void Open(DatArchive archive, string fileName, bool isCellDatabase) {
        string path = Path.Combine(DatDirectory, fileName);
        if (!File.Exists(path)) {
            throw new FileNotFoundException($"Legacy DAT export requires {fileName}.", path);
        }

        var database = new LegacyDatDatabase(path, isCellDatabase, writable: true);
        _databases[archive] = database;
        if (database.Version == LegacyDatVersion.DarkMajesty && database.Iteration > 8
            && ((archive == DatArchive.Portal && database.BlockSize == 1024)
                || (archive == DatArchive.Cell && database.BlockSize == 256))) {
            // Reopening after a commit must retain pending bytes if publication failed.
            if (!_patches.ContainsKey(archive)) _patches.Add(archive, new());
        }
    }

    bool TrySaveCellRecord(IDatRecord record) {
        uint id = GetRecordId(record);
        try {
            TryGetFileBytes(DatArchive.Cell, id, out var original);
            byte[] encoded;
            if (record is EnvCell cell) {
                if (original != null && (original.Length < 8
                    || BinaryPrimitives.ReadUInt32LittleEndian(original.AsSpan(4)) != id
                    || !LegacyEnvCellRoundTrips(original)))
                    throw new InvalidDataException("The original cell cannot be reproduced in DM format.");
                encoded = LegacyDatDecoders.EncodeLegacyEnvCell(cell);
                if (!LegacyEnvCellRoundTrips(encoded))
                    throw new InvalidDataException("The edited cell failed DM read-back.");
            }
            else {
                var info = (LandBlockInfo)record;
                if (!DatRecordTable.LandBlockInfo.Matches(id) || info.NumCells > 0xFEFE)
                    throw new InvalidDataException("The landblock info ID or cell count is out of range.");
                if (original != null && (original.Length < 4
                    || BinaryPrimitives.ReadUInt32LittleEndian(original) != id
                    || !CodecRoundTrips<LandBlockInfo>(DatKind.LandBlockInfo, original)))
                    throw new InvalidDataException("The original landblock info cannot be reproduced safely.");
                encoded = DatNativeRecords.Pack(info);
                if (!CodecRoundTrips<LandBlockInfo>(DatKind.LandBlockInfo, encoded))
                    throw new InvalidDataException("The edited landblock info failed read-back.");
                // A few original archives include dormant non-empty LBIs.
                // Re-saving an untouched LBI must not activate its terrain.
                if (original != null && original.AsSpan().SequenceEqual(encoded)) return true;
                // Publishing new objects or interiors requires setting the terrain
                // header's has-objects bit or the client will skip the entire LBI.
                if (info.NumCells != 0 || info.Buildings.Count != 0 || info.Objects.Count != 0) {
                    uint terrainId = id | 1u;
                    if (!TryGetLandblock(terrainId, out var terrain))
                        throw new InvalidDataException($"Missing terrain 0x{terrainId:X8}.");
                    if (!terrain.HasObjects) {
                        terrain.HasObjects = true;
                        if (!TrySaveLandblock(terrain)) return false;
                    }
                }
            }
            return TryWriteFileBytes(DatArchive.Cell, id, encoded);
        }
        catch (Exception ex) {
            Fail($"{record.GetType().Name} 0x{id:X8} could not be written into cell.dat: {ex.Message}");
            return false;
        }
    }

    bool TryDecodeRecord<T>(uint id, [MaybeNullWhen(false)] out T file) where T : class, IDatRecord, new() {
        file = default;
        if (!DatRecordTable.TryGet(typeof(T), out var info)) {
            return false;
        }

        uint[] ids = typeof(T) == typeof(Region) && id == 0x13000000u ? new[] { id, 0x130F0000u } : new[] { id };
        foreach (uint tryId in ids) {
            if (!TryGetFileBytes(info.Archive, tryId, out byte[]? bytes) || bytes == null) {
                continue;
            }

            try {
                file = AethDatNative.DecodeStatic<T>((uint)info.Kind, bytes);
                return file != null;
            }
            catch {
                file = default;
            }
        }

        return false;
    }

    static bool CodecRoundTrips<T>(DatKind kind, byte[] original) where T : class, IDatRecord, new() {
        try {
            T decoded = AethDatNative.DecodeStatic<T>((uint)kind, original);
            byte[] encoded = AethDatNative.EncodeStatic((uint)kind, decoded);
            return encoded.AsSpan().SequenceEqual(original);
        }
        catch {
            return false;
        }
    }

    static bool LegacyEnvCellRoundTrips(byte[] original) {
        if (!LegacyDatDecoders.TryDecodeLegacyEnvCell(original, out EnvCell? cell) || cell == null) {
            return false;
        }

        try {
            return LegacyDatDecoders.EncodeLegacyEnvCell(cell).AsSpan().SequenceEqual(original);
        }
        catch {
            return false;
        }
    }

    void Fail(string message) => _failures.Add(message);

    static string ArchiveFileName(DatArchive archive) => archive switch {
        DatArchive.Cell => "cell.dat",
        DatArchive.Local => "language.dat",
        DatArchive.Highres => "client_highres.dat",
        _ => "portal.dat",
    };

    static uint GetRecordId(IDatRecord file) => file switch {
        LandBlock lb => lb.Id,
        LandBlockInfo lbi => lbi.Id,
        EnvCell cell => cell.Id,
        Setup setup => setup.Id,
        Animation animation => animation.Id,
        MotionTable motionTable => motionTable.Id,
        Scene scene => scene.Id,
        Palette pal => pal.Id,
        SurfaceTexture st => st.Id,
        RenderTexture rt => rt.Id,
        RenderSurface rs => rs.Id,
        ParticleEmitter pe => pe.Id,
        LayoutDesc layout => layout.Id,
        StringTable strings => strings.Id,
        ClothingTable clothing => clothing.Id,
        PalSet palSet => palSet.Id,
        GfxObj gfx => gfx.Id,
        Acme.Dat.Environment env => env.Id,
        Region region => region.Id,
        Surface s => s.Id,
        ExperienceTable => 0x0E000018,
        SkillTable => 0x0E000004,
        VitalTable => 0x0E000003,
        CharGen => 0x0E000002,
        SpellTable => 0x0E00000E,
        SpellComponentTable => 0x0E00000F,
        _ => throw new NotImplementedException($"No Id on {file.GetType().Name}"),
    };
}

static class LegacyLandBlockPatch {
    const int HeaderSize = 8;
    const int TerrainBytes = 81 * 2;
    const int HeightBytes = 81;

    public static bool TryApply(byte[] original, LandBlock block, out byte[]? patched) {
        patched = null;
        int minimum = HeaderSize + TerrainBytes + HeightBytes;
        if (original.Length < minimum || block.Terrain.Length != 81 || block.Height.Length != 81) {
            return false;
        }

        uint fileId = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(original);
        if (fileId != block.Id) {
            return false;
        }

        patched = (byte[])original.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(patched.AsSpan(4), block.HasObjects ? 1u : 0u);
        for (int i = 0; i < 81; i++) {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(
                patched.AsSpan(HeaderSize + (i * 2)),
                block.Terrain[i]);
        }

        block.Height.AsSpan(0, HeightBytes).CopyTo(patched.AsSpan(HeaderSize + TerrainBytes));
        return true;
    }
}
