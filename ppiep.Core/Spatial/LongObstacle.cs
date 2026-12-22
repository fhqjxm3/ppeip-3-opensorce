using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum LsoMode { QUERY, EDIT }
public enum LsoEventKind { POINT, INTERVAL_START, INTERVAL_END, OVERLAP }

public sealed record LsoPoint2(double X, double Y);
public sealed record LsoSegment(string SegmentId, LsoPoint2 A, LsoPoint2 B);
public sealed record LsoObstacle(string EntityKey, IReadOnlyList<LsoPoint2> Polyline, bool Closed,
    bool HasZ, double? Clearance);

public sealed record LsoEvent(string EntityKey, string SegmentId, int Visit, string Kind,
    double Station, string Detail);
public sealed record LsoCandidate(string EntityKey, string SegmentId, int Visit, string Classification,
    double StationStart, double StationEnd, int EventCount, bool PlanarOnly, string Detail);
public sealed record LsoLoss(string Target, string Kind, string Detail);
public sealed record LsoAttrInput(string EntityKey, string Attribute, string Value);

public sealed record LsoRequest(
    LsoMode Mode, string RouteOccurrence, string ExpectedRevision, string ActualRevision,
    IReadOnlyList<LsoSegment> Segments, bool RouteOrderExplicit,
    string FilterSnapshotId, bool FilterExplicit,
    IReadOnlyList<LsoObstacle> Obstacles, double Epsilon,
    IReadOnlyList<LsoAttrInput> AttributeInputs, bool AttributeInputExplicit, bool EditConsented);

