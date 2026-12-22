using System;
using System.Collections.Generic;
using System.Linq;

namespace ppiep.Core;

public enum CellKind { Empty, Observed, Manual, Formula, Generated }

public sealed record SeriesPoint(
    string SeriesId, string SegmentId, double Distance, double? Value,
    CellKind Kind, string CellAddress);

public enum AnchorPolicy { ObservedOnly, ObservedAndManual }

public sealed record InterpCandidate(
    string CellAddress, string SeriesId, string SegmentId, double Distance, double Value,
    string LeftAnchorAddress, double LeftDistance, double LeftValue,
    string RightAnchorAddress, double RightDistance, double RightValue);

public sealed record InterpProvenance(
    string FeatureId, string BatchId, string CellAddress, string SeriesId, string SegmentId,
    double Distance, double GeneratedValue,
    string LeftAnchorAddress, double LeftDistance, double LeftValue,
    string RightAnchorAddress, double RightDistance, double RightValue,
    string SourceRevision, string CreatedAt);

public sealed record InterpResult(
    IReadOnlyList<InterpCandidate> Candidates, IReadOnlyList<string> Errors,
    string BatchId, string SourceRevision, string Receipt);

public sealed record RestorePlan(
    IReadOnlyList<string> RestoreAddresses, IReadOnlyList<string> Diagnostics, string Receipt);

public static class LinearInterpolationEngine
{
        public static InterpResult Interpolate(
        string featureId, IReadOnlyList<SeriesPoint> points,
        double maxGap, AnchorPolicy anchorPolicy, string sourceRevision)
    {
        var errors = new List<string>();
        var candidates = new List<InterpCandidate>();
        if (string.IsNullOrWhiteSpace(sourceRevision))
            errors.Add("기준 리비전을 지정해야 합니다.");
        if (maxGap <= 0)
            errors.Add("GAP_EXCEEDED: maxGap 양수 명시 필수(간격 정책 기본값 없음).");
        if (errors.Count > 0)
            return new InterpResult(candidates, errors, "", sourceRevision, "");
        string batchId = Guid.NewGuid().ToString("N");
        foreach (var group in points.GroupBy(p => (p.SeriesId, p.SegmentId)))
        {
            var pts = group.OrderBy(p => p.Distance).ToList();
            var dup = pts.GroupBy(p => p.Distance).Where(g => g.Count() > 1).ToList();
            foreach (var d in dup)
                errors.Add($"DUPLICATE_DISTANCE: series={group.Key.SeriesId} segment={group.Key.SegmentId} s={d.Key} 중복 {d.Count()}건.");
            if (dup.Count > 0) continue;
            var anchors = pts.Where(p => p.Kind == CellKind.Observed
                || (anchorPolicy == AnchorPolicy.ObservedAndManual && p.Kind == CellKind.Manual)).ToList();
            foreach (var target in pts.Where(p => p.Kind == CellKind.Empty))
            {
                var left = anchors.Where(a => a.Distance < target.Distance).LastOrDefault();
                var right = anchors.Where(a => a.Distance > target.Distance).FirstOrDefault();
                if (left == null || right == null)
                    continue;
                double gap = right.Distance - left.Distance;
                if (gap > maxGap)
                {
                    errors.Add($"GAP_EXCEEDED: {target.CellAddress} bracket 간격 {gap} > maxGap {maxGap} — 보간 없음.");
                    continue;
                }
                if (left.Value == null || right.Value == null) continue;
                double t = (target.Distance - left.Distance) / gap;
                double value = left.Value.Value + t * (right.Value.Value - left.Value.Value);
                candidates.Add(new InterpCandidate(target.CellAddress, group.Key.SeriesId, group.Key.SegmentId,
                    target.Distance, value,
                    left.CellAddress, left.Distance, left.Value.Value,
                    right.CellAddress, right.Distance, right.Value.Value));
            }
        }
        string receipt = $"EDIT|feature={featureId}|batch={batchId.Substring(0, 8)}|candidates={candidates.Count}|errors={errors.Count}|anchorPolicy={anchorPolicy}|빈셀만(수식·수동 보존)";
        return new InterpResult(candidates, errors, batchId, sourceRevision, receipt);
    }

        public static InterpProvenance ToProvenance(string featureId, InterpResult result, InterpCandidate c)
        => new(featureId, result.BatchId, c.CellAddress, c.SeriesId, c.SegmentId, c.Distance, c.Value,
            c.LeftAnchorAddress, c.LeftDistance, c.LeftValue,
            c.RightAnchorAddress, c.RightDistance, c.RightValue,
            result.SourceRevision, DateTimeOffset.UtcNow.ToString("O"));

        public static RestorePlan PlanRestore(
        IReadOnlyList<SeriesPoint> currentPoints, IReadOnlyList<InterpProvenance> provenance)
    {
        var restore = new List<string>();
        var diagnostics = new List<string>();
        var byAddress = currentPoints.ToDictionary(p => p.CellAddress, StringComparer.Ordinal);
        foreach (var prov in provenance)
        {
            if (!byAddress.TryGetValue(prov.CellAddress, out var cur))
            { diagnostics.Add("복구 제외(셀 부재): " + prov.CellAddress); continue; }
            if (cur.Kind != CellKind.Generated)
            { diagnostics.Add($"복구 제외(종류 불일치 {cur.Kind} — 수식·수동·관측 삭제 금지): " + prov.CellAddress); continue; }
            if (cur.Value == null || Math.Abs(cur.Value.Value - prov.GeneratedValue) > 1e-9)
            { diagnostics.Add("복구 제외(값 불일치 — 생성 후 변경됨, 삭제 금지): " + prov.CellAddress); continue; }
            restore.Add(prov.CellAddress);
        }
        string receipt = $"RESTORE|targets={restore.Count}|diagnostics={diagnostics.Count}|provenance+값 일치만(불일치 삭제 금지)";
        return new RestorePlan(restore, diagnostics, receipt);
    }
}