using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum SmkPairing { NORMAL_RAY, NORMALIZED_STATION }
public enum SmkOrientation { LEFT, RIGHT }
public enum SmkUnmatchedReason { NO_HIT, AMBIGUOUS_HIT, ZERO_WIDTH, ORDER_VIOLATION, CONNECTOR_CROSSING, GAP_BRIDGING }

public sealed record SmkVertex(double X, double Y);
public sealed record SmkCurve(string CurveId, string Revision, IReadOnlyList<SmkVertex> Vertices);
public sealed record SmkMark(string MarkId, string BaseCurve, string TargetCurve, double BaseStation, double TargetStation,
    SmkVertex BasePoint, SmkVertex TargetPoint, double Width, double DirectionDeg, string StyleId);
public sealed record SmkUnmatched(string Reason, SmkUnmatchedReason Code, double BaseStation, string Detail);
public sealed record SmkResidual(string Kind, string Target, string Detail);
public sealed record SmkLoss(string Target, string Kind, string Detail);

public sealed record SmkRequest(
    SmkCurve BaseCurve, SmkCurve TargetCurve, bool RolesExplicit,
    SmkOrientation? Orientation, SmkPairing? Pairing, string StyleId,
    double SampleSpacing, double GapBridgeFactor, double Tolerance, bool DrawConsented, double Epsilon);

