using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ppiep.Core;

public static class EpaNetReportParser
{
        public sealed record NodeRow(
        string Id, double? Demand, double? Head, double? Pressure, double? Quality,
        string RawLine);

        public sealed record LinkRow(
        string Id, double? Flow, double? Velocity, double? UnitHeadloss, double? Status,
        string RawLine);

    public sealed record ParseResult(
        bool IsEpaNet,
        string Version,
        int? JunctionCount,
        int? ReservoirCount,
        int? TankCount,
        int? PipeCount,
        int? PumpCount,
        int? ValveCount,
        string HeadlossFormula,
        bool Converged,
        int? TrialsAtFirstStep,
        IReadOnlyList<string> Warnings,
        bool HasResultTables,
        IReadOnlyList<NodeRow> Nodes,
        IReadOnlyList<LinkRow> Links,
        IReadOnlyList<string> Errors,
        string Receipt);

        public static ParseResult Parse(string reportText)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(reportText))
            return Fail("REPORT_EMPTY: 보고서 텍스트 없음.");

        var lines = reportText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        bool isEpaNet = lines.Any(l => l.IndexOf("E P A N E T", StringComparison.Ordinal) >= 0);
        if (!isEpaNet) return Fail("NOT_EPANET: EPANET 배너 없음.");

        var version = FindValue(lines, "Version") ?? "";
        if (!version.StartsWith("2.2", StringComparison.Ordinal))
            errors.Add($"VERSION_MISMATCH: '{version}' — 2.2 만 허용(2.0 대체 금지).");

        int? Num(string key) =>
            int.TryParse(FindValue(lines, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
                ? v : (int?)null;

        foreach (var l in lines)
        {
            var t = l.Trim();
            if (t.StartsWith("WARNING:", StringComparison.OrdinalIgnoreCase))
                warnings.Add(t);
            else if (t.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase))
                errors.Add(t);
        }

        int? trials = null;
        bool converged = false;
        foreach (var l in lines)
        {
            var m = System.Text.RegularExpressions.Regex.Match(l, @"Balanced after (\d+) trials");
            if (m.Success)
            {
                trials = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                converged = true;
                break;
            }
        }
        if (lines.Any(l => l.IndexOf("unbalanced", StringComparison.OrdinalIgnoreCase) >= 0))
            converged = false;

        bool noNodeTable = lines.Any(l => l.Trim().Equals("No Nodes", StringComparison.Ordinal));
        bool noLinkTable = lines.Any(l => l.Trim().Equals("No Links", StringComparison.Ordinal));

        var nodes = ParseNodeTable(lines);
        var links = ParseLinkTable(lines);
        bool hasTables = !noNodeTable && !noLinkTable && (nodes.Count > 0 || links.Count > 0);

        if (noNodeTable || noLinkTable)
            warnings.Add($"RESULT_TABLES_OMITTED: 보고서가 'No Nodes'/'No Links' 로 표를 생략 — " +
                         $"수치 결과 없음(수렴={converged}). 채울 값이 없으므로 생성하지 않는다.");

        return new ParseResult(
            true, version,
            Num("Number of Junctions"), Num("Number of Reservoirs"), Num("Number of Tanks"),
            Num("Number of Pipes"), Num("Number of Pumps"), Num("Number of Valves"),
            FindValue(lines, "Headloss Formula") ?? "",
            converged, trials,
            warnings, hasTables, nodes, links, errors,
            BuildReceipt(version, converged, trials, nodes.Count, links.Count, hasTables, warnings.Count, errors.Count));
    }

    private static ParseResult Fail(string error) => new(
        false, "", null, null, null, null, null, null, "",
        false, null, Array.Empty<string>(), false,
        Array.Empty<NodeRow>(), Array.Empty<LinkRow>(),
        new[] { error }, "result=REFUSED");

        private static string? FindValue(string[] lines, string key)
    {
        foreach (var l in lines)
        {
            int i = l.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if (i < 0) continue;
            string rest = l.Substring(i + key.Length).Trim().TrimStart('.').Trim();
            if (rest.Length == 0) continue;
            int sp = rest.IndexOf(' ');
            return (sp > 0 ? rest.Substring(0, sp) : rest).Trim();
        }
        return null;
    }

        private static List<NodeRow> ParseNodeTable(string[] lines)
    {
        var rows = new List<NodeRow>();
        int start = FindSection(lines, "Node Results");
        if (start < 0) return rows;

        for (int i = start + 1; i < lines.Length; i++)
        {
            var t = lines[i].Trim();
            if (t.Length == 0) continue;
            if (IsSectionBreak(t)) break;
            if (t.StartsWith("-", StringComparison.Ordinal) || t.StartsWith("Node", StringComparison.OrdinalIgnoreCase)) continue;

            var parts = t.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            if (parts[0].Trim('-').Length == 0) continue;
            if (IsHeaderToken(parts[0])) continue;
            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out _)) continue;

            double? D(int idx) => idx < parts.Length && double.TryParse(parts[idx],
                NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : (double?)null;

            rows.Add(new NodeRow(parts[0], D(1), D(2), D(3), D(4), lines[i].TrimEnd()));
        }
        return rows;
    }

        private static List<LinkRow> ParseLinkTable(string[] lines)
    {
        var rows = new List<LinkRow>();
        int start = FindSection(lines, "Link Results");
        if (start < 0) return rows;

        for (int i = start + 1; i < lines.Length; i++)
        {
            var t = lines[i].Trim();
            if (t.Length == 0) continue;
            if (IsSectionBreak(t)) break;
            if (t.StartsWith("-", StringComparison.Ordinal) || t.StartsWith("Link", StringComparison.OrdinalIgnoreCase)) continue;

            var parts = t.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            if (parts[0].Trim('-').Length == 0) continue;
            if (IsHeaderToken(parts[0])) continue;
            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out _)) continue;

            double? D(int idx) => idx < parts.Length && double.TryParse(parts[idx],
                NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : (double?)null;

            rows.Add(new LinkRow(parts[0], D(1), D(2), D(3), D(4), lines[i].TrimEnd()));
        }
        return rows;
    }

        private static bool IsHeaderToken(string tok)
    {
        switch (tok.ToUpperInvariant())
        {
            case "NODE": case "LINK": case "ID": case "JUNCTION": case "RESERVOIR":
            case "TANK": case "PIPE": case "PUMP": case "VALVE": case "DEMAND":
            case "HEAD": case "PRESSURE": case "QUALITY": case "FLOW": case "VELOCITY":
            case "STATUS": case "UNIT": case "HEADLOSS": case "LENGTH": case "DIAMETER":
            case "L/S": case "M": case "M/S": case "CFS": case "GPM": case "MM": case "CM":
                return true;
            default:
                return false;
        }
    }

    private static int FindSection(string[] lines, string marker)
    {
        for (int i = 0; i < lines.Length; i++)
            if (lines[i].IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0) return i;
        return -1;
    }

        private static bool IsSectionBreak(string trimmed)
    {
        if (trimmed.StartsWith("Analysis ended", StringComparison.OrdinalIgnoreCase)) return true;
        if (trimmed.StartsWith("Page ", StringComparison.OrdinalIgnoreCase)) return true;
        if (trimmed.StartsWith("***", StringComparison.Ordinal)) return true;
        if (trimmed.IndexOf("Results", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }

    private static string BuildReceipt(string version, bool converged, int? trials,
        int nodeRows, int linkRows, bool hasTables, int warnCount, int errCount) =>
        $"parser=EPANET_RPT v={version} converged={converged} trials={trials?.ToString(CultureInfo.InvariantCulture) ?? "NA"} " +
        $"tables={hasTables} nodes={nodeRows} links={linkRows} warnings={warnCount} errors={errCount}";
}