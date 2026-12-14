using Acme.Dat;

namespace WorldBuilder.Shared.Lib {
    /// <summary>Expose supported element fields while retaining the native layout payload.</summary>
    public static class LayoutDescBinary {
        public static LayoutDesc Decode(byte[] bytes) {
            var layout = DatNativeRecords.Unpack<LayoutDesc>(bytes);
            RetailLayoutElements.Hydrate(layout);
            return layout;
        }

        public static byte[] Encode(LayoutDesc layout) => RetailLayoutElements.Encode(layout);

        public static LayoutDesc Clone(LayoutDesc source, uint id) {
            var copy = Decode(Encode(source));
            copy.Id = id;
            return copy;
        }

        public static LayoutDesc Clone(LayoutDesc source, uint id, object? _) => Clone(source, id);
    }
}