public sealed record SmkResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<SmkMark> Marks,
    IReadOnlyList<SmkUnmatched> Unmatched, IReadOnlyList<SmkResidual> Residuals, IReadOnlyList<SmkLoss> Losses,
    int SampledPoints, int MatchedCount, int UnmatchedCount, double BaseLength, double TargetLength,
    double MeanWidth, bool RolesAndOrientationDeclared, bool NoArbitraryIndexMatching,
    bool OrderedCorrespondence, bool NoConnectorCrossing, bool NoGapBridging,
    bool MarkOnlyNoTerrainComputation, bool SourceCurvesPreserved,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class SlopeMarkEngine
{
    public static SmkResult Run(SmkRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var marks = new List<SmkMark>();
        var unmatched = new List<SmkUnmatched>();
        var residuals = new List<SmkResidual>();
        var losses = new List<SmkLoss>();

        if (!req.RolesExplicit) errors.Add("ROLES_UNSPECIFIED: 기준/대상 역할이 명시되지 않음.");
        if (req.Orientation == null) errors.Add("ORIENTATION_UNSPECIFIED: 방향(LEFT/RIGHT) 미명시.");
        if (req.Pairing == null) errors.Add("PAIRING_MODE_UNSPECIFIED: NORMAL_RAY/NORMALIZED_STATION 미명시.");
        if (string.IsNullOrWhiteSpace(req.StyleId)) errors.Add("STYLE_UNSPECIFIED: 표기 스타일 미명시.");
        if (!(req.SampleSpacing > 0)) errors.Add("SAMPLE_SPACING_INVALID: 샘플 간격이 0 이하.");
        var baseC = req.BaseCurve; var tgtC = req.TargetCurve;
        if (baseC == null || baseC.Vertices == null || baseC.Vertices.Count < 2) errors.Add("UNSUPPORTED: 기준선 vertex 부족.");
        if (tgtC == null || tgtC.Vertices == null || tgtC.Vertices.Count < 2) errors.Add("UNSUPPORTED: 대상선 vertex 부족.");
        if (string.Equals(baseC?.Revision, null) || string.IsNullOrWhiteSpace(baseC?.Revision))
            errors.Add("STALE: 기준선 revision 미확인.");
        else if (string.IsNullOrWhiteSpace(tgtC?.Revision)) errors.Add("STALE: 대상선 revision 미확인.");
        if (errors.Count > 0) return Refused(errors);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        IReadOnlyList<SmkVertex> bv = baseC?.Vertices ?? new List<SmkVertex>();
        IReadOnlyList<SmkVertex> tv = tgtC?.Vertices ?? new List<SmkVertex>();
        double baseLen = Length(bv), targetLen = Length(tv);

        string bId = baseC?.CurveId ?? "", bRev = baseC?.Revision ?? "";
        string tId = tgtC?.CurveId ?? "", tRev = tgtC?.Revision ?? "";
        steps.Add($"계획사면 · 기준 '{bId}'@{bRev}(길이 {baseLen:G6}) · 대상 '{tId}'@{tRev}(길이 {targetLen:G6}) · 방향 {req.Orientation} · 매칭 {req.Pairing} · 샘플간격 {req.SampleSpacing:G6} · style {req.StyleId}.");
        steps.Add("**두 curve revision + 역할/방향 명시** 후 명시 pairing mode로만 매칭 — 임의 정점 인덱스 매칭 금지.");
        steps.Add("**기준선을 물리거리로 샘플**하고 대상선은 unique admissible hit 또는 명시 normalized parameter로 대응.");

        var samples = SampleByDistance(bv, req.SampleSpacing);
        int sign = req.Orientation == SmkOrientation.LEFT ? 1 : -1;

        var pending = new List<(double SB, double ST, SmkVertex PB, SmkVertex PT, double Width, double DirDeg)>();
        foreach (var (sB, pB, tan) in samples)
        {
            var n = new SmkVertex(-tan.Y * sign, tan.X * sign);
            var hits = req.Pairing == SmkPairing.NORMAL_RAY
                ? RayHits(pB, n, tv, eps)
                : StationHit(sB / Math.Max(baseLen, eps) * targetLen, tv, eps);

            if (hits.Count == 0)
            {
                unmatched.Add(new SmkUnmatched("NO_HIT", SmkUnmatchedReason.NO_HIT, sB,
                    "admissible 교차 없음 — 임의 대응 금지"));
                continue;
            }
            if (hits.Count > 1)
            {
                unmatched.Add(new SmkUnmatched("AMBIGUOUS_HIT", SmkUnmatchedReason.AMBIGUOUS_HIT, sB,
                    $"교차 {hits.Count}건 — 고유 대응이 아니므로 채택 금지"));
                continue;
            }
            var h = hits[0];
            double width = Math.Sqrt((h.Point.X - pB.X) * (h.Point.X - pB.X) + (h.Point.Y - pB.Y) * (h.Point.Y - pB.Y));
            if (width <= req.Tolerance)
            {
                unmatched.Add(new SmkUnmatched("ZERO_WIDTH", SmkUnmatchedReason.ZERO_WIDTH, sB,
                    "폭 0 — 사면 표기 불가"));
                continue;
            }
            double dirDeg = Math.Atan2(h.Point.Y - pB.Y, h.Point.X - pB.X) * 180.0 / Math.PI;
            pending.Add((sB, h.Station, pB, h.Point, width, dirDeg));
        }

        bool ordered = true;
        for (int i = 1; i < pending.Count; i++)
        {
            if (pending[i].ST + req.Tolerance < pending[i - 1].ST)
            {
                ordered = false;
                unmatched.Add(new SmkUnmatched("ORDER_VIOLATION", SmkUnmatchedReason.ORDER_VIOLATION, pending[i].SB,
                    $"대상 station {pending[i].ST:G6} < 이전 {pending[i - 1].ST:G6} — 순서 역전"));
                pending.RemoveAt(i);
                i--;
            }
        }

        var widths = pending.Select(p => p.Width).ToList();
        double medianW = widths.Count > 0 ? widths.OrderBy(w => w).ElementAt(widths.Count / 2) : 0;
        bool noGapBridge = true;
        for (int i = pending.Count - 1; i >= 0; i--)
        {
            if (medianW > 0 && pending[i].Width > req.GapBridgeFactor * medianW + req.Tolerance)
            {
                noGapBridge = false;
                unmatched.Add(new SmkUnmatched("GAP_BRIDGING", SmkUnmatchedReason.GAP_BRIDGING, pending[i].SB,
                    $"폭 {pending[i].Width:G6} > {req.GapBridgeFactor}×중앙값 {medianW:G6} — 불연속 교량 금지"));
                pending.RemoveAt(i);
            }
        }

        bool noCrossing = true;
        var crossed = new HashSet<int>();
        for (int i = 0; i < pending.Count; i++)
            for (int j = i + 1; j < pending.Count; j++)
            {
                if (SegmentsCross(pending[i].PB, pending[i].PT, pending[j].PB, pending[j].PT, eps))
                {
                    crossed.Add(i); crossed.Add(j);
                }
            }
        if (crossed.Count > 0)
        {
            noCrossing = false;
            for (int i = pending.Count - 1; i >= 0; i--)
                if (crossed.Contains(i))
                {
                    unmatched.Add(new SmkUnmatched("CONNECTOR_CROSSING", SmkUnmatchedReason.CONNECTOR_CROSSING,
                        pending[i].SB, "커넥터가 다른 커넥터와 교차"));
                    pending.RemoveAt(i);
                }
        }

        foreach (var p in pending.OrderBy(p => p.SB))
        {
            string mid = "M" + (marks.Count + 1).ToString(CultureInfo.InvariantCulture);
            marks.Add(new SmkMark(mid, bId, tId, p.SB, p.ST, p.PB, p.PT,
                Math.Round(p.Width, 9), Math.Round(p.DirDeg, 6), req.StyleId));
        }

        double meanWidth = marks.Count > 0 ? marks.Average(m => m.Width) : 0;
        residuals.Add(new SmkResidual("PAIRING_MODE", "SLOPEMARK", $"명시 pairing {req.Pairing} 그대로 적용(휴리스틱 없음)"));
        residuals.Add(new SmkResidual("NO_ARBITRARY_INDEX", "SLOPEMARK",
            "선 길이 차이·불연속에서 정점 인덱스 대응을 사용하지 않음 — 미매칭으로 보고"));
        residuals.Add(new SmkResidual("MARK_TERRAIN_SEPARATED", "SLOPEMARK",
            "사면 표기 그룹만 생성하고 지형 계산/편집은 하지 않음"));
        if (unmatched.Count > 0)
            residuals.Add(new SmkResidual("UNMATCHED_REPORTED", "SLOPEMARK",
                $"미매칭 {unmatched.Count}건 — 사유 코드별로 보고"));

        losses.Add(new SmkLoss("CONTRACT", "SLOPEMARK_P01_NOT_BASELINE",
            "SLOPEMARK-P01은 독립 제안이며 baseline 승격 아님(A12-I027)"));
        losses.Add(new SmkLoss("SOURCE", "CURVES_PRESERVED", "두 기준/대상 선 불변 — 표기 그룹만 파생"));

        steps.Add($"샘플 {samples.Count} · 매칭 {marks.Count} · 미매칭 {unmatched.Count} · 평균폭 {meanWidth:G6}.");
        steps.Add("**순서 대응/폭>0/커넥터 교차 없음/gap 교량 없음** 검증 후 style mark 생성.");

        string commitState = req.DrawConsented && marks.Count > 0
            ? "NOT_APPLIED(slope mark draw plan; host draw pending)" : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-045 계획사면 PROVENANCE]");
        prov.AppendLine("source_curves_preserved=TRUE");
        prov.AppendLine("base_role_and_orientation_declared_required=TRUE");
        prov.AppendLine("no_arbitrary_vertex_index_matching=TRUE");
        prov.AppendLine("ordered_correspondence_verified=TRUE");
        prov.AppendLine("positive_width_required=TRUE");
        prov.AppendLine("no_connector_crossing=TRUE");
        prov.AppendLine("no_gap_bridging=TRUE");
        prov.AppendLine("slope_mark_separated_from_terrain_computation=TRUE");
        prov.AppendLine("contract=SLOPEMARK-P01_PROPOSAL_NOT_BASELINE");
        prov.AppendLine("write_scope=SLOPE_MARK_GROUP_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=A05-T08|CAD-T05|G03-T01|G03-T05");

        var manifest = "[SLOPEMARK MANIFEST]\nbase=" + bId + "@" + bRev +
            "\ntarget=" + tId + "@" + tRev +
            "\nbase_length=" + baseLen.ToString("G9", CultureInfo.InvariantCulture) +
            "\ntarget_length=" + targetLen.ToString("G9", CultureInfo.InvariantCulture) +
            "\norientation=" + req.Orientation + "\npairing=" + req.Pairing +
            "\nsample_spacing=" + req.SampleSpacing.ToString("G9", CultureInfo.InvariantCulture) +
            "\nsamples=" + samples.Count + "\nmarks=" + marks.Count + "\nunmatched=" + unmatched.Count +
            "\nunmatched_reasons=" + string.Join(",", unmatched.Select(u => u.Code.ToString())) +
            "\nmean_width=" + meanWidth.ToString("G9", CultureInfo.InvariantCulture) +
            "\nstyle=" + req.StyleId + "\ncommit_state=" + commitState;

        var receipt = "[G-045 계획사면 RECEIPT]\nmarks=" + marks.Count +
            "\nsamples=" + samples.Count + "\nunmatched=" + unmatched.Count +
            "\nmean_width=" + meanWidth.ToString("G9", CultureInfo.InvariantCulture) +
            "\nbase_modified=FALSE\ntarget_modified=FALSE" +
            "\nwrite_scope=SLOPE_MARK_GROUP_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_SLOPE_MARK_GROUP_AND_REMOVE_BY_RECEIPT";

        return new SmkResult(steps, errors, marks, unmatched, residuals, losses, samples.Count,
            marks.Count, unmatched.Count, Math.Round(baseLen, 9), Math.Round(targetLen, 9),
            Math.Round(meanWidth, 9), true, true, ordered, noCrossing, noGapBridge, true, true,
            commitState, manifest, prov.ToString(), receipt);
    }


    private static double Length(IReadOnlyList<SmkVertex> v)
    {
        double s = 0;
        for (int i = 0; i + 1 < v.Count; i++)
            s += Math.Sqrt((v[i + 1].X - v[i].X) * (v[i + 1].X - v[i].X) + (v[i + 1].Y - v[i].Y) * (v[i + 1].Y - v[i].Y));
        return s;
    }

    private static List<(double S, SmkVertex P, SmkVertex Tangent)> SampleByDistance(
        IReadOnlyList<SmkVertex> v, double spacing)
    {
        var result = new List<(double, SmkVertex, SmkVertex)>();
        double total = Length(v);
        for (double s = 0; s <= total + 1e-9; s += spacing)
        {
            var (p, t) = PointAt(v, s);
            if (p != null) result.Add((Math.Round(s, 9), p, t!));
            if (result.Count > 100000) break;
        }
        var (ep, et) = PointAt(v, total);
        if (ep != null && (result.Count == 0 || Math.Abs(result[result.Count - 1].Item1 - total) > 1e-9))
            result.Add((Math.Round(total, 9), ep, et!));
        return result;
    }

    private static (SmkVertex? P, SmkVertex? T) PointAt(IReadOnlyList<SmkVertex> v, double s)
    {
        double acc = 0;
        for (int i = 0; i + 1 < v.Count; i++)
        {
            double dx = v[i + 1].X - v[i].X, dy = v[i + 1].Y - v[i].Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len <= 1e-12) continue;
            if (acc + len >= s || i == v.Count - 2)
            {
                double t = Math.Min(1.0, Math.Max(0, (s - acc) / len));
                return (new SmkVertex(v[i].X + dx * t, v[i].Y + dy * t),
                        new SmkVertex(dx / len, dy / len));
            }
            acc += len;
        }
        return (null, null);
    }

    private static double StationOfPoint(IReadOnlyList<SmkVertex> v, int segIdx, SmkVertex p)
    {
        double acc = 0;
        for (int i = 0; i < segIdx && i + 1 < v.Count; i++)
            acc += Math.Sqrt((v[i + 1].X - v[i].X) * (v[i + 1].X - v[i].X) + (v[i + 1].Y - v[i].Y) * (v[i + 1].Y - v[i].Y));
        var a = v[segIdx];
        acc += Math.Sqrt((p.X - a.X) * (p.X - a.X) + (p.Y - a.Y) * (p.Y - a.Y));
        return acc;
    }

    private static List<(SmkVertex Point, double Station)> RayHits(SmkVertex origin, SmkVertex dir,
        IReadOnlyList<SmkVertex> v, double eps)
    {
        var hits = new List<(SmkVertex, double)>();
        for (int i = 0; i + 1 < v.Count; i++)
        {
            var p = v[i]; var q = v[i + 1];
            double ex = q.X - p.X, ey = q.Y - p.Y;
            double denom = dir.X * ey - dir.Y * ex;
            if (Math.Abs(denom) <= 1e-12) continue;
            double t = ((p.X - origin.X) * ey - (p.Y - origin.Y) * ex) / denom;
            double u = ((p.X - origin.X) * dir.Y - (p.Y - origin.Y) * dir.X) / denom;
            if (t < -1e-9 || u < -1e-9 || u > 1 + 1e-9) continue;
            var pt = new SmkVertex(origin.X + dir.X * t, origin.Y + dir.Y * t);
            hits.Add((pt, StationOfPoint(v, i, pt)));
        }
        return hits;
    }

    private static List<(SmkVertex Point, double Station)> StationHit(double station,
        IReadOnlyList<SmkVertex> v, double eps)
    {
        var (p, _) = PointAt(v, station);
        if (p == null) return new List<(SmkVertex, double)>();
        return new List<(SmkVertex, double)> { (p, station) };
    }

    private static bool SegmentsCross(SmkVertex a, SmkVertex b, SmkVertex c, SmkVertex d, double eps)
    {
        double d1 = Cross(c, d, a), d2 = Cross(c, d, b), d3 = Cross(a, b, c), d4 = Cross(a, b, d);
        if (((d1 > eps && d2 < -eps) || (d1 < -eps && d2 > eps)) &&
            ((d3 > eps && d4 < -eps) || (d3 < -eps && d4 > eps))) return true;
        return false;
    }

    private static double Cross(SmkVertex o, SmkVertex a, SmkVertex b)
        => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

    private static SmkResult Refused(List<string> errors) =>
        new(new List<string>(), errors, new List<SmkMark>(), new List<SmkUnmatched>(),
            new List<SmkResidual>(), new List<SmkLoss>(), 0, 0, 0, 0, 0, 0,
            true, true, true, true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}