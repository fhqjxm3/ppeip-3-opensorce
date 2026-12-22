using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum PoWidthMode { Unset, SourceProfile, ConstantTotal, ExplicitOneSide }
public enum PoSide { Left, Right }
public enum PoCap { Butt, Square }
public enum PoJoin { Miter, Round }

public sealed record PoSegment((double X, double Y) A, (double X, double Y) B, double Bulge, double StartWidth, double EndWidth);
public sealed record PoVertex(double X, double Y, double Bulge);
public sealed record PoLoop(IReadOnlyList<PoVertex> Vertices, bool IsHole, double ChordArea);

public sealed record PoRequest(
    string CurveId,
    string Revision,
    string ScopeRevision,
    IReadOnlyList<PoSegment> Segments,
    bool Closed,
    PoWidthMode WidthMode,
    double TotalWidth,
    double OneSideWidth,
    PoSide Side,
    PoCap Cap,
    PoJoin Join,
    double MiterLimit,
    double Tolerance,
    bool MixedWidthEncoding,
    string OutputLayer,
    string OutputColor);

public sealed record PoResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<PoLoop> Loops,
    IReadOnlyList<string> SourceMapping,
    string TopologyReport,
    string Provenance,
    string Receipt);

public static class PolyOutlineWidthEngine
{
    public static PoResult Run(PoRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var mapping = new List<string>();

        if (string.IsNullOrWhiteSpace(req.ScopeRevision)) errors.Add("STALE: 범위 revision 동결 필수.");
        if (req.Revision != req.ScopeRevision) errors.Add("STALE: 곡선 revision 불일치.");
        if (req.WidthMode == PoWidthMode.Unset) errors.Add("WIDTH_POLICY_REQUIRED: 폭 모드 SOURCE_PROFILE/CONSTANT_TOTAL/EXPLICIT_ONE_SIDE 명시 필수.");
        if (req.WidthMode == PoWidthMode.ConstantTotal && (req.TotalWidth <= 0 || double.IsNaN(req.TotalWidth))) errors.Add("WIDTH_INVALID: 총폭 양수 명시.");
        if (req.WidthMode == PoWidthMode.ExplicitOneSide && (req.OneSideWidth <= 0 || double.IsNaN(req.OneSideWidth))) errors.Add("WIDTH_INVALID: 편측 폭 양수 명시.");
        if (req.MixedWidthEncoding) errors.Add("WIDTH_ENCODING_CONFLICT: 혼합 폭 인코딩 — 미해결(원본 보존).");
        if (req.Tolerance <= 0) errors.Add("TOLERANCE_INVALID: 공차 양수 명시.");
        if (req.MiterLimit < 1) errors.Add("MITER_LIMIT_INVALID: miter 한도 1 이상.");
        if (req.Segments == null || req.Segments.Count == 0) errors.Add("DEGENERATE: 세그먼트 없음.");
        if (errors.Count > 0) return Refused(steps, errors, mapping);

        var segs = req.Segments!;
        int n = segs.Count;
        var centerPts = segs.Select(s => s.A).ToList();
        if (!req.Closed) centerPts.Add(segs[n - 1].B);
        if (req.Closed ? CalcEngine.SelfIntersects(CloseRing(centerPts)) : OpenSelfIntersects(centerPts))
        { errors.Add("INVALID_TOPOLOGY: 중심선 자기교차 — 임의 repair 금지(원본 보존·위상 재설계 필요)."); return Refused(steps, errors, mapping); }

        var dL0 = new double[n]; var dL1 = new double[n];
        var dR0 = new double[n]; var dR1 = new double[n];
        for (int i = 0; i < n; i++)
        {
            double w0, w1;
            if (req.WidthMode == PoWidthMode.ConstantTotal) { w0 = req.TotalWidth; w1 = req.TotalWidth; }
            else if (req.WidthMode == PoWidthMode.SourceProfile) { w0 = segs[i].StartWidth; w1 = segs[i].EndWidth; }
            else { w0 = req.OneSideWidth; w1 = req.OneSideWidth; }
            if (w0 < 0 || w1 < 0) { errors.Add($"WIDTH_INVALID: 세그먼트 {i} 음수 폭."); return Refused(steps, errors, mapping); }
            double hl0 = w0 / 2, hl1 = w1 / 2;
            if (req.WidthMode == PoWidthMode.ExplicitOneSide)
            {
                if (req.Side == PoSide.Left) { dL0[i] = w0; dL1[i] = w1; dR0[i] = 0; dR1[i] = 0; }
                else { dR0[i] = w0; dR1[i] = w1; dL0[i] = 0; dL1[i] = 0; }
            }
            else { dL0[i] = hl0; dL1[i] = hl1; dR0[i] = hl0; dR1[i] = hl1; }
        }

        for (int i = 0; i < n; i++)
        {
            if (Math.Abs(segs[i].Bulge) <= 1e-12) continue;
            if (Math.Abs(dL0[i] - dL1[i]) > req.Tolerance || Math.Abs(dR0[i] - dR1[i]) > req.Tolerance)
            { errors.Add($"UNSUPPORTED_VARIABLE_ARC: 세그먼트 {i} 가변 폭 호 — 오차 증명 전 미지원."); return Refused(steps, errors, mapping); }
            double r = ArcRadius(segs[i]);
            double dMax = Math.Max(Math.Max(dL0[i], dL1[i]), Math.Max(dR0[i], dR1[i]));
            if (r - dMax <= req.Tolerance)
            { errors.Add($"COLLAPSED_INNER_OFFSET: 세그먼트 {i} 안쪽 반경 소실(r={r:G6} ≤ d={dMax:G6}) — 위상 거절."); return Refused(steps, errors, mapping); }
        }

        var joinsUsed = new List<string>();
        var left = BuildSide(segs, dL0, dL1, +1, req, joinsUsed, mapping, "left");
        var right = BuildSide(segs, dR0, dR1, -1, req, joinsUsed, mapping, "right");
        if (left == null || right == null)
        { errors.Add("INVALID_TOPOLOGY: 오프셋 경계 구성 실패 — 원본 보존."); return Refused(steps, errors, mapping); }

        var loops = new List<PoLoop>();
        if (req.Closed)
        {
            double aL = Math.Abs(Shoelace(left));
            double aR = Math.Abs(Shoelace(right));
            bool leftHole = aL < aR;
            if (aL > req.Tolerance) loops.Add(new PoLoop(left, leftHole, aL));
            if (aR > req.Tolerance) loops.Add(new PoLoop(right, !leftHole, aR));
            steps.Add($"폐합: 외곽/내곽 2루프(hole 포함관계 판정) · 면적 {Math.Max(aL, aR):G6}/{Math.Min(aL, aR):G6}.");
        }
        else
        {
            var loop = new List<PoVertex>(left);
            var rev = ReverseChain(right);
            if (req.Cap == PoCap.Square)
            {
                var sl = segs[n - 1];
                double lenL = Math.Sqrt((sl.B.X - sl.A.X) * (sl.B.X - sl.A.X) + (sl.B.Y - sl.A.Y) * (sl.B.Y - sl.A.Y));
                if (lenL > 1e-12)
                {
                    double ux = (sl.B.X - sl.A.X) / lenL, uy = (sl.B.Y - sl.A.Y) / lenL;
                    var le = loop[loop.Count - 1];
                    loop.Add(new PoVertex(le.X + ux * dL1[n - 1], le.Y + uy * dL1[n - 1], 0));
                    loop.Add(new PoVertex(rev[0].X + ux * dR1[n - 1], rev[0].Y + uy * dR1[n - 1], 0));
                }
            }
            loop.AddRange(rev);
            if (req.Cap == PoCap.Square)
            {
                var s0 = segs[0];
                double len0 = Math.Sqrt((s0.B.X - s0.A.X) * (s0.B.X - s0.A.X) + (s0.B.Y - s0.A.Y) * (s0.B.Y - s0.A.Y));
                if (len0 > 1e-12)
                {
                    double ux = (s0.B.X - s0.A.X) / len0, uy = (s0.B.Y - s0.A.Y) / len0;
                    var rs = loop[loop.Count - 1];
                    loop.Add(new PoVertex(rs.X - ux * dR0[0], rs.Y - uy * dR0[0], 0));
                    loop.Add(new PoVertex(left[0].X - ux * dL0[0], left[0].Y - uy * dL0[0], 0));
                }
            }
            double area = Math.Abs(Shoelace(loop));
            bool hasArc = loop.Exists(v => Math.Abs(v.Bulge) > 1e-12);
            if (!hasArc && area <= req.Tolerance)
            { errors.Add("INVALID_TOPOLOGY: 외형 루프 면적 0 — 폭/형상 재확인."); return Refused(steps, errors, mapping); }
            if (CalcEngine.SelfIntersects(CloseRing(loop.Select(v => (v.X, v.Y)).ToList())))
            { errors.Add("INVALID_TOPOLOGY: 외형 루프 자기교차 — 임의 repair 금지."); return Refused(steps, errors, mapping); }
            loops.Add(new PoLoop(loop, false, area));
            steps.Add($"개방: 단일 외형 루프 정점 {loop.Count} · 면적 {area:G6} · cap {req.Cap}.");
        }

        steps.Add($"join {req.Join}(사용: {string.Join(",", joinsUsed.Distinct())}) · 동심호/법선 오프셋 경계 · 소스 폭/스타일 불변.");
        var topo = $"[TopologyReport] components=1 loops={loops.Count} holes={loops.Count(l => l.IsHole)} joins={string.Join("/", joinsUsed.Distinct())} cap={req.Cap} self_intersection_repair=NONE";
        var prov = BuildProvenance(req, loops);
        var receipt = BuildReceipt(req, loops);
        return new PoResult(steps, errors, loops, mapping, topo, prov, receipt);
    }

