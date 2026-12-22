using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum CalcKind { Length, Area }
public enum CalcPlane { XY, XZ, YZ }
public enum CalcAggregation { SumItems, UnionArea }
public enum CalcGeometry { Polyline, Line, Arc, Circle }

public sealed record CalcEntity(
    string RefId, string DrawingUuid, string Revision, string OccurrencePath,
    CalcGeometry Geometry, IReadOnlyList<(double X, double Y, double Z)> Points,
    bool IsClosed, bool IsHole, bool IsGenerated,
    double ArcRadius, double ArcStartDeg, double ArcEndDeg);

public sealed record CalcRequest(
    string Revision,
    IReadOnlyList<CalcEntity> Entities,
    CalcKind Kind,
    CalcPlane Plane,
    bool Projected,
    decimal UnitFactor,
    int DisplayDigits,
    CalcAggregation Aggregation,
    bool AutoClose,
    bool AnnotationRequested,
    double AnchorX,
    double AnchorY);

public sealed record CalcItem(string RefId, string Geometry, decimal RawLength, decimal RawArea, decimal DisplayValue, bool IsHole, string Note);

public sealed record CalcResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<CalcItem> Items,
    decimal RawTotal,
    string DisplayTotal,
    decimal ProjectionDifference,
    int DedupRemoved,
    string AnnotationText,
    string Provenance,
    string Receipt);

public static class CalcEngine
{
    private static string F(decimal v) => v.ToString("0.##########", CultureInfo.InvariantCulture);

    public static CalcResult Run(CalcRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var warnings = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: revision 명시 필수.");
        var ents = req.Entities ?? Array.Empty<CalcEntity>();
        if (ents.Count == 0) errors.Add("SELECTION_REQUIRED: 선택 객체 1건 이상.");
        if (req.UnitFactor <= 0) errors.Add("UNKNOWN_UNIT: 단위 factor 양수 명시(추측 금지).");
        if (req.DisplayDigits < 0 || req.DisplayDigits > 10) errors.Add("DIGITS_INVALID: 표시 자릿수 0~10.");
        if (req.Kind == CalcKind.Length && req.Aggregation == CalcAggregation.UnionArea)
            errors.Add("DIMENSION_MISMATCH: UNION_AREA는 면적 전용(길이 합은 SUM_ITEMS).");
        if (errors.Count > 0) return Empty(steps, errors, warnings);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<CalcEntity>();
        int dedup = 0;
        var byEntity = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var e in ents)
        {
            if (e.Revision != req.Revision) { errors.Add($"STALE: 객체 {e.RefId} revision 불일치(새 snapshot 필요)."); continue; }
            if (e.IsGenerated) { warnings.Add($"GENERATED_EXCLUDED: {e.RefId} 생성 annotation — 자동 재집계 제외."); continue; }
            string key = $"{e.DrawingUuid}|{e.RefId}|{e.Revision}|{e.OccurrencePath}";
            if (!seen.Add(key)) { dedup++; continue; }
            unique.Add(e);
            byEntity.TryGetValue(e.RefId, out int c);
            byEntity[e.RefId] = c + 1;
        }
        foreach (var kv in byEntity.Where(kv => kv.Value > 1))
            warnings.Add($"NESTED_OCCURRENCE: {kv.Key} 동일 엔티티 {kv.Value} occurrence — 중첩 집계 경고(정체성 보존).");
        if (errors.Count > 0) return Empty(steps, errors, warnings);
        if (unique.Count == 0) { errors.Add("SELECTION_REQUIRED: 적격 객체 0건(중복/생성 제외 후)."); return Empty(steps, errors, warnings); }

        var items = new List<CalcItem>();
        decimal rawTotal = 0m;
        decimal projDiff = 0m;
        var areaRings = new List<(string refId, List<(double x, double y)> ring, bool hole)>();

