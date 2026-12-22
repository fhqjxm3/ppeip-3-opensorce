using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum PqOutputPolicy { FULL_PARCEL, CLIPPED }
public enum PqTouchOption { INCLUDE, EXCLUDE }

public sealed record PqPoint(double X, double Y);
public sealed record PqParcel(string ParcelId, IReadOnlyList<PqPoint> Boundary, string SourceRevision);
public sealed record PqMatch(string ParcelId, string De9imClass, double InteriorLength, double BoundaryLength,
    double TouchCount, bool Matched, bool TouchedOnly, string OutputKind, string OutputRef, string SourceRevision);
public sealed record PqLoss(string Target, string Kind, string Detail);
public sealed record PqClipPiece(string ParcelId, double X1, double Y1, double X2, double Y2, double Length);

public sealed record PqRequest(
    string QueryId, string ExpectedRevision, string ActualRevision,
    IReadOnlyList<PqPoint> QueryPolyline, bool QueryExplicit,
    IReadOnlyList<PqParcel> Parcels,
    string DatasetCrs, string QueryCrs,
    PqTouchOption? TouchOption, PqOutputPolicy? OutputPolicy,
    bool WholeOrClippedSeparated, double Epsilon);

public sealed record PqResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<PqMatch> Matches,
    IReadOnlyList<PqClipPiece> ClipPieces, IReadOnlyList<PqLoss> Losses, double QueryLength,
    bool BoundaryAndInteriorSeparated, bool WholeClippedSeparated, bool TouchIndependent,
    bool ZeroWidthNotArea, bool SourceUnchanged, string CommitState, string Manifest,
    string Provenance, string Receipt);

