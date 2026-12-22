using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ppiep.Core;

public sealed record SampleAsset(
    string Id, string File, string Kind, string Title,
    string Source, string License, string Note, long Bytes, string Sha256);

public sealed record FeaturePageDef(
    string Key, string Title, string Command, string Badge, string Subtitle,
    string FeatureId, string Module, string SampleId,
    IReadOnlyList<PageParam> Params, IReadOnlyList<string> Inspections,
    IReadOnlyList<string> Modes, int UnknownDefaults)
{
        public PageDefinition ToPage() =>
        new(Key, Title, Command, Badge, Subtitle, FeatureLayouts.For(Key), Params, Inspections, Modes);

        public int FilledDefaults => Params.Count(p =>
        p.Source is "ENGINEERING" or "PRESET_ASSET" or "SPEC");
}

public static class FeaturePages
{
    private const string PagesResource = "ppiep.Core.Samples.feature_pages.json";
    private const string SampleResource = "ppiep.Core.Samples.sample_manifest.json";

    private sealed class State
    {
        public IReadOnlyList<FeaturePageDef> Pages { get; init; } = Array.Empty<FeaturePageDef>();
        public IReadOnlyDictionary<string, SampleAsset> Samples { get; init; } =
            new Dictionary<string, SampleAsset>(StringComparer.Ordinal);
        public IReadOnlyDictionary<string, FeaturePageDef> ByKey { get; init; } =
            new Dictionary<string, FeaturePageDef>(StringComparer.Ordinal);
    }

    private static readonly Lazy<State> Loaded = new(Load);

    public static IReadOnlyList<FeaturePageDef> All => Loaded.Value.Pages;

    public static IReadOnlyDictionary<string, SampleAsset> Samples => Loaded.Value.Samples;

    public static FeaturePageDef? Find(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        return Loaded.Value.ByKey.TryGetValue(key!, out var page) ? page : null;
    }

        public static SampleAsset? SampleFor(string? key)
    {
        var page = Find(key);
        if (page == null) return null;
        return Loaded.Value.Samples.TryGetValue(page.SampleId, out var asset) ? asset : null;
    }

        public static byte[]? ReadSample(string sampleId)
    {
        if (!Loaded.Value.Samples.TryGetValue(sampleId, out var asset)) return null;
        var asm = typeof(FeaturePages).Assembly;
        using var s = asm.GetManifestResourceStream("ppiep.Core.Samples." + asset.File);
        if (s == null) return null;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static State Load()
    {
        try
        {
            var asm = typeof(FeaturePages).Assembly;
            var pages = new List<FeaturePageDef>();
            var samples = new Dictionary<string, SampleAsset>(StringComparer.Ordinal);

            using (var stream = asm.GetManifestResourceStream(SampleResource))
            {
                if (stream != null)
                {
                    using var doc = JsonDocument.Parse(stream);
                    if (doc.RootElement.TryGetProperty("assets", out var assets))
                    {
                        foreach (var p in assets.EnumerateObject())
                        {
                            var v = p.Value;
                            samples[p.Name] = new SampleAsset(
                                p.Name,
                                Str(v, "file"), Str(v, "kind"), Str(v, "title"),
                                Str(v, "source"), Str(v, "license"), Str(v, "note"),
                                Long(v, "bytes"), Str(v, "sha256"));
                        }
                    }
                }
            }

            using (var stream = asm.GetManifestResourceStream(PagesResource))
            {
                if (stream != null)
                {
                    using var doc = JsonDocument.Parse(stream);
                    if (doc.RootElement.TryGetProperty("pages", out var arr))
                    {
                        foreach (var p in arr.EnumerateArray())
                        {
                            var ps = new List<PageParam>();
                            if (p.TryGetProperty("params", out var plist))
                            {
                                foreach (var q in plist.EnumerateArray())
                                {
                                    ps.Add(new PageParam(
                                        Str(q, "key"), Str(q, "label"), Str(q, "value"),
                                        q.TryGetProperty("advanced", out var adv) && adv.GetBoolean(),
                                        Str(q, "source")));
                                }
                            }
                            pages.Add(new FeaturePageDef(
                                Str(p, "key"), Str(p, "title"), Str(p, "command"),
                                Str(p, "badge"), Str(p, "subtitle"), Str(p, "featureId"),
                                Str(p, "module"), Str(p, "presetAsset"), ps,
                                StrList(p, "inspections"), StrList(p, "modes"),
                                (int)Long(p, "unknownDefaults")));
                        }
                    }
                }
            }

            var byKey = pages.GroupBy(p => p.Key, StringComparer.Ordinal)
                             .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            return new State { Pages = pages, Samples = samples, ByKey = byKey };
        }
        catch
        {
            return new State();
        }
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static long Long(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;

    private static IReadOnlyList<string> StrList(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array) return Array.Empty<string>();
        return v.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => s.Length > 0).ToList();
    }
}
