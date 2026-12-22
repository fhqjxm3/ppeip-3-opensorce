using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum TdMetric { Planar, Spatial }
public enum TdWrap { NoWrap, AllowWrap }
public enum TdEqualPolicy { Unset, Empty, FullCycle }

public sealed record TdSegment((double X, double Y, double Z) A, (double X, double Y, double Z) B, double Bulge, double StartWidth, double EndWidth);
public sealed record TdOccurrence(int Seg, double Distance, double T);
public sealed record TdPiece(
    (double X, double Y, double Z) A, (double X, double Y, double Z) B,
    double Bulge, double StartWidth, double EndWidth,
    int SourceSeg, double RawStart, double RawEnd);

public sealed record TdRequest(
    string CurveId,
    string Revision,
    string ScopeRevision,
    IReadOnlyList<TdSegment> Segments,
    bool Closed,
    TdMetric Metric,
    TdWrap Wrap,
    TdEqualPolicy EqualPolicy,
    double Start,
    double End,
    double StationOffset,
    (double X, double Y)? StartPick = null,
    (double X, double Y)? EndPick = null,
    int StartOccurrence = -1,
    int EndOccurrence = -1,
    double PickTolerance = 1e-6);

public sealed record TdResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<TdOccurrence> StartCandidates,
    IReadOnlyList<TdOccurrence> EndCandidates,
    double TotalLength,
    double RawStart,
    double RawEnd,
    IReadOnlyList<TdPiece> Pieces,
    double DisplayStart,
    double DisplayEnd,
    string Provenance,
    string Receipt);

public static class TraceDistEngine
{
    private const double Eps = 1e-9;

