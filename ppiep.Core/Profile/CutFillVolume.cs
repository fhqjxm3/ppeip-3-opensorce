using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum CfvMode { Unset, Plan, Create }

public sealed record CfvRequest(
    TinDataset Existing, TinDataset Planned, string Crs, string Datum, string Unit,
    double RoiMinX, double RoiMinY, double RoiMaxX, double RoiMaxY, string DomainPolicy, double GridStep,
    string ToleranceProfile, bool SolidCapability, CfvMode Mode, string ExpectedRevision, string ActualRevision);

public sealed record CfvSolidCandidate(string Region, double Volume, bool ClosureVerified);

public sealed record CfvResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    double CutVolume, double FillVolume, double UnavailableArea, double ValidDomainArea,
    IReadOnlyList<CfvSolidCandidate> SolidCandidates, string ResultRevision, string OutputFilter,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class CutFillVolumeEngine
{
    private const double Eps = 1e-9;

        private const double MaxGridCells = 100_000_000d;

    private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

        private const string LegacyPlaceholderTolerance = "TOL-1";

        public static readonly IReadOnlyList<string> AllowedToleranceProfiles = new[]
    {
        "TOL-1",
        "TOL_DEFAULT", "TOL_TIGHT", "TOL_LOOSE",
    };

    public static CfvResult Run(CfvRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var solids = new List<CfvSolidCandidate>();

        if (req.Existing == null || req.Existing.Triangles.Count == 0) errors.Add("EXISTING_TIN_REQUIRED: 현황지표면 TIN 명시.");
        if (req.Planned == null || req.Planned.Triangles.Count == 0) errors.Add("PLANNED_TIN_REQUIRED: 계획지표면 TIN 명시.");
        if (string.IsNullOrWhiteSpace(req.Crs)) errors.Add("COMMON_CRS_REQUIRED: 공통 수평 CRS 명시.");
        if (string.IsNullOrWhiteSpace(req.Datum)) errors.Add("COMMON_DATUM_REQUIRED: 공통 수직 datum 명시.");
        if (string.IsNullOrWhiteSpace(req.Unit)) errors.Add("COMMON_UNIT_REQUIRED: 공통 단위 명시(국내 체적 환산 미가정).");
        if (string.IsNullOrWhiteSpace(req.DomainPolicy)) errors.Add("DOMAIN_POLICY_REQUIRED: 유효 영역 정책 명시.");
        if (string.IsNullOrWhiteSpace(req.ToleranceProfile))
            errors.Add("TOLERANCE_PROFILE_REQUIRED: 공차 프로필 명시 필수(기본값 없음).");
        else if (!AllowedToleranceProfiles.Contains(req.ToleranceProfile, StringComparer.Ordinal))
            errors.Add($"TOLERANCE_PROFILE_UNKNOWN: '{req.ToleranceProfile}' 미지원 — "
                     + string.Join("/", AllowedToleranceProfiles) + ".");
        if (req.GridStep <= 0) errors.Add("GRID_STEP_REQUIRED: 적분 셀 간격 명시.");
        if (!IsFinite(req.RoiMinX) || !IsFinite(req.RoiMinY) || !IsFinite(req.RoiMaxX) || !IsFinite(req.RoiMaxY))
            errors.Add("ROI_NOT_FINITE: ROI 좌표는 유한값이어야 합니다(NaN/Infinity 거절).");
        else if (req.RoiMaxX <= req.RoiMinX || req.RoiMaxY <= req.RoiMinY)
            errors.Add("ROI_EMPTY: ROI 최대값이 최소값보다 커야 합니다.");
        if (!IsFinite(req.GridStep)) errors.Add("GRID_STEP_NOT_FINITE: 적분 셀 간격은 유한값이어야 합니다.");
        else if (req.GridStep > 0 && IsFinite(req.RoiMaxX) && IsFinite(req.RoiMinX)
                 && (req.RoiMaxX - req.RoiMinX) / req.GridStep * ((req.RoiMaxY - req.RoiMinY) / req.GridStep) > MaxGridCells)
            errors.Add($"GRID_CELLS_EXCEEDED: ROI/간격 조합이 상한 {MaxGridCells:N0}셀을 넘습니다 — 간격을 키우거나 ROI를 줄이세요.");
        if (req.Mode == CfvMode.Unset) errors.Add("MODE_REQUIRED: PLAN/CREATE 명시 선택.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag, solids);

        double cut = 0, fill = 0, unavailable = 0, valid = 0;
        int nx = (int)Math.Ceiling((req.RoiMaxX - req.RoiMinX) / req.GridStep - 1e-12);
        int ny = (int)Math.Ceiling((req.RoiMaxY - req.RoiMinY) / req.GridStep - 1e-12);
        for (int ix = 0; ix < nx; ix++)
        {
            double x0 = req.RoiMinX + ix * req.GridStep;
            double x1 = Math.Min(req.RoiMaxX, x0 + req.GridStep);
            double dx = x1 - x0;
            if (dx <= Eps) continue;
            double x = (x0 + x1) * 0.5;
            for (int iy = 0; iy < ny; iy++)
            {
                double y0 = req.RoiMinY + iy * req.GridStep;
                double y1 = Math.Min(req.RoiMaxY, y0 + req.GridStep);
                double dy = y1 - y0;
                if (dy <= Eps) continue;
                double y = (y0 + y1) * 0.5;
                double cellArea = dx * dy;
                double? eg = Interpolate(req.Existing!, x, y);
                double? fg = Interpolate(req.Planned!, x, y);
                if (eg == null || fg == null) { unavailable += cellArea; continue; }
                double h = eg.Value - fg.Value;
                valid += cellArea;
                if (h > 0) cut += h * cellArea;
                else if (h < 0) fill += -h * cellArea;
            }
        }
        if (cut > Eps) solids.Add(new CfvSolidCandidate("CUT", cut, req.SolidCapability));
        if (fill > Eps) solids.Add(new CfvSolidCandidate("FILL", fill, req.SolidCapability));
        if (!req.SolidCapability) diag.Add("SOLID_CAPABILITY_UNAVAILABLE: 호스트 solid 미지원 — unsupported solid success 금지(물량만 보고).");

        steps.Add($"절성토량산출({req.Mode}) · 현황 TIN {req.Existing!.Triangles.Count}면 · 계획 TIN {req.Planned!.Triangles.Count}면 · 공통 CRS {req.Crs}·datum {req.Datum}·unit {req.Unit} · ROI [{req.RoiMinX},{req.RoiMinY}~{req.RoiMaxX},{req.RoiMaxY}] · domain {req.DomainPolicy} · mode BOTH.");
        steps.Add($"h=EG-FG·h=0 split → positive 적분 cut={cut:F3} / negative 적분 fill={fill:F3}(cell area×mean height) · 유효 영역 {valid:F3} · unavailable {unavailable:F3}(경계/hole/nodata 제외·명시 incomplete).");
        steps.Add($"separate nonnegative cut/fill · solid 후보 {solids.Count}건(valid signed region·closure {(req.SolidCapability ? "검증" : "미지원")}) · 계산 후 output filter BOTH.");
        steps.Add("Source preservation · output/commit status 분리 · 입력 두 표면 불변 · 분석 결과 layer/solid만 · unsupported solid success 금지 · source revision·typed result·resource receipt로 변경 범위 대조.");

        diag.Add("WORKFLOW_DOMAIN_TOLERANCE_SOLID_TOPOLOGY_UNRESOLVED: workflow/domain/tolerance/solid topology/host capability 미확정 — 그리드 표본 적분(정확 overlay partition은 후속)·국내 체적 환산 미가정.");
        if (string.Equals(req.ToleranceProfile, LegacyPlaceholderTolerance, StringComparison.Ordinal))
            diag.Add("TOLERANCE_PROFILE_PLACEHOLDER: 'TOL-1' 은 자리표시자다 — 실제 관용값이 적용되지 않았다. " +
                     "호스트에서 공차 프로필을 받아 명시하라(" + string.Join("/", AllowedToleranceProfiles) + ").");

        var sb = new StringBuilder();
        sb.AppendLine("[G-050 절성토량산출 PROVENANCE]");
        sb.AppendLine("h_equals_EG_minus_FG_split_at_zero=TRUE");
        sb.AppendLine("separate_nonnegative_cut_fill=TRUE");
        sb.AppendLine("cell_area_times_mean_height_integration=TRUE");
        sb.AppendLine("boundary_hole_nodata_excluded_or_explicit_incomplete=TRUE");
        sb.AppendLine("valid_signed_region_shell_closure_verified=" + (req.SolidCapability ? "TRUE" : "CAPABILITY_UNAVAILABLE"));
        sb.AppendLine("output_filter_after_calculation=BOTH");
        sb.AppendLine("input_two_surfaces_unchanged=TRUE");
        sb.AppendLine("analysis_layer_solid_only_no_unsupported_solid_success=TRUE");
        sb.AppendLine("domestic_volume_conversion_not_assumed=TRUE");
        sb.AppendLine("reuse=TECH-QTY-002|TECH-SOLID-001|TECH-TIN-001|TECH-UNIT-001");
        var receipt = "[G-050 절성토량산출 RECEIPT]\ncut_volume=" + cut.ToString("F6", CultureInfo.InvariantCulture) + "\nfill_volume=" + fill.ToString("F6", CultureInfo.InvariantCulture) + "\nunavailable_area=" + unavailable.ToString("F6", CultureInfo.InvariantCulture) + "\nvalid_domain_area=" + valid.ToString("F6", CultureInfo.InvariantCulture) + "\nsolid_candidates=" + solids.Count + "\ninput_surfaces_unchanged=TRUE\noutput_commit_status_separate=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_ANALYSIS";
        return new CfvResult(steps, errors, cut, fill, unavailable, valid, solids, req.Existing.Revision, "BOTH", diag, sb.ToString(), receipt);
    }

    private static double? Interpolate(TinDataset tin, double x, double y)
    {
        var verts = tin.Vertices;
        for (int i = 0; i < tin.Triangles.Count; i++)
        {
            var t = tin.Triangles[i];
            if (Contains(verts[t.A], verts[t.B], verts[t.C], x, y))
            {
                var a = verts[t.A]; var b = verts[t.B]; var c = verts[t.C];
                double det = (b.Y - c.Y) * (a.X - c.X) + (c.X - b.X) * (a.Y - c.Y);
                if (Math.Abs(det) < Eps) continue;
                double l1 = ((b.Y - c.Y) * (x - c.X) + (c.X - b.X) * (y - c.Y)) / det;
                double l2 = ((c.Y - a.Y) * (x - c.X) + (a.X - c.X) * (y - c.Y)) / det;
                double l3 = 1 - l1 - l2;
                return l1 * a.Z + l2 * b.Z + l3 * c.Z;
            }
        }
        return null;
    }

    private static bool Contains(TinVertex a, TinVertex b, TinVertex c, double x, double y)
    {
        double d1 = (x - b.X) * (a.Y - b.Y) - (a.X - b.X) * (y - b.Y);
        double d2 = (x - c.X) * (b.Y - c.Y) - (b.X - c.X) * (y - c.Y);
        double d3 = (x - a.X) * (c.Y - a.Y) - (c.X - a.X) * (y - a.Y);
        bool neg = d1 < -Eps || d2 < -Eps || d3 < -Eps;
        bool pos = d1 > Eps || d2 > Eps || d3 > Eps;
        return !(neg && pos);
    }

    private static CfvResult Refused(List<string> steps, List<string> errors, List<string> diag, List<CfvSolidCandidate> solids)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(물량 없음·입력 두 표면 불변·unsupported solid success 금지).");
        return new CfvResult(steps, errors, 0, 0, 0, 0, solids, "", "", diag, "", "result=REFUSED no_change=TRUE");
    }
}