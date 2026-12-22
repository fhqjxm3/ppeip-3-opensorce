using System;
using System.Collections.Generic;
using System.Linq;

namespace ppiep.Core;

public enum ValueRole { Ground, InvertNode, InvertConduitEnd }

public enum InvertOffsetMode { NodeBased, ConduitEndDirect }

public sealed record RolePoint(
    string SeriesId, string SegmentId, double Distance, double? Value,
    CellKind Kind, string CellAddress, ValueRole Role, string Datum, string? BranchId);

public sealed record SlopeDiagnostic(
    string FromAddress, string ToAddress, double Distance, double? Slope, double? CoverDepth, string Note);

public sealed record OffsetRecalcCandidate(
    string EndAddress, string NodeAddress, double NodeInvert, double CurrentOffset, double ProposedOffset, string Note);

public sealed record RoleInterpResult(
    IReadOnlyList<InterpCandidate> Candidates, IReadOnlyList<string> Errors,
    IReadOnlyList<SlopeDiagnostic> Diagnostics, IReadOnlyList<OffsetRecalcCandidate> RecalcCandidates,
    string BatchId, string SourceRevision, string Receipt);

public static class RoleInterpolationEngine
{
        public static RoleInterpResult PlanGround(
        IReadOnlyList<RolePoint> points, string routeOccurrence, string datum,
        double maxGap, AnchorPolicy anchorPolicy, string sourceRevision)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(sourceRevision))
            errors.Add("기준 리비전을 지정해야 합니다.");
        if (string.IsNullOrWhiteSpace(datum))
            errors.Add("OUTSIDE_DOMAIN: datum 누락 — 보간 금지(명시 필수).");
        if (string.IsNullOrWhiteSpace(routeOccurrence))
            errors.Add("AMBIGUOUS_PATH: route occurrence 명시 필수.");
        var branchConflict = points.Where(p => p.Role == ValueRole.Ground)
            .GroupBy(p => p.Distance)
            .Where(g => g.Select(x => x.BranchId ?? "").Distinct().Count() > 1).ToList();
        foreach (var b in branchConflict)
            errors.Add($"BRANCH_AMBIGUITY: 거리 {b.Key}에 분기 {b.Select(x => x.BranchId).Distinct().Count()}개 혼재 — 보간 금지.");
        var dup = points.Where(p => p.Role == ValueRole.Ground)
            .GroupBy(p => (p.Distance, p.BranchId))
            .Where(g => g.Count() > 1).ToList();
        foreach (var d in dup)
            errors.Add($"DUPLICATE_STATION: 거리 {d.Key.Distance} 중복 {d.Count()}건.");
        if (errors.Count > 0)
            return new RoleInterpResult(Array.Empty<InterpCandidate>(), errors,
                Array.Empty<SlopeDiagnostic>(), Array.Empty<OffsetRecalcCandidate>(), "", sourceRevision, "");
        var ground = points.Where(p => p.Role == ValueRole.Ground
            && string.Equals(p.Datum, datum, StringComparison.Ordinal)).ToList();
        var anchors = ground.Where(p => p.Kind == CellKind.Observed
            || (anchorPolicy == AnchorPolicy.ObservedAndManual && p.Kind == CellKind.Manual))
            .OrderBy(p => p.Distance).ToList();
        for (int i = 1; i < anchors.Count; i++)
            if (Math.Abs(anchors[i].Distance - anchors[i - 1].Distance) < 1e-12)
                errors.Add($"ZERO_INTERVAL: 앵커 간격 0 — {anchors[i].CellAddress}.");
        if (errors.Count > 0)
            return new RoleInterpResult(Array.Empty<InterpCandidate>(), errors,
                Array.Empty<SlopeDiagnostic>(), Array.Empty<OffsetRecalcCandidate>(), "", sourceRevision, "");
        var series = ground.Select(p => new SeriesPoint(p.SeriesId, p.SegmentId, p.Distance, p.Value, p.Kind, p.CellAddress)).ToList();
        var inner = LinearInterpolationEngine.Interpolate("G-336", series, maxGap, anchorPolicy, sourceRevision);
        var diagnostics = new List<SlopeDiagnostic>();
        double? minA = anchors.Count > 0 ? anchors.Min(a => a.Distance) : null;
        double? maxA = anchors.Count > 0 ? anchors.Max(a => a.Distance) : null;
        foreach (var t in ground.Where(p => p.Kind == CellKind.Empty))
            if (minA == null || t.Distance < minA || t.Distance > maxA)
                errors.Add($"OUTSIDE_ANCHORS: {t.CellAddress} s={t.Distance} 앵커 범위 밖 — 외삽 없음(제외).");
        string receipt = $"EDIT|feature=G-336|ground-only|candidates={inner.Candidates.Count}|errors={errors.Count}|관저고/offset 쓰기 없음|행주소유지";
        return new RoleInterpResult(inner.Candidates, errors, diagnostics, Array.Empty<OffsetRecalcCandidate>(),
            inner.BatchId, sourceRevision, receipt);
    }

        public static RoleInterpResult PlanInvert(
        IReadOnlyList<RolePoint> points, string routeOccurrence, string datum,
        InvertOffsetMode? offsetMode, double maxGap, AnchorPolicy anchorPolicy, string sourceRevision)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(sourceRevision))
            errors.Add("기준 리비전을 지정해야 합니다.");
        if (string.IsNullOrWhiteSpace(datum))
            errors.Add("OUTSIDE_DOMAIN: vertical datum 누락 — 보간 금지.");
        if (string.IsNullOrWhiteSpace(routeOccurrence))
            errors.Add("AMBIGUOUS_PATH: route 명시 필수.");
        if (offsetMode == null)
            errors.Add("UNKNOWN_OFFSET_MODE: offset mode 명시 필수(NodeBased/ConduitEndDirect — 기본값 없음).");
        var ends = points.Where(p => p.Role == ValueRole.InvertConduitEnd
            && string.Equals(p.Datum, datum, StringComparison.Ordinal)).ToList();
        var nodes = points.Where(p => p.Role == ValueRole.InvertNode
            && string.Equals(p.Datum, datum, StringComparison.Ordinal)).ToList();
        var mixedSegments = ends.Select(e => e.SegmentId).Intersect(nodes.Select(n => n.SegmentId)).ToList();
        foreach (var seg in mixedSegments)
            errors.Add($"AMBIGUOUS_INVERT_ROLE: segment {seg}에 node·conduit end 혼재 — 호환 금지(따로 식별 필수).");
        foreach (var p in points.Where(p => p.Role == ValueRole.InvertConduitEnd
            && !string.Equals(p.Datum, datum, StringComparison.Ordinal)))
            errors.Add($"ENDPOINT_ROLE_MISMATCH: {p.CellAddress} datum 불일치 — 앵커 제외.");
        if (errors.Count > 0)
            return new RoleInterpResult(Array.Empty<InterpCandidate>(), errors,
                Array.Empty<SlopeDiagnostic>(), Array.Empty<OffsetRecalcCandidate>(), "", sourceRevision, "");
        var series = ends.Select(p => new SeriesPoint(p.SeriesId, p.SegmentId, p.Distance, p.Value, p.Kind, p.CellAddress)).ToList();
        var inner = LinearInterpolationEngine.Interpolate("G-337", series, maxGap, anchorPolicy, sourceRevision);
        double? minA = ends.Where(p => p.Kind == CellKind.Observed).Select(p => (double?)p.Distance).DefaultIfEmpty(null).Min();
        double? maxA = ends.Where(p => p.Kind == CellKind.Observed).Select(p => (double?)p.Distance).DefaultIfEmpty(null).Max();
        foreach (var t in ends.Where(p => p.Kind == CellKind.Empty))
            if (minA == null || t.Distance < minA || t.Distance > maxA)
                errors.Add($"OUTSIDE_ANCHORS: {t.CellAddress} 앵커 범위 밖 — 외삽 없음.");
        var diagnostics = new List<SlopeDiagnostic>();
        var groundByDist = points.Where(p => p.Role == ValueRole.Ground && p.Value != null)
            .GroupBy(p => p.Distance).ToDictionary(g => g.Key, g => g.First().Value!.Value);
        var ordered = ends.Where(p => p.Value != null).OrderBy(p => p.Distance).ToList();
        for (int i = 1; i < ordered.Count; i++)
        {
            double ds = ordered[i].Distance - ordered[i - 1].Distance;
            double? slope = ds > 1e-12 ? (ordered[i].Value - ordered[i - 1].Value) / ds : null;
            double? cover = groundByDist.TryGetValue(ordered[i].Distance, out double gz) && ordered[i].Value != null
                ? gz - ordered[i].Value!.Value : null;
            diagnostics.Add(new SlopeDiagnostic(ordered[i - 1].CellAddress, ordered[i].CellAddress, ds, slope, cover,
                "진단 표시만 — 쓰기 없음(지반고 유지·자동 갱신 금지)"));
        }
        var recalc = new List<OffsetRecalcCandidate>();
        if (offsetMode == InvertOffsetMode.NodeBased)
        {
            foreach (var end in ends.Where(p => p.Kind == CellKind.Generated || p.Kind == CellKind.Empty))
            {
                var node = nodes.FirstOrDefault(n => Math.Abs(n.Distance - end.Distance) < 1e-9 && n.Value != null);
                if (node == null) continue;
                double currentOffset = end.Value ?? 0;
                recalc.Add(new OffsetRecalcCandidate(end.CellAddress, node.CellAddress, node.Value!.Value,
                    currentOffset, node.Value!.Value,
                    "재계산 후보만 — node 변경은 별도 plan(자동 적용·zero-filling 금지)"));
            }
        }
        string receipt = $"EDIT|feature=G-337|invert-end-only|mode={offsetMode}|candidates={inner.Candidates.Count}|diagnostics={diagnostics.Count}(표시만)|recalc={recalc.Count}(후보만)|지반고유지";
        return new RoleInterpResult(inner.Candidates, errors, diagnostics, recalc, inner.BatchId, sourceRevision, receipt);
    }
}