    public static TdResult Run(TdRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var startCand = new List<TdOccurrence>();
        var endCand = new List<TdOccurrence>();

        if (string.IsNullOrWhiteSpace(req.ScopeRevision)) errors.Add("STALE: 범위 revision 동결 필수.");
        if (req.Revision != req.ScopeRevision) errors.Add("STALE: 곡선 revision 불일치.");
        if (req.Segments == null || req.Segments.Count == 0) errors.Add("DEGENERATE: 세그먼트 없음.");
        if (req.PickTolerance <= 0) errors.Add("TOLERANCE_INVALID: 선택 공차 양수 명시.");
        if (errors.Count > 0) return Refused(steps, errors, startCand, endCand);

        var segs = req.Segments!;
        int n = segs.Count;
        var lens = new double[n];
        var cum = new double[n + 1];
        for (int i = 0; i < n; i++)
        {
            lens[i] = SegLength(segs[i], req.Metric);
            cum[i + 1] = cum[i] + lens[i];
        }
        double L = cum[n];
        if (L <= Eps) { errors.Add("ZERO_LENGTH: 곡선 전체 길이 0 — 구간 정의 불가."); return Refused(steps, errors, startCand, endCand); }
        steps.Add($"누적 메트릭({req.Metric}): 세그먼트 {n} · 전체 길이 {L:G9}(호 길이=|sweep|·r — 현 길이 대체 금지).");

        double s = req.Start, e = req.End;
        if (req.StartPick.HasValue)
        {
            startCand.AddRange(FindOccurrences(segs, lens, cum, req.StartPick.Value, req.PickTolerance, req.Metric));
            if (startCand.Count == 0) { errors.Add("OUT_OF_RANGE: 시작 선택 점이 곡선 위 아님."); return Refused(steps, errors, startCand, endCand); }
            if (startCand.Count > 1 && req.StartOccurrence < 0)
            { errors.Add($"AMBIGUOUS_OCCURRENCE: 시작 점 occurrence {startCand.Count}개 — 위치만으로 병합 금지·확정 필요."); return Refused(steps, errors, startCand, endCand); }
            int idx = req.StartOccurrence >= 0 ? req.StartOccurrence : 0;
            if (idx >= startCand.Count) { errors.Add("OUT_OF_RANGE: 시작 occurrence 인덱스 범위 초과."); return Refused(steps, errors, startCand, endCand); }
            s = startCand[idx].Distance;
            steps.Add($"시작 occurrence 확정: seg{startCand[idx].Seg} s={s:G9}.");
        }
        if (req.EndPick.HasValue)
        {
            endCand.AddRange(FindOccurrences(segs, lens, cum, req.EndPick.Value, req.PickTolerance, req.Metric));
            if (endCand.Count == 0) { errors.Add("OUT_OF_RANGE: 종료 선택 점이 곡선 위 아님."); return Refused(steps, errors, startCand, endCand); }
            if (endCand.Count > 1 && req.EndOccurrence < 0)
            { errors.Add($"AMBIGUOUS_OCCURRENCE: 종료 점 occurrence {endCand.Count}개 — 확정 필요."); return Refused(steps, errors, startCand, endCand); }
            int idx = req.EndOccurrence >= 0 ? req.EndOccurrence : 0;
            if (idx >= endCand.Count) { errors.Add("OUT_OF_RANGE: 종료 occurrence 범위 초과."); return Refused(steps, errors, startCand, endCand); }
            e = endCand[idx].Distance;
            steps.Add($"종료 occurrence 확정: seg{endCand[idx].Seg} e={e:G9}.");
        }

        if (s < -Eps || s > L + Eps || e < -Eps || e > L + Eps)
        { errors.Add($"OUT_OF_RANGE: s={s:G9}/e={e:G9} 범위 [0,{L:G9}] 위반."); return Refused(steps, errors, startCand, endCand); }
        s = Math.Min(L, Math.Max(0, s)); e = Math.Min(L, Math.Max(0, e));

        var intervals = new List<(double Lo, double Hi)>();
        if (Math.Abs(s - e) <= Eps)
        {
            if (req.EqualPolicy == TdEqualPolicy.Unset)
            { errors.Add("EQUAL_POLICY_REQUIRED: s=e — EMPTY/FULL_CYCLE 명시 선택 필수(기본값 없음)."); return Refused(steps, errors, startCand, endCand); }
            if (req.EqualPolicy == TdEqualPolicy.Empty) steps.Add("s=e EMPTY 정책 — 빈 구간(overlay 없음).");
            else
            {
                if (!req.Closed) { errors.Add("WRAP_POLICY_REQUIRED: FULL_CYCLE은 폐합 곡선 전용."); return Refused(steps, errors, startCand, endCand); }
                intervals.Add((0, L));
                steps.Add("s=e FULL_CYCLE 정책 — 전체 폐합 구간(seam 보존).");
            }
        }
        else if (s < e) intervals.Add((s, e));
        else
        {
            if (!req.Closed || req.Wrap != TdWrap.AllowWrap)
            { errors.Add("WRAP_POLICY_REQUIRED: s>e 역방향 — 폐합+명시 Wrap 전용(암묵 최단 경로/modulo 금지)."); return Refused(steps, errors, startCand, endCand); }
            intervals.Add((s, L)); intervals.Add((0, e));
            steps.Add($"seam 통과 방향 구간: 두 정렬 조각 [{s:G9},{L:G9}] + [0,{e:G9}](seam occurrence 보존).");
        }

        var pieces = new List<TdPiece>();
        foreach (var (lo, hi) in intervals)
        {
            for (int i = 0; i < n; i++)
            {
                if (cum[i] >= hi - Eps || cum[i + 1] <= lo + Eps) continue;
                if (lens[i] <= Eps) continue;
                double f0 = Math.Max(0, (lo - cum[i]) / lens[i]);
                double f1 = Math.Min(1, (hi - cum[i]) / lens[i]);
                if (f1 - f0 <= Eps) continue;
                var seg = segs[i];
                var p0 = PointAt(seg, f0, req.Metric);
                var p1 = PointAt(seg, f1, req.Metric);
                double subBulge = Math.Abs(seg.Bulge) <= 1e-12 ? 0 : Math.Tan(4 * Math.Atan(seg.Bulge) * (f1 - f0) / 4);
                double w0 = seg.StartWidth + (seg.EndWidth - seg.StartWidth) * f0;
                double w1 = seg.StartWidth + (seg.EndWidth - seg.StartWidth) * f1;
                pieces.Add(new TdPiece(p0, p1, subBulge, w0, w1, i, Math.Max(lo, cum[i]), Math.Min(hi, cum[i + 1])));
            }
        }
        steps.Add($"절단 조각 {pieces.Count}건 — 폭/계보 보존·해석적 경계 절단.");

        double dispS = s + req.StationOffset, dispE = e + req.StationOffset;
        var prov = BuildProvenance(req, L, pieces, s, e);
        var receipt = BuildReceipt(req, L, pieces, s, e, dispS, dispE);
        return new TdResult(steps, errors, startCand, endCand, L, s, e, pieces, dispS, dispE, prov, receipt);
    }

