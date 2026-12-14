using Acme.Dat;

namespace WorldBuilder.Shared.Lib;

// Walk the native payload without reserializing property maps, state lists,
// media or child ordering. Unknown schemas leave the entire layout opaque.
internal sealed class RetailLayoutElements(byte[] blob) {
    private int offset;
    private int copied;
    private readonly MemoryStream output = new();

    public static void Hydrate(LayoutDesc layout) {
        var parser = new RetailLayoutElements(layout.ElementsBlob);
        try {
            var elements = parser.Elements(0, null);
            if (parser.offset == layout.ElementsBlob.Length) layout.Elements = elements;
        }
        catch (InvalidDataException) { /* unsupported revision, preserve native bytes */ }
    }

    public static byte[] Encode(LayoutDesc layout) {
        if (layout.Elements.Count == 0) return DatNativeRecords.Pack(layout);
        var parser = new RetailLayoutElements(layout.ElementsBlob);
        parser.Elements(0, layout.Elements);
        if (parser.offset != layout.ElementsBlob.Length) throw new InvalidDataException("Trailing layout bytes.");
        parser.CopyUntil(parser.offset);
        return DatNativeRecords.Pack(new LayoutDesc {
            Id = layout.Id, Width = layout.Width, Height = layout.Height, ElementsBlob = parser.output.ToArray()
        });
    }

    private void CopyUntil(int end) {
        output.Write(blob.AsSpan(copied, end - copied));
        copied = end;
    }

    private void Write(uint value) {
        Span<byte> word = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(word, value);
        output.Write(word);
    }

    private Dictionary<uint, ElementDesc> Elements(int depth, Dictionary<uint, ElementDesc>? edits) {
        Require(depth < 64);
        int count = MapCount();
        Require(edits == null || edits.Count == count);
        var result = new Dictionary<uint, ElementDesc>();
        for (int i = 0; i < count; i++) {
            uint key = Word();
            ElementDesc? edit = null;
            Require(edits == null || edits.TryGetValue(key, out edit));
            var state = State(edit?.StateDesc);
            int start = offset;
            var e = new ElementDesc {
                StateDesc = state, ReadOrder = Word(), ElementId = Word(), Type = Word(),
                BaseElement = Word(), BaseLayoutId = Word(), DefaultState = (UIStateId)Word()
            };
            Require(e.ElementId == key && result.TryAdd(key, e));
            uint flags = (uint)state.IncorporationFlags;
            e.X = Optional(flags, 2);
            e.Y = Optional(flags, 4);
            e.Width = Optional(flags, 8);
            e.Height = Optional(flags, 16);
            e.ZLevel = Optional(flags, 32);
            e.LeftEdge = Word();
            e.TopEdge = Word();
            e.RightEdge = Word();
            e.BottomEdge = Word();
            if (edit != null) {
                Require(edit.ElementId == key);
                uint updated = (uint)edit.StateDesc.IncorporationFlags;
                CopyUntil(start);
                Write(edit.ReadOrder); Write(key); Write(edit.Type);
                Write(edit.BaseElement); Write(edit.BaseLayoutId); Write((uint)edit.DefaultState);
                if ((updated & 2) != 0) Write(edit.X);
                if ((updated & 4) != 0) Write(edit.Y);
                if ((updated & 8) != 0) Write(edit.Width);
                if ((updated & 16) != 0) Write(edit.Height);
                if ((updated & 32) != 0) Write(edit.ZLevel);
                Write(edit.LeftEdge); Write(edit.TopEdge); Write(edit.RightEdge); Write(edit.BottomEdge);
                copied = offset;
            }
            int states = MapCount();
            for (int j = 0; j < states; j++) {
                var id = (UIStateId)Word();
                var value = State(edit?.States.GetValueOrDefault(id));
                Require(value.StateId == (uint)id && e.States.TryAdd(id, value));
            }
            e.Children = Elements(depth + 1, edit?.Children);
        }
        return result;
    }

