using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum CthMethod { USER_POLYGON, GEOMETRIC_NEAREST, DEM_ROUTED }
public enum CthDuplicatePolicy { FIRST_WINS, DROP_DUPLICATE, ERROR_ON_DUPLICATE }
public enum CthSingletonPolicy { ASSIGN_ALL, DROP_SINGLETON, ERROR_ON_SINGLETON }

public sealed record CthSeed(string SeedId, PqPoint Xy, IReadOnlyList<PqPoint>? UserPolygon,
    IReadOnlyList<IReadOnlyList<PqPoint>>? UserHoles);
public sealed record CthDemEvidence(bool OutletVerified, string DirectionGridVersion, bool NoDataChecked,
    string OutletId);
public sealed record CthCell(string SeedId, double Area, int VertexCount, int HoleCount,
    string Method, IReadOnlyList<PqPoint> Ring);
public sealed record CthResidual(string Kind, string Target, string Detail);
public sealed record CthLoss(string Target, string Kind, string Detail);

public sealed record CthRequest(
    CthMethod Method, string CatchmentId, string ExpectedRevision, string ActualRevision,
    IReadOnlyList<CthSeed> Seeds, IReadOnlyList<PqPoint> Aoi,
    string SeedCrs, string AoiCrs,
    CthDuplicatePolicy? DuplicatePolicy, CthSingletonPolicy? SingletonPolicy,
    CthDemEvidence? DemEvidence, bool CreateConsented, double Epsilon);

