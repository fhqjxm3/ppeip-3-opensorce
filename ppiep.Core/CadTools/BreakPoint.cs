using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum BpMode { Position, Parameter }
public enum BpAttrPolicy { PreserveAll, ExplicitOnly }
public enum BpClosedRule { Reject, Unroll }

public sealed record BpCurve(
    string EntityId,
    string Revision,
    IReadOnlyList<(double X, double Y, double Z)> Vertices,
    IReadOnlyList<double> Bulges,
    IReadOnlyList<double> StartWidths,
    IReadOnlyList<double> EndWidths,
    bool Closed,
    string Layer,
    string Color,
    string Linetype,
    IReadOnlyList<string> XDataApps);

public sealed record BpRequest(
    BpCurve Curve,
    BpMode Mode,
    double SplitX,
    double SplitY,
    int ParamSegment,
    double ParamT,
    int? ExplicitSegment,
    double Tolerance,
    double NearEndpoint,
    BpAttrPolicy AttrPolicy,
    IReadOnlyList<string> AllowedXDataApps,
    BpClosedRule ClosedRule);

public sealed record BpChild(
    string PlannedId,
    IReadOnlyList<(double X, double Y, double Z)> Vertices,
    IReadOnlyList<double> Bulges,
    IReadOnlyList<double> StartWidths,
    IReadOnlyList<double> EndWidths,
    decimal Length);

public sealed record BpResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<BpChild> Children,
    (double X, double Y, double Z) SplitPoint,
    int Segment,
    double Parameter,
    double ArcLengthAtSplit,
    decimal SourceLength,
    string Lineage,
    string Provenance,
    string Receipt);

public static class BreakPointEngine
{
    private static string F(double v) => v.ToString("0.##########", CultureInfo.InvariantCulture);
    private static string FD(decimal v) => v.ToString("0.##########", CultureInfo.InvariantCulture);