        foreach (var e in unique)
        {
            if (req.Kind == CalcKind.Length)
            {
                decimal len3 = SpatialLength(e);
                decimal lenUse = len3;
                if (req.Projected)
                {
                    decimal lp = ProjectedLength(e, req.Plane);
                    projDiff += Math.Abs(len3 - lp);
                    lenUse = lp;
                }
                if (len3 < 0) { errors.Add($"NONFINITE: {e.RefId} 비유한 길이."); continue; }
                decimal disp = Math.Round(lenUse * req.UnitFactor, req.DisplayDigits, MidpointRounding.AwayFromZero);
                items.Add(new CalcItem(e.RefId, e.Geometry.ToString(), len3, 0m, disp, false,
                    req.Projected ? $"투영({req.Plane}) 사용·공간/투영 차이 누적" : "공간 3D 길이"));
                rawTotal += lenUse;
            }
            else
            {
                if (e.Geometry == CalcGeometry.Circle)
                {
                    decimal a = (decimal)(Math.PI * (double)e.ArcRadius * (double)e.ArcRadius);
                    decimal dispA = Math.Round(a * req.UnitFactor * req.UnitFactor, req.DisplayDigits, MidpointRounding.AwayFromZero);
                    items.Add(new CalcItem(e.RefId, "Circle", 0m, a, dispA, e.IsHole, "원 면적 πr²"));
                    if (!e.IsHole) rawTotal += a; else rawTotal -= a;
                    continue;
                }
                var pts = e.Points ?? Array.Empty<(double, double, double)>();
                if (pts.Count < 3) { errors.Add($"UNSUPPORTED: {e.RefId} 면적 링 정점 3개 미만."); continue; }
                Func<(double X, double Y, double Z), double> normal = req.Plane switch
                {
                    CalcPlane.XY => p => p.Z,
                    CalcPlane.XZ => p => p.Y,
                    _ => p => p.X,
                };
                double n0 = normal(pts[0]);
                if (pts.Any(p => Math.Abs(normal(p) - n0) > 1e-9))
                { errors.Add($"NON_PLANAR: {e.RefId} 비평면 링(선언 평면 {req.Plane} 위반 — 별도 오류)."); continue; }
                var ring = pts.Select(p => req.Plane switch
                {
                    CalcPlane.XY => (p.X, p.Y),
                    CalcPlane.XZ => (p.X, p.Z),
                    _ => (p.Y, p.Z),
                }).ToList();
                bool closed = e.IsClosed || Dist(ring[0], ring[ring.Count - 1]) < 1e-9;
                if (!closed)
                {
                    if (!req.AutoClose) { errors.Add($"NOT_CLOSED: {e.RefId} 개방 링 — 자동폐합 미명시(거절)."); continue; }
                    warnings.Add($"AUTO_CLOSE: {e.RefId} 명시 자동폐합 적용(기록).");
                }
                if (Dist(ring[0], ring[ring.Count - 1]) > 1e-9) ring.Add(ring[0]);
                if (SelfIntersects(ring))
                { errors.Add($"SELF_INTERSECT: {e.RefId} 자기교차 링(별도 오류·임의 수리 금지)."); continue; }
                decimal area = Math.Abs(Shoelace(ring));
                decimal dispR = Math.Round(area * req.UnitFactor * req.UnitFactor, req.DisplayDigits, MidpointRounding.AwayFromZero);
                items.Add(new CalcItem(e.RefId, e.Geometry.ToString(), 0m, area, dispR, e.IsHole, e.IsHole ? "홀 차감" : "폐합 평면 링"));
                if (req.Aggregation == CalcAggregation.SumItems)
                {
                    if (!e.IsHole) rawTotal += area; else rawTotal -= area;
                    areaRings.Add((e.RefId, ring, e.IsHole));
                }
                else areaRings.Add((e.RefId, ring, e.IsHole));
            }
        }
        if (errors.Count > 0) return Empty(steps, errors, warnings);

