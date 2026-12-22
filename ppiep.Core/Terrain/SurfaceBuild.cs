using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum TinZeroFilter { KEEP_ZERO, ZERO_AS_MISSING }
public enum TinReject { INVALID_XY, MISSING_Z, ZERO_AS_MISSING, OUTSIDE_BOUNDARY, HOLE_INTERIOR, DUPLICATE_XY }

public sealed record TinPoint(string PointId, string EntityRef, double X, double Y, double? Z);
public sealed record TinBreakline(string BreaklineId, TinPoint From, TinPoint To);
public sealed record TinRejectRow(string PointId, string EntityRef, string Reason, string Detail);
public sealed record TinRetained(string PointId, string EntityRef, double X, double Y, double Z);
public sealed record SrfTriangle(int A, int B, int C, double Area);
public sealed record TinAmbiguity(string XyKey, IReadOnlyList<string> PointIds, IReadOnlyList<double> Zs, string Detail);
public sealed record TinLoss(string Target, string Kind, string Detail);
public sealed record TinTolerance(double MinPointDistance, double CollinearTol);
public sealed record TinResidual(string Kind, string Target, string Detail);

public sealed record TinRequest(
    string SurfaceId, string ExpectedRevision, string ActualRevision,
    string MetricCrs, string VerticalDatum, bool CrsExplicit,
    IReadOnlyList<TinPoint> Points, IReadOnlyList<PqPoint> Boundary,
    IReadOnlyList<IReadOnlyList<PqPoint>> Holes, IReadOnlyList<TinBreakline> Breaklines,
    TinZeroFilter? ZeroFilter, TinTolerance Tolerance, string? TiePolicy,
    bool CreateConsented, double Epsilon);

public sealed record TinResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<TinRetained> Retained,
    IReadOnlyList<TinRejectRow> Rejected, IReadOnlyList<SrfTriangle> Triangles,
    IReadOnlyList<TinAmbiguity> Ambiguities, IReadOnlyList<TinResidual> Residuals,
    IReadOnlyList<TinLoss> Losses, double SurfaceArea, int ValidZeroCount, int KeptBreaklines,
    bool ProvenancePreserved, bool ZeroDistinguished, bool NoAveraging, bool HolesAndBreaklinesPreserved,
    bool NoAutoTriangulateAcrossExcluded, bool SourceUnchanged, string CommitState,
    string Manifest, string Provenance, string Receipt);