    public static BpResult Run(BpRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var c0 = req.Curve;

        if (c0 == null || string.IsNullOrWhiteSpace(c0.EntityId)) errors.Add("ENTITY_REQUIRED: 대상 곡선 명시.");
        else
        {
            if (string.IsNullOrWhiteSpace(c0.Revision)) errors.Add("STALE: revision 명시 필수.");
            if (c0.Vertices == null || c0.Vertices.Count < 2) errors.Add("CURVE_INVALID: 정점 2개 이상.");
            if (c0.Vertices != null && c0.Vertices.Any(p => !Fin(p.X) || !Fin(p.Y) || !Fin(p.Z)))
                errors.Add("NONFINITE: 비유한 좌표(0 치환 금지).");
        }
        if (req.Tolerance <= 0) errors.Add("TOLERANCE_INVALID: 허용오차 양수 명시.");
        if (req.NearEndpoint < 0) errors.Add("POLICY_INVALID: 근끝점 거리 0 이상 명시.");
        if (req.Mode == BpMode.Parameter && (req.ParamT <= 0 || req.ParamT >= 1))
            errors.Add("PARAMETER_INVALID: 세그먼트 내 t는 (0,1) 개구간.");
        if (errors.Count > 0) return Empty(steps, errors);
        var c = c0!;

        int n = c.Vertices!.Count;
        int segCount = c.Closed ? n : n - 1;
        if (c.Bulges.Count < segCount || c.StartWidths.Count < segCount || c.EndWidths.Count < segCount)
        { errors.Add("CURVE_INVALID: 세그먼트별 bulge/폭 배열 부족."); return Empty(steps, errors); }
        if (c.Closed && req.ClosedRule == BpClosedRule.Reject)
        { errors.Add("CLOSED_TOPOLOGY: 폐곡선은 명시 토폴로지 규칙 필수(Reject 정책 — 원본 보존)."); return Empty(steps, errors); }

        if (req.AttrPolicy == BpAttrPolicy.ExplicitOnly)
        {
            var allowed = new HashSet<string>(req.AllowedXDataApps ?? Array.Empty<string>());
            var unknown = c.XDataApps.Where(a => !allowed.Contains(a)).ToList();
            if (unknown.Count > 0)
            { errors.Add($"ATTRIBUTE_LOSS: 미지 XData 앱 [{string.Join(",", unknown)}] 보존 불가 — 대상 변경 없음(묵시 삭제 금지)."); return Empty(steps, errors); }
        }

        int seg; double t; (double X, double Y, double Z) sp;
        if (req.Mode == BpMode.Position)
        {
            var candidates = new List<(int seg, double t, double dist, (double, double, double) pt)>();
            for (int i = 0; i < segCount; i++)
            {
                var a = c.Vertices[i]; var b = c.Vertices[(i + 1) % n];
                double bulge = c.Bulges[i];
                if (Math.Abs(bulge) < 1e-12)
                {
                    double dx = b.X - a.X, dy = b.Y - a.Y;
                    double len2 = dx * dx + dy * dy;
                    if (len2 < 1e-24) continue;
                    double tt = ((req.SplitX - a.X) * dx + (req.SplitY - a.Y) * dy) / len2;
                    if (tt < 0 || tt > 1) continue;
                    var proj = (a.X + tt * dx, a.Y + tt * dy, a.Z + tt * (b.Z - a.Z));
                    double d = Math.Sqrt((req.SplitX - proj.Item1) * (req.SplitX - proj.Item1) + (req.SplitY - proj.Item2) * (req.SplitY - proj.Item2));
                    if (d <= req.Tolerance) candidates.Add((i, tt, d, proj));
                }
                else
                {
                    var arc = ArcFrom(a, b, bulge);
                    if (arc == null) { errors.Add($"CURVE_INVALID: 세그먼트 {i} 호 해석 실패."); return Empty(steps, errors); }
                    var (cx, cy, r, a1, sweep) = arc.Value;
                    double qa = Math.Atan2(req.SplitY - cy, req.SplitX - cx);
                    double rel = NormAngle(qa - a1, sweep);
                    if (rel < 0 || rel > Math.Abs(sweep)) continue;
                    double radial = Math.Abs(Math.Sqrt((req.SplitX - cx) * (req.SplitX - cx) + (req.SplitY - cy) * (req.SplitY - cy)) - r);
                    if (radial > req.Tolerance) continue;
                    double tt = rel / Math.Abs(sweep);
                    double za = a.Z + tt * (b.Z - a.Z);
                    candidates.Add((i, tt, radial, (cx + r * Math.Cos(qa), cy + r * Math.Sin(qa), za)));
                }
            }
            if (candidates.Count == 0)
            { errors.Add("POINT_OFF_CURVE: 허용오차 내 곡선 위 점 없음(가장 가까운 점 대체 금지)."); return Empty(steps, errors); }
            if (candidates.Count > 1 && req.ExplicitSegment == null)
            { errors.Add($"AMBIGUOUS_PARAMETER: 유효 후보 {candidates.Count}건 — 명시 세그먼트 필수(자동 첫 매칭 금지)."); return Empty(steps, errors); }
            var pick = req.ExplicitSegment != null
                ? candidates.FirstOrDefault(x => x.seg == req.ExplicitSegment.Value)
                : candidates[0];
            if (req.ExplicitSegment != null && pick.seg != req.ExplicitSegment.Value)
            { errors.Add("AMBIGUOUS_PARAMETER: 명시 세그먼트가 후보에 없음."); return Empty(steps, errors); }
            seg = pick.seg; t = pick.t; sp = pick.pt;
        }
        else
        {
            seg = req.ParamSegment;
            if (seg < 0 || seg >= segCount)
            { errors.Add("PARAMETER_INVALID: 세그먼트 범위 밖."); return Empty(steps, errors); }
            t = req.ParamT;
            var a = c.Vertices[seg]; var b = c.Vertices[(seg + 1) % n];
            double bulge = c.Bulges[seg];
            if (Math.Abs(bulge) < 1e-12) sp = (a.X + t * (b.X - a.X), a.Y + t * (b.Y - a.Y), a.Z + t * (b.Z - a.Z));
            else
            {
                var arc = ArcFrom(a, b, bulge);
                if (arc == null) { errors.Add("CURVE_INVALID: 호 해석 실패."); return Empty(steps, errors); }
                var (cx, cy, r, a1, sweep) = arc.Value;
                double ang = a1 + sweep * t;
                sp = (cx + r * Math.Cos(ang), cy + r * Math.Sin(ang), a.Z + t * (b.Z - a.Z));
            }
        }

        for (int i = 0; i < n; i++)
        {
            var v = c.Vertices[i];
            double d = Math.Sqrt((sp.X - v.X) * (sp.X - v.X) + (sp.Y - v.Y) * (sp.Y - v.Y));
            if (d <= req.NearEndpoint || t <= 1e-9 || t >= 1 - 1e-9)
            { errors.Add($"ENDPOINT_SPLIT: 분할점이 정점 {i} 근접(거리 {F(d)} ≤ 근끝점 {F(req.NearEndpoint)}) — 거절(원본 보존)."); return Empty(steps, errors); }
        }

        double wSplit = c.StartWidths[seg] + t * (c.EndWidths[seg] - c.StartWidths[seg]);

        var children = new List<BpChild>();
        if (c.Closed && req.ClosedRule == BpClosedRule.Unroll)
        {
            var verts = new List<(double, double, double)> { sp };
            var bulges = new List<double>();
            var sw = new List<double>(); var ew = new List<double>();
            double bulge2 = SubBulge(c.Bulges[seg], t, 1.0);
            verts.Add(c.Vertices[(seg + 1) % n]);
            bulges.Add(bulge2); sw.Add(wSplit); ew.Add(c.EndWidths[seg]);
            for (int k = 1; k < segCount; k++)
            {
                int i = (seg + k) % segCount;
                int nv = (seg + k + 1) % n;
                verts.Add(c.Vertices[nv]);
                bulges.Add(c.Bulges[i]); sw.Add(c.StartWidths[i]); ew.Add(c.EndWidths[i]);
            }
            double bulge1 = SubBulge(c.Bulges[seg], 0.0, t);
            verts.Add(sp);
            bulges.Add(bulge1); sw.Add(c.StartWidths[seg]); ew.Add(wSplit);
            children.Add(new BpChild("child1", verts, bulges, sw, ew, PolyLength(verts, bulges)));
        }
        else
        {
            var v1 = new List<(double, double, double)>();
            var b1 = new List<double>(); var sw1 = new List<double>(); var ew1 = new List<double>();
            for (int i = 0; i <= seg; i++) v1.Add(c.Vertices[i]);
            for (int i = 0; i < seg; i++) { b1.Add(c.Bulges[i]); sw1.Add(c.StartWidths[i]); ew1.Add(c.EndWidths[i]); }
            v1.Add(sp);
            b1.Add(SubBulge(c.Bulges[seg], 0.0, t)); sw1.Add(c.StartWidths[seg]); ew1.Add(wSplit);
            children.Add(new BpChild("child1", v1, b1, sw1, ew1, PolyLength(v1, b1)));

            var v2 = new List<(double, double, double)> { sp };
            var b2 = new List<double>(); var sw2 = new List<double>(); var ew2 = new List<double>();
            for (int i = seg + 1; i < n; i++) v2.Add(c.Vertices[i]);
            b2.Add(SubBulge(c.Bulges[seg], t, 1.0)); sw2.Add(wSplit); ew2.Add(c.EndWidths[seg]);
            for (int i = seg + 1; i < segCount; i++) { b2.Add(c.Bulges[i]); sw2.Add(c.StartWidths[i]); ew2.Add(c.EndWidths[i]); }
            children.Add(new BpChild("child2", v2, b2, sw2, ew2, PolyLength(v2, b2)));
        }

        var srcVerts = c.Vertices.ToList();
        if (c.Closed) srcVerts.Add(c.Vertices[0]);
        decimal srcLen = PolyLength(srcVerts, c.Bulges.Take(segCount).ToList());
        decimal childSum = children.Sum(x => x.Length);
        if (Math.Abs((double)(childSum - srcLen)) > req.Tolerance)
        { errors.Add($"LENGTH_MISMATCH: 자식 길이 합 {FD(childSum)} ≠ 원본 {FD(srcLen)}(허용오차 초과 — 원본 보존)."); return Empty(steps, errors); }

        double arcAtSplit = ArcLengthTo(c, seg, t);
        string lineage = $"{c.EntityId} → [{string.Join(",", children.Select(x => x.PlannedId))}] (split seg={seg} t={F(t)})";

        steps.Add($"분할: 세그먼트 {seg} · t={F(t)} · 점=({F(sp.X)},{F(sp.Y)},{F(sp.Z)}) · 호길이@분할={F(arcAtSplit)}(파라미터와 별도).");
        steps.Add($"자식 {children.Count}건 · 길이 합={FD(childSum)} = 원본 {FD(srcLen)}(오차 {FD(Math.Abs(childSum - srcLen))} ≤ {F(req.Tolerance)}).");
        steps.Add($"속성: COPY(layer/color/linetype)·REISSUE(자식 신규 ID)·DERIVE(길이 재계산)·ALLOCATE(명시 규칙 없음 — 누적량 복사 합산 금지)·XData={req.AttrPolicy}.");
        steps.Add("원자성 게이트: 자식 전부 생성+readback 검증 후 원본 삭제 단일 트랜잭션(실패 시 원본 보존·자동 rollback 성공 단정 금지).");

        return new BpResult(steps, errors, children, sp, seg, t, arcAtSplit, srcLen, lineage,
            BuildProvenance(req, children, sp, seg, t, srcLen, childSum), BuildReceipt(req, children, seg, t, srcLen, childSum));
    }

