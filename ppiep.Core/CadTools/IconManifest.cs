using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace ppiep.Core;

public static class IconManifest
{
    private const string ResourceName = "ppiep.Core.Samples.icon_manifest.json";

    private static readonly Lazy<Manifest> Loaded = new(Load);

    private sealed class Manifest
    {
        public Dictionary<string, string> Items { get; set; } = new(StringComparer.Ordinal);
        public List<string> Glyphs { get; set; } = new();
    }

    public static IReadOnlyDictionary<string, string> Items => Loaded.Value.Items;

    public static IReadOnlyList<string> Glyphs => Loaded.Value.Glyphs;

        public static bool HasIconFile(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        string key = fileName.Trim();
        if (key.StartsWith("ic16_", StringComparison.Ordinal)) key = key.Substring(5);
        else if (key.StartsWith("ic_", StringComparison.Ordinal)) key = key.Substring(3);
        int dot = key.LastIndexOf('.');
        if (dot > 0) key = key.Substring(0, dot);
        return Loaded.Value.Items.ContainsKey(key);
    }

    private static Manifest Load()
    {
        try
        {
            var asm = typeof(IconManifest).Assembly;
            using var stream = asm.GetManifestResourceStream(ResourceName);
            if (stream == null) return new Manifest();
            using var reader = new StreamReader(stream);
            var json = reader.ReadToEnd();
            using var doc = JsonDocument.Parse(json);
            var result = new Manifest();
            if (doc.RootElement.TryGetProperty("items", out var items))
                foreach (var p in items.EnumerateObject())
                    result.Items[p.Name] = p.Value.GetString() ?? "";
            if (doc.RootElement.TryGetProperty("glyphs", out var glyphs))
                foreach (var g in glyphs.EnumerateArray())
                    result.Glyphs.Add(g.GetString() ?? "");
            return result;
        }
        catch
        {
            return new Manifest();
        }
    }
}