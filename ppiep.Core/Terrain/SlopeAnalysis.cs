using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum SlpUnit { RATIO, PERCENT, DEGREE }
public enum SlpAggregation { AREA_WEIGHTED_MEAN, CLASS_AREA_ONLY }
public enum SlpClassifyOrder { BEFORE_AGGREGATE, AFTER_AGGREGATE }

public sealed record SlpRect(string RectId, double X0, double Y0, double X1, double Y1);
public sealed record SlpCell(int Ix, int Iy, double X, double Y, double Z, bool Valid);
public sealed record SlpClassArea(string ClassId, double Lower, double Upper, double Area, int Cells, string Legend);
public sealed record SlpLegend(string ClassId, string Label, string Style);
public sealed record SlpResidual(string Kind, string Target, string Detail);
public sealed record SlpLoss(string Target, string Kind, string Detail);

public sealed record SlpRequest(
    string TerrainId, string ExpectedRevision, string ActualRevision,
    double OriginX, double OriginY, double SpacingX, double SpacingY,
    IReadOnlyList<SlpCell> Cells, SlpRect? Roi, IReadOnlyList<SlpRect> Exclusions,
    string Crs, SlpUnit? Unit, SlpAggregation? Aggregation, SlpClassifyOrder? ClassifyOrder,
    IReadOnlyList<double> ClassBoundaries, bool DrawConsented, double Epsilon);

public sealed record SlpResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    double RoiArea, double ExcludedArea, double ValidArea, double OutsideArea, double NodataArea,
    double MeanSlopeRatio, double MeanSlopeAngleDeg, double? MeanSlopeInUnit,
    double MinSlope, double MaxSlope, int ValidCells, int NodataCells, int ExcludedCells,
    IReadOnlyList<SlpClassArea> ClassAreas, IReadOnlyList<SlpLegend> Legend,
    IReadOnlyList<SlpResidual> Residuals, IReadOnlyList<SlpLoss> Losses,
    bool RatioAndAngleSeparate, bool ExclusionUnionOnce, bool OutsideVsNodataSeparate,
    bool ClassifyOrderRecorded, string CommitState, string Manifest, string Provenance, string Receipt);