    private static double MDist((double X, double Y, double Z) a, (double X, double Y, double Z) b, TdMetric m)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y, dz = m == TdMetric.Spatial ? b.Z - a.Z : 0;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private static double SegLength(TdSegment seg, TdMetric m)
    {
        double chord = MDist(seg.A, seg.B, m);
        if (Math.Abs(seg.Bulge) <= 1e-12) return chord;
        double theta = Math.Abs(4 * Math.Atan(seg.Bulge));
        double sinHalf = Math.Sin(theta / 2);
        if (sinHalf <= 1e-12) return chord;
        double r = chord / (2 * sinHalf);
        return r * theta;
    }

    private static (double X, double Y, double Z) PointAt(TdSegment seg, double f, TdMetric m)
    {
        if (Math.Abs(seg.Bulge) <= 1e-12 || f <= 0)
            return (seg.A.X + (seg.B.X - seg.A.X) * f, seg.A.Y + (seg.B.Y - seg.A.Y) * f, seg.A.Z + (seg.B.Z - seg.A.Z) * f);
        if (f >= 1) return seg.B;
        double theta = 4 * Math.Atan(seg.Bulge);
        double chord = MDist(seg.A, seg.B, m);
        double r = chord / (2 * Math.Sin(Math.Abs(theta) / 2));
        var un = (X: 0.0, Y: 0.0, Z: 1.0);
        double dx = seg.B.X - seg.A.X, dy = seg.B.Y - seg.A.Y;
        double c3 = Math.Sqrt(dx * dx + dy * dy);
        if (c3 < 1e-12) return seg.A;
        var mid = ((seg.A.X + seg.B.X) / 2, (seg.A.Y + seg.B.Y) / 2, (seg.A.Z + seg.B.Z) / 2);
        double h = r * Math.Cos(theta / 2);
        double sign = seg.Bulge >= 0 ? 1 : -1;
        var chordDir = (dx / c3, dy / c3, 0.0);
        var perp = (un.Y * chordDir.Item3 - un.Z * chordDir.Item2, un.Z * chordDir.Item1 - un.X * chordDir.Item3, un.X * chordDir.Item2 - un.Y * chordDir.Item1);
        var center = (mid.Item1 - sign * h * perp.Item1, mid.Item2 - sign * h * perp.Item2, mid.Item3 - sign * h * perp.Item3);
        var radA = (seg.A.X - center.Item1, seg.A.Y - center.Item2, seg.A.Z - center.Item3);
        double ang = theta * f;
        double c = Math.Cos(ang), s = Math.Sin(ang);
        var rot = (
            radA.Item1 * c + (un.Y * radA.Item3 - un.Z * radA.Item2) * s + un.X * (un.X * radA.Item1 + un.Y * radA.Item2 + un.Z * radA.Item3) * (1 - c),
            radA.Item2 * c + (un.Z * radA.Item1 - un.X * radA.Item3) * s + un.Y * (un.X * radA.Item1 + un.Y * radA.Item2 + un.Z * radA.Item3) * (1 - c),
            radA.Item3 * c + (un.X * radA.Item2 - un.Y * radA.Item1) * s + un.Z * (un.X * radA.Item1 + un.Y * radA.Item2 + un.Z * radA.Item3) * (1 - c));
        return (center.Item1 + rot.Item1, center.Item2 + rot.Item2, center.Item3 + rot.Item3);
    }