        if (req.Kind == CalcKind.Area)
        {
            if (req.Aggregation == CalcAggregation.SumItems)
            {
                var solids = areaRings.Where(r => !r.hole).ToList();
                for (int i = 0; i < solids.Count; i++)
                    for (int j = i + 1; j < solids.Count; j++)
                        if (RingsIntersect(solids[i].ring, solids[j].ring))
                            warnings.Add($"OVERLAP_WARNING: {solids[i].refId}×{solids[j].refId} 면적 중복 가능 — SUM_ITEMS는 원시 합(UNION_AREA 권장).");
            }
            else
            {
                var solids = areaRings.Where(r => !r.hole).Select(r => r.ring).ToList();
                var holes = areaRings.Where(r => r.hole).Select(r => r.ring).ToList();
                if (solids.Count > 10) { errors.Add("UNION_TOO_MANY: union 링 10개 초과(포함배제 한계 — 거절)."); return Empty(steps, errors, warnings); }
                if (solids.Any(r => !IsConvex(r))) { errors.Add("UNION_NONCONVEX_UNSUPPORTED: 비볼록 링 union 미지원(정직 거절·SUM_ITEMS 양립)."); return Empty(steps, errors, warnings); }
                decimal union = UnionArea(solids);
                foreach (var h in holes) union -= Math.Abs(Shoelace(h));
                rawTotal = union;
                steps.Add($"UNION_AREA: 볼록 {solids.Count}링 포함배제 정확 union={F(union)} · 홀 {holes.Count} 차감.");
            }
        }

        decimal factor = req.Kind == CalcKind.Area ? req.UnitFactor * req.UnitFactor : req.UnitFactor;
        string displayTotal = Math.Round(rawTotal * factor, req.DisplayDigits, MidpointRounding.AwayFromZero)
            .ToString("0." + new string('0', req.DisplayDigits), CultureInfo.InvariantCulture);
        string annText = "";
        if (req.AnnotationRequested)
            annText = $"Σ {(req.Kind == CalcKind.Length ? "L" : "A")}={displayTotal}";

        steps.Add($"kind={req.Kind} · 적격 {items.Count}(중복 제거 {dedup}) · 집계={req.Aggregation} · 원시 합계={F(rawTotal)} · 표시={displayTotal}(단위×{F(factor)}·1회 반올림).");
        if (req.Projected) steps.Add($"투영 모드({req.Plane}): 공간/투영 차이 누적={F(projDiff)}(보고).");
        steps.Add("측정/서식 분리·원시 스냅샷 보존·annotation은 명시 요청 시 신규 후보만·refresh=새 snapshot.");