public static class ParcelQueryEngine
{
    public static PqResult Run(PqRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var matches = new List<PqMatch>();
        var allPieces = new List<PqClipPiece>();
        var losses = new List<PqLoss>();
        var q = req.QueryPolyline ?? new List<PqPoint>();
        var parcels = req.Parcels ?? new List<PqParcel>();

        if (!req.QueryExplicit || q.Count < 2)
        {
            errors.Add("UNSUPPORTED: 선형 질의 미명시/정점 부족 — 지적선 조회 불가.");
            return Refused(steps, errors, losses);
        }
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: 필지 데이터셋 revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (string.IsNullOrWhiteSpace(req.DatasetCrs) || string.IsNullOrWhiteSpace(req.QueryCrs))
            errors.Add("CRS_UNRESOLVED: 데이터셋/질의 CRS 미확인 — 좌표 변환 없이 매칭 금지.");
        else if (!string.Equals(req.DatasetCrs.Trim(), req.QueryCrs.Trim(), StringComparison.OrdinalIgnoreCase))
            errors.Add($"CRS_UNRESOLVED: 질의 CRS '{req.QueryCrs}' ≠ 데이터셋 CRS '{req.DatasetCrs}' — 변환 정책 미확정.");
        if (req.TouchOption == null) errors.Add("TOUCH_OPTION_UNSPECIFIED: 점접촉 포함 여부 미명시(내부 통과와 독립).");
        if (req.OutputPolicy == null) errors.Add("OUTPUT_POLICY_UNSPECIFIED: 전체 필지/절단 형상 정책 미명시.");
        if (!req.WholeOrClippedSeparated) errors.Add("UNSUPPORTED: 전체/절단 결과 분리 미확인.");
        if (parcels.Count == 0) errors.Add("UNSUPPORTED: 필지 데이터셋 후보 없음.");
        if (errors.Count > 0) return Refused(steps, errors, losses);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        double axisTol = 1e-7;
        bool includeTouch = req.TouchOption == PqTouchOption.INCLUDE;

        double queryLen = 0;
        for (int i = 0; i + 1 < q.Count; i++)
            queryLen += Dist(q[i], q[i + 1]);

        foreach (var p in parcels)
        {
            if (p == null) continue;
            var poly = p.Boundary ?? new List<PqPoint>();
            if (poly.Count < 3) continue;
            string pid = p.ParcelId ?? "";

            if (!BBoxOverlap(q, poly)) continue;

            double interior = 0, boundaryLen = 0;
            var parcelPieces = new List<PqClipPiece>();

            for (int i = 0; i + 1 < q.Count; i++)
            {
                var a = q[i]; var b = q[i + 1];
                double segLen = Dist(a, b);
                if (segLen <= eps) continue;
                double dx = b.X - a.X, dy = b.Y - a.Y;

                var ts = new List<double> { 0.0, 1.0 };
                for (int j = 0; j < poly.Count; j++)
                {
                    var e0 = poly[j]; var e1 = poly[(j + 1) % poly.Count];
                    double ex = e1.X - e0.X, ey = e1.Y - e0.Y;
                    double denom = dx * ey - dy * ex;
                    if (Math.Abs(denom) <= eps) continue;
                    double rx = e0.X - a.X, ry = e0.Y - a.Y;
                    double t = (rx * ey - ry * ex) / denom;
                    double u = (rx * dy - ry * dx) / denom;
                    if (u < -eps || u > 1 + eps) continue;
                    if (t > eps && t < 1 - eps) ts.Add(t);
                }
                ts = ts.Distinct().OrderBy(x => x).ToList();
                for (int k = 0; k + 1 < ts.Count; k++)
                {
                    double t0 = ts[k], t1 = ts[k + 1];
                    if (t1 - t0 <= eps) continue;
                    double mid = (t0 + t1) / 2;
                    var mp = new PqPoint(a.X + mid * dx, a.Y + mid * dy);
                    if (OnBoundary(mp, poly, axisTol)) continue;
                    if (!PointInPolygon(mp, poly)) continue;
                    double len = (t1 - t0) * segLen;
                    interior += len;
                    parcelPieces.Add(new PqClipPiece(pid,
                        a.X + t0 * dx, a.Y + t0 * dy, a.X + t1 * dx, a.Y + t1 * dy, len));
                }

                for (int j = 0; j < poly.Count; j++)
                {
                    var e0 = poly[j]; var e1 = poly[(j + 1) % poly.Count];
                    double ex = e1.X - e0.X, ey = e1.Y - e0.Y;
                    double eLen = Math.Sqrt(ex * ex + ey * ey);
                    if (eLen <= eps) continue;
                    double crossDir = Math.Abs((dx / segLen) * (ey / eLen) - (dy / segLen) * (ex / eLen));
                    if (crossDir > axisTol) continue;
                    double distLine = Math.Abs((e0.X - a.X) * (dy / segLen) - (e0.Y - a.Y) * (dx / segLen));
                    if (distLine > axisTol) continue;
                    double ta = ((e0.X - a.X) * dx + (e0.Y - a.Y) * dy) / (segLen * segLen);
                    double tb = ((e1.X - a.X) * dx + (e1.Y - a.Y) * dy) / (segLen * segLen);
                    double lo = Math.Max(0, Math.Min(ta, tb)), hi = Math.Min(1, Math.Max(ta, tb));
                    if (hi - lo > eps) boundaryLen += (hi - lo) * segLen;
                }
            }

            int touches = 0;
            if (interior <= eps && boundaryLen <= eps)
                touches = CountTouchPoints(q, poly, axisTol, out _);

            if (interior <= eps && boundaryLen <= eps && touches == 0) continue;

            string cls;
            if (interior > eps && boundaryLen > eps) cls = "BOUNDARY_AND_INTERIOR";
            else if (interior > eps) cls = "INTERIOR";
            else if (boundaryLen > eps) cls = "BOUNDARY";
            else cls = "TOUCH";

            bool touchedOnly = cls == "TOUCH";
            bool matched = !touchedOnly || includeTouch;

            string outKind;
            string outRef;
            if (!matched)
            {
                outKind = "NONE";
                outRef = "";
            }
            else if (req.OutputPolicy == PqOutputPolicy.FULL_PARCEL)
            {
                outKind = "FULL";
                outRef = "parcel:" + pid + "@" + (p.SourceRevision ?? "") + "#whole";
            }
            else
            {
                outKind = "CLIPPED";
                outRef = "parcel:" + pid + "@" + (p.SourceRevision ?? "") + "#clipped:" + parcelPieces.Count;
                allPieces.AddRange(parcelPieces);
            }

            matches.Add(new PqMatch(pid, cls, Math.Round(interior, 9), Math.Round(boundaryLen, 9),
                touches, matched, touchedOnly, outKind, outRef, p.SourceRevision ?? ""));
        }

        matches = matches.OrderBy(m => m.ParcelId, StringComparer.Ordinal).ToList();

        losses.Add(new PqLoss("QUERY", "ZERO_WIDTH_NOT_AREA",
            "선형 질의는 점용면적이 아님 — 길이/교차만 보고(면적 산출 없음)"));

        steps.Add($"지적도가져오기(폴리선) · 질의 '{req.QueryId}' rev {req.ActualRevision} · CRS {req.QueryCrs}/{req.DatasetCrs} · 질의 길이 {queryLen.ToString("G6", CultureInfo.InvariantCulture)} · 후보 {parcels.Count}.");
        steps.Add("**선형 질의의 WCS/CRS와 원본 segment occurrence를 고정**하고 bbox 후보에 대해서만 계산.");
        steps.Add("**DE-9IM 및 내부 선 길이/경계 동행 길이를 각각 계산** — 경계 동행과 내부 통과를 합산/병합하지 않음.");
        steps.Add($"**전체 필지/절단 형상 정책을 별도 적용** — 정책 {req.OutputPolicy} · 접촉 옵션 {req.TouchOption}(내부 통과와 독립).");
        steps.Add($"매칭 {matches.Count(m => m.Matched)}건 · 점접촉 전용 {matches.Count(m => m.TouchedOnly)}건 · 절단 조각 {allPieces.Count}건 · 원본 불변.");

        string commitState = req.OutputPolicy == PqOutputPolicy.CLIPPED
            ? "NOT_APPLIED(clip output plan only)" : "NOT_APPLIED(whole-parcel output plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-277 지적도가져오기(폴리선) PROVENANCE]");
        prov.AppendLine("boundary_coincidence_and_interior_pass_separated=TRUE");
        prov.AppendLine("whole_and_clipped_outputs_separated=TRUE");
        prov.AppendLine("touch_inclusion_independent_of_interior=TRUE");
        prov.AppendLine("zero_width_line_is_not_area=TRUE");
        prov.AppendLine("source_parcel_modified=FALSE");
        prov.AppendLine("wcs_crs_and_segment_occurrence_fixed=TRUE");
        prov.AppendLine("candidate_gate=BOUNDING_BOX_PREFILTER");
        prov.AppendLine("host_de9im_engine=UNKNOWN");
        prov.AppendLine("write_scope=QUERY_MATCH_AND_DRAW_OUTPUT_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-PARCELPREDICATE-001|CAD-T05|G03-T04");

