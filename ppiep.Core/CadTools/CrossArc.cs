using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum CaClass { InteriorCrossing, Tangency, Endpoint, Overlap, Disjoint }
public enum CaSide { Left, Right }
public enum CaOutputMode { Overlay, Replace }

public sealed record CaSegment((double X, double Y, double Z) A, (double X, double Y, double Z) B, double Bulge);
public sealed record CaCurve(string Id, string Revision, IReadOnlyList<CaSegment> Segments);

public sealed record CaRequest(
    CaCurve Source,
    CaCurve Other,
    string ScopeRevision,
    (double X, double Y, double Z) PlaneNormal,
    (double X, double Y, double Z) PlaneOrigin,
    double PlaneTolerance,
    double IntersectionTolerance,
    double Radius,
    CaSide Side,
    int Priority,
    CaOutputMode OutputMode);

public sealed record CaEvent(
    int SourceSeg, int OtherSeg, CaClass Class,
    (double X, double Y) Point, double SourceZ, double OtherZ, bool ProjectedOnly);

public sealed record CaBridge(
    int SourceSeg, (double X, double Y) Center, double Radius,
    (double X, double Y) Start, (double X, double Y) End, double Sweep,
    double IntervalStart, double IntervalEnd);

public sealed record CaReplaceOp(int SourceSeg, double SplitS, double SplitT);

public sealed record CaResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<CaEvent> Events,
    IReadOnlyList<CaBridge> Bridges,
    IReadOnlyList<CaReplaceOp> ReplaceOps,
    string Provenance,
    string Receipt);

