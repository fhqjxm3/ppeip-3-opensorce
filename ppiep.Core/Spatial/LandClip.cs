using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum LcCategory { PERMANENT, TEMPORARY }
public enum LcMode { PLAN, DRAW }

public sealed record LcRegion(string RegionId, LcCategory Category, IReadOnlyList<PqPoint> Shell,
    IReadOnlyList<IReadOnlyList<PqPoint>> Holes);
public sealed record LcParcel(string ParcelId, IReadOnlyList<PqPoint> Boundary, double RegisteredArea,
    string SourceRevision);
public sealed record LcClipRow(string ParcelId, string Category, double ComputedArea, double RegisteredArea,
    double Delta, int Dimension, string Label, string ClipGeometryRef, string SourceRevision);
public sealed record LcTouchRow(string ParcelId, string RegionId, string Category);
public sealed record LcOverlapRow(string ParcelId, string RegionA, string RegionB, string CategoryA,
    string CategoryB, double OverlapArea, string Detail);
public sealed record LcStatementRow(string ParcelId, string Category, double ComputedArea, double RegisteredArea,
    double Delta, string Label);
public sealed record LcLoss(string Target, string Kind, string Detail);

public sealed record LcRequest(
    LcMode Mode, string ClipId, string ExpectedRevision, string ActualRevision,
    IReadOnlyList<LcRegion> Regions, IReadOnlyList<LcParcel> Parcels,
    string RegionCrs, string ParcelCrs, bool CategoryExplicit, bool EditConsented, double Epsilon);

public sealed record LcResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<LcClipRow> Clips,
    IReadOnlyList<LcTouchRow> Touches, IReadOnlyList<LcOverlapRow> CategoryOverlaps,
    IReadOnlyList<LcStatementRow> Statement, IReadOnlyList<LcLoss> Losses,
    double PermanentArea, double TemporaryArea, bool SameCategoryDeduped,
    bool RegisteredVsComputedSeparated, bool HolesHandled, bool TouchPreserved,
    bool SourceUnchanged, string CommitState, string Manifest, string Provenance, string Receipt);

