using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace ppiep.Core;

public sealed record LinkRecord(
    string Id, string FromNode, string ToNode, string Section, int SourceLine);

public sealed record SwmmNetworkSnapshot(
    string NetworkUuid,
    string Revision,
    string SourceSha256,
    IReadOnlyList<LinkRecord> Links,
    IReadOnlyList<string> NodeIds)
{
    public bool DrawingEditsApplied { get; init; }
    internal IReadOnlyList<ConduitHydraulicData> DrawingChanges { get; init; } = Array.Empty<ConduitHydraulicData>();

        public IReadOnlyList<LinkRecord> Conduits
    {
        get
        {
            var list = new List<LinkRecord>();
            foreach (var link in Links)
                if (link.Section == "CONDUITS") list.Add(link);
            return list;
        }
    }
}

public static class SwmmSnapshotParser
{
    private static readonly HashSet<string> NodeSections = new(StringComparer.Ordinal)
        { "JUNCTIONS", "OUTFALLS", "STORAGE", "DIVIDERS" };
    internal static bool IsNodeSection(string section) => NodeSections.Contains(section);

    private static readonly HashSet<string> LinkSections = new(StringComparer.Ordinal)
        { "CONDUITS", "PUMPS", "ORIFICES", "WEIRS", "OUTLETS" };
    private static readonly HashSet<string> OtherSections = new(StringComparer.Ordinal)
    {
        "TITLE","OPTIONS","FILES","RAINGAGES","TEMPERATURE","EVAPORATION","SUBCATCHMENTS",
        "SUBAREAS","INFILTRATION","AQUIFERS","GROUNDWATER","SNOWPACKS","XSECTIONS","TRANSECTS",
        "LOSSES","CONTROLS","POLLUTANTS","LANDUSES","BUILDUP","WASHOFF","COVERAGES","INFLOWS",
        "DWF","PATTERNS","RDII","HYDROGRAPHS","LOADINGS","TREATMENT","CURVES","TIMESERIES",
        "REPORT","COORDINATES","VERTICES","POLYGONS","LABELS","SYMBOLS","BACKDROP","TAGS",
        "PROFILES","MAP","LID_CONTROLS","LID_USAGE","GWF","ADJUSTMENTS","EVENTS","STREETS",
        "INLET_USAGE","INLETS",
    };

        public static SwmmNetworkSnapshot Parse(byte[] inpUtf8, string networkUuid)
    {
        if (inpUtf8 == null) throw new ArgumentNullException(nameof(inpUtf8));
        if (string.IsNullOrEmpty(networkUuid)) throw new ArgumentException("networkUuid 필수", nameof(networkUuid));

        string text;
        try
        {
            var body = inpUtf8;
            if (body.Length >= 3 && body[0] == 0xEF && body[1] == 0xBB && body[2] == 0xBF)
            {
                var trimmed = new byte[body.Length - 3];
                Array.Copy(body, 3, trimmed, 0, trimmed.Length);
                body = trimmed;
            }
            var strict = new UTF8Encoding(false, true);
            text = strict.GetString(body);
        }
        catch (DecoderFallbackException ex)
        {
            throw new ArgumentException("SWMM input must be UTF-8", ex);
        }

        string? section = null;
        var nodes = new Dictionary<string, string>(StringComparer.Ordinal);
        var nodeOrder = new List<string>();
        var links = new Dictionary<string, LinkRecord>(StringComparer.Ordinal);
        var linkOrder = new List<LinkRecord>();
        var unexamined = new SortedSet<string>(StringComparer.Ordinal);

        string[] lines = text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
        for (int i = 0; i < lines.Length; i++)
        {
            int number = i + 1;
            string raw = lines[i];
            int comment = raw.IndexOf(';');
            string content = (comment >= 0 ? raw.Substring(0, comment) : raw).Trim();
            if (content.Length == 0) continue;

            if (content[0] == '[' && content[content.Length - 1] == ']')
            {
                section = content.Substring(1, content.Length - 2).Trim().ToUpperInvariant();
                if (!NodeSections.Contains(section) && !LinkSections.Contains(section) &&
                    !OtherSections.Contains(section))
                    throw new ArgumentException($"line {number}: unsupported section {section}");
                if (OtherSections.Contains(section)) unexamined.Add(section);
                continue;
            }
            if (section == null)
                throw new ArgumentException($"line {number}: missing section header");

            string[] parts = content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            if (NodeSections.Contains(section))
            {
                string key = parts[0].ToLowerInvariant();
                if (nodes.ContainsKey(key))
                    throw new ArgumentException($"line {number}: duplicate node id {parts[0]}");
                nodes[key] = parts[0];
                nodeOrder.Add(parts[0]);
            }
            else if (LinkSections.Contains(section))
            {
                if (parts.Length < 3)
                    throw new ArgumentException($"line {number}: missing link endpoints");
                string key = parts[0].ToLowerInvariant();
                if (links.ContainsKey(key))
                    throw new ArgumentException($"line {number}: duplicate link id {parts[0]}");
                var record = new LinkRecord(parts[0], parts[1], parts[2], section, number);
                links[key] = record;
                linkOrder.Add(record);
            }
        }

        foreach (var link in linkOrder)
        {
            foreach (string ident in new[] { link.FromNode, link.ToNode })
            {
                string key = ident.ToLowerInvariant();
                if (!nodes.TryGetValue(key, out string? canonical))
                    throw new ArgumentException($"link {link.Id}: missing node {ident}");
                if (!string.Equals(ident, canonical, StringComparison.Ordinal))
                    throw new ArgumentException($"link {link.Id}: endpoint case differs from node {ident}");
            }
        }

        string digest = Sha256Hex(inpUtf8);
        return new SwmmNetworkSnapshot(networkUuid, digest, digest, linkOrder, nodeOrder);
    }

        public static IReadOnlyList<string> UnexaminedSections(byte[] inpUtf8)
    {
        var result = new SortedSet<string>(StringComparer.Ordinal);
        var strict = new UTF8Encoding(false, true);
        string text = strict.GetString(inpUtf8);
        foreach (string raw in text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None))
        {
            int comment = raw.IndexOf(';');
            string content = (comment >= 0 ? raw.Substring(0, comment) : raw).Trim();
            if (content.Length >= 2 && content[0] == '[' && content[content.Length - 1] == ']')
            {
                string name = content.Substring(1, content.Length - 2).Trim().ToUpperInvariant();
                if (OtherSections.Contains(name)) result.Add(name);
            }
        }
        return new List<string>(result);
    }

        public static string Sha256Hex(byte[] raw)
    {
        using var sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(raw);
        var sb = new StringBuilder(hash.Length * 2);
        foreach (byte b in hash) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }
}