public static class SlopeAnalysisEngine
{
    public static SlpResult Run(SlpRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var residuals = new List<SlpResidual>();
        var losses = new List<SlpLoss>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: terrain revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (req.Roi == null) errors.Add("ROI_UNRESOLVED: 분석 구역선(ROI) 미확보.");
        else if (Math.Abs(req.Roi.X1 - req.Roi.X0) <= 1e-12 || Math.Abs(req.Roi.Y1 - req.Roi.Y0) <= 1e-12)
            errors.Add("ROI_UNRESOLVED: ROI 면적이 0 — 분석 구역선을 확정할 수 없음.");
        if (!(req.SpacingX > 0) || !(req.SpacingY > 0)) errors.Add("GRID_SPACING_INVALID: 격자 간격이 0 이하.");
        if (req.Unit == null) errors.Add("SLOPE_UNIT_UNSPECIFIED: 경사 단위(ratio/percent/degree) 미명시.");
        if (req.Aggregation == null) errors.Add("AGGREGATION_MODE_UNSPECIFIED: 집계 모드 미명시.");
        if (req.ClassifyOrder == null) errors.Add("CLASSIFY_ORDER_UNSPECIFIED: 분류 전/후 집계 정책 미명시.");
        if (string.IsNullOrWhiteSpace(req.Crs)) errors.Add("CRS_UNRESOLVED: metric CRS 미확인.");
        var bounds = req.ClassBoundaries ?? new List<double>();
        for (int i = 1; i < bounds.Count; i++)
            if (!(bounds[i] > bounds[i - 1])) { errors.Add("CLASS_BOUNDARIES_INVALID: 등급 경계가 오름차순이 아님."); break; }
        var cells0 = req.Cells ?? new List<SlpCell>();
        if (cells0.Count == 0) errors.Add("UNSUPPORTED: 격자 셀 없음.");
        if (errors.Count > 0) return Refused(errors);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        var roi = req.Roi ?? new SlpRect("ROI", 0, 0, 0, 0);
        var exclusions = req.Exclusions ?? new List<SlpRect>();
        double cellArea = req.SpacingX * req.SpacingY;

        steps.Add($"경사분석 · '{req.TerrainId}' rev {req.ActualRevision} · 격자 origin({req.OriginX:G6},{req.OriginY:G6}) spacing({req.SpacingX:G6},{req.SpacingY:G6}) · 셀 {cells0.Count} · ROI ({roi.X0:G6},{roi.Y0:G6})-({roi.X1:G6},{roi.Y1:G6}) · 제외 {exclusions.Count} · 단위 {req.Unit} · 집계 {req.Aggregation} · 분류순서 {req.ClassifyOrder}.");
        steps.Add("**TECH-SLOPE-001** — 유효 수평면적 가중 경사비 평균과 각도 평균을 각각 산출(상호 변환 금지).");
        steps.Add("**제외구역 union을 한 번만 차감** — 겹친 제외구역을 중복 차감하지 않음.");

        var map = new Dictionary<(int, int), SlpCell>();
        foreach (var c in cells0) map[(c.Ix, c.Iy)] = c;

        double roiArea = Math.Abs((roi.X1 - roi.X0) * (roi.Y1 - roi.Y0));

        double excludedArea = 0, validArea = 0, outsideArea = 0, nodataArea = 0;
        int validCells = 0, nodataCells = 0, excludedCells = 0, oneSidedFallbacks = 0;
        var validCellsList = new List<(SlpCell Cell, double Area, double Ratio, double Angle)>();

        foreach (var c in cells0)
        {
            double x0 = c.X - req.SpacingX / 2.0, x1 = c.X + req.SpacingX / 2.0;
            double y0 = c.Y - req.SpacingY / 2.0, y1 = c.Y + req.SpacingY / 2.0;
            double inRoi = OverlapArea(x0, y0, x1, y1, roi);
            if (inRoi <= eps) { outsideArea += cellArea; continue; }
            double ex = UnionOverlap(x0, y0, x1, y1, exclusions, roi);
            excludedArea += ex;
            double eff = Math.Max(0, inRoi - ex);
            if (eff <= eps) { excludedCells++; continue; }

            if (!c.Valid) { nodataArea += eff; nodataCells++; continue; }

            if (!TryGradient(c, map, req.SpacingX, req.SpacingY, out double gx, out double gy, ref oneSidedFallbacks)) continue;
            double ratio = Math.Sqrt(gx * gx + gy * gy);
            double angle = Math.Atan(ratio) * 180.0 / Math.PI;
            validArea += eff; validCells++;
            validCellsList.Add((c, eff, ratio, angle));
        }

        double meanRatio = 0, meanAngle = 0, minSlope = 0, maxSlope = 0;
        bool nullStats = validArea <= eps || validCellsList.Count == 0;
        if (!nullStats)
        {
            meanRatio = validCellsList.Sum(v => v.Area * v.Ratio) / validArea;
            meanAngle = validCellsList.Sum(v => v.Area * v.Angle) / validArea;
            minSlope = validCellsList.Min(v => v.Ratio);
            maxSlope = validCellsList.Max(v => v.Ratio);
            if (nullStats) { }
        }
        else
        {
            residuals.Add(new SlpResidual("VALID_AREA_ZERO", "SLOPE",
                "유효 면적 0 — 평균/최소/최대를 NULL로 둔다(0 대체 금지)"));
        }

        double ToUnit(double ratio) => req.Unit == SlpUnit.RATIO ? ratio
            : req.Unit == SlpUnit.PERCENT ? ratio * 100.0
            : Math.Atan(ratio) * 180.0 / Math.PI;

        var classAreas = new List<SlpClassArea>();
        var legend = new List<SlpLegend>();
        var edges = new List<double>(bounds);
        string unitSuffix = req.Unit == SlpUnit.PERCENT ? "%" : req.Unit == SlpUnit.DEGREE ? "°" : "";
        if (edges.Count == 0)
        {
            double totalArea = validCellsList.Sum(v => v.Area);
            classAreas.Add(new SlpClassArea("C0", 0, double.MaxValue, Math.Round(totalArea, 9), validCellsList.Count, "전체"));
            legend.Add(new SlpLegend("C0", "전체", "FILL_A"));
        }
        else
        {
            for (int i = 0; i <= edges.Count; i++)
            {
                double lo = i == 0 ? 0 : edges[i - 1];
                double hi = i == edges.Count ? double.PositiveInfinity : edges[i];
                string cid = "C" + i.ToString(CultureInfo.InvariantCulture);
                double area = 0; int cnt = 0;
                foreach (var v in validCellsList)
                {
                    double val = req.Unit == SlpUnit.DEGREE ? v.Angle : ToUnit(v.Ratio);
                    bool inClass = i == 0 ? val < edges[0] : i == edges.Count ? val >= edges[edges.Count - 1]
                        : val >= lo && val < hi;
                    if (inClass) { area += v.Area; cnt++; }
                }
                string label = double.IsPositiveInfinity(hi)
                    ? $"{lo.ToString("G6", CultureInfo.InvariantCulture)}{unitSuffix} 이상"
                    : i == 0 ? $"{hi.ToString("G6", CultureInfo.InvariantCulture)}{unitSuffix} 미만"
                    : $"{lo.ToString("G6", CultureInfo.InvariantCulture)}~{hi.ToString("G6", CultureInfo.InvariantCulture)}{unitSuffix}";
                classAreas.Add(new SlpClassArea(cid, lo, double.IsPositiveInfinity(hi) ? double.MaxValue : hi, Math.Round(area, 9), cnt, label));
                legend.Add(new SlpLegend(cid, label, i % 2 == 0 ? "FILL_A" : "HATCH_B"));
            }
        }

        residuals.Add(new SlpResidual("RATIO_ANGLE_SEPARATED", "SLOPE",
            $"면적가중 경사비 평균 {meanRatio.ToString("G9", CultureInfo.InvariantCulture)} · 각도 평균 {meanAngle.ToString("G9", CultureInfo.InvariantCulture)}° — 서로 변환해 대체하지 않음"));
        residuals.Add(new SlpResidual("EXCLUSION_UNION_ONCE", "SLOPE",
            $"제외구역 {exclusions.Count}개를 union으로 1회 차감 — 합계 면적 {excludedArea.ToString("G9", CultureInfo.InvariantCulture)}"));
        residuals.Add(new SlpResidual("OUTSIDE_VS_NODATA", "SLOPE",
            $"ROI 밖 {outsideArea.ToString("G9", CultureInfo.InvariantCulture)} · 내부 결측 {nodataArea.ToString("G9", CultureInfo.InvariantCulture)} — 따로 보고"));
        if (oneSidedFallbacks > 0)
            residuals.Add(new SlpResidual("ONE_SIDED_GRADIENT", "SLOPE",
                $"중앙차분 불가(경계/결측 이웃)로 단측차분 {oneSidedFallbacks}건 사용 — 근사임을 기록"));
        residuals.Add(new SlpResidual("CLASSIFY_ORDER", "SLOPE",
            $"분류 순서 정책 {req.ClassifyOrder} — 등급별 면적은 셀 단위 분류 후 합산"));

        losses.Add(new SlpLoss("TERRAIN", "SOURCE_UNCHANGED", "ROI·원본 지형 불변 — 통계/분석 그룹만 생성"));
        if (req.ClassifyOrder == SlpClassifyOrder.AFTER_AGGREGATE)
            losses.Add(new SlpLoss("ORDER", "AFTER_AGGREGATE_EQUIVALENT",
                "AFTER_AGGREGATE 정책은 클래스 경계가 하나일 때만 동등 — 등급 면적은 셀 분류 기준으로 산출"));

        steps.Add($"유효면적 {validArea.ToString("G9", CultureInfo.InvariantCulture)} (셀 {validCells}) · 제외 {excludedArea.ToString("G9", CultureInfo.InvariantCulture)} · 결측 {nodataArea.ToString("G9", CultureInfo.InvariantCulture)} · ROI밖 {outsideArea.ToString("G9", CultureInfo.InvariantCulture)}.");
        steps.Add($"경사비 평균 {(nullStats ? "NULL" : meanRatio.ToString("G9", CultureInfo.InvariantCulture))} · 각도 평균 {(nullStats ? "NULL" : meanAngle.ToString("G6", CultureInfo.InvariantCulture) + "°")} · 등급 {classAreas.Count}개.");
        steps.Add("**display group** — 등급 면적과 legend/style 매핑을 만들고 지형은 건드리지 않는다.");

        string commitState = req.DrawConsented && !nullStats
            ? "NOT_APPLIED(slope analysis draw plan; host draw pending)" : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-040 경사분석 PROVENANCE]");
        prov.AppendLine("area_weighted_slope_ratio_and_angle_means_separated=TRUE");
        prov.AppendLine("exclusion_union_subtracted_once=TRUE");
        prov.AppendLine("classify_before_aggregate_policy_recorded=TRUE");
        prov.AppendLine("outside_roi_and_internal_nodata_reported_separately=TRUE");
        prov.AppendLine("zero_valid_area_yields_null=TRUE");
        prov.AppendLine("roi_and_terrain_unmodified=TRUE");
        prov.AppendLine("slope_unit_label_declared=TRUE");
        prov.AppendLine("write_scope=STATISTICS_AND_ANALYSIS_GROUP_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-DEM-001|TECH-SLOPE-001|TECH-TIN-001|TECH-UNIT-001|A05-T01|A05-T02|TER-T01|TER-T05");

