using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using PPAP.Swmm;

namespace ppiep.Core;

public sealed record SwmmCircularConduit(string Id, double Diameter);
public sealed record SwmmDiameterChange(string Id, double Baseline, double Alternative);
public sealed record SwmmDiameterPlan(string BaselineInput, string AlternativeInput, IReadOnlyList<SwmmDiameterChange> Changes);

public sealed record SwmmFloodDelta(string Id, bool WasFlooded, bool IsFlooded, double BaselineHours,
    double AlternativeHours, double BaselinePeak, double AlternativePeak, double BaselineVolume, double AlternativeVolume)
{
    public double VolumeDelta => AlternativeVolume - BaselineVolume;
    public string Status => WasFlooded ? (IsFlooded ? "지속 범람" : "범람 해소") : "신규 범람";
}

public sealed record SwmmLinkDelta(string Id, double BaselinePeak, double AlternativePeak,
    double? BaselineFlowRatio, double? AlternativeFlowRatio, double? BaselineDepthRatio, double? AlternativeDepthRatio);

public sealed record SwmmOutfallDelta(string Id, double BaselinePeak, double AlternativePeak,
    double BaselineVolume, double AlternativeVolume)
{
    public double PeakDelta => AlternativePeak - BaselinePeak;
}

public sealed record SwmmDiameterComparison(string FlowUnits, string RoutingMethod, IReadOnlyList<SwmmFloodDelta> Floods,
    IReadOnlyList<SwmmLinkDelta> Links, IReadOnlyList<SwmmOutfallDelta> Outfalls)
{
    public string DiameterUnit => FlowUnits is "CFS" or "GPM" or "MGD" ? "ft" : "m";
    public string VolumeUnit => DiameterUnit == "ft" ? "10^6 gal" : "10^6 L";
    public IReadOnlyList<string> NewFlooded => Floods.Where(row => !row.WasFlooded && row.IsFlooded).Select(row => row.Id).ToArray();
    public IReadOnlyList<string> ResolvedFlooded => Floods.Where(row => row.WasFlooded && !row.IsFlooded).Select(row => row.Id).ToArray();
    public double BaselineFloodVolume => Floods.Sum(row => row.BaselineVolume);
    public double AlternativeFloodVolume => Floods.Sum(row => row.AlternativeVolume);
}

public sealed record SwmmDiameterStudyResult(SwmmDiameterPlan Plan, SwmmPipelineResult Baseline,
    SwmmPipelineResult Alternative, SwmmDiameterComparison? Comparison);