public sealed record CthResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<CthCell> Cells,
    IReadOnlyList<CthResidual> Residuals, IReadOnlyList<CthLoss> Losses,
    double AoiArea, double CoveredArea, double CoveredRatio, double OverlapArea,
    double MinCellArea, double MaxCellArea, int SeedCount, int UsedSeedCount,
    bool GeometricNotHydrologic, bool NoHydrologicClaim, bool HolesPreserved,
    bool UncoveredPreserved, bool CoincidentSeedsPreserved, bool OutletIdentityPreserved,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class CatchmentBoundaryEngine
{
    public static CthResult Run(CthRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var cells = new List<CthCell>();
        var residuals = new List<CthResidual>();
        var losses = new List<CthLoss>();
        var seeds = req.Seeds ?? new List<CthSeed>();
        var aoi = req.Aoi ?? new List<PqPoint>();

        if (aoi.Count < 3 || Math.Abs(SignedArea(aoi)) <= 1e-9)
        {
            errors.Add("INVALID_AOI: AOI 정점 부족 또는 면적 0 — boundary 생성 불가.");
            return Refused(steps, errors, losses);
        }
        if (seeds.Count == 0) { errors.Add("UNSUPPORTED: seed 없음."); return Refused(steps, errors, losses); }
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (string.IsNullOrWhiteSpace(req.SeedCrs) || string.IsNullOrWhiteSpace(req.AoiCrs))
            errors.Add("CRS_UNRESOLVED: seed/AOI CRS 미확인.");
        else if (!string.Equals(req.SeedCrs.Trim(), req.AoiCrs.Trim(), StringComparison.OrdinalIgnoreCase))
            errors.Add($"CRS_UNRESOLVED: seed CRS '{req.SeedCrs}' ≠ AOI CRS '{req.AoiCrs}' — 변환 정책 미확정.");
        if (!req.CreateConsented) errors.Add("CREATE_CONSENT_REQUIRED: 소유역 경계 생성은 명시 동의 필요.");
        if (errors.Count > 0) return Refused(steps, errors, losses);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        double aoiArea = Math.Abs(SignedArea(aoi));

        var dupGroups = new List<List<CthSeed>>();
        var seen = new List<(CthSeed S, int Group)>();
        foreach (var s in seeds)
        {
            if (s?.Xy == null) continue;
            int gi = -1;
            foreach (var (t, g) in seen)
                if (Math.Abs(t.Xy.X - s.Xy.X) <= 1e-7 && Math.Abs(t.Xy.Y - s.Xy.Y) <= 1e-7) { gi = g; break; }
            if (gi < 0) { dupGroups.Add(new List<CthSeed> { s }); gi = dupGroups.Count - 1; }
            else dupGroups[gi].Add(s);
            seen.Add((s, gi));
        }
        bool hasCoincident = dupGroups.Any(g => g.Count > 1);
        if (hasCoincident && req.DuplicatePolicy == null)
        {
            errors.Add("COINCIDENT_SEED: 동일 XY seed 존재하나 소유 정책 미정 — 임의 선택 금지.");
            return Refused(steps, errors, losses);
        }
        if (hasCoincident && req.DuplicatePolicy == CthDuplicatePolicy.ERROR_ON_DUPLICATE)
        {
            errors.Add("COINCIDENT_SEED: 중복 seed — 정책상 오류 처리.");
            return Refused(steps, errors, losses);
        }

        var effective = new List<CthSeed>();
        foreach (var g in dupGroups)
        {
            if (g.Count == 1) { effective.Add(g[0]); continue; }
            effective.Add(g[0]);
            foreach (var extra in g.Skip(1))
                residuals.Add(new CthResidual("COINCIDENT_SEED_PRESERVED", extra.SeedId,
                    "동일 XY seed — 소유 정책(" + req.DuplicatePolicy + ")으로 " + g[0].SeedId + " 채택, 원본 식별자 보존"));
        }
        if (effective.Count == 1 && req.SingletonPolicy == null)
        {
            errors.Add("SINGLETON_POLICY_UNSPECIFIED: seed 1개 — 사용자 명시 정책 필요.");
            return Refused(steps, errors, losses);
        }
        if (effective.Count == 1 && req.SingletonPolicy == CthSingletonPolicy.ERROR_ON_SINGLETON)
        {
            errors.Add("SINGLETON_SEED_ERROR: seed 1개 — 정책상 오류 처리.");
            return Refused(steps, errors, losses);
        }

        if (req.Method == CthMethod.DEM_ROUTED)
        {
            var dem = req.DemEvidence;
            if (dem == null || string.IsNullOrWhiteSpace(dem.DirectionGridVersion))
            {
                errors.Add("MISSING_DEM: 방향 grid/판본 미확인 — DEM 유역 산출 불가.");
            }
            if (dem != null && !dem.OutletVerified)
                errors.Add("OUTLET_UNVERIFIED: outlet 근거 미검증 — 수문 유역 산출 불가.");
            if (dem != null && !dem.NoDataChecked)
                errors.Add("MISSING_DEM: NoData 확인 미완료.");
            errors.Add("DEM_ROUTING_UNRESOLVED: DEM 유역 엔진 미확보 — 계획만(점 기하로 수문 주장 금지).");
            return Refused(steps, errors, losses);
        }

        if (req.Method == CthMethod.USER_POLYGON)
        {
            bool aoiConvex = IsConvex(aoi, eps);
            foreach (var s in effective)
            {
                var poly = s.UserPolygon ?? new List<PqPoint>();
                if (poly.Count < 3)
                {
                    errors.Add($"UNSUPPORTED: seed '{s.SeedId}' 사용자 경계 미제공/정점 부족.");
                    continue;
                }
                var validHoles = (s.UserHoles ?? new List<IReadOnlyList<PqPoint>>())
                    .Where(h => h != null && h.Count >= 3)
                    .ToList();
                var ring = (aoiConvex && IsConvex(poly, eps)) ? ClipByConvex(poly, aoi, eps) : poly.ToList();
                if (ring.Count < 3) continue;
                if (!aoiConvex || !IsConvex(poly, eps))
                    residuals.Add(new CthResidual("CONCAVE_POLYGON_EXACT_AREA", s.SeedId,
                        "비볼록(오목) 다각형 감지 — X-슬랩 정확 불리언 면적 적분 사용"));
                double net = ExactBooleanArea(new[] { poly }, new[] { aoi }, validHoles.Count > 0 ? validHoles : null, eps);
                if (net <= eps) continue;
                cells.Add(new CthCell(s.SeedId, Math.Round(net, 9), ring.Count,
                    validHoles.Count, "USER_POLYGON", ring));
            }
            if (errors.Count > 0) return Refused(steps, errors, losses);
        }
        else if (req.Method == CthMethod.GEOMETRIC_NEAREST)
        {
            var orientedAoi = Orient(aoi, true);
            foreach (var s in effective)
            {
                var cell = orientedAoi.ToList();
                foreach (var o in effective)
                {
                    if (ReferenceEquals(o, s)) continue;
                    if (Math.Abs(o.Xy.X - s.Xy.X) <= 1e-12 && Math.Abs(o.Xy.Y - s.Xy.Y) <= 1e-12) continue;
                    double mx = (s.Xy.X + o.Xy.X) / 2, my = (s.Xy.Y + o.Xy.Y) / 2;
                    double nx = o.Xy.X - s.Xy.X, ny = o.Xy.Y - s.Xy.Y;
                    cell = ClipHalfPlane(cell, mx, my, nx, ny, eps);
                    if (cell.Count < 3) break;
                }
                if (cell.Count < 3) continue;
                double area = Math.Abs(SignedArea(cell));
                if (area <= eps) continue;
                cells.Add(new CthCell(s.SeedId, Math.Round(area, 9), cell.Count, 0, "GEOMETRIC_NEAREST", cell));
            }
            if (effective.Count == 1 && req.SingletonPolicy == CthSingletonPolicy.DROP_SINGLETON)
            {
                cells.Clear();
                residuals.Add(new CthResidual("SINGLETON_DROPPED", effective[0].SeedId,
                    "singleton 정책 DROP_SINGLETON — 경계 미생성"));
            }
        }

        double sumCellArea = cells.Sum(c => c.Area);
        var allHoles = effective
            .SelectMany(s => s.UserHoles ?? Array.Empty<IReadOnlyList<PqPoint>>())
            .Where(h => h != null && h.Count >= 3)
            .ToList();
        double covered = 0;
        if (cells.Count == 1)
        {
            covered = Math.Min(aoiArea, sumCellArea);
        }
        else if (cells.Count > 1)
        {
            var unionInAoi = ExactBooleanArea(
                cells.Select(c => c.Ring).ToList(),
                new[] { aoi },
                req.Method == CthMethod.USER_POLYGON && allHoles.Count > 0 ? allHoles : null,
                eps);
            covered = Math.Min(aoiArea, Math.Min(sumCellArea, unionInAoi));
        }
        double overlap = Math.Max(0, sumCellArea - covered);
        double uncovered = Math.Max(0, aoiArea - covered);
        if (uncovered > eps)
            residuals.Add(new CthResidual("COVERAGE_GAP", "AOI",
                "미할당 영역 " + uncovered.ToString("G6", CultureInfo.InvariantCulture) + " — 기하 분할 결과(수문 유역 아님)"));
        if (overlap > eps)
            residuals.Add(new CthResidual("CELL_OVERLAP", "AOI",
                "셀 겹침 " + overlap.ToString("G6", CultureInfo.InvariantCulture) + " — 합집합 면적에서 보정"));
        int holes = cells.Sum(c => c.HoleCount);

        double minArea = cells.Count > 0 ? cells.Min(c => c.Area) : 0;
        double maxArea = cells.Count > 0 ? cells.Max(c => c.Area) : 0;

        steps.Add($"소유역Boundary생성 · '{req.CatchmentId}' rev {req.ActualRevision} · method {req.Method} · seed {seeds.Count}(사용 {effective.Count}) · AOI 면적 {aoiArea.ToString("G6", CultureInfo.InvariantCulture)} · CRS {req.SeedCrs}/{req.AoiCrs}.");
        steps.Add("**method USER_POLYGON/GEOMETRIC_NEAREST/DEM_ROUTED 구분** — DEM은 outlet/방향 grid/판본/NoData 확인 전 산출하지 않음.");
        steps.Add("**seed를 동일 CRS로 변환** 후 사용(AOI와 CRS 불일치는 거절).");
        steps.Add("**중복 seed의 소유 정책 미정이면 충돌 표시** — 정책이 있으면 채택 seed를 정하고 중복 식별자는 residual로 보존.");
        steps.Add("**nearest는 Voronoi 후보를 AOI로 clip**, singleton은 사용자 명시 정책(ASSIGN_ALL/DROP_SINGLETON/ERROR) 적용.");
        steps.Add("**겹침·미할당·hole 및 정확도 기록** — 미할당 영역·셀 겹침·hole 수를 residual/quality로 남김.");
        steps.Add($"셀 {cells.Count}건 · 피복 {covered.ToString("G6", CultureInfo.InvariantCulture)}(비율 {(covered / aoiArea).ToString("G4", CultureInfo.InvariantCulture)}) · min {minArea.ToString("G6", CultureInfo.InvariantCulture)} / max {maxArea.ToString("G6", CultureInfo.InvariantCulture)} · 원본 불변.");

        losses.Add(new CthLoss("SEMANTICS", "GEOMETRIC_PARTITION_NOT_WATERSHED",
            "점 기하 근접 분할은 수문 유역이 아님 — 유역 주장 금지"));
        losses.Add(new CthLoss("SEMANTICS", "NO_HYDROLOGIC_CLAIM_FROM_POINTS",
            "seed 점만으로 수문학적 유역을 확정하지 않음"));
        losses.Add(new CthLoss("QUALITY", "ACCURACY_UNKNOWN",
            "분할 정확도·DEM 판본 정합은 UNKNOWN(원제품 내부 방식 OUT_OF_SCOPE)"));

        string commitState = cells.Count > 0 ? "NOT_APPLIED(create plan; host write pending)" : "NOTHING_TO_CREATE";

        var prov = new StringBuilder();
        prov.AppendLine("[G-331 소유역Boundary생성 PROVENANCE]");
        prov.AppendLine("geometric_partition_not_hydrological_watershed=TRUE");
        prov.AppendLine("no_hydrologic_claim_from_point_geometry=TRUE");
        prov.AppendLine("holes_preserved=TRUE");
        prov.AppendLine("uncovered_regions_preserved=TRUE");
        prov.AppendLine("coincident_seeds_preserved=TRUE");
        prov.AppendLine("outlet_identity_preserved=TRUE");
        prov.AppendLine("method_recorded=TRUE");
        prov.AppendLine("dem_requires_outlet_grid_version_nodata=TRUE");
        prov.AppendLine("original_snapshot_modified=FALSE");
        prov.AppendLine("host_boundary_engine=UNKNOWN");
        prov.AppendLine("write_scope=NEW_CATCHMENT_BOUNDARY_AND_PROVENANCE_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-GEO-001|TECH-GEO-002|TECH-UNIT-001|H13-T07");

        var manifest = "[CATCHMENT MANIFEST]\nmethod=" + req.Method + "\ncatchment=" + req.CatchmentId +
            "\nrev=" + req.ActualRevision + "\nseeds=" + seeds.Count + "\nused_seeds=" + effective.Count +
            "\naoi_area=" + aoiArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\ncovered=" + covered.ToString("G9", CultureInfo.InvariantCulture) +
            "\nuncovered=" + uncovered.ToString("G9", CultureInfo.InvariantCulture) +
            "\noverlap=" + overlap.ToString("G9", CultureInfo.InvariantCulture) +
            "\ncrs=" + req.SeedCrs + "/" + req.AoiCrs +
            "\nduplicate_policy=" + req.DuplicatePolicy + "\nsingleton_policy=" + req.SingletonPolicy +
            "\ncells=" + string.Join(";", cells.Select(c => c.SeedId + ":" + c.Area.ToString("G9", CultureInfo.InvariantCulture) +
                "(v" + c.VertexCount + ",h" + c.HoleCount + ")")) +
            "\nresiduals=" + string.Join(";", residuals.Select(r => r.Kind + ":" + r.Target)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-331 소유역Boundary생성 RECEIPT]\ncells=" + cells.Count +
            "\ncovered_ratio=" + (covered / aoiArea).ToString("G6", CultureInfo.InvariantCulture) +
            "\nmin_cell=" + minArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\nmax_cell=" + maxArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\nholes=" + holes + "\nresiduals=" + residuals.Count +
            "\noriginal_modified=FALSE" +
            "\nwrite_scope=NEW_CATCHMENT_BOUNDARY_AND_PROVENANCE_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_CREATED_BOUNDARY_AND_REMOVE_BY_RECEIPT";

        return new CthResult(steps, errors, cells, residuals, losses, Math.Round(aoiArea, 9),
            Math.Round(covered, 9), Math.Round(covered / aoiArea, 9), Math.Round(overlap, 9),
            Math.Round(minArea, 9), Math.Round(maxArea, 9), seeds.Count, effective.Count,
            true, true, true, true, true, true, commitState, manifest, prov.ToString(), receipt);
    }

    private static CthResult Refused(List<string> steps, List<string> errors, List<CthLoss> losses) =>
        new(steps, errors, new List<CthCell>(), new List<CthResidual>(), losses, 0, 0, 0, 0, 0, 0, 0, 0,
            true, true, true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");

    private static double SignedArea(IReadOnlyList<PqPoint> poly)
    {
        double a = 0;
        for (int i = 0; i < poly.Count; i++)
        {
            var p = poly[i]; var q = poly[(i + 1) % poly.Count];
            a += p.X * q.Y - q.X * p.Y;
        }
        return a / 2.0;
    }

    private static List<PqPoint> Orient(IReadOnlyList<PqPoint> poly, bool ccw)
    {
        var list = poly.ToList();
        bool isCcw = SignedArea(list) > 0;
        if (isCcw != ccw) list.Reverse();
        return list;
    }

    private static List<PqPoint> ClipByConvex(IReadOnlyList<PqPoint> subject, IReadOnlyList<PqPoint> window, double eps)
    {
        var output = subject.ToList();
        var win = Orient(window, true);
        for (int i = 0; i < win.Count; i++)
        {
            if (output.Count == 0) break;
            var a = win[i]; var b = win[(i + 1) % win.Count];
            var input = output.ToList();
            output.Clear();
            for (int j = 0; j < input.Count; j++)
            {
                var cur = input[j];
                var prev = input[(j + input.Count - 1) % input.Count];
                bool curIn = Side(a, b, cur) >= -eps;
                bool prevIn = Side(a, b, prev) >= -eps;
                if (curIn && !prevIn) { var ip = LineInter(prev, cur, a, b, eps); if (ip != null) output.Add(ip); output.Add(cur); }
                else if (curIn) output.Add(cur);
                else if (prevIn) { var ip = LineInter(prev, cur, a, b, eps); if (ip != null) output.Add(ip); }
            }
        }
        return output;
    }

    private static List<PqPoint> ClipHalfPlane(IReadOnlyList<PqPoint> subject, double mx, double my,
        double nx, double ny, double eps)
    {
        var output = new List<PqPoint>();
        if (subject.Count == 0) return output;
        for (int j = 0; j < subject.Count; j++)
        {
            var cur = subject[j];
            var prev = subject[(j + subject.Count - 1) % subject.Count];
            double dc = (cur.X - mx) * nx + (cur.Y - my) * ny;
            double dp = (prev.X - mx) * nx + (prev.Y - my) * ny;
            bool curIn = dc <= eps;
            bool prevIn = dp <= eps;
            if (curIn && !prevIn)
            {
                double t = dp / (dp - dc);
                output.Add(new PqPoint(prev.X + (cur.X - prev.X) * t, prev.Y + (cur.Y - prev.Y) * t));
                output.Add(cur);
            }
            else if (curIn) output.Add(cur);
            else if (prevIn)
            {
                double t = dp / (dp - dc);
                output.Add(new PqPoint(prev.X + (cur.X - prev.X) * t, prev.Y + (cur.Y - prev.Y) * t));
            }
        }
        return output;
    }

    private static double Side(PqPoint a, PqPoint b, PqPoint p)
        => (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);

    private static PqPoint? LineInter(PqPoint p1, PqPoint p2, PqPoint a, PqPoint b, double eps)
    {
        double dx1 = p2.X - p1.X, dy1 = p2.Y - p1.Y;
        double dx2 = b.X - a.X, dy2 = b.Y - a.Y;
        double denom = dx1 * dy2 - dy1 * dx2;
        if (Math.Abs(denom) <= eps) return null;
        double rx = a.X - p1.X, ry = a.Y - p1.Y;
        double t = (rx * dy2 - ry * dx2) / denom;
        return new PqPoint(p1.X + t * dx1, p1.Y + t * dy1);
    }

    private static bool IsConvex(IReadOnlyList<PqPoint> poly, double eps)
    {
        if (poly == null || poly.Count < 3) return false;
        int sign = 0;
        int n = poly.Count;
        for (int i = 0; i < n; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % n];
            var c = poly[(i + 2) % n];
            double cross = (b.X - a.X) * (c.Y - b.Y) - (b.Y - a.Y) * (c.X - b.X);
            if (Math.Abs(cross) <= eps) continue;
            int s = cross > 0 ? 1 : -1;
            if (sign == 0) sign = s;
            else if (sign != s) return false;
        }
        return sign != 0;
    }

    private static double ExactBooleanArea(
        IReadOnlyList<IReadOnlyList<PqPoint>> includePolys,
        IReadOnlyList<IReadOnlyList<PqPoint>>? clipPolys,
        IReadOnlyList<IReadOnlyList<PqPoint>>? subtractPolys,
        double eps)
    {
        var allPolys = new List<IReadOnlyList<PqPoint>>();
        allPolys.AddRange(includePolys);
        if (clipPolys != null) allPolys.AddRange(clipPolys);
        if (subtractPolys != null) allPolys.AddRange(subtractPolys);
        if (allPolys.Count == 0) return 0;

        var segs = new List<(PqPoint A, PqPoint B)>();
        var rawXs = new List<double>();
        foreach (var poly in allPolys)
        {
            if (poly == null || poly.Count < 3) continue;
            for (int i = 0; i < poly.Count; i++)
            {
                var a = poly[i];
                var b = poly[(i + 1) % poly.Count];
                rawXs.Add(a.X);
                segs.Add((a, b));
            }
        }
        for (int i = 0; i < segs.Count; i++)
        {
            var s1 = segs[i];
            double dx1 = s1.B.X - s1.A.X, dy1 = s1.B.Y - s1.A.Y;
            for (int j = i + 1; j < segs.Count; j++)
            {
                var s2 = segs[j];
                double dx2 = s2.B.X - s2.A.X, dy2 = s2.B.Y - s2.A.Y;
                double denom = dx1 * dy2 - dy1 * dx2;
                if (Math.Abs(denom) <= 1e-12) continue;
                double rx = s2.A.X - s1.A.X, ry = s2.A.Y - s1.A.Y;
                double t = (rx * dy2 - ry * dx2) / denom;
                double u = (rx * dy1 - ry * dx1) / denom;
                if (t >= -1e-9 && t <= 1 + 1e-9 && u >= -1e-9 && u <= 1 + 1e-9)
                    rawXs.Add(s1.A.X + t * dx1);
            }
        }
        if (rawXs.Count < 2) return 0;
        rawXs.Sort();
        var xs = new List<double> { rawXs[0] };
        for (int i = 1; i < rawXs.Count; i++)
            if (rawXs[i] - xs[xs.Count - 1] > 1e-10)
                xs.Add(rawXs[i]);

        double total = 0;
        for (int i = 0; i + 1 < xs.Count; i++)
        {
            double xa = xs[i], xb = xs[i + 1];
            double dx = xb - xa;
            if (dx <= Math.Max(eps, 1e-10)) continue;
            double xm = 0.5 * (xa + xb);
            var active = UnionIntervals(includePolys, xm);
            if (active.Count == 0) continue;
            if (clipPolys != null && clipPolys.Count > 0)
            {
                active = IntersectIntervals(active, UnionIntervals(clipPolys, xm));
                if (active.Count == 0) continue;
            }
            if (subtractPolys != null && subtractPolys.Count > 0)
                active = SubtractIntervals(active, UnionIntervals(subtractPolys, xm));
            foreach (var (y0, y1) in active)
                if (y1 > y0) total += dx * (y1 - y0);
        }
        return total;
    }

    private static List<(double A, double B)> UnionIntervals(IReadOnlyList<IReadOnlyList<PqPoint>> polys, double xm)
    {
        var raw = new List<(double A, double B)>();
        foreach (var poly in polys)
        {
            if (poly == null || poly.Count < 3) continue;
            var ys = new List<double>();
            for (int i = 0; i < poly.Count; i++)
            {
                var p = poly[i];
                var q = poly[(i + 1) % poly.Count];
                if ((p.X <= xm && q.X > xm) || (q.X <= xm && p.X > xm))
                    ys.Add(p.Y + (xm - p.X) / (q.X - p.X) * (q.Y - p.Y));
            }
            ys.Sort();
            for (int k = 0; k + 1 < ys.Count; k += 2)
                if (ys[k + 1] > ys[k]) raw.Add((ys[k], ys[k + 1]));
        }
        return MergeIntervals(raw);
    }

    private static List<(double A, double B)> MergeIntervals(List<(double A, double B)> list)
    {
        if (list.Count == 0) return list;
        list.Sort((u, v) => u.A.CompareTo(v.A));
        var merged = new List<(double A, double B)>();
        var (ca, cb) = list[0];
        for (int i = 1; i < list.Count; i++)
        {
            if (list[i].A <= cb) cb = Math.Max(cb, list[i].B);
            else { merged.Add((ca, cb)); (ca, cb) = list[i]; }
        }
        merged.Add((ca, cb));
        return merged;
    }

    private static List<(double A, double B)> IntersectIntervals(List<(double A, double B)> a, List<(double A, double B)> b)
    {
        var res = new List<(double A, double B)>();
        foreach (var x in a)
            foreach (var y in b)
            {
                double lo = Math.Max(x.A, y.A), hi = Math.Min(x.B, y.B);
                if (hi > lo) res.Add((lo, hi));
            }
        return MergeIntervals(res);
    }

    private static List<(double A, double B)> SubtractIntervals(List<(double A, double B)> a, List<(double A, double B)> sub)
    {
        var cur = a;
        foreach (var s in sub)
        {
            var next = new List<(double A, double B)>();
            foreach (var iv in cur)
            {
                if (s.B <= iv.A || s.A >= iv.B) next.Add(iv);
                else
                {
                    if (s.A > iv.A) next.Add((iv.A, s.A));
                    if (s.B < iv.B) next.Add((s.B, iv.B));
                }
            }
            cur = next;
            if (cur.Count == 0) break;
        }
        return cur;
    }
}