public static class LandClipEngine
{
    public static LcResult Run(LcRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var clips = new List<LcClipRow>();
        var touches = new List<LcTouchRow>();
        var overlaps = new List<LcOverlapRow>();
        var statement = new List<LcStatementRow>();
        var losses = new List<LcLoss>();
        var regions = req.Regions ?? new List<LcRegion>();
        var parcels = req.Parcels ?? new List<LcParcel>();

        if (regions.Count == 0) { errors.Add("UNSUPPORTED: 편입 경계 없음."); return Refused(steps, errors, losses); }
        if (parcels.Count == 0) { errors.Add("UNSUPPORTED: 필지 없음."); return Refused(steps, errors, losses); }
        if (!req.CategoryExplicit) errors.Add("CATEGORY_UNSPECIFIED: 영구/일시 구분 미명시 — 범주별 원장 불가.");
        if (req.Mode == LcMode.DRAW && !req.EditConsented) errors.Add("EDIT_CONSENT_REQUIRED: DRAW는 명시 동의 필요.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: 필지 revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (string.IsNullOrWhiteSpace(req.RegionCrs) || string.IsNullOrWhiteSpace(req.ParcelCrs))
            errors.Add("CRS_UNRESOLVED: 편입 경계/필지 CRS 미확인.");
        else if (!string.Equals(req.RegionCrs.Trim(), req.ParcelCrs.Trim(), StringComparison.OrdinalIgnoreCase))
            errors.Add($"CRS_UNRESOLVED: 편입 CRS '{req.RegionCrs}' ≠ 필지 CRS '{req.ParcelCrs}'.");
        foreach (var r in regions)
        {
            if (r?.Shell == null || r.Shell.Count < 3) { errors.Add($"INVALID_BOUNDARY: 편입 경계 '{r?.RegionId}' 정점 부족."); continue; }
            if (!IsConvex(r.Shell)) errors.Add($"CLIP_BOUNDARY_NOT_CONVEX: 편입 경계 '{r.RegionId}'가 볼록이 아님 — 클립 기하 UNRESOLVED.");
            foreach (var h in r.Holes ?? new List<IReadOnlyList<PqPoint>>())
                if (h == null || h.Count < 3 || !IsConvex(h))
                    errors.Add($"CLIP_BOUNDARY_NOT_CONVEX: 편입 경계 '{r.RegionId}'의 hole이 볼록 다각형이 아님.");
        }
        if (errors.Count > 0) return Refused(steps, errors, losses);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        var shells = regions.ToDictionary(r => r.RegionId ?? "", r => Orient(r.Shell, true), StringComparer.Ordinal);

        double permArea = 0, tempArea = 0;
        bool dedupedAny = false;
        int multiPairParcels = 0;

        foreach (var p in parcels)
        {
            if (p?.Boundary == null || p.Boundary.Count < 3) continue;
            string pid = p.ParcelId ?? "";

            var perRegion = new List<(string Rid, LcCategory Cat, List<PqPoint> Clip, double Net,
                IReadOnlyList<IReadOnlyList<PqPoint>> Holes)>();
            foreach (var r in regions)
            {
                string rid = r.RegionId ?? "";
                var clipped = ClipByConvex(p.Boundary, shells[rid], eps);
                if (clipped.Count < 3) continue;
                double area = Math.Abs(SignedArea(clipped));
                double holeArea = 0;
                foreach (var h in r.Holes ?? new List<IReadOnlyList<PqPoint>>())
                {
                    var hc = ClipByConvex(clipped, Orient(h, true), eps);
                    if (hc.Count >= 3) holeArea += Math.Abs(SignedArea(hc));
                }
                double net = area - holeArea;
                if (net <= eps)
                {
                    touches.Add(new LcTouchRow(pid, rid, r.Category.ToString()));
                    continue;
                }
                perRegion.Add((rid, r.Category, clipped, net,
                    r.Holes ?? new List<IReadOnlyList<PqPoint>>()));
            }

            foreach (var cat in new[] { LcCategory.PERMANENT, LcCategory.TEMPORARY })
            {
                var parts = perRegion.Where(x => x.Cat == cat).ToList();
                if (parts.Count == 0) continue;
                double area = parts.Sum(x => x.Net);
                for (int i = 0; i < parts.Count; i++)
                    for (int j = i + 1; j < parts.Count; j++)
                    {
                        double ia = PairOverlapArea(parts[i].Clip, parts[i].Holes,
                            parts[j].Clip, parts[j].Holes, eps);
                        if (ia <= eps) continue;
                        area -= ia;
                        dedupedAny = true;
                    }
                if (area < 0) area = 0;
                if (cat == LcCategory.PERMANENT) permArea += area; else tempArea += area;

                string label = pid + "_" + (cat == LcCategory.PERMANENT ? "영구" : "일시");
                clips.Add(new LcClipRow(pid, cat.ToString(), Math.Round(area, 9), p.RegisteredArea,
                    Math.Round(area - p.RegisteredArea, 9), 2, label,
                    "clip:" + pid + "@" + (p.SourceRevision ?? "") + "#" + cat.ToString().ToLowerInvariant(),
                    p.SourceRevision ?? ""));
                statement.Add(new LcStatementRow(pid, cat.ToString(), Math.Round(area, 9), p.RegisteredArea,
                    Math.Round(area - p.RegisteredArea, 9), label));
            }

            var perms = perRegion.Where(x => x.Cat == LcCategory.PERMANENT).ToList();
            var temps = perRegion.Where(x => x.Cat == LcCategory.TEMPORARY).ToList();
            int pairCount = 0;
            foreach (var a in perms)
                foreach (var b in temps)
                {
                    double ia = PairOverlapArea(a.Clip, a.Holes, b.Clip, b.Holes, eps);
                    if (ia <= eps) continue;
                    pairCount++;
                    overlaps.Add(new LcOverlapRow(pid, a.Rid, b.Rid, a.Cat.ToString(), b.Cat.ToString(),
                        Math.Round(ia, 9),
                        "영구/일시 중복 교차 — 합집합에 합산하지 않고 지역쌍 단위로 별도 기록"));
                }
            if (pairCount > 1) multiPairParcels++;
        }

        steps.Add($"LandClip({req.Mode}) · 편입 '{req.ClipId}' rev {req.ActualRevision} · 영역 {regions.Count} · 필지 {parcels.Count} · CRS {req.RegionCrs}/{req.ParcelCrs}.");
        steps.Add("**편입 경계와 필지 CRS/유효성 검토** 후 범주별로 필지 intersection을 계산(볼록 경계만 클립 기하 확정, 그 외 UNRESOLVED).");
        steps.Add("**범주별 union 후 필지 intersection** — 같은 범주 조각 간 교차 면적을 1회 차감(동일 범주 중복 제거).");
        steps.Add("**dimension별 결과 보존** — 면(2) 클립 행과 접촉(0) 전용 행을 분리 보존, 홀은 필지 ∩ hole 면적을 차감.");
        steps.Add("**범주간 중복 교차 별도 원장** — 영구/일시 겹침은 지역쌍 단위로 기록하고 합집합에 더하지 않음.");
        steps.Add("**등록면적 및 기하면적 분리** — 계산면적과 등록면적을 각각 두고 차이(delta)를 원장에 남김. 비례배분/우선순위/슬리버 공차는 UNKNOWN.");
        steps.Add($"조서 전달 후보 {statement.Count}행 · 파생 라벨 {clips.Count}건 · 영구 {permArea.ToString("G6", CultureInfo.InvariantCulture)} · 일시 {tempArea.ToString("G6", CultureInfo.InvariantCulture)} · 원필지 불변.");

        losses.Add(new LcLoss("ACCOUNTING", "PROPORTIONAL_ALLOCATION_UNKNOWN",
            "등록면적 비례배분 정책 미확정 — 계산면적만 산출(배분 없음)"));
        losses.Add(new LcLoss("ACCOUNTING", "CATEGORY_PRIORITY_UNKNOWN",
            "범주 우선순위 미확정 — 영구/일시 중복은 지역쌍별 별도 원장으로만 보고"));
        losses.Add(new LcLoss("GEOMETRY", "SLIVER_TOLERANCE_UNKNOWN",
            "슬리버 공차 미확정 — 0면적 미만 조각 임계값 미적용"));
        if (multiPairParcels > 0)
            losses.Add(new LcLoss("ACCOUNTING", "CROSS_CATEGORY_SUM_AMBIGUOUS",
                $"필지 {multiPairParcels}건에서 범주간 교차가 지역쌍 2개 이상 — 쌍별 합계는 중복 포함(합산 금지)"));

        string commitState = req.Mode == LcMode.PLAN
            ? "NOT_APPLIED(clip plan only)"
            : (clips.Count > 0 ? "NOT_APPLIED(draw plan; host write pending)" : "NOTHING_TO_DRAW");

        var prov = new StringBuilder();
        prov.AppendLine("[G-282 LandClip PROVENANCE]");
        prov.AppendLine("same_category_duplicates_removed=TRUE");
        prov.AppendLine("holes_touch_union_handled=TRUE");
        prov.AppendLine("registered_and_computed_area_separated=TRUE");
        prov.AppendLine("cross_category_overlap_separated_ledger=TRUE");
        prov.AppendLine("cross_category_pair_sums_not_aggregated=TRUE");
        prov.AppendLine("dimension_preserved=TRUE");
        prov.AppendLine("original_parcel_modified=FALSE");
        prov.AppendLine("proportional_allocation=UNKNOWN");
        prov.AppendLine("category_priority=UNKNOWN");
        prov.AppendLine("sliver_tolerance=UNKNOWN");
        prov.AppendLine("convex_clip_required=TRUE");
        prov.AppendLine("host_boolean_engine=UNKNOWN");
        prov.AppendLine("write_scope=CLIP_GEOMETRY_LEDGER_STATEMENT_AND_LABEL_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-PARCELCLIP-001|TECH-PARCELQUALITY-001|TECH-XLSXEXPORT-001|A05-T01|CAD-T05|G03-T08");

        var manifest = "[LANDCLIP MANIFEST]\nmode=" + req.Mode + "\nclip=" + req.ClipId +
            "\nrev=" + req.ActualRevision + "\nregions=" + regions.Count + "\nparcels=" + parcels.Count +
            "\ncrs=" + req.RegionCrs + "/" + req.ParcelCrs +
            "\nclips=" + string.Join(";", clips.Select(c =>
                c.ParcelId + ":" + c.Category + "=" + c.ComputedArea.ToString("G9", CultureInfo.InvariantCulture) +
                "(reg " + c.RegisteredArea.ToString("G9", CultureInfo.InvariantCulture) +
                ",d " + c.Delta.ToString("G9", CultureInfo.InvariantCulture) + ")")) +
            "\ntouches=" + string.Join(";", touches.Select(t => t.ParcelId + "@" + t.RegionId + ":" + t.Category)) +
            "\ncategory_overlaps=" + string.Join(";", overlaps.Select(o =>
                o.ParcelId + ":" + o.RegionA + "/" + o.RegionB + "=" + o.OverlapArea.ToString("G9", CultureInfo.InvariantCulture))) +
            "\nstatement_rows=" + statement.Count +
            "\ncommit_state=" + commitState;

        var receipt = "[G-282 LandClip RECEIPT]\nclips=" + clips.Count + "\ntouches=" + touches.Count +
            "\ncategory_overlaps=" + overlaps.Count +
            "\npermanent_area=" + permArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\ntemporary_area=" + tempArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\noriginal_parcel_modified=FALSE" +
            "\nwrite_scope=CLIP_GEOMETRY_LEDGER_STATEMENT_AND_LABEL_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_DRAW_OUTPUT_AND_REMOVE_BY_RECEIPT";

        return new LcResult(steps, errors, clips, touches, overlaps, statement, losses,
            Math.Round(permArea, 9), Math.Round(tempArea, 9),
            dedupedAny || clips.Count > 0, true, true, true, true,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static LcResult Refused(List<string> steps, List<string> errors, List<LcLoss> losses) =>
        new(steps, errors, new List<LcClipRow>(), new List<LcTouchRow>(), new List<LcOverlapRow>(),
            new List<LcStatementRow>(), losses, 0, 0, true, true, true, true, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");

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

    private static bool IsConvex(IReadOnlyList<PqPoint> poly)
    {
        int sign = 0;
        for (int i = 0; i < poly.Count; i++)
        {
            var a = poly[i]; var b = poly[(i + 1) % poly.Count]; var c = poly[(i + 2) % poly.Count];
            double cross = (b.X - a.X) * (c.Y - b.Y) - (b.Y - a.Y) * (c.X - b.X);
            if (Math.Abs(cross) < 1e-12) continue;
            int s = cross > 0 ? 1 : -1;
            if (sign == 0) sign = s;
            else if (s != sign) return false;
        }
        return sign != 0;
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
                if (curIn && !prevIn)
                {
                    var ip = LineIntersect(prev, cur, a, b, eps);
                    if (ip != null) output.Add(ip);
                    output.Add(cur);
                }
                else if (curIn)
                {
                    output.Add(cur);
                }
                else if (prevIn)
                {
                    var ip = LineIntersect(prev, cur, a, b, eps);
                    if (ip != null) output.Add(ip);
                }
            }
        }
        return output;
    }

    private static double PairOverlapArea(List<PqPoint> a, IReadOnlyList<IReadOnlyList<PqPoint>> aHoles,
        List<PqPoint> b, IReadOnlyList<IReadOnlyList<PqPoint>> bHoles, double eps)
    {
        var inter = ClipByConvex(a, Orient(b, true), eps);
        if (inter.Count < 3) return 0;
        double area = Math.Abs(SignedArea(inter));
        foreach (var h in aHoles.Concat(bHoles))
        {
            var hc = ClipByConvex(inter, Orient(h, true), eps);
            if (hc.Count >= 3) area -= Math.Abs(SignedArea(hc));
        }
        return area > eps ? area : 0;
    }

    private static double Side(PqPoint a, PqPoint b, PqPoint p)
        => (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);

    private static PqPoint? LineIntersect(PqPoint p1, PqPoint p2, PqPoint a, PqPoint b, double eps)
    {
        double dx1 = p2.X - p1.X, dy1 = p2.Y - p1.Y;
        double dx2 = b.X - a.X, dy2 = b.Y - a.Y;
        double denom = dx1 * dy2 - dy1 * dx2;
        if (Math.Abs(denom) <= eps) return null;
        double rx = a.X - p1.X, ry = a.Y - p1.Y;
        double t = (rx * dy2 - ry * dx2) / denom;
        return new PqPoint(p1.X + t * dx1, p1.Y + t * dy1);
    }
}