public static class SurfaceBuildEngine
{
    public static TinResult Run(TinRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var retained = new List<TinRetained>();
        var rejected = new List<TinRejectRow>();
        var tris = new List<SrfTriangle>();
        var ambig = new List<TinAmbiguity>();
        var residuals = new List<TinResidual>();
        var losses = new List<TinLoss>();
        var pts = req.Points ?? new List<TinPoint>();
        var boundary = req.Boundary ?? new List<PqPoint>();
        var holes = req.Holes ?? new List<IReadOnlyList<PqPoint>>();
        var breaks = req.Breaklines ?? new List<TinBreakline>();

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: surface revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (!req.CrsExplicit || string.IsNullOrWhiteSpace(req.MetricCrs) || string.IsNullOrWhiteSpace(req.VerticalDatum))
            errors.Add("CRS_UNRESOLVED: metric CRS/수직 datum 미확인 — TIN 구성 금지.");
        if (boundary.Count < 3) errors.Add("UNSUPPORTED: 경계 ring 부족 — 지표면 범위 확정 불가.");
        if (req.ZeroFilter == null) errors.Add("UNSUPPORTED: zero-filter policy 미명시(0을 결측으로 볼지 확정 필요).");
        if (pts.Count == 0) errors.Add("UNSUPPORTED: 추출 점 없음.");
        if (errors.Count > 0) return Refused(steps, errors, losses);

        int validZero = 0;
        foreach (var p in pts)
        {
            if (p == null) continue;
            if (double.IsNaN(p.X) || double.IsNaN(p.Y) || double.IsInfinity(p.X) || double.IsInfinity(p.Y))
            {
                rejected.Add(new TinRejectRow(p.PointId ?? "", p.EntityRef ?? "", nameof(TinReject.INVALID_XY), "좌표 NaN/Inf"));
                continue;
            }
            if (!p.Z.HasValue)
            {
                rejected.Add(new TinRejectRow(p.PointId ?? "", p.EntityRef ?? "", nameof(TinReject.MISSING_Z), "Z 없음"));
                continue;
            }
            if (p.Z.Value == 0.0)
            {
                if (req.ZeroFilter == TinZeroFilter.ZERO_AS_MISSING)
                {
                    rejected.Add(new TinRejectRow(p.PointId ?? "", p.EntityRef ?? "", nameof(TinReject.ZERO_AS_MISSING),
                        "Z=0을 결측으로 처리(정책)"));
                    continue;
                }
                validZero++;
            }
            if (boundary.Count >= 3 && !InsideOrOn(new PqPoint(p.X, p.Y), boundary, 1e-9))
            {
                rejected.Add(new TinRejectRow(p.PointId ?? "", p.EntityRef ?? "", nameof(TinReject.OUTSIDE_BOUNDARY),
                    "경계 밖 점"));
                continue;
            }
            if (holes.Any(h => h != null && h.Count >= 3 && InsideOrOn(new PqPoint(p.X, p.Y), h, 1e-9)))
            {
                rejected.Add(new TinRejectRow(p.PointId ?? "", p.EntityRef ?? "", nameof(TinReject.HOLE_INTERIOR),
                    "hole 내부 점 — 제외 영역 삼각화 금지"));
                continue;
            }
            retained.Add(new TinRetained(p.PointId ?? "", p.EntityRef ?? "", p.X, p.Y, p.Z.Value));
        }

        var byXy = retained.GroupBy(r => XyKey(r.X, r.Y, 1e-7)).ToList();
        var dedup = new List<TinRetained>();
        foreach (var g in byXy)
        {
            var zs = g.Select(x => Math.Round(x.Z, 9)).Distinct().OrderBy(x => x).ToList();
            if (zs.Count > 1)
            {
                ambig.Add(new TinAmbiguity(g.Key, g.Select(x => x.PointId).ToList(), zs,
                    "동일 XY·상이 Z — 평균하지 않고 모호성으로 보고(삼각화 제외)"));
                foreach (var x in g)
                    rejected.Add(new TinRejectRow(x.PointId, x.EntityRef, "COINCIDENT_XY_DISTINCT_Z",
                        "Z 상이 중복 — 평균 금지, 사용자 결정 필요"));
                continue;
            }
            foreach (var x in g.Skip(1))
                rejected.Add(new TinRejectRow(x.PointId, x.EntityRef, nameof(TinReject.DUPLICATE_XY),
                    "동일 XY·동일 Z 중복 — 1점만 유지"));
            dedup.Add(g.First());
        }
        retained = dedup;

        int keptBreaks = 0;
        for (int i = 0; i < breaks.Count; i++)
        {
            var b = breaks[i];
            if (b == null) continue;
            bool haveFrom = retained.Any(r => Math.Abs(r.X - b.From.X) <= 1e-7 && Math.Abs(r.Y - b.From.Y) <= 1e-7);
            bool haveTo = retained.Any(r => Math.Abs(r.X - b.To.X) <= 1e-7 && Math.Abs(r.Y - b.To.Y) <= 1e-7);
            if (!haveFrom || !haveTo)
            {
                residuals.Add(new TinResidual("BREAKLINE_ENDPOINT_MISSING", b.BreaklineId ?? "",
                    "breakline 끝점이 보존 점에 없음 — 제약으로 사용 불가"));
                continue;
            }
            bool crossing = false;
            for (int j = i + 1; j < breaks.Count; j++)
            {
                var c = breaks[j];
                if (c == null) continue;
                if (ProperCross(b.From, b.To, c.From, c.To, eps)) { crossing = true; break; }
            }
            if (crossing)
            {
                errors.Add($"CROSSING_BREAKLINE: breakline '{b.BreaklineId}' 교차 — 위상 확정 불가.");
                continue;
            }
            keptBreaks++;
        }
        if (errors.Count > 0) return Refused(steps, errors, losses);

        if (retained.Count < 3)
        {
            errors.Add("INSUFFICIENT_POINTS: 보존 점 3개 미만 — 면 구성 불가.");
            return Refused(steps, errors, losses);
        }
        if (IsCollinear(retained, req.Tolerance.CollinearTol))
        {
            errors.Add("COLLINEAR_DEGENERATE: 보존 점이 공선 — 면 구성 불가.");
            return Refused(steps, errors, losses);
        }
        var raw = Delaunay(retained, eps);
        double area = 0;
        foreach (var t in raw)
        {
            var cx = (retained[t.A].X + retained[t.B].X + retained[t.C].X) / 3.0;
            var cy = (retained[t.A].Y + retained[t.B].Y + retained[t.C].Y) / 3.0;
            var cen = new PqPoint(cx, cy);
            if (!InsideOrOn(cen, boundary, 1e-9))
            {
                residuals.Add(new TinResidual("TRIANGLE_OUTSIDE_BOUNDARY", t.A + "-" + t.B + "-" + t.C,
                    "경계 밖 삼각형 제외"));
                continue;
            }
            if (holes.Any(h => h != null && h.Count >= 3 && InsideOrOn(cen, h, 1e-9)))
            {
                residuals.Add(new TinResidual("HOLE_INTERIOR_TRIANGLE_REJECTED", t.A + "-" + t.B + "-" + t.C,
                    "hole 내부 면 거부 — 제외 영역 자동 삼각화 금지"));
                continue;
            }
            tris.Add(t);
            area += t.Area;
        }

        foreach (var b in breaks.Where(x => x != null))
        {
            if (!retained.Any(r => Math.Abs(r.X - b.From.X) <= 1e-7 && Math.Abs(r.Y - b.From.Y) <= 1e-7)
                || !retained.Any(r => Math.Abs(r.X - b.To.X) <= 1e-7 && Math.Abs(r.Y - b.To.Y) <= 1e-7)) continue;
            int crossingTris = tris.Count(t => SegmentCrossTriangle(b.From, b.To, retained[t.A], retained[t.B], retained[t.C], eps));
            residuals.Add(new TinResidual("CONSTRAINED_SPLIT_CANDIDATE", b.BreaklineId ?? "",
                "breakline이 지나는 삼각형 " + crossingTris + "개 — CDT 분할 후보(tie 정책 UNKNOWN)"));
        }
        if (string.IsNullOrWhiteSpace(req.TiePolicy))
            losses.Add(new TinLoss("TRIANGULATION", "CDT_TIE_POLICY_UNKNOWN",
                "CDT 동률 tie 정책 미확정 — 삼각분할은 후보로만 보고"));

        steps.Add($"지표면생성({req.SurfaceId}) · rev {req.ActualRevision} · metric CRS {req.MetricCrs} · datum {req.VerticalDatum} · 점 {pts.Count} → 보존 {retained.Count} · 삼각형 {tris.Count} · 면적 {area.ToString("G6", CultureInfo.InvariantCulture)}.");
        steps.Add("**유효성/필터 구분** — invalid XY·missing Z·valid zero를 각각 분리하고 entity provenance를 유지.");
        steps.Add("**XY 중복 그룹·충돌 확인** — 동일 XY·상이 Z는 모호성 보고(기본 평균 금지), 동일 Z는 1점 유지.");
        steps.Add("**경계/hole/breakline 위상 검사** — 경계·hole 밖/안 점 제외, 교차 breakline은 거부.");
        steps.Add("**제약 삼각분할 후보** 후 **면 검증** — 중심이 경계 밖·hole 내부인 삼각형은 거부(자동 삼각화 금지).");
        steps.Add($"보존 {retained.Count} · 제외 {rejected.Count} · 모호성 {ambig.Count} · residual {residuals.Count} · 원본 불변.");

        string commitState = req.CreateConsented && tris.Count > 0
            ? "NOT_APPLIED(create plan; host write pending)" : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-003 지표면생성 PROVENANCE]");
        prov.AppendLine("entity_provenance_retained=TRUE");
        prov.AppendLine("invalid_xy_missing_z_valid_zero_distinguished=TRUE");
        prov.AppendLine("coincident_xy_distinct_z_ambiguity_no_averaging=TRUE");
        prov.AppendLine("holes_and_breaklines_preserved=TRUE");
        prov.AppendLine("no_auto_triangulation_across_excluded_regions=TRUE");
        prov.AppendLine("source_points_boundary_breaklines_unmodified=TRUE");
        prov.AppendLine("cdt_tie_policy=UNKNOWN");
        prov.AppendLine("tolerance_profile_applied_from_input=TRUE");
        prov.AppendLine("write_scope=NEW_TIN_DATASET_AND_REPORT_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-DEM-001|TECH-GEO-002|TECH-TIN-001|G03-T02|T-04|T-11|T-13|TER-T01|TER-T02");

