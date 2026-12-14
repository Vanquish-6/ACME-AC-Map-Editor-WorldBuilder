using System.Numerics;
using System.Reflection;
using System.Text;
using Acme.Dat;
using Avalonia.Platform.Storage;
using Moq;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using WorldBuilder.Editors.MonsterBuilder;
using WorldBuilder.Lib;
using WorldBuilder.Shared.Lib;
using WorldBuilder.Shared.Lib.MonsterBuilder;

namespace WorldBuilder.App.Tests;

public class MonsterObjPackageExportTests {
    [Fact]
    public void Package_ExportsAsymmetricBgraAndBottomOriginUvsWithoutChangingLegacyExport() {
        var session = Session();
        uint surface = session.AddTexture("test", [0, 0, 255, 255, 0, 255, 0, 255, 255, 0, 0, 128, 255, 255, 255, 0], 2, 2, [], [], []);
        session.PaintParts(surface, [0]);
        string legacy = session.ExportSetupObj();
        var package = MonsterObjPackageExport.Build(session, "Willow dog.obj", (_, _) => null);
        Assert.Equal(legacy, session.ExportSetupObj());
        Assert.Contains("vt 0.1 0.2", legacy);
        Assert.Contains("vt 0.1 0.8", package.ObjText);
        Assert.True(ObjPartImport.UsesBottomOriginTextureV(package.ObjText));
        Assert.Contains("mtllib Willow_dog.mtl", package.ObjText);
        var material = ObjMaterialLibrary.Parse(Encoding.UTF8.GetString(package.Companions["Willow_dog.mtl"])).Values.Single();
        Assert.NotNull(material.DiffuseMap);
        using var image = Image.Load<Rgba32>(package.Companions[material.DiffuseMap!]);
        Assert.Equal(new Rgba32(255, 0, 0, 255), image[0, 0]);
        Assert.Equal(new Rgba32(0, 255, 0, 255), image[1, 0]);
        Assert.Equal(new Rgba32(0, 0, 255, 128), image[0, 1]);
        Assert.Equal(new Rgba32(255, 255, 255, 0), image[1, 1]);
        Assert.Contains("map_d -imfchan a " + material.DiffuseMap, Encoding.UTF8.GetString(package.Companions["Willow_dog.mtl"]));
    }

