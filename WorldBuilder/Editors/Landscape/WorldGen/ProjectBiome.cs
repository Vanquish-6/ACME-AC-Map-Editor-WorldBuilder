using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Acme.Dat;

namespace WorldBuilder.Editors.Landscape.WorldGen;

/// <summary>Store named climate and terrain choices independently of the area and seed.</summary>
public sealed record ProjectBiome(string Name, BiomePalette Palette, double Humidity, decimal Scale) {
    static readonly JsonSerializerOptions Json = new() {
        WriteIndented = true, Converters = { new JsonStringEnumConverter<TerrainTextureType>() }
    };

    static string Folder(string project) => Path.Combine(project, "biome-presets");

    public static List<ProjectBiome> Load(string project, TerrainTextureType[] available, out int ignored) {
        ignored = 0;
        var result = BiomePalette.Presets.Select(pair => new ProjectBiome(pair.Key, pair.Value, 0, 1)).ToList();
        if (string.IsNullOrEmpty(project) || !Directory.Exists(Folder(project))) return result;
        foreach (string path in Directory.EnumerateFiles(Folder(project), "*.json").Order(StringComparer.OrdinalIgnoreCase)) {
            try {
                if (new FileInfo(path).Length > 32768) throw new InvalidDataException();
                var item = JsonSerializer.Deserialize<ProjectBiome>(File.ReadAllText(path), Json);
                if (item == null) throw new InvalidDataException();
                item.Validate(result, available);
                result.Add(item);
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException) {
                ignored++;
            }
        }
        return result;
    }

    void Validate(IEnumerable<ProjectBiome> existing, TerrainTextureType[] available) {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 50 || Name.Trim() != Name || Name.Any(char.IsControl))
            throw new InvalidDataException("Enter a name with 1 to 50 characters.");
        if (existing.Any(p => string.Equals(p.Name, Name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("That name is taken. Choose another to keep both palettes.");
        if (Palette == null || !double.IsFinite(Humidity) || Humidity is < -0.5 or > 0.5 || Scale is < 0.25m or > 4m)
            throw new InvalidDataException("The saved climate settings are out of range.");
        foreach (var band in new[] { Palette.Lowlands, Palette.Midlands, Palette.Highlands })
            foreach (var type in new[] { band.Dry, band.Normal, band.Wet })
                if (!available.Contains(type)) throw new InvalidDataException($"Terrain {type} is unavailable in this project.");
    }

    public void Save(string project, TerrainTextureType[] available) {
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        Validate(Load(project, available, out _), available);
        Directory.CreateDirectory(Folder(project));
        // Names are display text only. They never become user-controlled paths.
        string path = Path.Combine(Folder(project), $"{Guid.NewGuid():N}.json");
        string json = JsonSerializer.Serialize(this, Json);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        using var writer = new StreamWriter(stream);
        writer.Write(json);
    }
}
