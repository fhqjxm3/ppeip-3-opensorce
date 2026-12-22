using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum ExmSourceKind { TERRAIN_SURFACE, PLAN_2D }
public enum ExmDirectionBasis { TERRAIN_GRADIENT, USER_EXPLICIT }
public enum ExmSlopeState { MEASURED_TERRAIN, NULL_NO_Z }

public sealed record ExmMark(string MarkId, double X, double Y, double DirX, double DirY,
    ExmDirectionBasis Basis, double? SlopeRatio, ExmSlopeState SlopeState, string Provenance, string SourceRef);
public sealed record ExmResidual(string Kind, string Target, string Detail);
public sealed record ExmLoss(string Target, string Kind, string Detail);

public sealed record ExmRequest(
    string SourceId, string ExpectedRevision, string ActualRevision, ExmSourceKind? SourceKind,
    IReadOnlyList<PsmTri> Triangles, SlpRect? Roi, double SampleSpacing,
    PsmDirectionSense? Sense, double UserDirX, double UserDirY, double FlatTolerance,
    string StyleId, bool DrawConsented, double Epsilon);

public sealed record ExmResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<ExmMark> Marks,
    IReadOnlyList<ExmResidual> Residuals, IReadOnlyList<ExmLoss> Losses,
    int MarkCount, int TerrainDerivedCount, int UserDerivedCount, int FlatCount, int OutsideDomain,
    double? MeanSlopeRatio, bool SlopeMetricNullFor2D, bool BasisSeparated,
    bool NoSlopeEstimationFrom2D, bool SourcePreserved, string CommitState,
    string Manifest, string Provenance, string Receipt);

