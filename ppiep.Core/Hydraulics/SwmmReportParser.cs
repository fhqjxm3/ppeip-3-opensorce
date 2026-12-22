using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ppiep.Core;

public sealed record SwmmSubcatchmentRow(
    string Id,
    double? TotalPrecipMm,
    double? TotalRunoffMm,
    double? TotalRunoffVolumeMl,
    double? PeakRunoff,
    double? RunoffCoeff,
    string RawLine);

public sealed record SwmmNodeDepthRow(
    string Id,
    string NodeType,
    double? AverageDepth,
    double? MaximumDepth,
    double? MaximumHgl,
    string TimeOfMax,
    double? ReportedMaxDepth,
    string RawLine);

public sealed record SwmmNodeSurchargeRow(
    string Id,
    string NodeType,
    double? HoursSurcharged,
    double? MaxHeightAboveCrown,
    double? MinDepthBelowRim,
    string RawLine);

public sealed record SwmmNodeFloodingRow(
    string Id,
    double? HoursFlooded,
    double? MaximumRate,
    string TimeOfMax,
    double? TotalFloodVolumeMl,
    double? MaxPondedDepth,
    string RawLine);

public sealed record SwmmOutfallRow(
    string Id,
    double? FlowFreqPcnt,
    double? AvgFlow,
    double? MaxFlow,
    double? TotalVolumeMl,
    string RawLine);

public sealed record SwmmLinkFlowRow(
    string Id,
    string LinkType,
    double? MaxAbsFlow,
    string TimeOfMax,
    double? MaxVelocity,
    double? MaxOverFullFlow,
    double? MaxOverFullDepth,
    string RawLine);

public sealed record SwmmConduitSurchargeRow(
    string Id,
    double? HoursBothEndsFull,
    double? HoursUpstreamFull,
    double? HoursDownstreamFull,
    double? HoursAboveFullNormalFlow,
    double? HoursCapacityLimited,
    string RawLine);

public sealed record SwmmReportParseResult(
    bool IsSwmm,
    string Version,
    string FlowUnits,
    string RoutingMethod,
    string InfiltrationMethod,
    double? RunoffContinuityErrorPct,
    double? RoutingContinuityErrorPct,
    bool AnalysisCompleted,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> ReportErrors,
    IReadOnlyList<SwmmSubcatchmentRow> Subcatchments,
    IReadOnlyList<SwmmNodeDepthRow> NodeDepths,
    IReadOnlyList<SwmmNodeSurchargeRow> NodeSurcharges,
    IReadOnlyList<SwmmNodeFloodingRow> NodeFloodings,
    IReadOnlyList<SwmmOutfallRow> Outfalls,
    IReadOnlyList<SwmmLinkFlowRow> LinkFlows,
    IReadOnlyList<SwmmConduitSurchargeRow> ConduitSurcharges,
    IReadOnlyList<string> Errors,
    string Receipt)
{
    public bool HasCompleteFloodingSummary { get; init; }

    public bool IsValidResult =>
        IsSwmm
        && Version.StartsWith("5.2", StringComparison.Ordinal)
        && AnalysisCompleted
        && ReportErrors.Count == 0
        && Errors.Count == 0;
}