    [Fact]
    public void SolidSurface_ExportsColourAndMaterialOpacity() {
        var session = Session();
        uint id = session.AddSolidSurface("solid", 0xBF204080, []);
        session.Surfaces[id].Translucency = .25f;
        session.PaintParts(id, [0]);
        var package = MonsterObjPackageExport.Build(session, "solid.obj", (_, _) => null);
        Assert.Equal(0, package.TextureCount);
        Assert.Single(package.Companions);
        var material = ObjMaterialLibrary.Parse(Encoding.UTF8.GetString(package.Companions["solid.mtl"])).Values.Single();
        Assert.Equal(.75f, material.Opacity);
        Assert.Equal(0xBF204080u, material.DiffuseColor);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IndexedImage_UsesSurfacePaletteOverrideAndCorrectNativeOrRetailIndices(bool native) {
        var session = Session();
        uint imageId = native ? 0xF6000001u : 0x06000001u;
        var surface = new Surface { Id = 0x08000001, Type = SurfaceType.Base1ClipMap, OrigTextureId = 0x05000001, OrigPaletteId = 0x04000002 };
        var texture = new SurfaceTexture { Id = surface.OrigTextureId, Textures = [imageId] };
        var image = new RenderSurface { Id = imageId, Format = (uint)PixelFormat.PFID_INDEX16, Width = 2, Height = 2,
            DefaultPaletteId = 0x04000001, SourceData = native ? [0, 0, 1, 0, 8, 0, 255, 0] : [0, 0, 8, 0, 64, 0, 248, 7] };
        var palette = new Palette { Id = surface.OrigPaletteId, Colors = Enumerable.Range(0, 256).Select(i => (uint)(i << 16) | 0x00001122u).ToList() };
        if (!native) for (int i = 0; i < 256; i++) palette.Colors[i] |= 0xFF000000;
        var records = new Dictionary<uint, IDatRecord> { [surface.Id] = surface, [texture.Id] = texture, [image.Id] = image, [palette.Id] = palette };
        var package = MonsterObjPackageExport.Build(session, "indexed.obj", (_, id) => records.GetValueOrDefault(id));
        using var png = Image.Load<Rgba32>(package.Companions["indexed_surface_08000001.png"]);
        Assert.Equal(new Rgba32(0, 0x11, 0x22, 0), png[0, 0]);
        Assert.Equal(new Rgba32(1, 0x11, 0x22, 255), png[1, 0]);
        Assert.Equal(new Rgba32(8, 0x11, 0x22, 255), png[0, 1]);
        Assert.Equal(new Rgba32(255, 0x11, 0x22, 255), png[1, 1]);
    }

    [Fact]
    public void CompanionRename_UpdatesBothMaterialAndImageReferences() {
        var session = Session();
        uint surface = session.AddTexture("skin", [0, 0, 255, 128], 1, 1, [], [], []);
        session.PaintParts(surface, [0]);
        var package = MonsterObjPackageExport.Build(session, "dog.obj", (_, _) => null).WithCompanionSuffix("_unique");
        Assert.Contains("mtllib dog_unique.mtl", package.ObjText);
        string mtl = Encoding.UTF8.GetString(package.Companions["dog_unique.mtl"]);
        var material = ObjMaterialLibrary.Parse(mtl).Values.Single();
        Assert.True(package.Companions.ContainsKey(material.DiffuseMap!));
        Assert.Contains("map_d -imfchan a " + material.DiffuseMap, mtl);
    }

    [Fact]
    public async Task MissingDependency_FailsBeforeOpeningOrReplacingObj() {
        var file = new Mock<IStorageFile>();
        file.SetupGet(item => item.Name).Returns("dog.obj");
        await Assert.ThrowsAsync<InvalidDataException>(() => MonsterObjPackageExport.ExportAsync(Session(), file.Object));
        file.Verify(item => item.GetParentAsync(), Times.Never);
        file.Verify(item => item.OpenWriteAsync(), Times.Never);
    }

    [Fact]
    public async Task WriteAsync_SavesAllReferencedCompanionsBeforeObj() {
        var storage = new StorageFixture();
        await MonsterObjPackageExport.WriteAsync(storage.Obj, TexturedPackage());
        Assert.Equal("dog.obj", storage.Writes.Last());
        Assert.Equal(3, storage.Writes.Count);
        string obj = storage.Text("dog.obj");
        string library = ObjPartImport.ScanMaterials(obj).Libraries.Single();
        Assert.Contains(library, storage.Writes.Take(2));
        var material = ObjMaterialLibrary.Parse(storage.Text(library)).Values.Single();
        Assert.Contains(material.DiffuseMap!, storage.Writes.Take(2));
        using var png = Image.Load<Rgba32>(storage.Files[material.DiffuseMap!].ToArray());
        Assert.Equal(new Rgba32(255, 0, 0, 128), png[0, 0]);
    }

    [Fact]
    public async Task WriteAsync_CompanionFailureLeavesExistingObjUntouched() {
        var storage = new StorageFixture { FailWriteName = "dog.mtl" };
        await Assert.ThrowsAsync<IOException>(() => MonsterObjPackageExport.WriteAsync(storage.Obj, TexturedPackage()));
        Assert.Equal("existing OBJ", storage.Text("dog.obj"));
        Assert.DoesNotContain("dog.obj", storage.Writes);
    }

    [Fact]
    public async Task WriteAsync_RenamesCompanionsRatherThanReplacingExistingFiles() {
        var storage = new StorageFixture();
        storage.Files["dog.mtl"] = StorageFixture.Content("existing material");
        await MonsterObjPackageExport.WriteAsync(storage.Obj, TexturedPackage());
        Assert.Equal("existing material", storage.Text("dog.mtl"));
        string library = ObjPartImport.ScanMaterials(storage.Text("dog.obj")).Libraries.Single();
        Assert.NotEqual("dog.mtl", library);
        var material = ObjMaterialLibrary.Parse(storage.Text(library)).Values.Single();
        Assert.True(storage.Files.ContainsKey(material.DiffuseMap!));
    }

    [Theory]
    [InlineData(PixelFormat.PFID_DXT1, 7)]
    [InlineData(PixelFormat.PFID_DXT3, 15)]
    [InlineData(PixelFormat.PFID_DXT5, 15)]
    [InlineData(PixelFormat.PFID_A8R8G8B8, 3)]
    public void IncompleteImage_FailsRatherThanSilentlyExportingBlack(PixelFormat format, int bytes) {
        var session = Session();
        var surface = new Surface { Id = 0x08000001, Type = SurfaceType.Base1Image, OrigTextureId = 0x05000001 };
        var texture = new SurfaceTexture { Id = surface.OrigTextureId, Textures = [0x06000001] };
        var image = new RenderSurface { Id = 0x06000001, Width = 1, Height = 1, Format = (uint)format, SourceData = new byte[bytes] };
        var records = new Dictionary<uint, IDatRecord> { [surface.Id] = surface, [texture.Id] = texture, [image.Id] = image };
        Assert.Throws<InvalidDataException>(() => MonsterObjPackageExport.Build(session, "broken.obj", (_, id) => records.GetValueOrDefault(id)));
    }

    [Fact]
    public void MaterialImport_SharedImageKeepsTwoDifferentOpacities() {
        string folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ACME-obj-opacity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try {
            using (var png = new Image<Rgba32>(1, 1, new Rgba32(255, 0, 0, 255))) png.SaveAsPng(System.IO.Path.Combine(folder, "shared.png"));
            File.WriteAllText(System.IO.Path.Combine(folder, "dog.mtl"), "newmtl Opaque\nmap_Kd shared.png\nd 1\nnewmtl Faint\nmap_Kd shared.png\nd 0.25\n");
            var vm = new MonsterBuilderViewModel();
            var session = Session();
            typeof(MonsterBuilderViewModel).GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, session);
            var resolve = typeof(MonsterBuilderViewModel).GetMethod("ResolveMaterials", BindingFlags.Instance | BindingFlags.NonPublic,
                null, [typeof(string), typeof(string), typeof(bool)], null)!;
            var result = resolve.Invoke(vm, [System.IO.Path.Combine(folder, "dog.obj"), "mtllib dog.mtl\nusemtl Opaque\nf 1 2 3\nusemtl Faint\nf 1 2 3\n", true])!;
            var map = (Dictionary<string, uint>)result.GetType().GetProperty("Map")!.GetValue(result)!;
            Assert.NotEqual(map["Opaque"], map["Faint"]);
            Assert.Equal(0f, session.Surfaces[map["Opaque"]].Translucency);
            Assert.Equal(.75f, session.Surfaces[map["Faint"]].Translucency);
            Assert.True(session.Surfaces[map["Faint"]].Type.HasFlag(SurfaceType.Translucent));
            Assert.False(session.Surfaces[map["Opaque"]].Type.HasFlag(SurfaceType.Translucent));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    static MonsterSession Session() {
        var setup = new Setup { Id = 0x02000034, NumParts = 1, Parts = [0x01000010] };
        var gfx = new GfxObj { Id = 0x01000010, Surfaces = [0x08000001],
            VertexArray = new VertexArray { VertexType = VertexType.CSWVertexType, Vertices = new Dictionary<ushort, SWVertex> {
                [0] = Vertex(Vector3.Zero, new Vector2(.1f, .2f)), [1] = Vertex(Vector3.UnitX, new Vector2(.8f, .3f)), [2] = Vertex(Vector3.UnitY, new Vector2(.4f, .9f)) } },
            Polygons = new Dictionary<ushort, Polygon> { [0] = GfxObjMesh.Triangle(0, 1, 2, 0) } };
        return MonsterSession.FromRecords(setup, new Dictionary<uint, GfxObj> { [gfx.Id] = gfx });
    }
    static SWVertex Vertex(Vector3 position, Vector2 uv) => new() { Origin = position, Normal = Vector3.UnitZ, UVs = [new Vec2Duv { U = uv.X, V = uv.Y }] };

    static MonsterObjPackage TexturedPackage() {
        var session = Session();
        uint surface = session.AddTexture("skin", [0, 0, 255, 128], 1, 1, [], [], []);
        session.PaintParts(surface, [0]);
        return MonsterObjPackageExport.Build(session, "dog.obj", (_, _) => null);
    }

    sealed class StorageFixture {
        public readonly Dictionary<string, MemoryStream> Files = new(StringComparer.Ordinal);
        public readonly List<string> Writes = [];
        public string? FailWriteName;
        public IStorageFile Obj { get; }
        readonly Mock<IStorageFolder> _folder = new();

        public StorageFixture() {
            Files["dog.obj"] = Content("existing OBJ");
            _folder.Setup(item => item.GetItemsAsync()).Returns(() => Items());
            _folder.Setup(item => item.CreateFileAsync(It.IsAny<string>())).Returns((string name) => {
                Files.TryAdd(name, new MemoryStream());
                return Task.FromResult<IStorageFile?>(File(name));
            });
            Obj = File("dog.obj");
        }
        IStorageFile File(string name) {
            var file = new Mock<IStorageFile>();
            file.SetupGet(item => item.Name).Returns(name);
            file.Setup(item => item.GetParentAsync()).ReturnsAsync(_folder.Object);
            file.Setup(item => item.OpenWriteAsync()).Returns(() => {
                if (name == FailWriteName) throw new IOException("Companion write failed.");
                Writes.Add(name);
                Files[name].Position = 0;
                return Task.FromResult<Stream>(Files[name]);
            });
            return file.Object;
        }
        async IAsyncEnumerable<IStorageItem> Items() {
            await Task.CompletedTask;
            foreach (string name in Files.Keys.ToArray()) yield return File(name);
        }
        public string Text(string name) => Encoding.UTF8.GetString(Files[name].ToArray());
        public static MemoryStream Content(string text) {
            var stream = new MemoryStream();
            stream.Write(Encoding.UTF8.GetBytes(text));
            stream.Position = 0;
            return stream;
        }
    }

}