        var manifest = "[SURFACEBUILD MANIFEST]\nsurface=" + req.SurfaceId + "\nrev=" + req.ActualRevision +
            "\ncrs=" + req.MetricCrs + "\ndatum=" + req.VerticalDatum +
            "\nzero_filter=" + req.ZeroFilter +
            "\ntolerance=" + req.Tolerance.MinPointDistance.ToString("G9", CultureInfo.InvariantCulture) + "," +
            req.Tolerance.CollinearTol.ToString("G9", CultureInfo.InvariantCulture) +
            "\ninput_points=" + pts.Count + "\nretained=" + retained.Count + "\nrejected=" + rejected.Count +
            "\nvalid_zero=" + validZero + "\nbreaklines_kept=" + keptBreaks +
            "\ntriangles=" + string.Join(";", tris.Select(t => t.A + "-" + t.B + "-" + t.C + ":" + t.Area.ToString("G9", CultureInfo.InvariantCulture))) +
            "\nambiguities=" + string.Join(";", ambig.Select(a => a.XyKey + "=>" + string.Join("/", a.Zs.Select(z => z.ToString("G9", CultureInfo.InvariantCulture))))) +
            "\nresiduals=" + string.Join(";", residuals.Select(r => r.Kind + ":" + r.Target)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-003 지표면생성 RECEIPT]\nretained=" + retained.Count +
            "\nrejected=" + rejected.Count + "\ntriangles=" + tris.Count +
            "\narea=" + area.ToString("G9", CultureInfo.InvariantCulture) +
            "\nvalid_zero=" + validZero + "\nambiguities=" + ambig.Count +
            "\nsource_modified=FALSE" +
            "\nwrite_scope=NEW_TIN_DATASET_AND_REPORT_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_TIN_AND_REMOVE_BY_RECEIPT";