public static class SwmmReportParser
{
    private static readonly Regex BannerVersionRx = new(
        @"VERSION\s+([0-9]+\.[0-9]+)(?:\s*\(Build\s+([0-9.]+)\))?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ErrorLineRx = new(
        @"^\s*ERROR\s+\d+\s*:",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex WarningLineRx = new(
        @"^\s*WARNING\s+\d+\s*:",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static SwmmReportParseResult Parse(string reportText)
    {
        if (string.IsNullOrWhiteSpace(reportText))
            return Fail("REPORT_EMPTY: SWMM 보고서 텍스트가 비어 있습니다.");

        string[] lines = reportText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        bool isSwmm = lines.Any(l => l.IndexOf("STORM WATER MANAGEMENT MODEL", StringComparison.OrdinalIgnoreCase) >= 0);
        if (!isSwmm)
            return Fail("NOT_SWMM: EPA SWMM 보고서 배너가 없습니다.");

        string version = "";
        foreach (string line in lines)
        {
            Match m = BannerVersionRx.Match(line);
            if (m.Success)
            {
                version = m.Groups[2].Success && !string.IsNullOrWhiteSpace(m.Groups[2].Value)
                    ? m.Groups[2].Value.Trim()
                    : m.Groups[1].Value.Trim();
                break;
            }
        }

        var errors = new List<string>();
        if (string.IsNullOrEmpty(version) || !version.StartsWith("5.2", StringComparison.Ordinal))
            errors.Add($"VERSION_MISMATCH: SWMM 5.2 전용 파서 — 감지된 판본 '{(string.IsNullOrEmpty(version) ? "UNKNOWN" : version)}'.");

        string flowUnits = FindDotValue(lines, "Flow Units") ?? "";
        string routingMethod = FindDotValue(lines, "Flow Routing Method") ?? "";
        string infilMethod = FindDotValue(lines, "Infiltration Method") ?? "";
        bool completed = lines.Any(l => l.IndexOf("Analysis ended on:", StringComparison.OrdinalIgnoreCase) >= 0);

        double? runoffErr = FindSectionContinuityError(lines, "Runoff Quantity Continuity");
        double? routingErr = FindSectionContinuityError(lines, "Flow Routing Continuity");

        var warnings = new List<string>();
        var reportErrors = new List<string>();
        foreach (string line in lines)
        {
            string t = line.Trim();
            if (ErrorLineRx.IsMatch(t)) reportErrors.Add(t);
            else if (WarningLineRx.IsMatch(t)) warnings.Add(t);
        }

        if (reportErrors.Count > 0)
            errors.Add($"SIMULATION_ERROR: 보고서에 SWMM 오류 {reportErrors.Count}건 존재.");
        else if (!completed)
            errors.Add("REPORT_INCOMPLETE: 'Analysis ended on:' 종료 기록이 없습니다.");

        var subcatchments = ParseSubcatchments(lines);
        var nodeDepths = ParseNodeDepths(lines);
        var nodeSurcharges = ParseNodeSurcharges(lines);
        var nodeFloodings = ParseNodeFloodings(lines);
        var outfalls = ParseOutfalls(lines);
        var linkFlows = ParseLinkFlows(lines);
        var conduitSurcharges = ParseConduitSurcharges(lines);

        string receipt = BuildReceipt(
            version, flowUnits, routingMethod, completed,
            runoffErr, routingErr,
            subcatchments.Count, nodeDepths.Count, nodeSurcharges.Count,
            nodeFloodings.Count, linkFlows.Count, conduitSurcharges.Count,
            warnings.Count, reportErrors.Count, errors.Count);

        return new SwmmReportParseResult(
            true, version, flowUnits, routingMethod, infilMethod,
            runoffErr, routingErr, completed,
            warnings, reportErrors,
            subcatchments, nodeDepths, nodeSurcharges, nodeFloodings,
            outfalls, linkFlows, conduitSurcharges,
            errors, receipt)
        {
            HasCompleteFloodingSummary = HasFloodingEvidence(lines, nodeFloodings),
        };
    }

    private static SwmmReportParseResult Fail(string error)
    {
        return new SwmmReportParseResult(
            false, "", "", "", "", null, null, false,
            Array.Empty<string>(), Array.Empty<string>(),
            Array.Empty<SwmmSubcatchmentRow>(), Array.Empty<SwmmNodeDepthRow>(),
            Array.Empty<SwmmNodeSurchargeRow>(), Array.Empty<SwmmNodeFloodingRow>(),
            Array.Empty<SwmmOutfallRow>(), Array.Empty<SwmmLinkFlowRow>(),
            Array.Empty<SwmmConduitSurchargeRow>(),
            new[] { error }, $"result=FAILED\nerror={error}\n");
    }

    private static string? FindDotValue(string[] lines, string key)
    {
        foreach (string line in lines)
        {
            int idx = line.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) continue;
            int dots = line.IndexOf("...", idx, StringComparison.Ordinal);
            if (dots < 0) continue;
            int pos = dots;
            while (pos < line.Length && line[pos] == '.') pos++;
            string val = line.Substring(pos).Trim();
            if (val.Length > 0) return val;
        }
        return null;
    }

    private static double? FindSectionContinuityError(string[] lines, string sectionHeader)
    {
        int start = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].IndexOf(sectionHeader, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                start = i;
                break;
            }
        }
        if (start < 0) return null;

        for (int i = start + 1; i < Math.Min(lines.Length, start + 25); i++)
        {
            if (lines[i].IndexOf("Continuity Error (%)", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string? raw = FindDotValue(new[] { lines[i] }, "Continuity Error (%)");
                return ParseDouble(raw);
            }
        }
        return null;
    }