    private static bool Fin(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

    private static (double cx, double cy, double r, double a1, double sweep)? ArcFrom(
        (double X, double Y, double Z) a, (double X, double Y, double Z) b, double bulge)
    {
        double mx = (a.X + b.X) / 2, my = (a.Y + b.Y) / 2;
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double chord = Math.Sqrt(dx * dx + dy * dy);
        if (chord < 1e-12) return null;
        double sx = mx + (dy / chord) * (bulge * chord / 2);
        double sy = my + (-dx / chord) * (bulge * chord / 2);
        double d = 2 * (a.X * (sy - b.Y) + sx * (b.Y - a.Y) + b.X * (a.Y - sy));
        if (Math.Abs(d) < 1e-18) return null;
        double a2 = a.X * a.X + a.Y * a.Y, s2 = sx * sx + sy * sy, b2 = b.X * b.X + b.Y * b.Y;
        double cx = (a2 * (sy - b.Y) + s2 * (b.Y - a.Y) + b2 * (a.Y - sy)) / d;
        double cy = (a2 * (b.X - sx) + s2 * (a.X - b.X) + b2 * (sx - a.X)) / d;
        double r = Math.Sqrt((a.X - cx) * (a.X - cx) + (a.Y - cy) * (a.Y - cy));
        double a1 = Math.Atan2(a.Y - cy, a.X - cx);
        double sweep = 4 * Math.Atan(bulge);
        return (cx, cy, r, a1, sweep);
    }

    private static double NormAngle(double rel, double sweep)
    {
        if (sweep > 0) { while (rel < 0) rel += 2 * Math.PI; while (rel > 2 * Math.PI) rel -= 2 * Math.PI; return rel; }
        while (rel > 0) rel -= 2 * Math.PI; while (rel < -2 * Math.PI) rel += 2 * Math.PI; return -rel;
    }

    private static double SubBulge(double bulge, double t0, double t1)
    {
        if (Math.Abs(bulge) < 1e-12) return 0;
        double sweep = 4 * Math.Atan(bulge);
        return Math.Tan(sweep * (t1 - t0) / 4);
    }

    private static double ArcLengthTo(BpCurve c, int seg, double t)
    {
        double len = 0;
        for (int i = 0; i < seg; i++) len += SegLength(c.Vertices[i], c.Vertices[(i + 1) % c.Vertices.Count], c.Bulges[i]);
        len += SegLength(c.Vertices[seg], c.Vertices[(seg + 1) % c.Vertices.Count], c.Bulges[seg]) * t;
        return len;
    }

    private static double SegLength((double X, double Y, double Z) a, (double X, double Y, double Z) b, double bulge)
    {
        double chord = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y) + (b.Z - a.Z) * (b.Z - a.Z));
        if (Math.Abs(bulge) < 1e-12) return chord;
        double theta = Math.Abs(4 * Math.Atan(bulge));
        double r = chord / (2 * Math.Sin(theta / 2));
        return r * theta;
    }

    private static decimal PolyLength(List<(double X, double Y, double Z)> verts, List<double> bulges)
    {
        double s = 0;
        for (int i = 0; i < verts.Count - 1; i++) s += SegLength(verts[i], verts[i + 1], i < bulges.Count ? bulges[i] : 0);
        return (decimal)s;
    }

    private static string BuildProvenance(BpRequest req, IReadOnlyList<BpChild> children, (double X, double Y, double Z) sp, int seg, double t, decimal srcLen, decimal childSum)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-128 BreakPoint PROVENANCE]");
        sb.AppendLine($"entity={req.Curve.EntityId} revision={req.Curve.Revision} mode={req.Mode} tolerance={F(req.Tolerance)} near_endpoint={F(req.NearEndpoint)}");
        sb.AppendLine($"split=({F(sp.X)},{F(sp.Y)},{F(sp.Z)}) segment={seg} t={F(t)} closed={req.Curve.Closed} closed_rule={req.ClosedRule}");
        sb.AppendLine($"source_length={FD(srcLen)} children_sum={FD(childSum)} delta={FD(Math.Abs(childSum - srcLen))}");
        foreach (var ch in children)
            sb.AppendLine($"child {ch.PlannedId}: verts={ch.Vertices.Count} length={FD(ch.Length)}");
        sb.AppendLine($"attribute_policy={req.AttrPolicy}");
        sb.AppendLine("attribute_classes=COPY(layer/color/linetype),REISSUE(child ids),DERIVE(lengths),ALLOCATE(explicit rule only),UNRESOLVED(refused)");
        sb.AppendLine("unknown_xdata_implicit_drop=FORBIDDEN");
        sb.AppendLine("cumulative_copy_sum_without_rule=FORBIDDEN");
        sb.AppendLine("bulge_preserved_subarcs=TRUE");
        sb.AppendLine("width_interpolated=TRUE");
        sb.AppendLine("z_interpolated=TRUE");
        sb.AppendLine("parameter_and_arclength_separate=TRUE");
        sb.AppendLine("length_sum_verified=TRUE");
        sb.AppendLine("lineage=" + req.Curve.EntityId + "→[" + string.Join(",", children.Select(x => x.PlannedId)) + "]");
        return sb.ToString();
    }

    private static BpResult Empty(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족 — 원본 보존(무변경).");
        return new BpResult(steps, errors, Array.Empty<BpChild>(), (0, 0, 0), -1, 0, 0, 0m, "", "", "result=REFUSED original_preserved=TRUE");
    }

    private static string BuildReceipt(BpRequest req, IReadOnlyList<BpChild> children, int seg, double t, decimal srcLen, decimal childSum)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-128 BreakPoint RECEIPT]");
        sb.AppendLine($"entity={req.Curve.EntityId}");
        sb.AppendLine($"revision={req.Curve.Revision}");
        sb.AppendLine($"mode={req.Mode}");
        sb.AppendLine($"segment={seg} t={F(t)}");
        sb.AppendLine($"children={children.Count}");
        sb.AppendLine($"source_length={FD(srcLen)}");
        sb.AppendLine($"children_length_sum={FD(childSum)}");
        sb.AppendLine($"attribute_policy={req.AttrPolicy}");
        sb.AppendLine($"closed_rule={req.ClosedRule}");
        sb.AppendLine("atomicity_gate=ALL_CHILDREN_CREATED_AND_READBACK_THEN_ERASE_ORIGINAL_SINGLE_TX");
        sb.AppendLine("failure_preserves_original=TRUE");
        sb.AppendLine("auto_rollback_success_claim=FORBIDDEN");
        sb.AppendLine("original_id_not_duplicated=TRUE");
        sb.AppendLine("endpoint_split=REFUSED");
        sb.AppendLine("ambiguous_requires_explicit_segment=TRUE");
        return sb.ToString();
    }
}