        var manifest = "[PARCELQUERY MANIFEST]\nquery=" + req.QueryId +
            "\nrev=" + req.ActualRevision + "\nquery_pts=" + q.Count +
            "\nquery_length=" + queryLen.ToString("G9", CultureInfo.InvariantCulture) +
            "\ncrs=" + req.QueryCrs + "/" + req.DatasetCrs +
            "\ntouch=" + req.TouchOption + "\npolicy=" + req.OutputPolicy +
            "\nmatches=" + string.Join(";", matches.Select(m =>
                m.ParcelId + ":" + m.De9imClass + "[i=" + m.InteriorLength.ToString("G6", CultureInfo.InvariantCulture) +
                ",b=" + m.BoundaryLength.ToString("G6", CultureInfo.InvariantCulture) + ",t=" + m.TouchCount + "]:" + m.OutputKind)) +
            "\nclip_pieces=" + string.Join(";", allPieces.Select(x =>
                x.ParcelId + "(" + x.X1.ToString("G6", CultureInfo.InvariantCulture) + "," + x.Y1.ToString("G6", CultureInfo.InvariantCulture) +
                ")-(" + x.X2.ToString("G6", CultureInfo.InvariantCulture) + "," + x.Y2.ToString("G6", CultureInfo.InvariantCulture) + ")L" +
                x.Length.ToString("G6", CultureInfo.InvariantCulture))) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-277 지적도가져오기(폴리선) RECEIPT]\nmatched=" + matches.Count(m => m.Matched) +
            "\nparcels_matched=" + string.Join(",", matches.Where(m => m.Matched).Select(m => m.ParcelId)) +
            "\noutput_policy=" + req.OutputPolicy +
            "\nclip_pieces=" + allPieces.Count +
            "\nsource_parcel_modified=FALSE" +
            "\nwrite_scope=QUERY_MATCH_AND_DRAW_OUTPUT_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_DRAW_OUTPUT_AND_REMOVE_BY_RECEIPT";

        return new PqResult(steps, errors, matches, allPieces, losses, queryLen,
            true, true, true, true, true, commitState, manifest, prov.ToString(), receipt);
    }

    private static PqResult Refused(List<string> steps, List<string> errors, List<PqLoss> losses) =>
        new(steps, errors, new List<PqMatch>(), new List<PqClipPiece>(), losses, 0,
            true, true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");

    private static double Dist(PqPoint a, PqPoint b) => Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2));

    private static bool BBoxOverlap(IReadOnlyList<PqPoint> q, IReadOnlyList<PqPoint> poly)
    {
        double qx0 = q.Min(p => p.X), qx1 = q.Max(p => p.X), qy0 = q.Min(p => p.Y), qy1 = q.Max(p => p.Y);
        double px0 = poly.Min(p => p.X), px1 = poly.Max(p => p.X), py0 = poly.Min(p => p.Y), py1 = poly.Max(p => p.Y);
        return !(qx1 < px0 || qx0 > px1 || qy1 < py0 || qy0 > py1);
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
        if (len2 <= 1e-24) return Dist(p, a);
        double t = ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2;
        t = Math.Max(0, Math.Min(1, t));
        var proj = new PqPoint(a.X + t * dx, a.Y + t * dy);
        return Dist(p, proj);
    }

    private static int CountTouchPoints(IReadOnlyList<PqPoint> q, IReadOnlyList<PqPoint> poly, double tol, out List<PqPoint> points)
    {
        points = new List<PqPoint>();
        foreach (var v in q)
        {
            if (!OnBoundary(v, poly, tol)) continue;
            if (points.Any(x => Dist(x, v) <= tol)) continue;
            points.Add(v);
        }
        return points.Count;
    }
}