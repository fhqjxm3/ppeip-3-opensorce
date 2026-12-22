using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum PgqPredicate { INTERSECTS, COVERS, AREA_OVERLAP }

public sealed record PgqMatch(string ParcelId, bool Intersects, bool Covers, bool AreaOverlap,
    int Dimension, bool TouchedOnly, bool InsideHole, string Lineage, string SourceRevision);
public sealed record PgqLoss(string Target, string Kind, string Detail);
public sealed record PgqRequest(
    string PolygonId, string ExpectedRevision, string ActualRevision,
    IReadOnlyList<PqPoint> Shell, IReadOnlyList<IReadOnlyList<PqPoint>> Holes, bool MultipartExplicit,
    IReadOnlyList<PqParcel> Parcels, string DatasetCrs, string QueryCrs,
    PgqPredicate? Predicate, bool PredicateExplicit, double Epsilon);
public sealed record PgqResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<PgqMatch> Matches,
    IReadOnlyList<PgqLoss> Losses, string SelectedPredicate, double ShellArea,
    bool PredicatesIndependent, bool HolesPreserved, bool HoleInteriorExcluded,
    bool SourceUnchanged, string CommitState, string Manifest, string Provenance, string Receipt);

public static class ParcelPolygonEngine
{
    public static PgqResult Run(PgqRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var matches = new List<PgqMatch>();
        var losses = new List<PgqLoss>();
        var shell = req.Shell ?? new List<PqPoint>();
        var holes = req.Holes ?? new List<IReadOnlyList<PqPoint>>();
        var parcels = req.Parcels ?? new List<PqParcel>();

        if (shell.Count < 3)
        {
            errors.Add("POLYGON_INVALID: shell 정점 3개 미만 — polygon 정의 불가(repair 제안: shell 재구성).");
            return Refused(steps, errors, losses);
        }
        double shellArea = Math.Abs(SignedArea(shell));
        if (shellArea <= (req.Epsilon > 0 ? req.Epsilon : 1e-9))
        {
            errors.Add("POLYGON_INVALID: shell 면적 0 — repair 제안: 중복/공선 정점 제거.");
            return Refused(steps, errors, losses);
        }
        if (!req.MultipartExplicit)
        {
            errors.Add("UNSUPPORTED: multipart 여부 미확인 — shell/hole 구성 검증 불가.");
            return Refused(steps, errors, losses);
        }
        foreach (var h in holes)
        {
            if (h == null || h.Count < 3)
            {
                errors.Add("POLYGON_INVALID: hole 정점 부족 — repair 제안: hole 제거 또는 재구성(홀 보존 원칙).");
                return Refused(steps, errors, losses);
            }
            if (!h.All(v => InsideOrOn(v, shell, 1e-7)))
            {
                errors.Add("HOLE_NOT_INSIDE_SHELL: hole이 shell 밖 — invalid polygon(repair 제안: hole 좌표 재검토, 자동 수정 금지).");
                return Refused(steps, errors, losses);
            }
        }
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: 필지 데이터셋 revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (string.IsNullOrWhiteSpace(req.DatasetCrs) || string.IsNullOrWhiteSpace(req.QueryCrs))
            errors.Add("CRS_UNRESOLVED: 데이터셋/질의 CRS 미확인.");
        else if (!string.Equals(req.DatasetCrs.Trim(), req.QueryCrs.Trim(), StringComparison.OrdinalIgnoreCase))
            errors.Add($"CRS_UNRESOLVED: 질의 CRS '{req.QueryCrs}' ≠ 데이터셋 CRS '{req.DatasetCrs}'.");
        if (!req.PredicateExplicit || req.Predicate == null)
            errors.Add("PREDICATE_UNSPECIFIED: INTERSECTS/COVERS/AREA_OVERLAP 중 선택 미명시 — 임의 기본값 금지.");
        if (parcels.Count == 0) errors.Add("UNSUPPORTED: 필지 데이터 없음.");
        if (errors.Count > 0) return Refused(steps, errors, losses);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        string predName = req.Predicate!.Value.ToString();

        foreach (var p in parcels)
        {
            if (p == null) continue;
            var poly = p.Boundary ?? new List<PqPoint>();
            if (poly.Count < 3) continue;
            string pid = p.ParcelId ?? "";

            if (!AabbOverlap(shell, poly)) continue;

            bool inHole = holes.Any(h => poly.All(v => InsideOrOnHole(v, h, 1e-7)));
            if (inHole)
            {
                matches.Add(new PgqMatch(pid, false, false, false, -1, false, true,
                    "parcel:" + pid + "@" + (p.SourceRevision ?? "") + "#excluded_by_hole", p.SourceRevision ?? ""));
                continue;
            }

            int shellInside = poly.Count(v => StrictlyInside(v, shell, eps));
            int shellOn = poly.Count(v => OnBoundary(v, shell, 1e-7));
            int crossings = ProperCrossings(poly, shell, eps);
            double coincident = CoincidentLength(poly, shell, eps);
            int holeCrossings = holes.Sum(h => ProperCrossings(poly, h, eps));
            int holeInside = holes.Sum(h => poly.Count(v => StrictlyInside(v, h, eps)));

            bool interiorOverlap = shellInside > 0 || crossings > 0 || holeInside > 0 || holeCrossings > 0;
            bool boundaryContact = coincident > eps || shellOn > 0 || AnyVertexOn(poly, shell, 1e-7);
            bool intersects = interiorOverlap || boundaryContact;

            bool allInsideOrOnShell = poly.All(v => InsideOrOn(v, shell, 1e-7));
            bool covers = allInsideOrOnShell && crossings == 0 && holeCrossings == 0 && holeInside == 0;
            bool areaOverlap = interiorOverlap;

            int dimension = interiorOverlap ? 2 : (coincident > eps || crossings > 0 ? 1 : (boundaryContact ? 0 : -1));
            bool touchedOnly = intersects && !interiorOverlap;

            bool selected = predName switch
            {
                "INTERSECTS" => intersects,
                "COVERS" => covers,
                "AREA_OVERLAP" => areaOverlap,
                _ => false,
            };
            if (!selected) continue;

            matches.Add(new PgqMatch(pid, intersects, covers, areaOverlap, dimension, touchedOnly, false,
                "parcel:" + pid + "@" + (p.SourceRevision ?? "") + "#" + predName.ToLowerInvariant(),
                p.SourceRevision ?? ""));
        }

        matches = matches.OrderBy(m => m.ParcelId, StringComparer.Ordinal).ToList();

        steps.Add($"지적도가져오기(폴리곤) · 폴리곤 '{req.PolygonId}' rev {req.ActualRevision} · shell {shell.Count}점 · hole {holes.Count}개 · shell 면적 {shellArea.ToString("G6", CultureInfo.InvariantCulture)} · CRS {req.QueryCrs}/{req.DatasetCrs}.");
        steps.Add("**shell/hole/multipart 및 CRS를 검증**하고 hole이 shell 밖이면 invalid로 거절(자동 수정 금지).");
        steps.Add($"**INTERSECTS/COVERS/AREA_OVERLAP를 별도 선택** — 선택 predicate {predName}만 적용(동시 기본값 없음).");
        steps.Add("**관계·교차차원·geometry lineage 출력** — 차원 2(면)/1(선)/0(점), lineage는 필지 참조+predicate.");
        steps.Add($"선택 매칭 {matches.Count(m => !m.InsideHole)}건 · 홀 내부 제외 {matches.Count(m => m.InsideHole)}건 · 원본 불변.");

        string commitState = "NOT_APPLIED(polygon relation report only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-279 지적도가져오기(폴리곤) PROVENANCE]");
        prov.AppendLine("predicates_selected_independently=TRUE");
        prov.AppendLine("holes_preserved=TRUE");
        prov.AppendLine("hole_interior_excluded=TRUE");
        prov.AppendLine("invalid_polygon_rejected_with_repair_suggestion=TRUE");
        prov.AppendLine("multipart_flag_required=TRUE");
        prov.AppendLine("aabb_prefilter_only_and_not_final_result=TRUE");
        prov.AppendLine("crossing_dimension_reported=TRUE");
        prov.AppendLine("source_parcel_modified=FALSE");
        prov.AppendLine("area_overlap_from_interior_overlap_only_and_exact_area=UNKNOWN");
        prov.AppendLine("host_predicate_engine=UNKNOWN");
        prov.AppendLine("write_scope=POLYGON_RELATION_REPORT_AND_DRAW_OUTPUT_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-PARCELPREDICATE-001|CAD-T05|G03-T04");

