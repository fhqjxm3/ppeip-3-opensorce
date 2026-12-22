using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum OlMode { Convex, Concave, UnionBoundary }
public enum OlIslandPolicy { Keep, Reject }
public enum OlInvalidPolicy { Reject, SkipRecord }

public sealed record OlSource(
    string SourceId,
    string Revision,
    string Kind,
    IReadOnlyList<(double X, double Y, double Z)> Points,
    bool Closed,
    double Bulge,
    double Radius);

public sealed record OlRequest(
    IReadOnlyList<OlSource> Sources,
    string ScopeRevision,
    (double X, double Y, double Z) PlaneNormal,
    (double X, double Y, double Z) PlaneOrigin,
    OlMode Mode,
    double CurveTolerance,
    string ConcaveAlgorithm,
    string ConcaveVersion,
    bool AllowHoles,
    OlIslandPolicy IslandPolicy,
    OlInvalidPolicy InvalidPolicy);

public sealed record OlRing(string Role, IReadOnlyList<(double X, double Y)> Points2D, double Area, string Lineage);
public sealed record OlApprox(string SourceId, int Samples, double MaxChordError);

public sealed record OlResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    string Dimension,
    IReadOnlyList<OlRing> Rings,
    IReadOnlyList<OlApprox> Approximation,
    IReadOnlyList<string> InvalidRecords,
    string Provenance,
    string Receipt);

public static class OutlineEngine
{
    private static double Cross2((double X, double Y) o, (double X, double Y) a, (double X, double Y) b)
        => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

    private static List<(double X, double Y)> ConvexHull(List<(double X, double Y)> pts)
    {
        var p = pts.Distinct().OrderBy(q => q.X).ThenBy(q => q.Y).ToList();
        if (p.Count <= 2) return p;
        var lower = new List<(double X, double Y)>();
        foreach (var q in p)
        {
            while (lower.Count >= 2 && Cross2(lower[lower.Count - 2], lower[lower.Count - 1], q) <= 0) lower.RemoveAt(lower.Count - 1);
            lower.Add(q);
        }
        var upper = new List<(double X, double Y)>();
        for (int i = p.Count - 1; i >= 0; i--)
        {
            var q = p[i];
            while (upper.Count >= 2 && Cross2(upper[upper.Count - 2], upper[upper.Count - 1], q) <= 0) upper.RemoveAt(upper.Count - 1);
            upper.Add(q);
        }
        lower.RemoveAt(lower.Count - 1);
        upper.RemoveAt(upper.Count - 1);
        lower.AddRange(upper);
        return lower;
    }

    private static double Shoelace(IReadOnlyList<(double X, double Y)> r)
    {
        double a = 0;
        for (int i = 0; i < r.Count; i++)
        {
            var p = r[i]; var q = r[(i + 1) % r.Count];
            a += p.X * q.Y - q.X * p.Y;
        }
        return Math.Abs(a) / 2.0;
    }

    private static bool PointInRing((double X, double Y) p, IReadOnlyList<(double X, double Y)> r)
    {
        bool inside = false;
        for (int i = 0, j = r.Count - 1; i < r.Count; j = i++)
        {
            if ((r[i].Y > p.Y) != (r[j].Y > p.Y)
                && p.X < (r[j].X - r[i].X) * (p.Y - r[i].Y) / (r[j].Y - r[i].Y) + r[i].X)
                inside = !inside;
        }
        return inside;
    }

    private static bool RingsPartiallyOverlap(IReadOnlyList<(double X, double Y)> a, IReadOnlyList<(double X, double Y)> b)
    {
        bool aInB = a.Any(p => PointInRing(p, b));
        bool bInA = b.Any(p => PointInRing(p, a));
        if (aInB && bInA) return true;
        for (int i = 0; i < a.Count; i++)
            for (int j = 0; j < b.Count; j++)
            {
                var p1 = a[i]; var p2 = a[(i + 1) % a.Count];
                var p3 = b[j]; var p4 = b[(j + 1) % b.Count];
                double d1 = Cross2(p3, p4, p1), d2 = Cross2(p3, p4, p2), d3 = Cross2(p1, p2, p3), d4 = Cross2(p1, p2, p4);
                if (((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0))) return true;
            }
        return false;
    }