    private static List<PoVertex>? BuildSide(IReadOnlyList<PoSegment> segs, double[] d0, double[] d1, int sideSign, PoRequest req, List<string> joins, List<string> mapping, string sideName)
    {
        int n = segs.Count;
        var chain = new List<PoVertex>();
        var starts = new (double X, double Y)[n];
        var ends = new (double X, double Y)[n];
        for (int i = 0; i < n; i++)
        {
            var seg = segs[i];
            if (Math.Abs(seg.Bulge) > 1e-12)
            {
                double r = ArcRadius(seg);
                var c = ArcCenter(seg);
                double sgn = seg.Bulge > 0 ? 1 : -1;
                double rOff = r - sideSign * sgn * d0[i];
                if (rOff <= req.Tolerance) return null;
                starts[i] = Scale(c, seg.A, rOff / r);
                ends[i] = Scale(c, seg.B, rOff / r);
                mapping.Add($"seg{i} → {sideName} 동심호 r={rOff:G6}(원 r={r:G6})");
            }
            else
            {
                double dx = seg.B.X - seg.A.X, dy = seg.B.Y - seg.A.Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 1e-12) return null;
                double nx = -dy / len * sideSign, ny = dx / len * sideSign;
                starts[i] = (seg.A.X + nx * d0[i], seg.A.Y + ny * d0[i]);
                ends[i] = (seg.B.X + nx * d1[i], seg.B.Y + ny * d1[i]);
                mapping.Add($"seg{i} → {sideName} 법선 오프셋 {d0[i]:G6}/{d1[i]:G6}");
            }
        }
        int joinsCount = req.Closed ? n : n - 1;
        for (int i = 0; i < n; i++)
        {
            double bulge = Math.Abs(segs[i].Bulge) > 1e-12 ? segs[i].Bulge : 0;
            chain.Add(new PoVertex(starts[i].X, starts[i].Y, bulge));
            if (i < joinsCount)
            {
                int j = (i + 1) % n;
                var pEnd = ends[i]; var pNext = starts[j];
                double gap = Math.Sqrt((pEnd.X - pNext.X) * (pEnd.X - pNext.X) + (pEnd.Y - pNext.Y) * (pEnd.Y - pNext.Y));
                if (gap <= req.Tolerance)
                {
                    chain.Add(new PoVertex(pEnd.X, pEnd.Y, 0));
                    joins.Add("coincident");
                    continue;
                }
                bool arcInvolved = Math.Abs(segs[i].Bulge) > 1e-12 || Math.Abs(segs[j].Bulge) > 1e-12;
                if (arcInvolved)
                {
                    chain.Add(new PoVertex(pEnd.X, pEnd.Y, 0));
                    chain.Add(new PoVertex(pNext.X, pNext.Y, 0));
                    joins.Add("arc_bevel");
                    continue;
                }
                if (req.Join == PoJoin.Round)
                {
                    double a1 = Math.Atan2(segs[i].B.Y - segs[i].A.Y, segs[i].B.X - segs[i].A.X);
                    double a2 = Math.Atan2(segs[j].B.Y - segs[j].A.Y, segs[j].B.X - segs[j].A.X);
                    double turn = a2 - a1;
                    while (turn > Math.PI) turn -= 2 * Math.PI;
                    while (turn < -Math.PI) turn += 2 * Math.PI;
                    chain.Add(new PoVertex(pEnd.X, pEnd.Y, Math.Tan(turn / 4)));
                    joins.Add("round");
                    continue;
                }
                var m = LineIntersect(starts[i], ends[i], starts[j], ends[j]);
                if (m == null)
                {
                    chain.Add(new PoVertex(pEnd.X, pEnd.Y, 0));
                    chain.Add(new PoVertex(pNext.X, pNext.Y, 0));
                    joins.Add("bevel_parallel");
                    continue;
                }
                double vx = req.Closed || i < n - 1 ? segs[j].A.X : segs[i].B.X;
                double vy = req.Closed || i < n - 1 ? segs[j].A.Y : segs[i].B.Y;
                double miterLen = Math.Sqrt((m.Value.X - vx) * (m.Value.X - vx) + (m.Value.Y - vy) * (m.Value.Y - vy));
                double dRef = Math.Max(d1[i], d0[j]);
                if (miterLen > req.MiterLimit * Math.Max(dRef, req.Tolerance))
                {
                    chain.Add(new PoVertex(pEnd.X, pEnd.Y, 0));
                    chain.Add(new PoVertex(pNext.X, pNext.Y, 0));
                    joins.Add("bevel_limit");
                }
                else
                {
                    chain.Add(new PoVertex(m.Value.X, m.Value.Y, 0));
                    joins.Add("miter");
                }
            }
            else
            {
                chain.Add(new PoVertex(ends[i].X, ends[i].Y, 0));
            }
        }
        if (req.Closed)
        {
            if (chain.Count > 1)
            {
                var f = chain[0]; var l = chain[chain.Count - 1];
                if (Math.Sqrt((f.X - l.X) * (f.X - l.X) + (f.Y - l.Y) * (f.Y - l.Y)) <= req.Tolerance)
                    chain.RemoveAt(chain.Count - 1);
            }
        }
        bool changed = true;
        while (changed && chain.Count > 3)
        {
            changed = false;
            for (int i = 0; i < chain.Count; i++)
            {
                if (Math.Abs(chain[i].Bulge) > 1e-12) continue;
                if (!req.Closed && (i == 0 || i == chain.Count - 1)) continue;
                var prev = chain[(i - 1 + chain.Count) % chain.Count];
                var cur = chain[i];
                var next = chain[(i + 1) % chain.Count];
                if (Math.Abs(prev.Bulge) > 1e-12 || Math.Abs(next.Bulge) > 1e-12) continue;
                double ax = cur.X - prev.X, ay = cur.Y - prev.Y;
                double bx = next.X - cur.X, by = next.Y - cur.Y;
                double cross = ax * by - ay * bx;
                double scale = Math.Max(Math.Sqrt(ax * ax + ay * ay), Math.Sqrt(bx * bx + by * by));
                if (Math.Abs(cross) <= req.Tolerance * Math.Max(scale, 1e-9))
                { chain.RemoveAt(i); changed = true; break; }
            }
        }
        return chain;
    }

    private static List<PoVertex> ReverseChain(List<PoVertex> chain)
    {
        var rev = new List<PoVertex>();
        int m = chain.Count;
        for (int i = m - 1; i >= 0; i--)
        {
            double bulge = i > 0 ? -chain[i - 1].Bulge : 0;
            rev.Add(new PoVertex(chain[i].X, chain[i].Y, bulge));
        }
        return rev;
    }

    private static double ArcRadius(PoSegment seg)
    {
        double chord = Math.Sqrt((seg.B.X - seg.A.X) * (seg.B.X - seg.A.X) + (seg.B.Y - seg.A.Y) * (seg.B.Y - seg.A.Y));
        double theta = Math.Abs(4 * Math.Atan(seg.Bulge));
        double s = Math.Sin(theta / 2);
        return s <= 1e-12 ? chord : chord / (2 * s);
    }

    private static (double X, double Y) ArcCenter(PoSegment seg)
    {
        double dx = seg.B.X - seg.A.X, dy = seg.B.Y - seg.A.Y;
        double chord = Math.Sqrt(dx * dx + dy * dy);
        double theta = 4 * Math.Atan(seg.Bulge);
        double r = ArcRadius(seg);
        double h = r * Math.Cos(theta / 2);
        double sign = seg.Bulge >= 0 ? 1 : -1;
        double mx = (seg.A.X + seg.B.X) / 2, my = (seg.A.Y + seg.B.Y) / 2;
        double px = -dy / chord, py = dx / chord;
        return (mx - sign * h * px, my - sign * h * py);
    }

    private static (double X, double Y) Scale((double X, double Y) c, (double X, double Y) p, double k)
        => (c.X + (p.X - c.X) * k, c.Y + (p.Y - c.Y) * k);

    private static (double X, double Y)? LineIntersect((double X, double Y) p1, (double X, double Y) p2, (double X, double Y) p3, (double X, double Y) p4)
    {
        double d1x = p2.X - p1.X, d1y = p2.Y - p1.Y;
        double d2x = p4.X - p3.X, d2y = p4.Y - p3.Y;
        double denom = d1x * d2y - d1y * d2x;
        if (Math.Abs(denom) < 1e-12) return null;
        double t = ((p3.X - p1.X) * d2y - (p3.Y - p1.Y) * d2x) / denom;
        return (p1.X + d1x * t, p1.Y + d1y * t);
    }

    private static double Shoelace(IReadOnlyList<PoVertex> loop)
    {
        double a = 0;
        for (int i = 0; i < loop.Count; i++)
        {
            var p = loop[i]; var q = loop[(i + 1) % loop.Count];
            a += p.X * q.Y - q.X * p.Y;
        }
        return a / 2;
    }

    private static List<(double X, double Y)> CloseRing(List<(double X, double Y)> pts)
    {
        var r = new List<(double X, double Y)>(pts);
        if (r.Count > 0 && (Math.Abs(r[0].X - r[r.Count - 1].X) > 1e-12 || Math.Abs(r[0].Y - r[r.Count - 1].Y) > 1e-12)) r.Add(r[0]);
        return r;
    }

    private static bool OpenSelfIntersects(List<(double X, double Y)> pts)
    {
        for (int i = 0; i < pts.Count - 1; i++)
            for (int j = i + 2; j < pts.Count - 1; j++)
                if (SegCross(pts[i], pts[i + 1], pts[j], pts[j + 1])) return true;
        return false;
    }

    private static bool SegCross((double X, double Y) p1, (double X, double Y) p2, (double X, double Y) p3, (double X, double Y) p4)
    {
        double d1 = Cross(p3, p4, p1), d2 = Cross(p3, p4, p2), d3 = Cross(p1, p2, p3), d4 = Cross(p1, p2, p4);
        return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
    }

    private static double Cross((double X, double Y) a, (double X, double Y) b, (double X, double Y) c)
        => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    private static PoResult Refused(List<string> steps, List<string> errors, List<string> mapping)
    {
        steps.Add("거절: 게이트 미충족 — 소스 보존(루프 없음).");
        return new PoResult(steps, errors, Array.Empty<PoLoop>(), mapping, "", "",
            "result=REFUSED source_preserved=TRUE no_loops=TRUE");
    }

    private static string BuildProvenance(PoRequest req, IReadOnlyList<PoLoop> loops)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-162 PolyOutLine PROVENANCE]");
        sb.AppendLine($"curve={req.CurveId}@{req.Revision} width_mode={req.WidthMode} side={req.Side} cap={req.Cap} join={req.Join}");
        sb.AppendLine($"loops={loops.Count} holes={loops.Count(l => l.IsHole)} output_layer={req.OutputLayer} output_color={req.OutputColor}");
        sb.AppendLine("geometric_width_not_lineweight=TRUE");
        sb.AppendLine("source_width_and_style_unchanged=TRUE");
        sb.AppendLine("new_loops_not_source_width_edit=TRUE");
        sb.AppendLine("no_arbitrary_self_intersection_repair=TRUE");
        sb.AppendLine("hole_preserved_by_containment=TRUE");
        sb.AppendLine("multi_component_union_overlap=OVERLAP_UNION_DEFERRED");
        return sb.ToString();
    }

    private static string BuildReceipt(PoRequest req, IReadOnlyList<PoLoop> loops)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-162 PolyOutLine RECEIPT]");
        sb.AppendLine($"new_loops={loops.Count}");
        sb.AppendLine($"width_mode={req.WidthMode}");
        sb.AppendLine("source_preserved=TRUE");
        sb.AppendLine("host_roundtrip=HOST_PENDING");
        sb.AppendLine("commit_gate=NEW_LOOPS_READBACK_LINEAGE");
        return sb.ToString();
    }
}