        var manifest = "[PARCELPOLYGON MANIFEST]\npolygon=" + req.PolygonId + "\nrev=" + req.ActualRevision +
            "\nshell_pts=" + shell.Count + "\nholes=" + holes.Count +
            "\nshell_area=" + shellArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\npredicate=" + predName +
            "\ncrs=" + req.QueryCrs + "/" + req.DatasetCrs +
            "\nrelations=" + string.Join(";", matches.Select(m =>
                m.ParcelId + ":" + (m.InsideHole ? "EXCLUDED_BY_HOLE" :
                    "I" + (m.Intersects ? 1 : 0) + "C" + (m.Covers ? 1 : 0) + "A" + (m.AreaOverlap ? 1 : 0) + "D" + m.Dimension))) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-279 지적도가져오기(폴리곤) RECEIPT]\npredicate=" + predName +
            "\nselected=" + matches.Count(m => !m.InsideHole) +
            "\nexcluded_by_hole=" + matches.Count(m => m.InsideHole) +
            "\nparcels=" + string.Join(",", matches.Where(m => !m.InsideHole).Select(m => m.ParcelId)) +
            "\nsource_parcel_modified=FALSE" +
            "\nwrite_scope=POLYGON_RELATION_REPORT_AND_DRAW_OUTPUT_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_DRAW_OUTPUT_AND_REMOVE_BY_RECEIPT";

        return new PgqResult(steps, errors, matches, losses, predName, shellArea,
            true, true, true, true, commitState, manifest, prov.ToString(), receipt);
    }

    private static PgqResult Refused(List<string> steps, List<string> errors, List<PgqLoss> losses) =>
        new(steps, errors, new List<PgqMatch>(), losses, "", 0,
            true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");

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

    private static bool AabbOverlap(IReadOnlyList<PqPoint> a, IReadOnlyList<PqPoint> b)
    {
        double ax0 = a.Min(p => p.X), ax1 = a.Max(p => p.X), ay0 = a.Min(p => p.Y), ay1 = a.Max(p => p.Y);
        double bx0 = b.Min(p => p.X), bx1 = b.Max(p => p.X), by0 = b.Min(p => p.Y), by1 = b.Max(p => p.Y);
        return !(ax1 < bx0 || ax0 > bx1 || ay1 < by0 || ay0 > by1);
    }

    private static bool PointInPolygon(PqPoint p, IReadOnlyList<PqPoint> poly)
    {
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

    private static bool StrictlyInside(PqPoint p, IReadOnlyList<PqPoint> poly, double eps)
        => !OnBoundary(p, poly, Math.Max(eps, 1e-9)) && PointInPolygon(p, poly);

    private static bool InsideOrOn(PqPoint p, IReadOnlyList<PqPoint> poly, double tol)
        => OnBoundary(p, poly, tol) || PointInPolygon(p, poly);

    private static bool InsideOrOnHole(PqPoint p, IReadOnlyList<PqPoint> hole, double tol)
        => OnBoundary(p, hole, tol) || PointInPolygon(p, hole);

    private static bool AnyVertexOn(IReadOnlyList<PqPoint> vs, IReadOnlyList<PqPoint> poly, double tol)
        => vs.Any(v => OnBoundary(v, poly, tol));

    private static bool OnBoundary(PqPoint p, IReadOnlyList<PqPoint> poly, double tol)
    {
        for (int j = 0; j < poly.Count; j++)
            if (DistToSegment(p, poly[j], poly[(j + 1) % poly.Count]) <= tol) return true;
        return false;
    }

    private static double DistToSegment(PqPoint p, PqPoint a, PqPoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double len2 = dx * dx + dy * dy;
        if (len2 <= 1e-24) return Math.Sqrt(Math.Pow(p.X - a.X, 2) + Math.Pow(p.Y - a.Y, 2));
        double t = ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2;
        t = Math.Max(0, Math.Min(1, t));
        double px = a.X + t * dx, py = a.Y + t * dy;
        return Math.Sqrt(Math.Pow(p.X - px, 2) + Math.Pow(p.Y - py, 2));
    }

    private static int ProperCrossings(IReadOnlyList<PqPoint> a, IReadOnlyList<PqPoint> b, double eps)
    {
        int n = 0;
        for (int i = 0; i < a.Count; i++)
            for (int j = 0; j < b.Count; j++)
                if (ProperCross(a[i], a[(i + 1) % a.Count], b[j], b[(j + 1) % b.Count], eps)) n++;
        return n;
    }

    private static bool ProperCross(PqPoint p1, PqPoint p2, PqPoint q1, PqPoint q2, double eps)
    {
        double dx1 = p2.X - p1.X, dy1 = p2.Y - p1.Y, dx2 = q2.X - q1.X, dy2 = q2.Y - q1.Y;
        double denom = dx1 * dy2 - dy1 * dx2;
        if (Math.Abs(denom) <= eps) return false;
        double rx = q1.X - p1.X, ry = q1.Y - p1.Y;
        double t = (rx * dy2 - ry * dx2) / denom;
        double u = (rx * dy1 - ry * dx1) / denom;
        return t > eps && t < 1 - eps && u > eps && u < 1 - eps;
    }

    private static double CoincidentLength(IReadOnlyList<PqPoint> a, IReadOnlyList<PqPoint> b, double eps)
    {
        double sum = 0;
        for (int i = 0; i < a.Count; i++)
        {
            var p1 = a[i]; var p2 = a[(i + 1) % a.Count];
            double dx = p2.X - p1.X, dy = p2.Y - p1.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len <= eps) continue;
            for (int j = 0; j < b.Count; j++)
            {
                var q1 = b[j]; var q2 = b[(j + 1) % b.Count];
                double ex = q2.X - q1.X, ey = q2.Y - q1.Y;
                double eLen = Math.Sqrt(ex * ex + ey * ey);
                if (eLen <= eps) continue;
                double crossDir = Math.Abs((dx / len) * (ey / eLen) - (dy / len) * (ex / eLen));
                if (crossDir > 1e-7) continue;
                double distLine = Math.Abs((q1.X - p1.X) * (dy / len) - (q1.Y - p1.Y) * (dx / len));
                if (distLine > 1e-7) continue;
                double t1 = ((q1.X - p1.X) * dx + (q1.Y - p1.Y) * dy) / (len * len);
                double t2 = ((q2.X - p1.X) * dx + (q2.Y - p1.Y) * dy) / (len * len);
                double lo = Math.Max(0, Math.Min(t1, t2)), hi = Math.Min(1, Math.Max(t1, t2));
                if (hi - lo > eps) sum += (hi - lo) * len;
            }
        }
        return sum;
    }
}