    public static OlResult Run(OlRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var invalid = new List<string>();
        var approx = new List<OlApprox>();

        if (req.Sources == null || req.Sources.Count == 0) errors.Add("DEGENERATE: 소스 기하 0건(empty).");
        if (string.IsNullOrWhiteSpace(req.ScopeRevision)) errors.Add("STALE: 범위 revision 동결 필수.");
        var n = req.PlaneNormal;
        double nn = Math.Sqrt(n.X * n.X + n.Y * n.Y + n.Z * n.Z);
        if (nn < 1e-12 || double.IsNaN(nn) || double.IsInfinity(nn)) errors.Add("INVALID_GEOMETRY: 평면 법선 유한 비영 필수.");
        if (req.CurveTolerance <= 0) errors.Add("TOLERANCE_INVALID: 곡선 근사 공차 양수 명시.");
        if (req.Mode == OlMode.Concave && (string.IsNullOrWhiteSpace(req.ConcaveAlgorithm) || string.IsNullOrWhiteSpace(req.ConcaveVersion)))
            errors.Add("MODE_UNDEFINED: CONCAVE는 알고리즘/버전 파라미터 명시 필수(기본값 금지).");

        var un = (X: n.X / (nn < 1e-12 ? 1 : nn), Y: n.Y / (nn < 1e-12 ? 1 : nn), Z: n.Z / (nn < 1e-12 ? 1 : nn));
        var seed = Math.Abs(un.X) < 0.9 ? (X: 1.0, Y: 0.0, Z: 0.0) : (X: 0.0, Y: 1.0, Z: 0.0);
        double sd = seed.X * un.X + seed.Y * un.Y + seed.Z * un.Z;
        var u0 = (X: seed.X - sd * un.X, Y: seed.Y - sd * un.Y, Z: seed.Z - sd * un.Z);
        double un0 = Math.Sqrt(u0.X * u0.X + u0.Y * u0.Y + u0.Z * u0.Z);
        var u = (X: u0.X / un0, Y: u0.Y / un0, Z: u0.Z / un0);
        var v = (X: un.Y * u.Z - un.Z * u.Y, Y: un.Z * u.X - un.X * u.Z, Z: un.X * u.Y - un.Y * u.X);
        (double X, double Y) Proj((double X, double Y, double Z) p)
        {
            double dx = p.X - req.PlaneOrigin.X, dy = p.Y - req.PlaneOrigin.Y, dz = p.Z - req.PlaneOrigin.Z;
            return (dx * u.X + dy * u.Y + dz * u.Z, dx * v.X + dy * v.Y + dz * v.Z);
        }

        var support = new List<(double X, double Y)>();
        var areaRings = new List<(string Id, List<(double X, double Y)> Ring)>();
        if (req.Sources != null)
        {
            foreach (var s in req.Sources)
            {
                if (s.Revision != req.ScopeRevision) { errors.Add($"STALE: 소스 {s.SourceId} revision 불일치."); continue; }
                if (s.Points == null || s.Points.Count == 0)
                {
                    if (req.InvalidPolicy == OlInvalidPolicy.Reject) errors.Add($"INVALID_GEOMETRY: 소스 {s.SourceId} 좌표 결손.");
                    else invalid.Add($"{s.SourceId}:missing_geometry");
                    continue;
                }
                if (s.Points.Any(p => double.IsNaN(p.X) || double.IsNaN(p.Y) || double.IsNaN(p.Z) || double.IsInfinity(p.X) || double.IsInfinity(p.Y) || double.IsInfinity(p.Z)))
                {
                    if (req.InvalidPolicy == OlInvalidPolicy.Reject) errors.Add($"INVALID_GEOMETRY: 소스 {s.SourceId} 비유한 좌표.");
                    else invalid.Add($"{s.SourceId}:non_finite");
                    continue;
                }
                if (s.Kind == "CIRCLE" || (s.Kind == "ARC" && Math.Abs(s.Bulge) > 1e-12))
                {
                    double r = s.Radius;
                    if (r <= 0) { errors.Add($"INVALID_GEOMETRY: 소스 {s.SourceId} 반지름 0 이하."); continue; }
                    var c = s.Points[0];
                    double theta = s.Kind == "CIRCLE" ? 2 * Math.PI : 4 * Math.Atan(Math.Abs(s.Bulge));
                    int samples = Math.Max(8, (int)Math.Ceiling(theta / (2 * Math.Acos(Math.Max(-1, Math.Min(1, 1 - req.CurveTolerance / Math.Max(r, 1e-9)))))));
                    if (samples > 100000) { errors.Add($"RESOURCE_LIMIT: 소스 {s.SourceId} 샘플 상한 초과."); continue; }
                    var pts2 = new List<(double X, double Y)>();
                    var p0 = Proj(s.Points.Count > 1 ? s.Points[1] : (c.X + r, c.Y, c.Z));
                    var pc = Proj(c);
                    double ang0 = Math.Atan2(p0.Y - pc.Y, p0.X - pc.X);
                    double rr = r;
                    double sign = s.Bulge >= 0 ? 1 : -1;
                    for (int i = 0; i <= samples; i++)
                    {
                        double a = ang0 + sign * theta * i / samples;
                        pts2.Add((pc.X + rr * Math.Cos(a), pc.Y + rr * Math.Sin(a)));
                    }
                    double maxErr = rr * (1 - Math.Cos(theta / (2 * samples)));
                    approx.Add(new OlApprox(s.SourceId, samples, maxErr));
                    if (s.Kind == "CIRCLE" || s.Closed) areaRings.Add((s.SourceId, pts2));
                    support.AddRange(pts2);
                    continue;
                }
                var proj = s.Points.Select(Proj).ToList();
                support.AddRange(proj);
                if (s.Closed && proj.Count >= 3) areaRings.Add((s.SourceId, proj));
                else if (!s.Closed && req.Mode == OlMode.UnionBoundary)
                {
                    if (req.InvalidPolicy == OlInvalidPolicy.Reject) errors.Add($"INVALID_GEOMETRY: 소스 {s.SourceId} 열린 선 — 합집합 면 불가(묵시 폐합 금지).");
                    else invalid.Add($"{s.SourceId}:open_line_dangling");
                }
                else if (!s.Closed && req.Mode == OlMode.Concave && s.Kind != "POINT")
                    errors.Add($"POLYGONIZE_REQUIRED: 소스 {s.SourceId} 열린 선 면 생성은 별도 polygonize 정책(폐합 발명 금지).");
            }
        }
        if (errors.Count > 0) return Refused(steps, errors, invalid, approx);

        var rings = new List<OlRing>();
        string dim;
        if (req.Mode == OlMode.Convex)
        {
            var hull = ConvexHull(support);
            if (hull.Count == 0) { dim = "EMPTY"; }
            else if (hull.Count == 1) { dim = "POINT"; rings.Add(new OlRing("POINT", hull, 0, "hull")); }
            else if (hull.Count == 2) { dim = "LINE"; rings.Add(new OlRing("LINE", hull, 0, "hull")); }
            else
            {
                double area = Shoelace(hull);
                if (area < 1e-12) { dim = "LINE"; rings.Add(new OlRing("LINE", hull, 0, "hull_collinear")); }
                else { dim = "AREA"; rings.Add(new OlRing("SHELL", hull, area, "convex_hull")); }
            }
        }
        else if (req.Mode == OlMode.Concave)
        {
            if (areaRings.Count == 0)
            { errors.Add("CONCAVE_DEFERRED: 포인트 클라우드 concave 알고리즘 미구현(폐합 링 소스만 지원 — 정직 거절)."); return Refused(steps, errors, invalid, approx); }
            dim = areaRings.Count > 1 ? "MULTI" : "AREA";
            foreach (var ar in areaRings)
            {
                double area = Shoelace(ar.Ring);
                if (area < 1e-12) { invalid.Add($"{ar.Id}:degenerate_ring"); continue; }
                rings.Add(new OlRing("SHELL", ar.Ring, area, $"concave:{req.ConcaveAlgorithm}@{req.ConcaveVersion}:{ar.Id}"));
            }
        }
        else
        {
            if (areaRings.Count == 0) { errors.Add("DEGENERATE: 합집합 면 소스 0건(열린 선/퇴화)."); return Refused(steps, errors, invalid, approx); }
            for (int i = 0; i < areaRings.Count; i++)
                for (int j = i + 1; j < areaRings.Count; j++)
                    if (RingsPartiallyOverlap(areaRings[i].Ring, areaRings[j].Ring))
                    { errors.Add($"OVERLAP_UNION_DEFERRED: 링 {areaRings[i].Id}/{areaRings[j].Id} 부분 겹침 — 합집합 부울 연산 미구현(면적 중복 합산 금지·정직 거절)."); }
            if (errors.Count > 0) return Refused(steps, errors, invalid, approx);
            var depths = new int[areaRings.Count];
            for (int i = 0; i < areaRings.Count; i++)
                for (int j = 0; j < areaRings.Count; j++)
                    if (i != j && PointInRing(areaRings[i].Ring[0], areaRings[j].Ring)) depths[i]++;
            dim = areaRings.Count > 1 ? "MULTI" : "AREA";
            for (int i = 0; i < areaRings.Count; i++)
            {
                var ar = areaRings[i];
                double area = Shoelace(ar.Ring);
                if (area < 1e-12) { invalid.Add($"{ar.Id}:degenerate_ring"); continue; }
                string role = depths[i] % 2 == 0 ? "SHELL" : "HOLE";
                if (depths[i] >= 2 && depths[i] % 2 == 0)
                {
                    if (req.IslandPolicy == OlIslandPolicy.Reject) { errors.Add($"ISLAND_REJECTED: 링 {ar.Id} 섬(깊이 {depths[i]}) — Reject 정책."); continue; }
                    role = "ISLAND";
                }
                if (role == "HOLE" && !req.AllowHoles) { errors.Add($"HOLES_NOT_ALLOWED: 링 {ar.Id} 홀 — 허용 미선언."); continue; }
                rings.Add(new OlRing(role, ar.Ring, area, $"union:{ar.Id}:depth{depths[i]}"));
            }
            if (errors.Count > 0) return Refused(steps, errors, invalid, approx);
        }

        steps.Add($"모드 {req.Mode} · 차원 {dim} · 링 {rings.Count}(shell {rings.Count(r => r.Role == "SHELL")}/hole {rings.Count(r => r.Role == "HOLE")}/island {rings.Count(r => r.Role == "ISLAND")}) · 근사 {approx.Count}건.");
        steps.Add("묵시 polygonization 없음·면적 중복 합산 없음·볼록≠합집합·원본 불변·무효 기록 보존.");

        return new OlResult(steps, errors, dim, rings, approx, invalid,
            BuildProvenance(req, rings, approx, invalid, dim), BuildReceipt(req, rings, dim));
    }