public static class CrossArcEngine
{
    public static CaResult Run(CaRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var events = new List<CaEvent>();
        var bridges = new List<CaBridge>();
        var replaces = new List<CaReplaceOp>();

        if (string.IsNullOrWhiteSpace(req.ScopeRevision)) errors.Add("STALE: 범위 revision 동결 필수.");
        if (req.Source.Revision != req.ScopeRevision || req.Other.Revision != req.ScopeRevision)
            errors.Add("STALE: 곡선 revision 불일치.");
        if (req.Radius <= 0 || double.IsNaN(req.Radius) || double.IsInfinity(req.Radius))
            errors.Add("RADIUS_INVALID: 반경 양수 유한 명시(모델 단위·기본값 없음).");
        if (req.PlaneTolerance <= 0) errors.Add("TOLERANCE_INVALID: 평면 공차 양수 명시.");
        if (req.IntersectionTolerance <= 0) errors.Add("TOLERANCE_INVALID: 교차 공차 양수 명시.");
        if (req.Source.Segments.Count == 0 || req.Other.Segments.Count == 0)
            errors.Add("DEGENERATE: 세그먼트 없음.");
        var n = req.PlaneNormal;
        double nn = Math.Sqrt(n.X * n.X + n.Y * n.Y + n.Z * n.Z);
        if (nn < 1e-12 || double.IsNaN(nn) || double.IsInfinity(nn)) errors.Add("PLANE_INVALID: 평면 법선 유한 비영 필수.");
        if (errors.Count > 0) return Refused(steps, errors, events);

        steps.Add($"곡선 동결: source={req.Source.Id}@{req.Source.Revision} other={req.Other.Id}@{req.Other.Revision} · 평면 잔차 공차 {req.PlaneTolerance:G6}.");

        var un = (X: n.X / nn, Y: n.Y / nn, Z: n.Z / nn);
        double maxRes = 0;
        foreach (var seg in req.Source.Segments.Concat(req.Other.Segments))
            foreach (var p in new[] { seg.A, seg.B })
                maxRes = Math.Max(maxRes, Math.Abs((p.X - req.PlaneOrigin.X) * un.X + (p.Y - req.PlaneOrigin.Y) * un.Y + (p.Z - req.PlaneOrigin.Z) * un.Z));
        if (maxRes > req.PlaneTolerance)
        { errors.Add($"PLANE_MISMATCH: 평면 잔차 {maxRes:G9} > 공차 — 공통 평면 재확인 필요."); return Refused(steps, errors, events); }

        double tol = req.IntersectionTolerance;
        var candidates = new List<(int Si, int Oi, CaClass Cls, double T, double S, (double X, double Y) P, double Za, double Zb)>();
        for (int i = 0; i < req.Source.Segments.Count; i++)
        {
            var a = req.Source.Segments[i];
            for (int j = 0; j < req.Other.Segments.Count; j++)
            {
                var b = req.Other.Segments[j];
                var cls = Classify(a, b, tol, out double t, out double s, out var p);
                if (cls == CaClass.Disjoint) continue;
                double za = a.A.Z + (a.B.Z - a.A.Z) * t;
                double zb = b.A.Z + (b.B.Z - b.A.Z) * s;
                candidates.Add((i, j, cls, t, s, p, za, zb));
            }
        }
        candidates = candidates.OrderBy(c => req.Priority).ThenBy(c => c.Si).ThenBy(c => c.Oi).ToList();

        foreach (var c in candidates)
        {
            bool projOnly = Math.Abs(c.Za - c.Zb) > req.PlaneTolerance;
            events.Add(new CaEvent(c.Si, c.Oi, c.Cls, c.P, c.Za, c.Zb, projOnly));
            if (c.Cls == CaClass.Overlap) { errors.Add($"OVERLAP: 소스 세그먼트 {c.Si} 중첩 교차 — 브리지 생성 금지."); continue; }
            if (c.Cls != CaClass.InteriorCrossing)
            { steps.Add($"세그먼트 {c.Si}×{c.Oi}: {c.Cls} — 접점/끝점은 브리지 없음(교차만으로 노드 생성 금지)."); continue; }
            if (projOnly) steps.Add($"세그먼트 {c.Si}×{c.Oi}: PROJECTED_ONLY(고도차 {Math.Abs(c.Za - c.Zb):G6}) — 그래픽 증거이지 물리 연결 아님.");

            var seg = req.Source.Segments[c.Si];
            if (Math.Abs(seg.Bulge) > 1e-12)
            { errors.Add($"UNSUPPORTED_CURVE: 소스 세그먼트 {c.Si} 곡선(bulge {seg.Bulge:G6}) — 별도 유도 제약 브리지 필요(DEFERRED)."); continue; }

            double dx = seg.B.X - seg.A.X, dy = seg.B.Y - seg.A.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-12) { errors.Add($"DEGENERATE: 소스 세그먼트 {c.Si} 영길이."); continue; }
            double ux = dx / len, uy = dy / len;
            double sAlong = c.T * len;
            if (sAlong - req.Radius < -tol || sAlong + req.Radius > len + tol)
            { errors.Add($"INSUFFICIENT_LENGTH: 세그먼트 {c.Si} 교차점 가용 거리 부족(s={sAlong:G6}, r={req.Radius:G6}, len={len:G6})."); continue; }

            double i0 = sAlong - req.Radius, i1 = sAlong + req.Radius;
            bool conflict = bridges.Where(br => br.SourceSeg == c.Si)
                .Any(br => i0 < br.IntervalEnd - tol && i1 > br.IntervalStart + tol);
            if (conflict) { errors.Add($"BRIDGE_CONFLICT: 세그먼트 {c.Si} 인접 브리지 구간 겹침 [{i0:G6},{i1:G6}]."); continue; }

            double sweep = req.Side == CaSide.Left ? Math.PI : -Math.PI;
            var start = (X: c.P.X - req.Radius * ux, Y: c.P.Y - req.Radius * uy);
            var end = (X: c.P.X + req.Radius * ux, Y: c.P.Y + req.Radius * uy);
            bridges.Add(new CaBridge(c.Si, c.P, req.Radius, start, end, sweep, i0, i1));
            steps.Add($"브리지: 세그먼트 {c.Si} 중심 ({c.P.X:G6},{c.P.Y:G6}) r={req.Radius:G6} 측면 {req.Side} 스윕 {sweep / Math.PI:G3}π · 구간 [{i0:G6},{i1:G6}].");

            if (req.OutputMode == CaOutputMode.Replace)
            {
                replaces.Add(new CaReplaceOp(c.Si, i0 / len, i1 / len));
                steps.Add($"Replace 계획: 세그먼트 {c.Si} 분할 s={i0 / len:G6}/{i1 / len:G6} + 호 삽입(위상 연결 비단정).");
            }
        }

        if (errors.Count > 0) return Refused(steps, errors, events);
        if (bridges.Count == 0) steps.Add("브리지 없음 — 교차 사건만 기록(overlay 무변경).");

