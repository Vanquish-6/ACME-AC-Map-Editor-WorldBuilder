using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.Input;
using DialogHostAvalonia;
using System;
using System.Linq;
using System.IO;
using Acme.Dat;
using WorldBuilder.Shared.Documents;
using System.Threading.Tasks;

namespace WorldBuilder.Editors.Landscape.WorldGen {
    public static class WorldGeneratorDialogService {
        private static readonly (string label, int w, int h)[] SizePresets = {
            ("Small Island (10\u00d710)", 10, 10),
            ("Region (20\u00d720)", 20, 20),
            ("Continent (50\u00d750)", 50, 50),
            ("Large Continent (100\u00d7100)", 100, 100),
            ("Full World (254\u00d7254)", 254, 254),
            ("Custom", 0, 0)
        };

        private const int MapDisplaySize = 300;
        private const int WorldSize = 254;
        private const double MapScale = (double)MapDisplaySize / WorldSize;

        public static async Task<WorldGeneratorResult?> ShowDialog(Region region,
            Func<WorldGeneratorParams, Task<WorldGeneratorResult>> generate, byte[]? minimapHeights = null, string projectDirectory = "") {
            WorldGeneratorParams? result = null;

            int selX = 100, selY = 100, selW = 20, selH = 20;
            bool isFullWorld = false;

            using var mapBitmap = BuildMinimapBitmap(minimapHeights);
            var mapImage = new Image {
                Source = mapBitmap,
                Width = MapDisplaySize,
                Height = MapDisplaySize,
                Stretch = Stretch.Fill
            };
            Canvas.SetLeft(mapImage, 0);
            Canvas.SetTop(mapImage, 0);

            var selectionRect = new Border {
                Background = new SolidColorBrush(Color.FromArgb(45, 80, 160, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(200, 100, 170, 255)),
                BorderThickness = new Thickness(1.5),
                IsHitTestVisible = false,
                CornerRadius = new CornerRadius(1)
            };

            var coordLabel = new TextBlock {
                FontSize = 11, Opacity = 0.7,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var mapCanvas = new Canvas {
                Width = MapDisplaySize,
                Height = MapDisplaySize,
                Background = Brushes.Transparent,
                ClipToBounds = true,
                Cursor = new Cursor(StandardCursorType.Hand)
            };
            mapCanvas.Children.Add(mapImage);
            mapCanvas.Children.Add(selectionRect);

            void UpdateSelectionVisual() {
                if (isFullWorld) {
                    Canvas.SetLeft(selectionRect, 0);
                    Canvas.SetTop(selectionRect, 0);
                    selectionRect.Width = MapDisplaySize;
                    selectionRect.Height = MapDisplaySize;
                    coordLabel.Text = "Full World (254\u00d7254)";
                    return;
                }
                selX = Math.Clamp(selX, 0, Math.Max(WorldSize - selW, 0));
                selY = Math.Clamp(selY, 0, Math.Max(WorldSize - selH, 0));
                Canvas.SetLeft(selectionRect, selX * MapScale);
                Canvas.SetTop(selectionRect, (WorldSize - selY - selH) * MapScale);
                selectionRect.Width = Math.Max(selW * MapScale, 2);
                selectionRect.Height = Math.Max(selH * MapScale, 2);
                coordLabel.Text = $"Landblocks ({selX}, {selY}) to ({selX + selW - 1}, {selY + selH - 1})  \u2014  {selW}\u00d7{selH}";
            }

            bool dragging = false;
            double dragOfsX = 0, dragOfsY = 0;

            mapCanvas.PointerPressed += (s, e) => {
                if (isFullWorld) return;
                var pos = e.GetPosition(mapCanvas);
                double rectL = selX * MapScale;
                double rectT = (WorldSize - selY - selH) * MapScale;
                double rectR = rectL + selW * MapScale;
                double rectB = rectT + selH * MapScale;

                if (pos.X >= rectL && pos.X <= rectR && pos.Y >= rectT && pos.Y <= rectB) {
                    dragOfsX = pos.X - rectL;
                    dragOfsY = pos.Y - rectT;
                } else {
                    int lbX = Math.Clamp((int)(pos.X / MapScale), 0, WorldSize - 1);
                    int lbY = Math.Clamp(WorldSize - 1 - (int)(pos.Y / MapScale), 0, WorldSize - 1);
                    selX = lbX - selW / 2;
                    selY = lbY - selH / 2;
                    UpdateSelectionVisual();
                    dragOfsX = selW * MapScale / 2;
                    dragOfsY = selH * MapScale / 2;
                }
                dragging = true;
                e.Pointer.Capture(mapCanvas);
                e.Handled = true;
            };

            mapCanvas.PointerMoved += (s, e) => {
                if (!dragging || isFullWorld) return;
                var pos = e.GetPosition(mapCanvas);
                selX = (int)((pos.X - dragOfsX) / MapScale);
                int bitmapTopRow = (int)((pos.Y - dragOfsY) / MapScale);
                selY = WorldSize - bitmapTopRow - selH;
                UpdateSelectionVisual();
                e.Handled = true;
            };

            mapCanvas.PointerReleased += (s, e) => {
                if (dragging) {
                    dragging = false;
                    e.Pointer.Capture(null);
                }
            };

            var seedBox = new TextBox { Text = new Random().Next(1, 999999).ToString(), Width = 120, FontSize = 12 };
            var randomizeBtn = new Button {
                Content = "\u21bb", FontSize = 14, Padding = new Thickness(6, 2),
                Command = new RelayCommand(() => seedBox.Text = new Random().Next(1, 999999).ToString())
            };

            var sizePresetCombo = new ComboBox {
                FontSize = 12, Width = 200,
                ItemsSource = Array.ConvertAll(SizePresets, p => p.label),
                SelectedIndex = 1
            };

            var widthBox = new NumericUpDown { Value = 20, Minimum = 2, Maximum = 254, Width = 90, FontSize = 12 };
            var heightBox = new NumericUpDown { Value = 20, Minimum = 2, Maximum = 254, Width = 90, FontSize = 12 };
            var customSizePanel = new StackPanel {
                Spacing = 6, IsVisible = false,
                Children = { MakeRow("Width:", widthBox), MakeRow("Height:", heightBox) }
            };

            widthBox.ValueChanged += (_, _) => {
                if (!isFullWorld) { selW = (int)(widthBox.Value ?? 20); UpdateSelectionVisual(); }
            };
            heightBox.ValueChanged += (_, _) => {
                if (!isFullWorld) { selH = (int)(heightBox.Value ?? 20); UpdateSelectionVisual(); }
            };

            sizePresetCombo.SelectionChanged += (_, _) => {
                int idx = sizePresetCombo.SelectedIndex;
                if (idx < 0 || idx >= SizePresets.Length) return;
                var preset = SizePresets[idx];
                isFullWorld = preset.w == 254;
                customSizePanel.IsVisible = preset.w == 0;
                mapCanvas.Cursor = isFullWorld ? new Cursor(StandardCursorType.Arrow) : new Cursor(StandardCursorType.Hand);

                if (isFullWorld) {
                    selX = 0; selY = 0; selW = 254; selH = 254;
                } else if (preset.w != 0) {
                    int cx = selX + selW / 2;
                    int cy = selY + selH / 2;
                    selW = preset.w;
                    selH = preset.h;
                    selX = cx - selW / 2;
                    selY = cy - selH / 2;
                } else {
                    selW = (int)(widthBox.Value ?? 20);
                    selH = (int)(heightBox.Value ?? 20);
                }
                UpdateSelectionVisual();
            };

            var continentCountBox = new NumericUpDown { Value = 1, Minimum = 0, Maximum = 12, Width = 90, FontSize = 12 };
            var islandCountBox = new NumericUpDown { Value = 0, Minimum = 0, Maximum = 20, Width = 90, FontSize = 12 };
            var landCoverageSlider = new Slider { Minimum = 0, Maximum = 1, Value = 0.5, Width = 180 };
            var roughnessSlider = new Slider { Minimum = 0, Maximum = 1, Value = 0.5, Width = 180 };
            var seaLevelBox = new NumericUpDown { Value = 20, Minimum = 5, Maximum = 50, Width = 90, FontSize = 12 };
            var mountainScaleSlider = new Slider { Minimum = 0.3, Maximum = 2.0, Value = 1.0, Width = 180 };
            var humidity = new Slider { Minimum = -0.5, Maximum = 0.5, Value = 0, Width = 180 };
            var biomeScale = new NumericUpDown { Value = 1, Minimum = 0.25m, Maximum = 4, Increment = 0.25m, Width = 100 };
            var types = BiomePalette.AvailableLandTypes(region);
            var presets = ProjectBiome.Load(projectDirectory, types, out int ignored);
            var preset = new ComboBox { ItemsSource = presets.Select(p => p.Name).ToArray(), SelectedIndex = 0, Width = 200 };
            var choices = new ComboBox[9];
            var customBiomes = new StackPanel { Spacing = 5 };
            for (int i = 0; i < choices.Length; i++) {
                choices[i] = new ComboBox { ItemsSource = types, Width = 190, FontSize = 12 };
                var altitude = i < 3 ? "Lowland" : i < 6 ? "Midland" : "Highland";
                var climate = (i % 3) switch { 0 => "dry", 1 => "normal", _ => "wet" };
                customBiomes.Children.Add(MakeRow($"{altitude} / {climate}", choices[i]));
            }
            void LoadPreset() {
                if (preset.SelectedIndex < 0) return;
                var selected = presets[preset.SelectedIndex];
                var palette = selected.Palette;
                humidity.Value = selected.Humidity;
                biomeScale.Value = selected.Scale;
                int slot = 0;
                foreach (var band in new[] { palette.Lowlands, palette.Midlands, palette.Highlands }) {
                    foreach (var type in new[] { band.Dry, band.Normal, band.Wet })
                        choices[slot++].SelectedIndex = Array.IndexOf(types, type);
                }
            }
            BiomeBand ReadBand(int start) => new(types[choices[start].SelectedIndex],
                types[choices[start + 1].SelectedIndex], types[choices[start + 2].SelectedIndex]);
            preset.SelectionChanged += (_, _) => LoadPreset();
            LoadPreset();
            var name = new TextBox { Watermark = "My biome name", Width = 195, MaxLength = 50 };
            var saved = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12,
                Text = ignored == 0 ? "" : $"Skipped {ignored} damaged or incompatible biome presets." };
            var save = new Button { Content = "Save as new biome", IsEnabled = !string.IsNullOrEmpty(projectDirectory) };
            save.Click += (_, _) => {
                if (choices.Any(c => c.SelectedIndex < 0)) {
                    saved.Text = "Select all nine terrain types before saving.";
                    return;
                }
                try {
                    var item = new ProjectBiome(name.Text?.Trim() ?? "",
                        new BiomePalette(ReadBand(0), ReadBand(3), ReadBand(6)), humidity.Value, biomeScale.Value ?? 1);
                    item.Save(projectDirectory, types);
                    presets.Add(item);
                    preset.ItemsSource = presets.Select(p => p.Name).ToArray();
                    preset.SelectedIndex = presets.Count - 1;
                    name.Text = "";
                    saved.Text = $"Saved {item.Name} in this project. Select it under Starting palette.";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) {
                    saved.Text = ex.Message;
                }
            };
            customBiomes.Children.Add(new StackPanel {
                Orientation = Orientation.Horizontal, Spacing = 6, Children = { name, save }
            });
            customBiomes.Children.Add(saved);
            var townSize = new ComboBox {
                ItemsSource = new[] { "Adapt to terrain", "Hamlets", "Villages", "Towns", "Cities" },
                SelectedIndex = 0, Width = 200
            };
            var spacing = new NumericUpDown { Value = 0, Minimum = 0, Maximum = 254, Width = 90, FontSize = 12 };
            var error = new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap, FontSize = 12 };
            var townCountBox = new NumericUpDown { Value = 5, Minimum = 0, Maximum = 50, Width = 90, FontSize = 12 };
            var roadsCheck = new CheckBox { Content = "Generate roads", IsChecked = true, FontSize = 12 };
            var buildingsCheck = new CheckBox { Content = "Generate buildings", IsChecked = true, FontSize = 12 };
            var retailTownBuildingsCheck = new CheckBox {
                Content = "Only use buildings from existing towns",
                IsChecked = false,
                FontSize = 12,
                Opacity = 0.95
            };
            void SyncRetailCheckEnabled() {
                retailTownBuildingsCheck.IsEnabled = buildingsCheck.IsChecked == true;
                if (!retailTownBuildingsCheck.IsEnabled)
                    retailTownBuildingsCheck.IsChecked = false;
            }
            buildingsCheck.Click += (_, _) => SyncRetailCheckEnabled();
            SyncRetailCheckEnabled();

            UpdateSelectionVisual();

            var mapContainer = new StackPanel {
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = {
                    new TextBlock {
                        Text = "Click or drag to position the region",
                        FontSize = 11, Opacity = 0.5,
                        HorizontalAlignment = HorizontalAlignment.Center
                    },
                    new Border {
                        BorderBrush = new SolidColorBrush(Color.FromArgb(80, 128, 128, 128)),
                        BorderThickness = new Thickness(1),
                        Child = mapCanvas
                    },
                    coordLabel
                }
            };

            var panel = new StackPanel {
                Margin = new Thickness(24),
                Spacing = 10,
                Width = 460,
                Children = {
                    new TextBlock { Text = "Generate World", FontSize = 18, FontWeight = FontWeight.Bold },
                    new TextBlock {
                        Text = "Choose an area and preview the terrain and settlements. Changes apply only after review.",
                        FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap
                    },
                    new Separator { Margin = new Thickness(0, 4) },

                    MakeRow("Seed:", new StackPanel {
                        Orientation = Orientation.Horizontal, Spacing = 4,
                        Children = { seedBox, randomizeBtn }
                    }),
                    MakeRow("Size:", sizePresetCombo),
                    customSizePanel,
                    mapContainer,

                    new Separator { Margin = new Thickness(0, 4) },
                    new TextBlock { Text = "Landmasses", FontSize = 14, FontWeight = FontWeight.SemiBold },
                    MakeRow("Continents:", continentCountBox),
                    MakeRow("Islands:", islandCountBox),
                    MakeRow("Land Coverage:", landCoverageSlider),
                    MakeRow("Roughness:", roughnessSlider),
                    MakeRow("Sea Level:", seaLevelBox),
                    MakeRow("Mountain Scale:", mountainScaleSlider),

                    new Separator { Margin = new Thickness(0, 4) },
                    new TextBlock { Text = "Biomes", FontSize = 14, FontWeight = FontWeight.SemiBold },
                    MakeRow("Starting palette", preset),
                    MakeRow("Dry to wet", humidity),
                    MakeRow("Biome scale", biomeScale),
                    new TextBlock {
                        Text = "Lower scales make smaller patches. Choosing a palette loads its terrain, moisture and scale.",
                        FontSize = 11, Opacity = 0.8, TextWrapping = TextWrapping.Wrap
                    },
                    new Expander { Header = "Customize terrain by height and moisture", Content = customBiomes },

                    new Separator { Margin = new Thickness(0, 4) },
                    new TextBlock { Text = "Civilization", FontSize = 14, FontWeight = FontWeight.SemiBold },
                    MakeRow("Town Count:", townCountBox),
                    MakeRow("Town size", townSize),
                    MakeRow("Min. spacing", spacing),
                    new TextBlock { Text = "Spacing is in landblocks. Use 0 for automatic spacing.", FontSize = 11, Opacity = 0.8 },
                    roadsCheck,
                    buildingsCheck,
                    new TextBlock {
                        Text = "Town buildings come from landblocks with multiple buildings and outdoor objects in the loaded DATs.",
                        FontSize = 10, Opacity = 0.55, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(22, 0, 0, 0)
                    },
                    retailTownBuildingsCheck,

                    new Separator { Margin = new Thickness(0, 4) },
                    error,
                    new StackPanel {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 10,
                        Children = {
                            new Button {
                                Content = "Cancel",
                                Command = new RelayCommand(() => DialogHost.Close("MainDialogHost"))
                            },
                            new Button {
                                Content = "Preview",
                                Command = new RelayCommand(() => {
                                    if (!int.TryParse(seedBox.Text, out int seed) || seed == 0) {
                                        error.Text = "Enter a nonzero integer seed or use the randomize button.";
                                        error.IsVisible = true;
                                        return;
                                    }
                                    if (choices.Any(c => c.SelectedIndex < 0)) {
                                        error.Text = "Select a texture for each biome.";
                                        error.IsVisible = true;
                                        return;
                                    }
                                    result = new WorldGeneratorParams {
                                        Seed = seed,
                                        FullWorld = isFullWorld,
                                        StartX = selX,
                                        StartY = selY,
                                        Width = selW,
                                        Height = selH,
                                        ContinentCount = (int)(continentCountBox.Value ?? 1),
                                        IslandCount = (int)(islandCountBox.Value ?? 0),
                                        LandCoverage = (float)landCoverageSlider.Value,
                                        Roughness = (float)roughnessSlider.Value,
                                        SeaLevelIndex = (int)(seaLevelBox.Value ?? 20),
                                        MountainScale = (float)mountainScaleSlider.Value,
                                        Biomes = new BiomePalette(ReadBand(0), ReadBand(3), ReadBand(6)),
                                        Humidity = (float)humidity.Value,
                                        BiomeScale = (float)(biomeScale.Value ?? 1),
                                        TownSpacing = (float)(spacing.Value ?? 0),
                                        TownSize = townSize.SelectedIndex - 1,
                                        TownCount = (int)(townCountBox.Value ?? 5),
                                        GenerateRoads = roadsCheck.IsChecked == true,
                                        GenerateBuildings = buildingsCheck.IsChecked == true,
                                        RetailTownBuildingsOnly = retailTownBuildingsCheck.IsChecked == true
                                    };
                                    DialogHost.Close("MainDialogHost");
                                })
                            }
                        }
                    }
                }
            };

            var scrollWrapper = new ScrollViewer {
                Content = panel,
                MaxHeight = 780,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
            };

            while (true) {
                result = null;
                await DialogHost.Show(scrollWrapper, "MainDialogHost");
                if (result == null) return null;
                error.IsVisible = false;
                try {
                    var proposal = await generate(result);
                    var action = await Review(result, proposal);
                    if (action == ReviewAction.Apply) return proposal;
                    if (action == ReviewAction.Cancel) return null;
                }
                catch (Exception ex) {
                    error.Text = $"Preview failed. {ex.Message}";
                    error.IsVisible = true;
                }
            }
        }

