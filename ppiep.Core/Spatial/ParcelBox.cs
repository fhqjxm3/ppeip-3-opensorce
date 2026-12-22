using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum BxqContact { CONTAINED, BOX_INSIDE, CROSS, TOUCH_EDGE, TOUCH_POINT, NONE }

public sealed record BxqFrame(double OriginX, double OriginY, double RotationDeg, bool Explicit);
public sealed record BxqMatch(string ParcelId, string Contact, bool Matched, int VertexInsideBox,
    int BoxVertexInsideParcel, int EdgeCrossings, double BoundaryCoincidentLength, string SourceRevision);
public sealed record BxqLoss(string Target, string Kind, string Detail);
public sealed record BxqRequest(
    string BoxId, string ExpectedRevision, string ActualRevision,
    BxqFrame Frame, PqPoint Corner1, PqPoint Corner2, bool CornersExplicit,
    IReadOnlyList<PqParcel> Parcels, string DatasetCrs, string QueryCrs, double Epsilon);
public sealed record BxqResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<BxqMatch> Matches,
    IReadOnlyList<PqPoint> BoxWorldCorners, double BoxArea, IReadOnlyList<BxqLoss> Losses,
    bool AabbNotFinal, bool RotatedFrameInverseMapped, bool SourceUnchanged,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class ParcelBoxEngine
{
    public static BxqResult Run(BxqRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var matches = new List<BxqMatch>();
        var losses = new List<BxqLoss>();
        var parcels = req.Parcels ?? new List<PqParcel>();
        var noCorners = new List<PqPoint>();

        if (!req.Frame.Explicit)
        {
            errors.Add("FRAME_UNSPECIFIED: 회전 기준 프레임 미명시 — BOX 정의 불가.");
            return Refused(steps, errors, losses);
        }
        if (!req.CornersExplicit || req.Corner1 == null || req.Corner2 == null)
        {
            errors.Add("UNSUPPORTED: 두 모서리 미명시.");
            return Refused(steps, errors, losses);
        }
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: 필지 데이터셋 revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (string.IsNullOrWhiteSpace(req.DatasetCrs) || string.IsNullOrWhiteSpace(req.QueryCrs))
            errors.Add("CRS_UNRESOLVED: 데이터셋/질의 CRS 미확인.");
        else if (!string.Equals(req.DatasetCrs.Trim(), req.QueryCrs.Trim(), StringComparison.OrdinalIgnoreCase))
            errors.Add($"CRS_UNRESOLVED: 질의 CRS '{req.QueryCrs}' ≠ 데이터셋 CRS '{req.DatasetCrs}'.");
        if (parcels.Count == 0) errors.Add("UNSUPPORTED: 필지 데이터 없음.");
        if (errors.Count > 0) return Refused(steps, errors, losses);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;

        var (l1x, l1y) = ToLocal(req.Corner1, req.Frame);
        var (l2x, l2y) = ToLocal(req.Corner2, req.Frame);
        double lx0 = Math.Min(l1x, l2x), lx1 = Math.Max(l1x, l2x);
        double ly0 = Math.Min(l1y, l2y), ly1 = Math.Max(l1y, l2y);
        double w = lx1 - lx0, h = ly1 - ly0;
        double area = w * h;
        if (area <= eps)
        {
            errors.Add("ZERO_AREA_BOX: 면적 0 BOX — 실패(선/점 질의는 별도 모드).");
            return Refused(steps, errors, losses);
        }

        var boxWorld = new List<PqPoint>
        {
            ToWorld(lx0, ly0, req.Frame), ToWorld(lx1, ly0, req.Frame),
            ToWorld(lx1, ly1, req.Frame), ToWorld(lx0, ly1, req.Frame),
        };
        bool rotated = Math.Abs(req.Frame.RotationDeg) > 1e-12;

        foreach (var p in parcels)
        {
            if (p == null) continue;
            var poly = p.Boundary ?? new List<PqPoint>();
            if (poly.Count < 3) continue;
            string pid = p.ParcelId ?? "";

            if (!AabbOverlap(boxWorld, poly)) continue;

            var polyLocal = poly.Select(v => ToLocalPoint(v, req.Frame)).ToList();
            int vInside = polyLocal.Count(v => StrictlyInsideLocal(v, lx0, ly0, lx1, ly1, eps));
            int boxInside = boxWorld.Count(v => StrictlyInside(v, poly, eps));
            int crossings = 0;
            double coincident = 0;
            for (int i = 0; i < poly.Count; i++)
            {
                var a = poly[i]; var b = poly[(i + 1) % poly.Count];
                for (int j = 0; j < 4; j++)
                {
                    var c = boxWorld[j]; var d = boxWorld[(j + 1) % 4];
                    var r = SegSeg(a, b, c, d, eps);
                    if (r.Cross) crossings++;
                    if (r.CollinearOverlap > eps) coincident += r.CollinearOverlap;
                }
            }

            bool allInsideOrOn = polyLocal.All(v => InsideOrOnLocal(v, lx0, ly0, lx1, ly1, 1e-7));
            bool interiorOverlap = vInside > 0 || boxInside > 0 || crossings > 0;
            bool boundaryContact = coincident > eps || AnyVertexOnBoundary(poly, boxWorld, eps) ||
                                   AnyVertexOnBoundary(boxWorld, poly, eps);
            if (!interiorOverlap && !boundaryContact) continue;

            string contact;
            if (interiorOverlap && boxInside > 0) contact = nameof(BxqContact.BOX_INSIDE);
            else if (interiorOverlap && crossings == 0 && allInsideOrOn) contact = nameof(BxqContact.CONTAINED);
            else if (interiorOverlap) contact = nameof(BxqContact.CROSS);
            else if (coincident > eps) contact = nameof(BxqContact.TOUCH_EDGE);
            else contact = nameof(BxqContact.TOUCH_POINT);

            matches.Add(new BxqMatch(pid, contact, true, vInside, boxInside, crossings,
                Math.Round(coincident, 9), p.SourceRevision ?? ""));
        }

        matches = matches.OrderBy(m => m.ParcelId, StringComparer.Ordinal).ToList();

        steps.Add($"지적도가져오기(BOX) · BOX '{req.BoxId}' rev {req.ActualRevision} · frame O({req.Frame.OriginX:G4},{req.Frame.OriginY:G4}) rot {req.Frame.RotationDeg:G4}° · 로컬 [{lx0:G6},{lx1:G6}]×[{ly0:G6},{ly1:G6}] · 면적 {area.ToString("G6", CultureInfo.InvariantCulture)}.");
        steps.Add("**두 모서리를 명시 frame으로 변환 후 min/max 정렬**해 BOX를 정의.");
        steps.Add(rotated
            ? "**회전 frame은 네 모서리를 역변환**해 실제 BOX 폴리곤을 구성(AABB와 분리)."
            : "축 정렬 frame — 네 모서리가 BOX와 일치(AABB와 동일하나 predicate는 별도 적용).");
        steps.Add("**범위 후보 조회 후 실제 polygon predicate 적용** — AABB 후보를 확정 결과로 쓰지 않음.");
        steps.Add($"매칭 {matches.Count}건 · 접촉 종류 {string.Join(",", matches.Select(m => m.ParcelId + ":" + m.Contact))} · 원본 불변.");

        string commitState = "NOT_APPLIED(box match report only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-278 지적도가져오기(BOX) PROVENANCE]");
        prov.AppendLine("frame_explicit_required=TRUE");
        prov.AppendLine("rotated_frame_four_corners_inverse_mapped=TRUE");
        prov.AppendLine("aabb_prefilter_only_and_not_final_result=TRUE");
        prov.AppendLine("real_polygon_predicate_applied=TRUE");
        prov.AppendLine("zero_area_box_rejected=TRUE");
        prov.AppendLine("touch_kind_reported_separately=TRUE");
        prov.AppendLine("source_parcel_modified=FALSE");
        prov.AppendLine("host_predicate_engine=UNKNOWN");
        prov.AppendLine("write_scope=BOX_MATCH_REPORT_AND_DRAW_OUTPUT_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-PARCELPREDICATE-001|CAD-T05|T-06");

        var manifest = "[PARCELBOX MANIFEST]\nbox=" + req.BoxId + "\nrev=" + req.ActualRevision +
            "\nframe_origin=" + req.Frame.OriginX.ToString("G9", CultureInfo.InvariantCulture) + "," + req.Frame.OriginY.ToString("G9", CultureInfo.InvariantCulture) +
            "\nframe_rotation=" + req.Frame.RotationDeg.ToString("G9", CultureInfo.InvariantCulture) +
            "\nlocal=[" + lx0.ToString("G9", CultureInfo.InvariantCulture) + "," + lx1.ToString("G9", CultureInfo.InvariantCulture) + "]x[" +
            ly0.ToString("G9", CultureInfo.InvariantCulture) + "," + ly1.ToString("G9", CultureInfo.InvariantCulture) + "]" +
            "\narea=" + area.ToString("G9", CultureInfo.InvariantCulture) +
            "\nworld_corners=" + string.Join(";", boxWorld.Select(c => c.X.ToString("G6", CultureInfo.InvariantCulture) + "," + c.Y.ToString("G6", CultureInfo.InvariantCulture))) +
            "\nmatches=" + string.Join(";", matches.Select(m => m.ParcelId + ":" + m.Contact +
                "[v=" + m.VertexInsideBox + ",b=" + m.BoxVertexInsideParcel + ",x=" + m.EdgeCrossings + ",c=" + m.BoundaryCoincidentLength.ToString("G6", CultureInfo.InvariantCulture) + "]")) +
            "\ncrs=" + req.QueryCrs + "/" + req.DatasetCrs +
            "\ncommit_state=" + commitState;

        var receipt = "[G-278 지적도가져오기(BOX) RECEIPT]\nmatched=" + matches.Count +
            "\nparcels=" + string.Join(",", matches.Select(m => m.ParcelId + ":" + m.Contact)) +
            "\nbox_area=" + area.ToString("G9", CultureInfo.InvariantCulture) +
            "\nsource_parcel_modified=FALSE" +
            "\nwrite_scope=BOX_MATCH_REPORT_AND_DRAW_OUTPUT_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_DRAW_OUTPUT_AND_REMOVE_BY_RECEIPT";

        return new BxqResult(steps, errors, matches, boxWorld, area, losses,
            true, true, true, commitState, manifest, prov.ToString(), receipt);
    }

    private static BxqResult Refused(List<string> steps, List<string> errors, List<BxqLoss> losses) =>
        new(steps, errors, new List<BxqMatch>(), new List<PqPoint>(), 0, losses,
            true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");

    private static (double, double) ToLocal(PqPoint p, BxqFrame f)
    {
        double rad = f.RotationDeg * Math.PI / 180.0;
        double dx = p.X - f.OriginX, dy = p.Y - f.OriginY;
        double c = Math.Cos(rad), s = Math.Sin(rad);
        return (dx * c + dy * s, -dx * s + dy * c);
    }

    private static PqPoint ToLocalPoint(PqPoint p, BxqFrame f)
    {
        var (lx, ly) = ToLocal(p, f);
        return new PqPoint(lx, ly);
    }

    private static PqPoint ToWorld(double lx, double ly, BxqFrame f)
    {
        double rad = f.RotationDeg * Math.PI / 180.0;
        double c = Math.Cos(rad), s = Math.Sin(rad);
        return new PqPoint(f.OriginX + lx * c - ly * s, f.OriginY + lx * s + ly * c);
    }

    private static bool StrictlyInsideLocal(PqPoint v, double x0, double y0, double x1, double y1, double eps)
        => v.X > x0 + eps && v.X < x1 - eps && v.Y > y0 + eps && v.Y < y1 - eps;

    private static bool InsideOrOnLocal(PqPoint v, double x0, double y0, double x1, double y1, double eps)
        => v.X >= x0 - eps && v.X <= x1 + eps && v.Y >= y0 - eps && v.Y <= y1 + eps;

    private static bool StrictlyInside(PqPoint p, IReadOnlyList<PqPoint> poly, double eps)
    {
        if (OnBoundary(p, poly, 1e-9)) return false;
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

    private static bool AabbOverlap(IReadOnlyList<PqPoint> q, IReadOnlyList<PqPoint> poly)
    {
        double qx0 = q.Min(p => p.X), qx1 = q.Max(p => p.X), qy0 = q.Min(p => p.Y), qy1 = q.Max(p => p.Y);
        double px0 = poly.Min(p => p.X), px1 = poly.Max(p => p.X), py0 = poly.Min(p => p.Y), py1 = poly.Max(p => p.Y);
        return !(qx1 < px0 || qx0 > px1 || qy1 < py0 || qy0 > py1);
    }

    private static bool AnyVertexOnBoundary(IReadOnlyList<PqPoint> vs, IReadOnlyList<PqPoint> poly, double tol)
        => vs.Any(v => OnBoundary(v, poly, Math.Max(tol, 1e-9)));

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

    private static (bool Cross, double CollinearOverlap) SegSeg(PqPoint a, PqPoint b, PqPoint c, PqPoint d, double eps)
    {
        double dx1 = b.X - a.X, dy1 = b.Y - a.Y, dx2 = d.X - c.X, dy2 = d.Y - c.Y;
        double denom = dx1 * dy2 - dy1 * dx2;
        double rx = c.X - a.X, ry = c.Y - a.Y;
        double len1 = Math.Sqrt(dx1 * dx1 + dy1 * dy1), len2 = Math.Sqrt(dx2 * dx2 + dy2 * dy2);
        if (len1 <= eps || len2 <= eps) return (false, 0);
        if (Math.Abs(denom) <= eps)
        {
            double cross = rx * dy1 - ry * dx1;
            if (Math.Abs(cross) / len1 > 1e-7) return (false, 0);
            double t1 = (rx * dx1 + ry * dy1) / (len1 * len1);
            double t2 = ((d.X - a.X) * dx1 + (d.Y - a.Y) * dy1) / (len1 * len1);
            double lo = Math.Max(0, Math.Min(t1, t2)), hi = Math.Min(1, Math.Max(t1, t2));
            return (false, hi > lo ? (hi - lo) * len1 : 0);
        }
        double t = (rx * dy2 - ry * dx2) / denom;
        double u = (rx * dy1 - ry * dx1) / denom;
        if (t < -eps || t > 1 + eps || u < -eps || u > 1 + eps) return (false, 0);
        bool proper = t > eps && t < 1 - eps && u > eps && u < 1 - eps;
        return (proper, 0);
    }
}