        var prov = BuildProvenance(req, events, bridges, maxRes);
        var receipt = BuildReceipt(req, events, bridges, replaces);
        return new CaResult(steps, errors, events, bridges, replaces, prov, receipt);
    }

    private static CaClass Classify(CaSegment a, CaSegment b, double tol, out double t, out double s, out (double X, double Y) p)
    {
        t = 0; s = 0; p = (0, 0);
        double rx = a.B.X - a.A.X, ry = a.B.Y - a.A.Y;
        double sx = b.B.X - b.A.X, sy = b.B.Y - b.A.Y;
        double denom = rx * sy - ry * sx;
        double qpx = b.A.X - a.A.X, qpy = b.A.Y - a.A.Y;
        if (Math.Abs(denom) < 1e-12)
        {
            double cross = qpx * ry - qpy * rx;
            if (Math.Abs(cross) > tol * Math.Max(1, Math.Sqrt(rx * rx + ry * ry))) return CaClass.Disjoint;
            double rr = rx * rx + ry * ry;
            if (rr < 1e-24) return CaClass.Disjoint;
            double t0 = (qpx * rx + qpy * ry) / rr;
            double t1 = t0 + (sx * rx + sy * ry) / rr;
            double lo = Math.Max(0, Math.Min(t0, t1)), hi = Math.Min(1, Math.Max(t0, t1));
            if (hi - lo > tol / Math.Sqrt(rr)) { t = (lo + hi) / 2; s = 0; p = (a.A.X + rx * t, a.A.Y + ry * t); return CaClass.Overlap; }
            if (Math.Abs(hi - lo) <= tol / Math.Sqrt(rr) && hi >= -tol && lo <= 1 + tol)
            { t = Math.Min(1, Math.Max(0, lo)); p = (a.A.X + rx * t, a.A.Y + ry * t); return CaClass.Endpoint; }
            return CaClass.Disjoint;
        }
        t = (qpx * sy - qpy * sx) / denom;
        s = (qpx * ry - qpy * rx) / denom;
        double eps = tol / Math.Max(1e-12, Math.Sqrt(rx * rx + ry * ry));
        double epsS = tol / Math.Max(1e-12, Math.Sqrt(sx * sx + sy * sy));
        if (t < -eps || t > 1 + eps || s < -epsS || s > 1 + epsS) return CaClass.Disjoint;
        t = Math.Min(1, Math.Max(0, t)); s = Math.Min(1, Math.Max(0, s));
        p = (a.A.X + rx * t, a.A.Y + ry * t);
        bool tEnd = t <= eps || t >= 1 - eps;
        bool sEnd = s <= epsS || s >= 1 - epsS;
        if (tEnd || sEnd) return CaClass.Endpoint;
        return CaClass.InteriorCrossing;
    }

    private static CaResult Refused(List<string> steps, List<string> errors, List<CaEvent> events)
    {
        steps.Add("거절: 게이트 미충족 — 소스 보존(무변경·브리지 없음).");
        return new CaResult(steps, errors, events, Array.Empty<CaBridge>(), Array.Empty<CaReplaceOp>(), "",
            "result=REFUSED source_preserved=TRUE no_bridge=TRUE network_connectivity=NOT_ASSERTED");
    }

    private static string BuildProvenance(CaRequest req, IReadOnlyList<CaEvent> events, IReadOnlyList<CaBridge> bridges, double residual)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-157 PolyLine Cross PROVENANCE]");
        sb.AppendLine($"source={req.Source.Id}@{req.Source.Revision} other={req.Other.Id}@{req.Other.Revision} plane_residual={residual:G9}");
        sb.AppendLine($"radius={req.Radius:G9} side={req.Side} priority={req.Priority} output_mode={req.OutputMode}");
        sb.AppendLine($"events={events.Count} projected_only={events.Count(e => e.ProjectedOnly)} bridges={bridges.Count}");
        sb.AppendLine("graphic_evidence_not_network_connectivity=TRUE");
        sb.AppendLine("contact_or_crossing_alone_creates_no_node=TRUE");
        sb.AppendLine("source_unchanged_in_overlay=TRUE");
        sb.AppendLine("replacement_explicit_independent_of_topology=TRUE");
        sb.AppendLine("radius_in_model_units=TRUE");
        return sb.ToString();
    }

    private static string BuildReceipt(CaRequest req, IReadOnlyList<CaEvent> events, IReadOnlyList<CaBridge> bridges, IReadOnlyList<CaReplaceOp> replaces)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-157 PolyLine Cross RECEIPT]");
        sb.AppendLine($"crossing_events={events.Count}");
        sb.AppendLine($"bridges={bridges.Count}");
        sb.AppendLine($"replace_ops={replaces.Count}");
        sb.AppendLine($"output_mode={req.OutputMode}");
        sb.AppendLine("network_connectivity=NOT_ASSERTED");
        sb.AppendLine("host_roundtrip=HOST_PENDING");
        sb.AppendLine("commit_gate=OVERLAY_NEW_ARC_OR_EXPLICIT_REPLACE_READBACK");
        return sb.ToString();
    }
}