        private enum ReviewAction { Cancel, Edit, Apply }

        private static async Task<ReviewAction> Review(WorldGeneratorParams p, WorldGeneratorResult result) {
            var action = ReviewAction.Cancel;
            Button Choose(string label, ReviewAction choice) => new() {
                Content = label,
                Command = new RelayCommand(() => {
                    action = choice;
                    DialogHost.Close("MainDialogHost");
                })
            };
            int occupiedCount = result.SettlementBlocks.Count();
            var replace = new CheckBox {
                Content = $"Replace existing objects in the {occupiedCount} blocks receiving town objects",
                FontSize = 12, IsVisible = occupiedCount > 0, IsChecked = false
            };
            using var bitmap = RenderPlan(p, result);
            var panel = new StackPanel {
                Margin = new Thickness(22), Width = 460, Spacing = 9,
                Children = {
                    new TextBlock { Text = $"Preview   ·   Seed {result.Seed}", FontSize = 18, FontWeight = FontWeight.Bold },
                    new TextBlock {
                        Text = $"Landblocks ({p.StartX}, {p.StartY}) to ({p.StartX + p.Width - 1}, {p.StartY + p.Height - 1})",
                        FontSize = 12
                    },
                    new Image { Source = bitmap, Width = 440, Height = 285, Stretch = Stretch.Uniform },
                    new TextBlock {
                        Text = "Gold marks settlements. Pale lines show roads.", Opacity = .8, FontSize = 11,
                        HorizontalAlignment = HorizontalAlignment.Center
                    },
                    new TextBlock {
                        Text = $"{result.Towns.Count} of {p.TownCount} settlement sites   ·   {result.TotalBuildingsPlaced} buildings   ·   {result.TotalDecorationsPlaced} decorations",
                        FontSize = 12
                    },
                    new TextBlock {
                        Text = "For more towns, reduce spacing or increase the amount of flat, dry land.",
                        TextWrapping = TextWrapping.Wrap, FontSize = 12, IsVisible = result.Towns.Count < p.TownCount
                    },
                    new TextBlock {
                        Text = "No buildings fit. Check the loaded building catalog or try a larger area.",
                        TextWrapping = TextWrapping.Wrap, FontSize = 12,
                        IsVisible = p.GenerateBuildings && result.Towns.Count > 0 && result.TotalBuildingsPlaced == 0
                    },
                    new Separator(),
                    new TextBlock {
                        Text = $"Apply replaces base terrain across {result.TerrainChanges.Count:N0} landblocks. The outer seam, dungeons and terrain layers stay intact. Existing objects keep their original height and may need adjustment.",
                        FontSize = 12, TextWrapping = TextWrapping.Wrap
                    },
                    replace,
                    new StackPanel {
                        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 10,
                        Children = { Choose("Cancel", ReviewAction.Cancel), Choose("Adjust settings", ReviewAction.Edit),
                            Choose("Apply to project", ReviewAction.Apply) }
                    }
                }
            };
            await DialogHost.Show(new ScrollViewer { Content = panel, MaxHeight = 700 }, "MainDialogHost");
            result.ReplaceTownObjects = occupiedCount > 0 && replace.IsChecked == true;
            return action;
        }