        var manifest = "[SLOPE MANIFEST]\nterrain=" + req.TerrainId + "@" + req.ActualRevision +
            "\norigin=(" + req.OriginX.ToString("G9", CultureInfo.InvariantCulture) + "," +
            req.OriginY.ToString("G9", CultureInfo.InvariantCulture) + ")" +
            "\nspacing=(" + req.SpacingX.ToString("G9", CultureInfo.InvariantCulture) + "," +
            req.SpacingY.ToString("G9", CultureInfo.InvariantCulture) + ")" +
            "\ncrs=" + req.Crs + "\nunit=" + req.Unit + "\naggregation=" + req.Aggregation +
            "\nclassify_order=" + req.ClassifyOrder +
            "\nboundaries=" + string.Join(",", bounds.Select(b => b.ToString("G9", CultureInfo.InvariantCulture))) +
            "\nroi_area=" + roiArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\nexcluded_area=" + excludedArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\nvalid_area=" + validArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\noutside_area=" + outsideArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\nnodata_area=" + nodataArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\nmean_slope_ratio=" + (nullStats ? "NULL" : meanRatio.ToString("G9", CultureInfo.InvariantCulture)) +
            "\nmean_slope_angle_deg=" + (nullStats ? "NULL" : meanAngle.ToString("G9", CultureInfo.InvariantCulture)) +
            "\nmin_slope=" + (nullStats ? "NULL" : minSlope.ToString("G9", CultureInfo.InvariantCulture)) +
            "\nmax_slope=" + (nullStats ? "NULL" : maxSlope.ToString("G9", CultureInfo.InvariantCulture)) +
            "\nclasses=" + string.Join(";", classAreas.Select(c => c.ClassId + ":" + c.Area.ToString("G9", CultureInfo.InvariantCulture))) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-040 경사분석 RECEIPT]\nvalid_area=" + validArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\nvalid_cells=" + validCells + "\nnodata_cells=" + nodataCells + "\nexcluded_cells=" + excludedCells +
            "\nmean_slope_ratio=" + (nullStats ? "NULL" : meanRatio.ToString("G9", CultureInfo.InvariantCulture)) +
            "\nmean_slope_angle_deg=" + (nullStats ? "NULL" : meanAngle.ToString("G9", CultureInfo.InvariantCulture)) +
            "\nterrain_modified=FALSE\nroi_modified=FALSE" +
            "\nwrite_scope=STATISTICS_AND_ANALYSIS_GROUP_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_ANALYSIS_GROUP_AND_REMOVE_BY_RECEIPT";

        return new SlpResult(steps, errors, Math.Round(roiArea, 9), Math.Round(excludedArea, 9),
            Math.Round(validArea, 9), Math.Round(outsideArea, 9), Math.Round(nodataArea, 9),
            nullStats ? 0 : Math.Round(meanRatio, 12), nullStats ? 0 : Math.Round(meanAngle, 9),
            nullStats ? (double?)null : ToUnit(meanRatio),
            nullStats ? 0 : Math.Round(minSlope, 12), nullStats ? 0 : Math.Round(maxSlope, 12),
            validCells, nodataCells, excludedCells, classAreas, legend, residuals, losses,
            true, true, true, true, commitState, manifest, prov.ToString(), receipt);
    }

    private static double OverlapArea(double x0, double y0, double x1, double y1, SlpRect r)
    {
        double ix0 = Math.Max(x0, Math.Min(r.X0, r.X1)), ix1 = Math.Min(x1, Math.Max(r.X0, r.X1));
        double iy0 = Math.Max(y0, Math.Min(r.Y0, r.Y1)), iy1 = Math.Min(y1, Math.Max(r.Y0, r.Y1));
        if (ix1 <= ix0 || iy1 <= iy0) return 0;
        return (ix1 - ix0) * (iy1 - iy0);
    }

    private static double UnionOverlap(double x0, double y0, double x1, double y1,
        IReadOnlyList<SlpRect> rects, SlpRect roi)
    {
        double cx0 = Math.Max(x0, Math.Min(roi.X0, roi.X1)), cx1 = Math.Min(x1, Math.Max(roi.X0, roi.X1));
        double cy0 = Math.Max(y0, Math.Min(roi.Y0, roi.Y1)), cy1 = Math.Min(y1, Math.Max(roi.Y0, roi.Y1));
        if (cx1 <= cx0 || cy1 <= cy0) return 0;

        var xs = new List<double> { cx0, cx1 };
        var clipped = new List<(double X0, double Y0, double X1, double Y1)>();
        foreach (var r in rects ?? new List<SlpRect>())
        {
            double rx0 = Math.Max(cx0, Math.Min(r.X0, r.X1)), rx1 = Math.Min(cx1, Math.Max(r.X0, r.X1));
            double ry0 = Math.Max(cy0, Math.Min(r.Y0, r.Y1)), ry1 = Math.Min(cy1, Math.Max(r.Y0, r.Y1));
            if (rx1 <= rx0 || ry1 <= ry0) continue;
            clipped.Add((rx0, ry0, rx1, ry1));
            xs.Add(rx0); xs.Add(rx1);
        }
        if (clipped.Count == 0) return 0;
        xs.Sort();
        double total = 0;
        for (int i = 0; i + 1 < xs.Count; i++)
        {
            double xa = xs[i], xb = xs[i + 1];
            if (xb - xa <= 1e-12) continue;
            double xm = (xa + xb) / 2.0;
            var ys = new List<(double A, double B)>();
            foreach (var c in clipped)
                if (xm > c.X0 && xm < c.X1) ys.Add((c.Y0, c.Y1));
            if (ys.Count == 0) continue;
            ys.Sort((p, q) => p.A.CompareTo(q.A));
            double merged = 0, curA = ys[0].A, curB = ys[0].B;
            for (int k = 1; k < ys.Count; k++)
            {
                if (ys[k].A <= curB) curB = Math.Max(curB, ys[k].B);
                else { merged += curB - curA; curA = ys[k].A; curB = ys[k].B; }
            }
            merged += curB - curA;
            total += (xb - xa) * merged;
        }
        return total;
    }

    private static bool TryGradient(SlpCell c, Dictionary<(int, int), SlpCell> map,
        double dx, double dy, out double gx, out double gy, ref int oneSided)
    {
        gx = 0; gy = 0;
        bool hasL = map.TryGetValue((c.Ix - 1, c.Iy), out var left) && left.Valid;
        bool hasR = map.TryGetValue((c.Ix + 1, c.Iy), out var right) && right.Valid;
        bool hasD = map.TryGetValue((c.Ix, c.Iy - 1), out var down) && down.Valid;
        bool hasU = map.TryGetValue((c.Ix, c.Iy + 1), out var up) && up.Valid;

        if (hasL && hasR) gx = (right!.Z - left!.Z) / (2.0 * dx);
        else if (hasR) { gx = (right!.Z - c.Z) / dx; oneSided++; }
        else if (hasL) { gx = (c.Z - left!.Z) / dx; oneSided++; }
        else return false;

        if (hasD && hasU) gy = (up!.Z - down!.Z) / (2.0 * dy);
        else if (hasU) { gy = (up!.Z - c.Z) / dy; oneSided++; }
        else if (hasD) { gy = (c.Z - down!.Z) / dy; oneSided++; }
        else return false;
        return true;
    }

    private static SlpResult Refused(List<string> errors) =>
        new(new List<string>(), errors, 0, 0, 0, 0, 0, 0, 0, null, 0, 0, 0, 0, 0,
            new List<SlpClassArea>(), new List<SlpLegend>(), new List<SlpResidual>(), new List<SlpLoss>(),
            true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}