        return new CalcResult(steps, errors, warnings, items, rawTotal, displayTotal, projDiff, dedup, annText,
            BuildProvenance(req, items, rawTotal, displayTotal, dedup), BuildReceipt(req, items.Count, rawTotal, displayTotal, dedup, warnings.Count));
    }

    private static decimal SpatialLength(CalcEntity e)
    {
        if (e.Geometry == CalcGeometry.Arc)
        {
            double sweep = Math.Abs(e.ArcEndDeg - e.ArcStartDeg) * Math.PI / 180.0;
            return (decimal)(e.ArcRadius * sweep);
        }
        if (e.Geometry == CalcGeometry.Circle) return (decimal)(2 * Math.PI * e.ArcRadius);
        var p = e.Points ?? Array.Empty<(double, double, double)>();
        double sum = 0;
        for (int i = 1; i < p.Count; i++)
            sum += Math.Sqrt((p[i].X - p[i - 1].X) * (p[i].X - p[i - 1].X) + (p[i].Y - p[i - 1].Y) * (p[i].Y - p[i - 1].Y) + (p[i].Z - p[i - 1].Z) * (p[i].Z - p[i - 1].Z));
        if (e.IsClosed && p.Count > 2)
            sum += Math.Sqrt((p[0].X - p[p.Count - 1].X) * (p[0].X - p[p.Count - 1].X) + (p[0].Y - p[p.Count - 1].Y) * (p[0].Y - p[p.Count - 1].Y) + (p[0].Z - p[p.Count - 1].Z) * (p[0].Z - p[p.Count - 1].Z));
        return (decimal)sum;
    }

    private static decimal ProjectedLength(CalcEntity e, CalcPlane plane)
    {
        if (e.Geometry == CalcGeometry.Arc || e.Geometry == CalcGeometry.Circle)
            return SpatialLength(e);
        var p = e.Points ?? Array.Empty<(double, double, double)>();
        (double, double) Pr((double X, double Y, double Z) q) => plane switch
        {
            CalcPlane.XY => (q.X, q.Y),
            CalcPlane.XZ => (q.X, q.Z),
            _ => (q.Y, q.Z),
        };
        double sum = 0;
        for (int i = 1; i < p.Count; i++)
        {
            var a = Pr(p[i - 1]); var b = Pr(p[i]);
            sum += Math.Sqrt((b.Item1 - a.Item1) * (b.Item1 - a.Item1) + (b.Item2 - a.Item2) * (b.Item2 - a.Item2));
        }
        return (decimal)sum;
    }

    public static double Dist((double x, double y) a, (double x, double y) b)
        => Math.Sqrt((a.x - b.x) * (a.x - b.x) + (a.y - b.y) * (a.y - b.y));

    public static decimal Shoelace(List<(double x, double y)> r)
    {
        double s = 0;
        for (int i = 0; i < r.Count - 1; i++) s += r[i].x * r[i + 1].y - r[i + 1].x * r[i].y;
        return (decimal)(s / 2.0);
    }

    private static bool SegIntersect((double x, double y) p1, (double x, double y) p2, (double x, double y) p3, (double x, double y) p4)
    {
        double d1 = Cross(p3, p4, p1), d2 = Cross(p3, p4, p2), d3 = Cross(p1, p2, p3), d4 = Cross(p1, p2, p4);
        return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
    }
    private static double Cross((double x, double y) a, (double x, double y) b, (double x, double y) c)
        => (b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x);

    public static bool SelfIntersects(List<(double x, double y)> r) => SelfIntersects(r, closed: true);

    internal static bool SelfIntersects(List<(double x, double y)> r, bool closed)
    {
        int n = r.Count - 1;
        for (int i = 0; i < n; i++)
            for (int j = i + 2; j < n; j++)
            {
                if (closed && i == 0 && j == n - 1) continue;
                if (SegIntersect(r[i], r[i + 1], r[j], r[j + 1])) return true;
            }
        return false;
    }

    private static bool RingsIntersect(List<(double x, double y)> a, List<(double x, double y)> b)
    {
        for (int i = 0; i < a.Count - 1; i++)
            for (int j = 0; j < b.Count - 1; j++)
                if (SegIntersect(a[i], a[i + 1], b[j], b[j + 1])) return true;
        return PointInRing(a[0], b) || PointInRing(b[0], a);
    }

    private static bool PointInRing((double x, double y) p, List<(double x, double y)> r)
    {
        bool inside = false;
        for (int i = 0, j = r.Count - 1; i < r.Count; j = i++)
        {
            if ((r[i].y > p.y) != (r[j].y > p.y)
                && p.x < (r[j].x - r[i].x) * (p.y - r[i].y) / (r[j].y - r[i].y) + r[i].x)
                inside = !inside;
        }
        return inside;
    }

    private static bool IsConvex(List<(double x, double y)> r)
    {
        int sign = 0;
        int n = r.Count - 1;
        for (int i = 0; i < n; i++)
        {
            double c = Cross(r[i], r[(i + 1) % n], r[(i + 2) % n]);
            if (Math.Abs(c) < 1e-12) continue;
            int s = c > 0 ? 1 : -1;
            if (sign == 0) sign = s;
            else if (s != sign) return false;
        }
        return true;
    }

        private static List<(double x, double y)> ClipConvex(List<(double x, double y)> subject, List<(double x, double y)> clip)
    {
        var output = new List<(double x, double y)>(subject);
        int cn = clip.Count - 1;
        for (int i = 0; i < cn && output.Count > 0; i++)
        {
            var a = clip[i]; var b = clip[i + 1];
            var input = new List<(double x, double y)>(output);
            output.Clear();
            for (int j = 0; j < input.Count; j++)
            {
                var cur = input[j]; var prev = input[(j + input.Count - 1) % input.Count];
                bool curIn = Cross(a, b, cur) >= -1e-12;
                bool prevIn = Cross(a, b, prev) >= -1e-12;
                if (curIn)
                {
                    if (!prevIn) output.Add(LineIntersect(prev, cur, a, b));
                    output.Add(cur);
                }
                else if (prevIn) output.Add(LineIntersect(prev, cur, a, b));
            }
        }
        return output;
    }

    private static (double x, double y) LineIntersect((double x, double y) p1, (double x, double y) p2, (double x, double y) a, (double x, double y) b)
    {
        double d1 = Cross(a, b, p1), d2 = Cross(a, b, p2);
        double t = d1 / (d1 - d2);
        return (p1.x + t * (p2.x - p1.x), p1.y + t * (p2.y - p1.y));
    }

        private static decimal UnionArea(List<List<(double x, double y)>> rings)
    {
        decimal total = 0;
        int n = rings.Count;
        for (int mask = 1; mask < (1 << n); mask++)
        {
            var subset = new List<int>();
            for (int i = 0; i < n; i++) if ((mask & (1 << i)) != 0) subset.Add(i);
            var inter = new List<(double x, double y)>(rings[subset[0]]);
            for (int k = 1; k < subset.Count && inter.Count > 0; k++)
                inter = ClipConvex(inter, rings[subset[k]]);
            if (inter.Count < 3) continue;
            if (Dist(inter[0], inter[inter.Count - 1]) > 1e-9) inter.Add(inter[0]);
            decimal a = Math.Abs(Shoelace(inter));
            total += (subset.Count % 2 == 1) ? a : -a;
        }
        return total;
    }

    private static string BuildProvenance(CalcRequest req, IReadOnlyList<CalcItem> items, decimal rawTotal, string display, int dedup)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-126 계산기 PROVENANCE]");
        sb.AppendLine($"revision={req.Revision} kind={req.Kind} plane={req.Plane} projected={req.Projected}");
        sb.AppendLine($"unit_factor={F(req.UnitFactor)} digits={req.DisplayDigits} aggregation={req.Aggregation} auto_close={req.AutoClose}");
        sb.AppendLine($"dedup_removed={dedup}");
        foreach (var it in items)
            sb.AppendLine($"item {it.RefId}({it.Geometry}): raw_L={F(it.RawLength)} raw_A={F(it.RawArea)} display={it.DisplayValue} hole={it.IsHole} {it.Note}");
        sb.AppendLine($"raw_total={F(rawTotal)} display_total={display}");
        sb.AppendLine("measurement_format_separate=TRUE");
        sb.AppendLine("raw_precision_accumulate=TRUE");
        sb.AppendLine("display_round_once=TRUE");
        sb.AppendLine("area_unit_factor_squared=TRUE");
        sb.AppendLine("generated_annotation_reaggregation=EXCLUDED");
        sb.AppendLine("annotation_explicit_only=TRUE");
        sb.AppendLine("source_objects_immutable=TRUE");
        return sb.ToString();
    }

    private static CalcResult Empty(List<string> steps, List<string> errors, List<string> warnings)
    {
        steps.Add("거절: 게이트 미충족.");
        return new CalcResult(steps, errors, warnings, Array.Empty<CalcItem>(), 0m, "", 0m, 0, "", "", "result=REFUSED");
    }

    private static string BuildReceipt(CalcRequest req, int items, decimal rawTotal, string display, int dedup, int warnings)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-126 계산기 RECEIPT]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"kind={req.Kind}");
        sb.AppendLine($"plane={req.Plane} projected={req.Projected}");
        sb.AppendLine($"aggregation={req.Aggregation}");
        sb.AppendLine($"items={items}");
        sb.AppendLine($"dedup_removed={dedup}");
        sb.AppendLine($"warnings={warnings}");
        sb.AppendLine($"raw_total={F(rawTotal)}");
        sb.AppendLine($"display_total={display}");
        sb.AppendLine($"unit_factor={F(req.UnitFactor)} (면적 제곱 적용)");
        sb.AppendLine($"display_digits={req.DisplayDigits}");
        sb.AppendLine("display_round_once=TRUE");
        sb.AppendLine("unit_guess=FORBIDDEN");
        sb.AppendLine("auto_close_explicit=" + req.AutoClose);
        sb.AppendLine("annotation_requested=" + req.AnnotationRequested);
        sb.AppendLine("generated_reaggregation=EXCLUDED");
        sb.AppendLine("refresh_new_snapshot=TRUE");
        sb.AppendLine("measurement_list_only=TRUE (annotation 외 무쓰기)");
        return sb.ToString();
    }
}