public static class ExistingSlopeMarkEngine
{
    public static ExmResult Run(ExmRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var marks = new List<ExmMark>();
        var residuals = new List<ExmResidual>();
        var losses = new List<ExmLoss>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: 현황 원본 revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (req.SourceKind == null)
            errors.Add("SOURCE_KIND_UNSPECIFIED: TERRAIN_SURFACE/PLAN_2D 원본 종류 미명시.");
        if (req.Roi == null || Math.Abs(req.Roi.X1 - req.Roi.X0) <= 1e-12 || Math.Abs(req.Roi.Y1 - req.Roi.Y0) <= 1e-12)
            errors.Add("ROI_UNRESOLVED: 표기 범위(선택구간) 미확보 또는 면적 0.");
        if (!(req.SampleSpacing > 0)) errors.Add("SAMPLE_DENSITY_INVALID: 표기 밀도가 0 이하.");
        if (string.IsNullOrWhiteSpace(req.StyleId)) errors.Add("STYLE_UNSPECIFIED: 표기 스타일 미명시.");
        if (req.SourceKind == ExmSourceKind.TERRAIN_SURFACE)
        {
            if (req.Sense == null) errors.Add("DIRECTION_SENSE_UNSPECIFIED: 지형 유도 방향 기준(downhill/uphill) 미명시.");
            if (req.Triangles == null || req.Triangles.Count == 0) errors.Add("SURFACE_UNRESOLVED: 현황 지형 삼각형 없음.");
        }
        else if (req.SourceKind == ExmSourceKind.PLAN_2D)
        {
            double ul = Math.Sqrt(req.UserDirX * req.UserDirX + req.UserDirY * req.UserDirY);
            if (ul <= 1e-12) errors.Add("USER_DIRECTION_UNSPECIFIED: 2D 평면도는 명시 사용자 방향이 필수.");
        }
        if (errors.Count > 0) return Refused(errors);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        var roi = req.Roi!;
        bool terrainMode = req.SourceKind == ExmSourceKind.TERRAIN_SURFACE;
        string srcRef = req.SourceId + "@" + req.ActualRevision;

        steps.Add($"현황사면 · '{req.SourceId}' rev {req.ActualRevision} · 원본 종류 {req.SourceKind} · 표기범위 ({roi.X0:G6},{roi.Y0:G6})-({roi.X1:G6},{roi.Y1:G6}) · 밀도 {req.SampleSpacing:G6} · 스타일 {req.StyleId}.");
        steps.Add(terrainMode
            ? "**지형 유도 방향**: 유효 gradient에서 방향·경사비를 산출(provenance=STATUS_QUO_TERRAIN)."
            : "**2D 평면도**: 사용자 방향만 사용하고 물리 경사값은 NULL(provenance=STATUS_QUO_MANUAL_2D).");

        double x0 = Math.Min(roi.X0, roi.X1), x1 = Math.Max(roi.X0, roi.X1);
        double y0 = Math.Min(roi.Y0, roi.Y1), y1 = Math.Max(roi.Y0, roi.Y1);
        int flat = 0, outside = 0, terrainCount = 0, userCount = 0;
        double slopeSum = 0; int slopeN = 0;

        double ul2 = Math.Sqrt(req.UserDirX * req.UserDirX + req.UserDirY * req.UserDirY);
        double ux = ul2 > 1e-12 ? req.UserDirX / ul2 : 0;
        double uy = ul2 > 1e-12 ? req.UserDirY / ul2 : 0;

        for (double x = x0 + req.SampleSpacing / 2.0; x < x1 - 1e-9; x += req.SampleSpacing)
            for (double y = y0 + req.SampleSpacing / 2.0; y < y1 - 1e-9; y += req.SampleSpacing)
            {
                if (terrainMode)
                {
                    if (!TryZ(req.Triangles!, x, y, out double z)) { outside++; continue; }
                    double h = req.SampleSpacing;
                    bool okX = TryZ(req.Triangles!, x + h / 2.0, y, out double xr) & TryZ(req.Triangles!, x - h / 2.0, y, out double xl);
                    bool okY = TryZ(req.Triangles!, x, y + h / 2.0, out double yu) & TryZ(req.Triangles!, x, y - h / 2.0, out double yd);
                    if (!okX && !okY) { outside++; continue; }
                    double gx = okX ? (xr - xl) / h : 0;
                    double gy = okY ? (yu - yd) / h : 0;
                    double ratio = Math.Sqrt(gx * gx + gy * gy);
                    if (ratio <= req.FlatTolerance)
                    {
                        flat++;
                        continue;
                    }
                    double sign = req.Sense == PsmDirectionSense.UPHILL ? 1.0 : -1.0;
                    marks.Add(new ExmMark("E" + marks.Count.ToString(CultureInfo.InvariantCulture),
                        Math.Round(x, 9), Math.Round(y, 9),
                        Math.Round(sign * gx / ratio, 9), Math.Round(sign * gy / ratio, 9),
                        ExmDirectionBasis.TERRAIN_GRADIENT, Math.Round(ratio, 9), ExmSlopeState.MEASURED_TERRAIN,
                        "STATUS_QUO_TERRAIN", srcRef));
                    terrainCount++;
                    slopeSum += ratio; slopeN++;
                }
                else
                {
                    marks.Add(new ExmMark("E" + marks.Count.ToString(CultureInfo.InvariantCulture),
                        Math.Round(x, 9), Math.Round(y, 9), Math.Round(ux, 9), Math.Round(uy, 9),
                        ExmDirectionBasis.USER_EXPLICIT, null, ExmSlopeState.NULL_NO_Z,
                        "STATUS_QUO_MANUAL_2D", srcRef));
                    userCount++;
                }
            }

        residuals.Add(new ExmResidual("BASIS_SEPARATED", "SLOPEMARK",
            $"지형 유도 {terrainCount} · 사용자 명시 {userCount} — 근거를 마크마다 분리 기록"));
        residuals.Add(new ExmResidual("SELECTED_RANGE", "SLOPEMARK",
            $"선택구간 ({x0:G6},{y0:G6})-({x1:G6},{y1:G6}) 고정 · 원본 참조 유지"));
        if (!terrainMode)
            residuals.Add(new ExmResidual("SLOPE_METRIC_NULL", "SLOPEMARK",
                "2D 평면도는 Z 정보가 없어 물리 경사값을 추정하지 않음(전건 NULL)"));
        if (flat > 0)
            residuals.Add(new ExmResidual("FLAT_UNDEFINED", "SLOPEMARK",
                $"평탄 표본 {flat}건 — 방향 미생성"));

        losses.Add(new ExmLoss("SOURCE", "SOURCE_PRESERVED", "현황 원본(지형/평면도) 불변 — 표기 그룹만"));
        if (!terrainMode)
            losses.Add(new ExmLoss("METRIC", "NO_PHYSICAL_SLOPE_2D",
                "2D 수동방향 분기에는 물리 경사값이 없음(A12-I028: DEM/slope는 지형 유도에만)"));

        double? meanSlope = slopeN > 0 ? Math.Round(slopeSum / slopeN, 9) : (double?)null;
        steps.Add($"마크 {marks.Count}(지형 {terrainCount}/사용자 {userCount}) · 평탄 {flat} · 범위밖 {outside} · 평균경사 {(meanSlope.HasValue ? meanSlope.Value.ToString("G9", CultureInfo.InvariantCulture) : "NULL")}.");
        steps.Add("**display group + source refs** — 현황 표기만 생성하고 원본은 그대로 둔다.");

        string commitState = req.DrawConsented && marks.Count > 0
            ? "NOT_APPLIED(status-quo slope mark draw plan; host draw pending)" : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-047 현황사면 PROVENANCE]");
        prov.AppendLine("no_slope_estimation_from_2d_plan=TRUE");
        prov.AppendLine("user_direction_and_terrain_direction_separated=TRUE");
        prov.AppendLine("selected_range_and_source_preserved=TRUE");
        prov.AppendLine("physical_slope_null_for_manual_2d=TRUE");
        prov.AppendLine("status_quo_marking_only=TRUE");
        prov.AppendLine("a12_i028_respected=TRUE");
        prov.AppendLine("write_scope=STATUS_QUO_SLOPE_MARK_GROUP_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=A05-T08|G03-T06|TER-T03");