    private static OlResult Refused(List<string> steps, List<string> errors, List<string> invalid, List<OlApprox> approx)
    {
        steps.Add("거절: 게이트 미충족 — 경계 생성 없음·원본 불변.");
        return new OlResult(steps, errors, "NONE", Array.Empty<OlRing>(), approx, invalid, "", "result=REFUSED source_unchanged=TRUE no_output=TRUE");
    }

    private static string BuildProvenance(OlRequest req, IReadOnlyList<OlRing> rings, IReadOnlyList<OlApprox> approx, IReadOnlyList<string> invalid, string dim)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-146 OUTLINE PROVENANCE]");
        sb.AppendLine($"mode={req.Mode} dimension={dim} curve_tol={req.CurveTolerance} allow_holes={req.AllowHoles} island={req.IslandPolicy} invalid={req.InvalidPolicy}");
        sb.AppendLine($"plane_normal=({req.PlaneNormal.X},{req.PlaneNormal.Y},{req.PlaneNormal.Z}) origin=({req.PlaneOrigin.X},{req.PlaneOrigin.Y},{req.PlaneOrigin.Z})");
        foreach (var r in rings) sb.AppendLine($"ring {r.Role}: pts={r.Points2D.Count} area={r.Area:G9} lineage={r.Lineage}");
        foreach (var a in approx) sb.AppendLine($"approx {a.SourceId}: samples={a.Samples} max_chord_error={a.MaxChordError:G9}");
        foreach (var i in invalid) sb.AppendLine($"invalid_record {i}");
        sb.AppendLine("no_implicit_polygonization=TRUE");
        sb.AppendLine("no_invented_closure=TRUE");
        sb.AppendLine("no_area_double_count=TRUE");
        sb.AppendLine("convex_not_interchangeable_with_union=TRUE");
        sb.AppendLine("source_unchanged=TRUE");
        sb.AppendLine("concave_pointcloud=CONCAVE_DEFERRED");
        sb.AppendLine("partial_overlap_union=OVERLAP_UNION_DEFERRED");
        return sb.ToString();
    }

    private static string BuildReceipt(OlRequest req, IReadOnlyList<OlRing> rings, string dim)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-146 OUTLINE RECEIPT]");
        sb.AppendLine($"mode={req.Mode}");
        sb.AppendLine($"dimension={dim}");
        sb.AppendLine($"rings={rings.Count}");
        sb.AppendLine($"holes={rings.Count(r => r.Role == "HOLE")}");
        sb.AppendLine($"islands={rings.Count(r => r.Role == "ISLAND")}");
        sb.AppendLine("source_unchanged=TRUE");
        sb.AppendLine("commit_gate=NEW_BOUNDARY_ONLY_READBACK");
        return sb.ToString();
    }
}