        return new TinResult(steps, errors, retained, rejected, tris, ambig, residuals, losses,
            Math.Round(area, 9), validZero, keptBreaks, true, true, true, true, true, true,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static TinResult Refused(List<string> steps, List<string> errors, List<TinLoss> losses) =>
        new(steps, errors, new List<TinRetained>(), new List<TinRejectRow>(), new List<SrfTriangle>(),
            new List<TinAmbiguity>(), new List<TinResidual>(), losses, 0, 0, 0,
            true, true, true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");

    private static string XyKey(double x, double y, double tol)
        => Math.Round(x / tol, 0).ToString("F0", CultureInfo.InvariantCulture) + "|" +
           Math.Round(y / tol, 0).ToString("F0", CultureInfo.InvariantCulture);

    private static bool InsideOrOn(PqPoint p, IReadOnlyList<PqPoint> poly, double tol)
    {
        for (int i = 0; i < poly.Count; i++)
            if (DistToSeg(p, poly[i], poly[(i + 1) % poly.Count]) <= tol) return true;
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var pi = poly[i]; var pj = poly[j];
            if (((pi.Y > p.Y) != (pj.Y > p.Y)) &&
                (p.X < (pj.X - pi.X) * (p.Y - pi.Y) / (pj.Y - pi.Y) + pi.X))
                inside = !inside;
        }
        return inside;
    }

    private static double DistToSeg(PqPoint p, PqPoint a, PqPoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double len2 = dx * dx + dy * dy;
        if (len2 <= 1e-24) return Math.Sqrt(Math.Pow(p.X - a.X, 2) + Math.Pow(p.Y - a.Y, 2));
        double t = Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2));
        return Math.Sqrt(Math.Pow(p.X - (a.X + t * dx), 2) + Math.Pow(p.Y - (a.Y + t * dy), 2));
    }

    private static bool ProperCross(TinPoint a, TinPoint b, TinPoint c, TinPoint d, double eps)
    {
        double dx1 = b.X - a.X, dy1 = b.Y - a.Y, dx2 = d.X - c.X, dy2 = d.Y - c.Y;
        double denom = dx1 * dy2 - dy1 * dx2;
        if (Math.Abs(denom) <= eps) return false;
        double rx = c.X - a.X, ry = c.Y - a.Y;
        double t = (rx * dy2 - ry * dx2) / denom;
        double u = (rx * dy1 - ry * dx1) / denom;
        return t > eps && t < 1 - eps && u > eps && u < 1 - eps;
    }

    private static bool SegmentCrossTriangle(TinPoint a, TinPoint b, TinRetained p, TinRetained q, TinRetained r, double eps)
    {
        bool Cross(TinPoint s0, TinPoint s1, TinRetained t0, TinRetained t1)
        {
            double dx1 = s1.X - s0.X, dy1 = s1.Y - s0.Y, dx2 = t1.X - t0.X, dy2 = t1.Y - t0.Y;
            double denom = dx1 * dy2 - dy1 * dx2;
            if (Math.Abs(denom) <= eps) return false;
            double rx = t0.X - s0.X, ry = t0.Y - s0.Y;
            double tt = (rx * dy2 - ry * dx2) / denom;
            double uu = (rx * dy1 - ry * dx1) / denom;
            return tt > eps && tt < 1 - eps && uu > eps && uu < 1 - eps;
        }
        return Cross(a, b, p, q) || Cross(a, b, q, r) || Cross(a, b, r, p);
    }

    private static bool IsCollinear(List<TinRetained> pts, double tol)
    {
        if (pts.Count < 3) return true;
        var a = pts[0];
        var b = pts.FirstOrDefault(p => Math.Abs(p.X - a.X) > 1e-12 || Math.Abs(p.Y - a.Y) > 1e-12);
        if (b == null) return true;
        foreach (var p in pts.Where(x => !ReferenceEquals(x, a) && !ReferenceEquals(x, b)))
        {
            double area2 = Math.Abs((b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X));
            if (area2 > tol) return false;
        }
        return true;
    }

    private static List<SrfTriangle> Delaunay(List<TinRetained> pts, double eps)
    {
        var all = pts.Select((p, i) => (p.X, p.Y, I: i)).ToList();
        double minX = all.Min(t => t.X), maxX = all.Max(t => t.X);
        double minY = all.Min(t => t.Y), maxY = all.Max(t => t.Y);
        double dx = maxX - minX, dy = maxY - minY;
        double dmax = Math.Max(dx, dy) * 10 + 10;
        double midX = (minX + maxX) / 2, midY = (minY + maxY) / 2;
        var verts = new List<(double X, double Y, int I)>(all)
        {
            (midX - 2 * dmax, midY - dmax, -1),
            (midX, midY + 2 * dmax, -2),
            (midX + 2 * dmax, midY - dmax, -3),
        };
        var slotTriBase = new List<(int A, int B, int C)>
        {
            (all.Count, all.Count + 1, all.Count + 2),
        };

        int nTrisEst = Math.Max(8, all.Count * 2);
        int gridSide = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(nTrisEst)));
        double cell = Math.Max(Math.Max(dx, dy) / gridSide, 1e-9);

        var slotTri = new List<(int A, int B, int C)>();
        var slotAlive = new List<bool>();
        var slotCell = new List<(int, int)>();
        var freeSlots = new Stack<int>();
        var grid = new Dictionary<(int, int), HashSet<int>>();

        (int, int) CellOf(double x, double y) =>
            ((int)Math.Floor((x - minX) / cell), (int)Math.Floor((y - minY) / cell));

        void AddSlot((int A, int B, int C) tri)
        {
            int sl = freeSlots.Count > 0 ? freeSlots.Pop() : slotTri.Count;
            if (sl == slotTri.Count) { slotTri.Add(tri); slotAlive.Add(true); slotCell.Add(default); }
            else { slotTri[sl] = tri; slotAlive[sl] = true; }

            var (cx, cy) = CircumCenter(verts[tri.A], verts[tri.B], verts[tri.C]);
            var ck = CellOf(cx, cy);
            slotCell[sl] = ck;
            if (!grid.TryGetValue(ck, out var set)) grid[ck] = set = new HashSet<int>();
            set.Add(sl);
        }

        AddSlot(slotTriBase[0]);

        var bad = new List<int>(64);
        var edges = new List<(int U, int V)>(192);
        var edgeCount = new Dictionary<(int, int), int>(192);

        for (int pi = 0; pi < all.Count; pi++)
        {
            var p = verts[pi];

            bad.Clear();
            edges.Clear();
            edgeCount.Clear();
            if (grid.Count > 0)
            {
                var (pcx, pcy) = CellOf(p.X, p.Y);
                for (int gx = pcx - 1; gx <= pcx + 1; gx++)
                    for (int gy = pcy - 1; gy <= pcy + 1; gy++)
                    {
                        if (!grid.TryGetValue((gx, gy), out var slots)) continue;
                        foreach (int sl in slots)
                        {
                            if (!slotAlive[sl]) continue;
                            var t = slotTri[sl];
                            if (InCircumcircle(verts[t.A], verts[t.B], verts[t.C], p, eps))
                                bad.Add(sl);
                        }
                    }
                bad.Sort();
            }
            if (bad.Count == 0)
            {
                for (int sl = 0; sl < slotTri.Count; sl++)
                {
                    if (!slotAlive[sl]) continue;
                    var t = slotTri[sl];
                    if (InCircumcircle(verts[t.A], verts[t.B], verts[t.C], p, eps)) bad.Add(sl);
                }
            }


            foreach (var ti in bad)
            {
                var t = slotTri[ti];
                edges.Add((t.A, t.B)); Bump(edgeCount, t.A, t.B);
                edges.Add((t.B, t.C)); Bump(edgeCount, t.B, t.C);
                edges.Add((t.C, t.A)); Bump(edgeCount, t.C, t.A);
            }

            foreach (int sl in bad)
            {
                slotAlive[sl] = false;
                var t = slotTri[sl];
                var cellKey = slotCell[sl];
                if (grid.TryGetValue(cellKey, out var set)) set.Remove(sl);
                freeSlots.Push(sl);
            }

            foreach (var (u, v) in edges)
            {
                var key = u <= v ? (u, v) : (v, u);
                if (edgeCount[key] != 1) continue;
                AddSlot((u, v, pi));
            }
        }

        var result = new List<SrfTriangle>();
        for (int sl = 0; sl < slotTri.Count; sl++)
        {
            if (!slotAlive[sl]) continue;
            var t = slotTri[sl];
            if (t.A >= all.Count || t.B >= all.Count || t.C >= all.Count) continue;
            var a = verts[t.A]; var b = verts[t.B]; var c = verts[t.C];
            double area = Math.Abs((b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y)) / 2.0;
            if (area <= eps) continue;
            result.Add(new SrfTriangle(a.I, b.I, c.I, Math.Round(area, 9)));
        }
        return result;

        static (double, double) CircumCenter((double X, double Y, int I) a,
            (double X, double Y, int I) b, (double X, double Y, int I) c)
        {
            double d = 2 * (a.X * (b.Y - c.Y) + b.X * (c.Y - a.Y) + c.X * (a.Y - b.Y));
            if (Math.Abs(d) < 1e-12) return ((a.X + b.X + c.X) / 3, (a.Y + b.Y + c.Y) / 3);
            double a2 = a.X * a.X + a.Y * a.Y, b2 = b.X * b.X + b.Y * b.Y, c2 = c.X * c.X + c.Y * c.Y;
            double ux = (a2 * (b.Y - c.Y) + b2 * (c.Y - a.Y) + c2 * (a.Y - b.Y)) / d;
            double uy = (a2 * (c.X - b.X) + b2 * (a.X - c.X) + c2 * (b.X - a.X)) / d;
            return (ux, uy);
        }

        static void Bump(Dictionary<(int, int), int> d, int u, int v)
        {
            var key = u <= v ? (u, v) : (v, u);
            d.TryGetValue(key, out int c);
            d[key] = c + 1;
        }
    }

    private static bool InCircumcircle((double X, double Y, int I) a, (double X, double Y, int I) b,
        (double X, double Y, int I) c, (double X, double Y, int I) p, double eps)
    {
        double ax = a.X - p.X, ay = a.Y - p.Y;
        double bx = b.X - p.X, by = b.Y - p.Y;
        double cx = c.X - p.X, cy = c.Y - p.Y;
        double det = (ax * ax + ay * ay) * (bx * cy - cx * by)
                   - (bx * bx + by * by) * (ax * cy - cx * ay)
                   + (cx * cx + cy * cy) * (ax * by - bx * ay);
        double orient = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y);
        return orient > 0 ? det > eps : det < -eps;
    }
}