    private static List<TdOccurrence> FindOccurrences(IReadOnlyList<TdSegment> segs, double[] lens, double[] cum, (double X, double Y) pick, double tol, TdMetric m)
    {
        var list = new List<TdOccurrence>();
        for (int i = 0; i < segs.Count; i++)
        {
            var seg = segs[i];
            if (Math.Abs(seg.Bulge) <= 1e-12)
            {
                double dx = seg.B.X - seg.A.X, dy = seg.B.Y - seg.A.Y;
                double rr = dx * dx + dy * dy;
                if (rr < 1e-24) continue;
                double t = ((pick.X - seg.A.X) * dx + (pick.Y - seg.A.Y) * dy) / rr;
                if (t < -tol || t > 1 + tol) continue;
                t = Math.Min(1, Math.Max(0, t));
                double px = seg.A.X + dx * t, py = seg.A.Y + dy * t;
                if (Math.Sqrt((pick.X - px) * (pick.X - px) + (pick.Y - py) * (pick.Y - py)) <= tol)
                    list.Add(new TdOccurrence(i, cum[i] + t * lens[i], t));
            }
            else
            {
                double best = double.MaxValue; double bestT = 0;
                for (int k = 0; k <= 256; k++)
                {
                    double t = k / 256.0;
                    var p = PointAt(seg, t, m);
                    double d = Math.Sqrt((pick.X - p.X) * (pick.X - p.X) + (pick.Y - p.Y) * (pick.Y - p.Y));
                    if (d < best) { best = d; bestT = t; }
                }
                if (best <= tol) list.Add(new TdOccurrence(i, cum[i] + bestT * lens[i], bestT));
            }
        }
        return list;
    }

    private static TdResult Refused(List<string> steps, List<string> errors, List<TdOccurrence> sc, List<TdOccurrence> ec)
    {
        steps.Add("거절: 게이트 미충족 — 소스 보존(overlay 없음).");
        return new TdResult(steps, errors, sc, ec, 0, 0, 0, Array.Empty<TdPiece>(), 0, 0, "",
            "result=REFUSED source_preserved=TRUE no_overlay=TRUE");
    }

    private static string BuildProvenance(TdRequest req, double L, IReadOnlyList<TdPiece> pieces, double s, double e)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-158 Trace PolyLine PROVENANCE]");
        sb.AppendLine($"curve={req.CurveId}@{req.Revision} metric={req.Metric} wrap={req.Wrap} equal_policy={req.EqualPolicy} closed={req.Closed}");
        sb.AppendLine($"total_length={L:G9} raw_start={s:G9} raw_end={e:G9} pieces={pieces.Count}");
        sb.AppendLine("no_chord_length_substitution=TRUE");
        sb.AppendLine("equal_xy_not_equal_station=TRUE");
        sb.AppendLine("no_implicit_shortest_path_or_modulo=TRUE");
        sb.AppendLine("seam_occurrence_preserved=TRUE");
        sb.AppendLine("raw_distances_before_display=TRUE");
        sb.AppendLine("source_unchanged_overlay=TRUE");
        return sb.ToString();
    }

    private static string BuildReceipt(TdRequest req, double L, IReadOnlyList<TdPiece> pieces, double s, double e, double dispS, double dispE)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-158 Trace PolyLine RECEIPT]");
        sb.AppendLine($"total_length={L:G9}");
        sb.AppendLine($"raw_interval=[{s:G9},{e:G9}]");
        sb.AppendLine($"display_interval=[{dispS:G9},{dispE:G9}] station_offset={req.StationOffset:G9}");
        sb.AppendLine($"overlay_pieces={pieces.Count}");
        sb.AppendLine("host_roundtrip=HOST_PENDING");
        sb.AppendLine("commit_gate=OVERLAY_NEW_POLYLINE_READBACK");
        return sb.ToString();
    }
}