        private static WriteableBitmap RenderPlan(WorldGeneratorParams p, WorldGeneratorResult result) {
            const int size = 480;
            int width = Math.Max(1, p.Width * size / Math.Max(p.Width, p.Height));
            int height = Math.Max(1, p.Height * size / Math.Max(p.Width, p.Height));
            var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96),
                Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
            using var fb = bitmap.Lock();
            // Display the exact packed terrain being reviewed, north up, without re-running the generator.
            unsafe {
                for (int row = 0; row < height; row++) {
                    var pixels = (uint*)((byte*)fb.Address + row * fb.RowBytes);
                    for (int col = 0; col < width; col++) {
                        int x = (2 * col + 1) * p.Width * 4 / width;
                        int y = (2 * (height - 1 - row) + 1) * p.Height * 4 / height;
                        ushort key = (ushort)(((p.StartX + x / 8) << 8) | (p.StartY + y / 8));
                        var entry = new TerrainEntry(result.TerrainChanges[key][(byte)(x % 8 * 9 + y % 8)]);
                        pixels[col] = entry.Road != 0 ? 0xFFFFF3CDu : entry.Type switch {
                            0 or 6 => 0xFF433F45u, 1 or 9 => 0xFF78A85Cu, 2 or 27 => 0xFFB3DEEFu,
                            3 or 21 or 28 or 29 => 0xFF326D43u, 4 or 5 => 0xFF496E69u, 7 or 8 => 0xFF9B7350u,
                            10 => 0xFFE4C787u, 11 or 12 => 0xFFBAB3A6u, 13 or 14 => 0xFF81776Cu,
                            15 => 0xFFF1F5F8u, 16 or 17 or 18 or 19 => 0xFF3D879Eu, 20 => 0xFF204B74u,
                            _ => 0xFF994630u
                        };
                    }
                }
                foreach (var town in result.Towns) {
                    int cx = (int)((town.CenterLbX - p.StartX + .5f) * width / p.Width);
                    int cy = height - 1 - (int)((town.CenterLbY - p.StartY + .5f) * height / p.Height);
                    for (int row = Math.Max(0, cy - 5); row <= Math.Min(height - 1, cy + 5); row++) {
                        var pixels = (uint*)((byte*)fb.Address + row * fb.RowBytes);
                        for (int col = Math.Max(0, cx - 5); col <= Math.Min(width - 1, cx + 5); col++) {
                            int dist = Math.Abs(row - cy) + Math.Abs(col - cx);
                            if (dist <= 5) pixels[col] = dist <= 3 ? 0xFFFFC737u : 0xFF332919u;
                        }
                    }
                }
            }
            return bitmap;
        }

