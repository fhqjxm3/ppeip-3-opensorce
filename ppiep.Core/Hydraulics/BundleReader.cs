using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace ppiep.Core;

public static class BundleParts
{
    public const string Network = "network.json";
    public const string Route = "route.json";
    public const string Lengths = "lengths.json";
    public const string Elevations = "elevations.json";
    public const string Source = "source.xlsx";
    public const string Review = "review.xlsx";
    public const string RouteReceipt = "route-receipt.json";
    public const string Stations = "stations.json";
    public const string Manifest = "manifest.json";

        public static readonly IReadOnlyList<string> DiagnosticsRequired =
        new[] { Network, Route, Lengths, Elevations };
}

public sealed record BundleDiagnosticsParts(
    byte[] Network, byte[] Route, byte[] Lengths, byte[] Elevations,
    IReadOnlyList<string> AllPartNames)
{
        public IReadOnlyList<string> ExtraPartNames
    {
        get
        {
            var extra = new List<string>();
            var required = new HashSet<string>(BundleParts.DiagnosticsRequired, StringComparer.Ordinal);
            foreach (var n in AllPartNames) if (!required.Contains(n)) extra.Add(n);
            return extra;
        }
    }
}

public static class BundleReader
{
        public static IReadOnlyDictionary<string, byte[]> ReadParts(byte[] zip)
    {
        if (zip == null) throw new ArgumentNullException(nameof(zip));
        if (zip.Length == 0) throw new ArgumentException("빈 ZIP 입니다.", nameof(zip));
        var parts = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        try
        {
            using var ms = new MemoryStream(zip);
            using var archive = new ZipArchive(ms, ZipArchiveMode.Read);
            foreach (var entry in archive.Entries)
            {
                if (entry.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                if (parts.ContainsKey(entry.FullName))
                    throw new ArgumentException($"ZIP 안에 같은 이름의 파트가 둘 이상 있습니다: {entry.FullName}");
                using var es = entry.Open();
                using var outMs = new MemoryStream();
                es.CopyTo(outMs);
                parts[entry.FullName] = outMs.ToArray();
            }
        }
        catch (InvalidDataException ex)
        {
            throw new ArgumentException("ZIP 형식이 아닙니다: " + ex.Message, ex);
        }
        if (parts.Count == 0) throw new ArgumentException("ZIP 에 파일이 없습니다.", nameof(zip));
        return parts;
    }

        public static BundleDiagnosticsParts ReadDiagnosticsParts(byte[] zip)
    {
        var parts = ReadParts(zip);
        var missing = new List<string>();
        foreach (var name in BundleParts.DiagnosticsRequired)
            if (!parts.ContainsKey(name)) missing.Add(name);
        if (missing.Count > 0)
            throw new ArgumentException(
                "번들 ZIP 에 진단용 파트가 없습니다: " + string.Join(", ", missing) +
                " (있는 파트: " + string.Join(", ", SortedNames(parts)) + ")");

        var names = new List<string>(SortedNames(parts));
        return new BundleDiagnosticsParts(
            parts[BundleParts.Network], parts[BundleParts.Route],
            parts[BundleParts.Lengths], parts[BundleParts.Elevations], names);
    }

    private static List<string> SortedNames(IReadOnlyDictionary<string, byte[]> parts)
    {
        var names = new List<string>();
        foreach (var kv in parts) names.Add(kv.Key);
        names.Sort(StringComparer.Ordinal);
        return names;
    }
}