public static class SwmmDiameterStudy
{
    public static IReadOnlyList<SwmmCircularConduit> ListCircularConduits(string input)
    {
        var document = new InpDocument(input);
        return document.Rows("XSECTIONS")
            .Where(row => row.Length >= 3 && row[1].Equals("CIRCULAR", StringComparison.OrdinalIgnoreCase))
            .Select(row => new SwmmCircularConduit(row[0], PositiveDiameter(row[2])))
            .OrderBy(row => row.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static SwmmDiameterPlan Create(string input, IReadOnlyDictionary<string, double> requested)
    {
        var known = ListCircularConduits(input).ToDictionary(row => row.Id, StringComparer.OrdinalIgnoreCase);
        var changes = new Dictionary<string, SwmmDiameterChange>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in requested)
        {
            if (!known.TryGetValue(pair.Key, out var row) || !seen.Add(pair.Key))
                throw new InvalidDataException($"원형 관로 ID를 한 번씩 지정하세요. {pair.Key}");
            if (!(pair.Value > 0) || double.IsInfinity(pair.Value))
                throw new InvalidDataException($"대안 관경은 양수여야 합니다. {row.Id}");
            if (row.Diameter != pair.Value)
                changes.Add(row.Id, new(row.Id, row.Diameter, pair.Value));
        }
        if (changes.Count == 0)
            throw new InvalidDataException("기준과 다른 관경을 한 곳 이상 입력하세요.");

        var parts = Regex.Split(input, "(\\r\\n|\\n|\\r)");
        bool inCrossSections = false;
        int changed = 0;
        for (int i = 0; i < parts.Length; i += 2)
        {
            string line = parts[i];
            int comment = line.IndexOf(';');
            string body = comment < 0 ? line : line.Substring(0, comment);
            string trimmed = body.Trim();
            if (trimmed.StartsWith("[", StringComparison.Ordinal))
            {
                inCrossSections = trimmed.Equals("[XSECTIONS]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inCrossSections || trimmed.Length == 0) continue;
            var tokens = Regex.Matches(body, @"\S+");
            if (!changes.TryGetValue(tokens[0].Value, out var change)) continue;
            Match diameter = tokens[2];
            string value = change.Alternative.ToString("R", CultureInfo.InvariantCulture);
            parts[i] = line.Substring(0, diameter.Index) + value + line.Substring(diameter.Index + diameter.Length);
            changed++;
        }
        if (changed != changes.Count)
            throw new InvalidDataException("일부 관경을 대안 INP에 반영하지 못했습니다.");

        string alternative = string.Concat(parts);
        return new(input, alternative, changes.Values.OrderBy(row => row.Id, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public static SwmmDiameterComparison CompareReports(SwmmReportParseResult baseline, SwmmReportParseResult alternative)
    {
        if (!baseline.IsValidResult || !alternative.IsValidResult ||
            baseline.Warnings.Count > 0 || alternative.Warnings.Count > 0 ||
            baseline.Version != alternative.Version || baseline.FlowUnits != alternative.FlowUnits ||
            baseline.RoutingMethod != alternative.RoutingMethod || string.IsNullOrEmpty(baseline.RoutingMethod) ||
            !baseline.RoutingContinuityErrorPct.HasValue || !alternative.RoutingContinuityErrorPct.HasValue ||
            !baseline.HasCompleteFloodingSummary || !alternative.HasCompleteFloodingSummary)
            throw new InvalidDataException("두 결과의 해석 조건과 범람 요약 증거를 확인할 수 없습니다.");

        var baseNodes = baseline.NodeDepths.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var altNodes = alternative.NodeDepths.ToDictionary(row => row.Id, StringComparer.Ordinal);
        RequireSameIds(baseNodes.Keys, altNodes.Keys);
        foreach (var node in baseNodes)
            if (node.Value.NodeType != altNodes[node.Key].NodeType)
                throw new InvalidDataException("두 결과의 절점 유형이 다릅니다.");
        var baseFlood = baseline.NodeFloodings.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var altFlood = alternative.NodeFloodings.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var floodRows = new List<SwmmFloodDelta>();
        foreach (string id in baseFlood.Keys.Union(altFlood.Keys, StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal))
        {
            if (!baseNodes.TryGetValue(id, out var node) || node.NodeType.Equals("OUTFALL", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"범람 행을 기준 절점과 연결할 수 없습니다. {id}");
            baseFlood.TryGetValue(id, out var first);
            altFlood.TryGetValue(id, out var second);
            floodRows.Add(new(id, first != null, second != null,
                first == null ? 0 : Required(first.HoursFlooded),
                second == null ? 0 : Required(second.HoursFlooded),
                first == null ? 0 : Required(first.MaximumRate),
                second == null ? 0 : Required(second.MaximumRate),
                first == null ? 0 : Required(first.TotalFloodVolumeMl),
                second == null ? 0 : Required(second.TotalFloodVolumeMl)));
        }

        var altLinks = alternative.LinkFlows.ToDictionary(row => row.Id, StringComparer.Ordinal);
        RequireSameIds(baseline.LinkFlows.Select(row => row.Id), altLinks.Keys);
        var links = baseline.LinkFlows.OrderBy(row => row.Id, StringComparer.Ordinal).Select(row =>
        {
            var second = altLinks[row.Id];
            return new SwmmLinkDelta(row.Id, Required(row.MaxAbsFlow), Required(second.MaxAbsFlow),
                row.MaxOverFullFlow, second.MaxOverFullFlow, row.MaxOverFullDepth, second.MaxOverFullDepth);
        }).ToArray();
        var outfallIds = baseNodes.Values.Where(row => row.NodeType.Equals("OUTFALL", StringComparison.OrdinalIgnoreCase))
            .Select(row => row.Id).ToArray();
        var altOutfalls = alternative.Outfalls.ToDictionary(row => row.Id, StringComparer.Ordinal);
        RequireSameIds(outfallIds, altOutfalls.Keys);
        RequireSameIds(outfallIds, baseline.Outfalls.Select(row => row.Id));
        var outfalls = baseline.Outfalls.OrderBy(row => row.Id, StringComparer.Ordinal).Select(row =>
        {
            var second = altOutfalls[row.Id];
            return new SwmmOutfallDelta(row.Id, Required(row.MaxFlow), Required(second.MaxFlow),
                Required(row.TotalVolumeMl), Required(second.TotalVolumeMl));
        }).ToArray();

        return new(baseline.FlowUnits, baseline.RoutingMethod, floodRows.AsReadOnly(), links, outfalls);
    }

    private static void RequireSameIds(IEnumerable<string> first, IEnumerable<string> second)
    {
        var left = first.ToArray();
        var right = second.ToArray();
        var ids = new HashSet<string>(left, StringComparer.Ordinal);
        if (ids.Count != left.Length || left.Length != right.Length ||
            right.Distinct(StringComparer.Ordinal).Count() != right.Length || !ids.SetEquals(right))
            throw new InvalidDataException("두 결과에서 동일한 절점·관로·방류구 집합을 확인할 수 없습니다.");
    }

    private static double Required(double? value)
    {
        if (!value.HasValue || double.IsNaN(value.Value) || double.IsInfinity(value.Value))
            throw new InvalidDataException("비교에 필요한 보고서 수치가 없습니다.");
        return value.Value;
    }

    private static double PositiveDiameter(string value)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double diameter) ||
            !(diameter > 0) || double.IsInfinity(diameter))
            throw new InvalidDataException($"원형 관로의 기준 관경을 읽을 수 없습니다. {value}");
        return diameter;
    }
}