        var manifest = "[EXISTINGSLOPEMARK MANIFEST]\nsource=" + srcRef +
            "\nsource_kind=" + req.SourceKind + "\nstyle=" + req.StyleId +
            "\nroi=" + x0.ToString("G9", CultureInfo.InvariantCulture) + "," + y0.ToString("G9", CultureInfo.InvariantCulture) +
            ".." + x1.ToString("G9", CultureInfo.InvariantCulture) + "," + y1.ToString("G9", CultureInfo.InvariantCulture) +
            "\nsample_spacing=" + req.SampleSpacing.ToString("G9", CultureInfo.InvariantCulture) +
            "\nmarks=" + marks.Count + "\nterrain_derived=" + terrainCount + "\nuser_derived=" + userCount +
            "\nflat=" + flat + "\noutside=" + outside +
            "\nmean_slope_ratio=" + (meanSlope.HasValue ? meanSlope.Value.ToString("G9", CultureInfo.InvariantCulture) : "NULL") +
            "\ncommit_state=" + commitState;

        var receipt = "[G-047 현황사면 RECEIPT]\nsource_kind=" + req.SourceKind +
            "\nmarks=" + marks.Count + "\nterrain_derived=" + terrainCount + "\nuser_derived=" + userCount +
            "\nmean_slope_ratio=" + (meanSlope.HasValue ? meanSlope.Value.ToString("G9", CultureInfo.InvariantCulture) : "NULL") +
            "\nsource_modified=FALSE" +
            "\nwrite_scope=STATUS_QUO_SLOPE_MARK_GROUP_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_STATUS_QUO_MARK_GROUP_AND_REMOVE_BY_RECEIPT";

        return new ExmResult(steps, errors, marks, residuals, losses, marks.Count, terrainCount,
            userCount, flat, outside, meanSlope, !terrainMode, true, true, true,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static bool TryZ(IReadOnlyList<PsmTri> tris, double x, double y, out double z)
    {
        z = 0;
        foreach (var t in tris)
        {
            double d = (t.X1 - t.X0) * (t.Y2 - t.Y0) - (t.X2 - t.X0) * (t.Y1 - t.Y0);
            if (Math.Abs(d) <= 1e-15) continue;
            double w0 = ((t.Y1 - t.Y2) * (x - t.X2) + (t.X2 - t.X1) * (y - t.Y2)) / d;
            double w1 = ((t.Y2 - t.Y0) * (x - t.X2) + (t.X0 - t.X2) * (y - t.Y2)) / d;
            double w2 = 1 - w0 - w1;
            if (w0 >= -1e-9 && w1 >= -1e-9 && w2 >= -1e-9)
            {
                z = w0 * t.Z0 + w1 * t.Z1 + w2 * t.Z2;
                return true;
            }
        }
        return false;
    }

    private static ExmResult Refused(List<string> errors) =>
        new(new List<string>(), errors, new List<ExmMark>(), new List<ExmResidual>(), new List<ExmLoss>(),
            0, 0, 0, 0, 0, null, false, true, true, true, "REFUSED", "",
            "result=REFUSED no_change=TRUE", "");
}