        private static WriteableBitmap BuildMinimapBitmap(byte[]? heights) {
            var bitmap = new WriteableBitmap(
                new PixelSize(WorldSize, WorldSize),
                new Vector(96, 96),
                Avalonia.Platform.PixelFormat.Bgra8888,
                Avalonia.Platform.AlphaFormat.Premul);

            using var fb = bitmap.Lock();
            unsafe {
                var ptr = (byte*)fb.Address;
                int stride = fb.RowBytes;
                for (int row = 0; row < WorldSize; row++) {
                    for (int col = 0; col < WorldSize; col++) {
                        int lbX = col;
                        int lbY = WorldSize - 1 - row;
                        byte h = heights != null ? heights[lbY * WorldSize + lbX] : (byte)0;
                        var (r, g, b) = HeightToColor(h);
                        int ofs = row * stride + col * 4;
                        ptr[ofs + 0] = b;
                        ptr[ofs + 1] = g;
                        ptr[ofs + 2] = r;
                        ptr[ofs + 3] = 255;
                    }
                }
            }
            return bitmap;
        }

        private static (byte r, byte g, byte b) HeightToColor(byte h) {
            if (h < 12) return (25, 50, 100);
            if (h < 20) return (40, 80, 140);
            if (h < 26) return (170, 160, 110);
            if (h < 45) return (75, 135, 55);
            if (h < 75) return (55, 115, 40);
            if (h < 110) return (95, 85, 55);
            if (h < 160) return (125, 120, 110);
            if (h < 210) return (155, 150, 145);
            return (205, 205, 210);
        }

        private static StackPanel MakeRow(string label, Control control) {
            return new StackPanel {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children = {
                    new TextBlock {
                        Text = label, FontSize = 12, Width = 120,
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    control
                }
            };
        }
    }
}