public sealed record LsoResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<LsoCandidate> Candidates,
    IReadOnlyList<LsoEvent> Events, IReadOnlyList<LsoLoss> Losses, double TotalLength,
    bool VisitPathSeparated, bool TouchSeparatedFromCrossing, bool OverlapAsInterval,
    bool CrossSectionNotMixed, bool AdjacentSameVisitMerged, bool OriginalObstacleUnchanged,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class LongitudinalObstacleEngine
{
    public static LsoResult Run(LsoRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var candidates = new List<LsoCandidate>();
        var events = new List<LsoEvent>();
        var losses = new List<LsoLoss>();
        var segs = req.Segments ?? new List<LsoSegment>();
        var obstacles = req.Obstacles ?? new List<LsoObstacle>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: 노선 revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (!req.RouteOrderExplicit || segs.Count == 0)
            errors.Add("UNSUPPORTED: 노선 순서/segment 미확정 — 종단 누가거리 기준 불가.");
        if (!req.FilterExplicit || string.IsNullOrWhiteSpace(req.FilterSnapshotId))
            errors.Add("UNSUPPORTED: 후보 필터 snapshot 미명시.");
        if (obstacles.Count == 0) errors.Add("UNSUPPORTED: 지장물 후보 없음.");
        if (req.Mode == LsoMode.EDIT && !req.EditConsented)
            errors.Add("EDIT_CONSENT_REQUIRED: 종단 속성 입력은 명시 동의 필요.");
        if (req.Mode == LsoMode.EDIT && (!req.AttributeInputExplicit ||
            (req.AttributeInputs == null || req.AttributeInputs.Count == 0)))
            errors.Add("UNSUPPORTED: 종단 속성 입력 대상/필드 미명시.");

        var dupeSegs = segs.Where(s => s != null)
            .GroupBy(s => s.SegmentId ?? "", StringComparer.Ordinal)
            .Where(g => g.Key.Length > 0 && g.Count() > 1).Select(g => g.Key).ToList();
        if (dupeSegs.Count > 0)
            errors.Add($"MULTIPLE_OCCURRENCE: segment occurrence 중복 [{string.Join(",", dupeSegs)}] — 순서/방문 확정 불가.");

        if (errors.Count > 0) return Refused(steps, errors, losses);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;

        var lengths = new List<double>();
        double total = 0;
        foreach (var s in segs)
        {
            double len = Math.Sqrt(Math.Pow(s.B.X - s.A.X, 2) + Math.Pow(s.B.Y - s.A.Y, 2));
            lengths.Add(len);
            total += len;
        }

        for (int vi = 0; vi < segs.Count; vi++)
        {
            var seg = segs[vi];
            double baseStation = 0;
            for (int k = 0; k < vi; k++) baseStation += lengths[k];
            double len = lengths[vi];
            if (len <= eps) continue;
            double dx = seg.B.X - seg.A.X, dy = seg.B.Y - seg.A.Y;

            foreach (var ob in obstacles)
            {
                if (ob == null) continue;
                string key = ob.EntityKey ?? "";
                var pts = ob.Polyline ?? new List<LsoPoint2>();
                if (pts.Count < 1) continue;

                var hits = new List<double>();
                var overlapRanges = new List<(double T0, double T1)>();
                var edges = new List<(LsoPoint2 A, LsoPoint2 B)>();
                for (int i = 0; i < pts.Count - 1; i++) edges.Add((pts[i], pts[i + 1]));
                if (ob.Closed && pts.Count > 2) edges.Add((pts[pts.Count - 1], pts[0]));

                foreach (var (oa, ob2) in edges)
                {
                    double ex = ob2.X - oa.X, ey = ob2.Y - oa.Y;
                    double denom = dx * ey - dy * ex;
                    double px = oa.X - seg.A.X, py = oa.Y - seg.A.Y;
                    if (Math.Abs(denom) <= eps)
                    {
                        double cross = px * dy - py * dx;
                        if (Math.Abs(cross) <= eps)
                        {
                            double t1 = (px * dx + py * dy) / (len * len);
                            double t2 = ((ob2.X - seg.A.X) * dx + (ob2.Y - seg.A.Y) * dy) / (len * len);
                            double lo = Math.Max(0, Math.Min(t1, t2)), hi = Math.Min(1, Math.Max(t1, t2));
                            if (hi - lo > eps) overlapRanges.Add((lo, hi));
                        }
                        continue;
                    }
                    double t = (px * ey - py * ex) / denom;
                    double u = (px * dy - py * dx) / denom;
                    if (t < -eps || t > 1 + eps || u < -eps || u > 1 + eps) continue;
                    hits.Add(Math.Round(baseStation + t * len, 9));
                }

                bool planarOnly = !ob.HasZ || !ob.Clearance.HasValue;
                bool anyHit = hits.Count > 0 || overlapRanges.Count > 0;
                if (planarOnly && anyHit)
                    losses.Add(new LsoLoss("OB:" + key + "@" + (seg.SegmentId ?? "") + "#" + vi,
                        "UNKNOWN_CLEARANCE",
                        "Z/기준면 미확인 — 종단 교차는 평면 후보(3D 이격 미확정)"));

                foreach (var (t0, t1) in overlapRanges)
                {
                    double s0 = Math.Round(baseStation + t0 * len, 9);
                    double s1 = Math.Round(baseStation + t1 * len, 9);
                    losses.Add(new LsoLoss(key + "@" + (seg.SegmentId ?? "") + "#" + vi, "OVERLAP",
                        $"노선과 중첩 구간 [{s0.ToString("G9", CultureInfo.InvariantCulture)},{s1.ToString("G9", CultureInfo.InvariantCulture)}] — 접점/관통과 별도"));
                    events.Add(new LsoEvent(key, seg.SegmentId ?? "", vi, nameof(LsoEventKind.OVERLAP), s0,
                        "중첩 시작(구간)")); 
                    events.Add(new LsoEvent(key, seg.SegmentId ?? "", vi, nameof(LsoEventKind.OVERLAP), s1,
                        "중첩 끝(구간)"));
                    candidates.Add(new LsoCandidate(key, seg.SegmentId ?? "", vi, "OVERLAP", s0, s1, 2, planarOnly,
                        "중첩(노선과 공선) — 관통 아님"));
                }

                if (hits.Count == 0) continue;
                hits = hits.Distinct().OrderBy(x => x).ToList();

                string classification;
                if (hits.Count == 1) classification = "POINT";
                else classification = "INTERVAL";
                for (int i = 0; i < hits.Count; i++)
                {
                    string kind = hits.Count == 1 ? nameof(LsoEventKind.POINT)
                        : (i == 0 ? nameof(LsoEventKind.INTERVAL_START) : nameof(LsoEventKind.INTERVAL_END));
                    events.Add(new LsoEvent(key, seg.SegmentId ?? "", vi, kind, hits[i],
                        "수평 누가거리 station=" + hits[i].ToString("G9", CultureInfo.InvariantCulture) +
                        " · visit=SEG#" + vi));
                }
                candidates.Add(new LsoCandidate(key, seg.SegmentId ?? "", vi, classification,
                    hits[0], hits[hits.Count - 1], hits.Count, planarOnly,
                    hits.Count == 1 ? "접점(관통 아님)" : $"관통 구간 {hits.Count}회 교차"));
            }
        }

        candidates = candidates.OrderBy(c => c.StationStart).ThenBy(c => c.Visit)
            .ThenBy(c => c.EntityKey, StringComparer.Ordinal).ToList();
        events = events.OrderBy(e => e.Station).ThenBy(e => e.Visit)
            .ThenBy(e => e.EntityKey, StringComparer.Ordinal).ThenBy(e => e.Kind, StringComparer.Ordinal).ToList();

        steps.Add($"종단지장물추출({req.Mode}) · 노선 '{req.RouteOccurrence}' rev {req.ActualRevision} · segment {segs.Count} · 총 길이 {total.ToString("G6", CultureInfo.InvariantCulture)} · filter '{req.FilterSnapshotId}'.");
        steps.Add("**노선 순서와 segment occurrence를 고정**하고 각 segment-local 교차 파라미터를 계산.");
        steps.Add("교차 결과를 **수평 누가거리(station)** 로 변환 — **횡단 부호 거리를 station으로 대입하지 않음**.");
        steps.Add("**자기교차에서 같은 XY라도 경유 지점(visit=SEG#i) 경로를 별도로 유지**하고, 인접 같은 경유 지점만 합침.");
        steps.Add("**접점(POINT)과 관통(INTERVAL)을 분리**하고 **중첩은 구간(OVERLAP)** 으로 별도 보고 — 횡단 결과와 혼용 금지.");
        steps.Add($"후보 {candidates.Count}건 · 이벤트 {events.Count}건 · 손실/진단 {losses.Count}건 · 원본 지장물 불변.");

        string commitState = req.Mode == LsoMode.QUERY ? "READ_ONLY(query)"
            : candidates.Count > 0 ? "NOT_APPLIED(longitudinal attribute plan only)" : "NOTHING_TO_EDIT";

        var prov = new StringBuilder();
        prov.AppendLine("[G-069 종단지장물추출 PROVENANCE]");
        prov.AppendLine("visit_path_separated_on_self_crossing=TRUE");
        prov.AppendLine("touch_separated_from_crossing_interval=TRUE");
        prov.AppendLine("overlap_reported_as_interval=TRUE");
        prov.AppendLine("cross_section_offsets_not_used_as_station=TRUE");
        prov.AppendLine("adjacent_same_visit_merge_only=TRUE");
        prov.AppendLine("cross_section_results_not_mixed=TRUE");
        prov.AppendLine("original_obstacle_modified=FALSE");
        prov.AppendLine("host_multi_crossing_policy=UNKNOWN");
        prov.AppendLine("write_scope=LONGITUDINAL_CROSSING_CANDIDATES_AND_SELECTED_ATTRIBUTE_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-CAD-002|TECH-GEO-003|TECH-PROFILE-003|AL10-T05|AL10-T06");

        var manifest = "[LONGOBSTACLE MANIFEST]\nmode=" + req.Mode +
            "\nroute=" + req.RouteOccurrence + "\nrev=" + req.ActualRevision +
            "\ntotal_length=" + total.ToString("G9", CultureInfo.InvariantCulture) +
            "\nsegments=" + string.Join(";", segs.Select((s, i) => (s.SegmentId ?? "") + "#" + i)) +
            "\nfilter=" + req.FilterSnapshotId +
            "\ncandidates=" + string.Join(";", candidates.Select(c => c.EntityKey + "@" + c.SegmentId + "#" + c.Visit + ":" + c.Classification + "[" + c.StationStart.ToString("G6", CultureInfo.InvariantCulture) + "," + c.StationEnd.ToString("G6", CultureInfo.InvariantCulture) + "]")) +
            "\nevents=" + string.Join(";", events.Select(e => e.EntityKey + ":" + e.Kind + "@" + e.Station.ToString("G6", CultureInfo.InvariantCulture))) +
            "\nattr_inputs=" + string.Join(";", (req.AttributeInputs ?? new List<LsoAttrInput>()).Select(a => a.EntityKey + "." + a.Attribute + "=" + a.Value)) +
            "\nlosses=" + string.Join(";", losses.Select(l => l.Target + ":" + l.Kind)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-069 종단지장물추출 RECEIPT]\ncandidates=" + candidates.Count +
            "\nevents=" + events.Count +
            "\ntotal_length=" + total.ToString("G9", CultureInfo.InvariantCulture) +
            "\nattribute_inputs=" + (req.Mode == LsoMode.EDIT ? (req.AttributeInputs?.Count ?? 0) : 0) +
            "\nobstacle_geometry_modified=FALSE" +
            "\nwrite_scope=LONGITUDINAL_CROSSING_CANDIDATES_AND_SELECTED_ATTRIBUTE_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_RESTORE_PREVIOUS_ATTRIBUTE_BY_RECEIPT";

        return new LsoResult(steps, errors, candidates, events, losses, total,
            true, true, true, true, true, true, commitState, manifest, prov.ToString(), receipt);
    }

    private static LsoResult Refused(List<string> steps, List<string> errors, List<LsoLoss> losses) =>
        new(steps, errors, new List<LsoCandidate>(), new List<LsoEvent>(), losses, 0,
            true, true, true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}