    private StateDesc State(StateDesc? edit) {
        var state = new StateDesc { StateId = Word(), PassToChildren = Byte() != 0 };
        if (edit != null) {
            CopyUntil(offset);
            Write((uint)edit.IncorporationFlags);
            copied = offset + 4;
        }
        state.IncorporationFlags = (IncorporationFlags)Word();
        int properties = MapCount();
        for (int i = 0; i < properties; i++) Property(0, Word(), state);
        int countOffset = offset;
        int media = Count();
        int mediaStart = offset;
        List<(int Position, MediaDescImage Image)>? replacements = null;
        for (int i = 0; i < media; i++) {
            uint kind = Word();
            Require(kind == Word());
            switch (kind) {
                case 1: Skip(Count() + 1); break;
                case 2: Skip(4); break;
                case 3:
                    Skip(8);
                    uint frames = Word();
                    Require(frames <= (blob.Length - offset) / 4);
                    Skip((int)frames * 4);
                    break;
                case 4 or 11: Skip(12); break;
                case 5:
                    int position = offset;
                    var original = new MediaDescImage { Type = MediaType.Image, File = Word(), DrawMode = (DrawModeType)Word() };
                    if (edit != null) {
                        Require(edit.Media.Count > state.Media.Count && edit.Media[state.Media.Count] is MediaDescImage);
                        var image = (MediaDescImage)edit.Media[state.Media.Count];
                        if (image.File != original.File || image.DrawMode != original.DrawMode)
                            (replacements ??= []).Add((position, image));
                    }
                    state.Media.Add(original);
                    break;
                case 7:
                    Require(edit == null || (edit.Media.Count > state.Media.Count && edit.Media[state.Media.Count] is MediaDescMessage));
                    state.Media.Add(new MediaDescMessage { Type = MediaType.Message, MessageId = Word() });
                    Skip(4);
                    break;
                case 6 or 8 or 9 or 10: Skip(8); break;
                default: throw new InvalidDataException("Unknown layout media type.");
            }
        }
        if (edit == null) return state;
        // The count includes opaque media, which are deliberately absent
        // from the editor list. Only increase it by the appended image count.
        int extra = edit.Media.Count - state.Media.Count;
        Require(extra >= 0);
        if (extra > 0) {
            CopyUntil(countOffset);
            using var writer = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true);
            RetailStringTableCodec.WriteCompressed(writer, checked(media + extra));
            copied = mediaStart;
        }
        if (replacements != null) {
            foreach (var (position, image) in replacements) {
                CopyUntil(position);
                Write(image.File); Write((uint)image.DrawMode);
                copied = position + 8;
            }
        }
        if (extra > 0) {
            CopyUntil(offset);
            for (int i = state.Media.Count; i < edit.Media.Count; i++) {
                if (edit.Media[i] is not MediaDescImage image)
                    throw new InvalidDataException("Only image media can be appended to a layout.");
                Write(5); Write(5); // EOR media discriminator and image type
                Write(image.File); Write((uint)image.DrawMode);
            }
        }
        return state;
    }

    private void Property(int depth, uint? key, StateDesc? state) {
        uint id = Word();
        Require(depth < 32 && (key == null || key == id));
        if (Booleans.Contains(id)) Skip(1);
        else if (Scalars.Contains(id)) Skip(4);
        else if (StringRefs.Contains(id)) {
            Skip(1);
            var value = new StringInfo { StringId = Word(), TableId = Word() };
            Skip(3);
            if (state != null) Require(state.Properties.TryAdd(id, new StringInfoBaseProperty { PropertyKey = id, Value = value }));
        }
        else if (Arrays.Contains(id)) {
            uint n = Word();
            Require(n <= (blob.Length - offset) / 4);
            for (int i = 0; i < n; i++) Property(depth + 1, null, null);
        }
        else if (Structures.Contains(id)) {
            Skip(1);
            int n = Byte();
            for (int i = 0; i < n; i++) Property(depth + 1, Word(), null);
        }
        else throw new InvalidDataException("Unknown layout property.");
    }

    private static void Require(bool valid) {
        if (!valid) throw new InvalidDataException("Invalid or unsupported layout element.");
    }
    private void Skip(int size) {
        Require(size >= 0 && size <= blob.Length - offset);
        offset += size;
    }
    private byte Byte() { Skip(1); return blob[offset - 1]; }
    private uint Word() {
        Skip(4);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(offset - 4));
    }
    private uint Optional(uint flags, uint bit) => (flags & bit) == 0 ? 0 : Word();
    private int MapCount() { Skip(1); return Count(); }
    private int Count() {
        int first = Byte();
        if (first < 128) return first;
        int high = ((first & 63) << 8) | Byte();
        return first < 192 ? high : (high << 16) | Byte() | (Byte() << 8);
    }

    // Wire types from the EOR MasterProperty record (0x39000001). Restrict
    // traversal to known IDs even in standalone client_local archives.
    private static readonly HashSet<uint> Booleans = [
        3, 4, 5, 11, 12, 13, 14, 15, 19, 22, 31, 32, 33, 39, 40, 41, 42, 43, 44, 45, 50, 51, 52, 53, 54, 55, 56,
        57, 58, 59, 64, 65, 66, 67, 68, 69, 70, 75, 76, 81, 83, 89, 90, 91, 92, 97, 103, 104, 106, 112, 115, 116,
        117, 118, 121, 122, 123, 124, 126, 127, 130, 131, 141, 146, 172, 174, 193, 203, 204, 208, 209, 225, 226,
        228, 232, 233, 234, 235, 236, 237, 238, 239, 241, 242, 243, 247, 250, 251, 252, 255, 256, 260, 263, 264,
        265, 266, 267, 268, 269, 280, 281, 282, 286, 287, 289, 290, 291, 292, 293, 300, 301, 306, 307,
        0x10000011, 0x10000012, 0x10000013, 0x10000014, 0x10000016, 0x10000017, 0x10000049, 0x10000052,
        0x10000053, 0x10000054, 0x1000005c, 0x1000005d, 0x1000008a
    ];
    private static readonly HashSet<uint> Scalars = [
        1, 2, 6, 7, 8, 9, 10, 16, 17, 18, 20, 21, 24, 25, 30, 34, 35, 36, 37, 38, 48, 49, 60, 61, 62, 63, 71, 72,
        74, 77, 78, 80, 82, 84, 85, 87, 88, 93, 94, 95, 96, 98, 99, 102, 105, 107, 108, 110, 111, 113, 114, 119,
        120, 125, 128, 129, 132, 133, 134, 135, 136, 137, 138, 139, 140, 142, 158, 164, 171, 175, 176, 177, 195,
        198, 205, 214, 215, 216, 217, 218, 219, 221, 227, 230, 231, 240, 245, 246, 248, 249, 253, 254, 257, 258,
        259, 261, 262, 270, 271, 272, 273, 274, 275, 276, 277, 278, 279, 283, 284, 285, 288, 294, 295, 296, 297,
        298, 299, 302, 304, 305, 0x10000001, 0x10000002, 0x10000003, 0x10000004, 0x10000007, 0x10000008,
        0x10000009, 0x1000000a, 0x1000000b, 0x1000000c, 0x1000000d, 0x1000000e, 0x1000000f, 0x10000010,
        0x10000015, 0x10000018, 0x10000019, 0x1000001a, 0x1000001b, 0x1000001c, 0x1000001d, 0x1000001e,
        0x1000001f, 0x10000022, 0x10000025, 0x10000026, 0x10000027, 0x10000028, 0x10000029, 0x1000002a,
        0x1000002c, 0x1000002d, 0x1000002f, 0x10000030, 0x10000031, 0x10000032, 0x10000033, 0x10000034,
        0x10000035, 0x10000036, 0x10000037, 0x10000038, 0x10000039, 0x1000003a, 0x1000003b, 0x1000003c,
        0x1000003d, 0x1000003e, 0x1000003f, 0x10000040, 0x10000041, 0x10000044, 0x10000048, 0x1000004c,
        0x1000004d, 0x1000004e, 0x1000004f, 0x10000050, 0x10000051, 0x10000057, 0x10000059, 0x1000005a,
        0x1000005b, 0x10000064, 0x10000065, 0x10000067, 0x10000068, 0x1000007e, 0x10000080, 0x10000081,
        0x10000082, 0x10000083, 0x10000084, 0x10000085, 0x10000086, 0x10000087, 0x10000088, 0x10000089,
        0x1000008e, 0x1000008f
    ];
    private static readonly HashSet<uint> StringRefs = [
        23, 73, 144, 145, 149, 151, 154, 155, 161, 162, 167, 168, 169, 197, 199, 212, 213, 0x10000023,
        0x10000024, 0x1000008d
    ];
    private static readonly HashSet<uint> Arrays = [
        26, 27, 28, 29, 46, 100, 109, 160, 166, 210, 222, 224, 0x10000005, 0x10000006, 0x10000021, 0x1000002b,
        0x10000042, 0x10000043, 0x10000047, 0x1000005e, 0x1000008c
    ];
    private static readonly HashSet<uint> Structures = [
        47, 86, 101, 211, 223, 0x1000002e, 0x1000008b
    ];
}