    private static IEnumerable<string> ReadSectionTableRows(string[] lines, string sectionHeader)
    {
        int start = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim().Equals(sectionHeader, StringComparison.OrdinalIgnoreCase))
            {
                start = i;
                break;
            }
        }
        if (start < 0) yield break;

        int dashCount = 0;
        for (int i = start + 1; i < lines.Length; i++)
        {
            string t = lines[i].Trim();
            bool isStarRule = t.Length >= 4 && t.All(c => c == '*');
            bool isDashRule = t.Length >= 4 && t.All(c => c == '-');
            if (i == start + 1 && isStarRule)
                continue;
            if (isStarRule || t.StartsWith("Analysis begun on:", StringComparison.OrdinalIgnoreCase))
                yield break;

            if (isDashRule)
            {
                dashCount++;
                if (dashCount >= 3) yield break;
                continue;
            }

            if (dashCount < 2) continue;
            if (t.Length == 0) yield break;
            if (t.StartsWith("====", StringComparison.Ordinal)) continue;
            yield return lines[i];
        }
    }

    private static string[] SplitTokens(string line) =>
        line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

    private static double? ParseDouble(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return double.TryParse(text!.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && !double.IsNaN(v) && !double.IsInfinity(v)
            ? v
            : (double?)null;
    }

    private static List<SwmmSubcatchmentRow> ParseSubcatchments(string[] lines)
    {
        var list = new List<SwmmSubcatchmentRow>();
        foreach (string line in ReadSectionTableRows(lines, "Subcatchment Runoff Summary"))
        {
            string[] tok = SplitTokens(line);
            if (tok.Length < 11) continue;
            if (tok[0].Equals("System", StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(new SwmmSubcatchmentRow(
                tok[0],
                ParseDouble(tok[1]),
                ParseDouble(tok[7]),
                ParseDouble(tok[8]),
                ParseDouble(tok[9]),
                ParseDouble(tok[10]),
                line.TrimEnd()));
        }
        return list;
    }

    private static List<SwmmNodeDepthRow> ParseNodeDepths(string[] lines)
    {
        var list = new List<SwmmNodeDepthRow>();
        foreach (string line in ReadSectionTableRows(lines, "Node Depth Summary"))
        {
            string[] tok = SplitTokens(line);
            if (tok.Length < 7) continue;
            string time = tok.Length >= 8 ? $"{tok[5]} {tok[6]}" : tok[5];
            double? reported = tok.Length >= 8 ? ParseDouble(tok[7]) : ParseDouble(tok[6]);
            list.Add(new SwmmNodeDepthRow(
                tok[0], tok[1],
                ParseDouble(tok[2]), ParseDouble(tok[3]), ParseDouble(tok[4]),
                time, reported, line.TrimEnd()));
        }
        return list;
    }

    private static List<SwmmNodeSurchargeRow> ParseNodeSurcharges(string[] lines)
    {
        var list = new List<SwmmNodeSurchargeRow>();
        foreach (string line in ReadSectionTableRows(lines, "Node Surcharge Summary"))
        {
            string[] tok = SplitTokens(line);
            if (tok.Length < 5) continue;
            list.Add(new SwmmNodeSurchargeRow(
                tok[0], tok[1],
                ParseDouble(tok[2]), ParseDouble(tok[3]), ParseDouble(tok[4]),
                line.TrimEnd()));
        }
        return list;
    }

    private static bool HasFloodingEvidence(string[] lines, IReadOnlyList<SwmmNodeFloodingRow> rows)
    {
        const string section = "Node Flooding Summary";
        var headings = Enumerable.Range(0, lines.Length)
            .Where(i => lines[i].Trim().Equals(section, StringComparison.Ordinal)).ToArray();
        if (headings.Length != 1) return false;
        int i = headings[0] + 1;
        if (i >= lines.Length || !lines[i].Trim().StartsWith("***", StringComparison.Ordinal)) return false;
        var content = lines.Skip(i + 1).Select(line => line.Trim())
            .TakeWhile(line => !line.StartsWith("***", StringComparison.Ordinal)
                && !line.StartsWith("Analysis begun on:", StringComparison.Ordinal))
            .Where(line => line.Length > 0).ToArray();
        if (rows.Count == 0)
            return content.Length == 1 && content[0].Equals("No nodes were flooded.", StringComparison.Ordinal);
        return ReadSectionTableRows(lines, section).Count() == rows.Count &&
            rows.All(row => row.HoursFlooded > 0 && row.MaximumRate >= 0 && row.TotalFloodVolumeMl >= 0);
    }

    private static List<SwmmNodeFloodingRow> ParseNodeFloodings(string[] lines)
    {
        var list = new List<SwmmNodeFloodingRow>();
        foreach (string line in ReadSectionTableRows(lines, "Node Flooding Summary"))
        {
            string[] tok = SplitTokens(line);
            if (tok.Length < 7) continue;
            list.Add(new SwmmNodeFloodingRow(
                tok[0],
                ParseDouble(tok[1]), ParseDouble(tok[2]),
                $"{tok[3]} {tok[4]}",
                ParseDouble(tok[5]), ParseDouble(tok[6]),
                line.TrimEnd()));
        }
        return list;
    }

    private static List<SwmmOutfallRow> ParseOutfalls(string[] lines)
    {
        var list = new List<SwmmOutfallRow>();
        foreach (string line in ReadSectionTableRows(lines, "Outfall Loading Summary"))
        {
            string[] tok = SplitTokens(line);
            if (tok.Length < 5) continue;
            if (tok[0].Equals("System", StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(new SwmmOutfallRow(
                tok[0],
                ParseDouble(tok[1]), ParseDouble(tok[2]), ParseDouble(tok[3]), ParseDouble(tok[4]),
                line.TrimEnd()));
        }
        return list;
    }

    private static List<SwmmLinkFlowRow> ParseLinkFlows(string[] lines)
    {
        var list = new List<SwmmLinkFlowRow>();
        foreach (string line in ReadSectionTableRows(lines, "Link Flow Summary"))
        {
            string[] tok = SplitTokens(line);
            if (tok.Length < 8) continue;
            list.Add(new SwmmLinkFlowRow(
                tok[0], tok[1],
                ParseDouble(tok[2]),
                $"{tok[3]} {tok[4]}",
                ParseDouble(tok[5]), ParseDouble(tok[6]), ParseDouble(tok[7]),
                line.TrimEnd()));
        }
        return list;
    }

    private static List<SwmmConduitSurchargeRow> ParseConduitSurcharges(string[] lines)
    {
        var list = new List<SwmmConduitSurchargeRow>();
        foreach (string line in ReadSectionTableRows(lines, "Conduit Surcharge Summary"))
        {
            string[] tok = SplitTokens(line);
            if (tok.Length < 6) continue;
            list.Add(new SwmmConduitSurchargeRow(
                tok[0],
                ParseDouble(tok[1]), ParseDouble(tok[2]), ParseDouble(tok[3]),
                ParseDouble(tok[4]), ParseDouble(tok[5]),
                line.TrimEnd()));
        }
        return list;
    }

    private static string BuildReceipt(
        string version, string flowUnits, string routingMethod, bool completed,
        double? runoffErr, double? routingErr,
        int subCount, int nodeDepthCount, int nodeSurchargeCount,
        int nodeFloodCount, int linkCount, int conduitSurchargeCount,
        int warningCount, int reportErrorCount, int parseErrorCount)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[SWMM 5.2 REPORT PARSER RECEIPT]");
        sb.AppendLine($"version={version}");
        sb.AppendLine($"flow_units={flowUnits}");
        sb.AppendLine($"routing_method={routingMethod}");
        sb.AppendLine($"analysis_completed={completed}");
        sb.AppendLine($"runoff_continuity_error_pct={(runoffErr.HasValue ? runoffErr.Value.ToString("0.###", CultureInfo.InvariantCulture) : "N/A")}");
        sb.AppendLine($"routing_continuity_error_pct={(routingErr.HasValue ? routingErr.Value.ToString("0.###", CultureInfo.InvariantCulture) : "N/A")}");
        sb.AppendLine($"subcatchments={subCount}");
        sb.AppendLine($"nodes={nodeDepthCount} (surcharged={nodeSurchargeCount}, flooded={nodeFloodCount})");
        sb.AppendLine($"links={linkCount} (surcharged={conduitSurchargeCount})");
        sb.AppendLine($"warnings={warningCount}");
        sb.AppendLine($"report_errors={reportErrorCount}");
        sb.AppendLine($"parser_errors={parseErrorCount}");
        return sb.ToString();
    }
}
