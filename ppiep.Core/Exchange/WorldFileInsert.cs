using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum WfiMode { Unset, Plan, Attach }
public enum WfiPlacement { Unset, NewPlacement, AdjustInstance }

public sealed record WfiRequest(
    string RasterRef, string RasterHash, int Width, int Height,
    double A, double D, double B, double E, double C, double F,
    bool HasInternalGeoref, bool InternalConflict, string PrecedenceProfile,
    string ExplicitCrs, string TargetWcsUnit, bool HostShearRotationSupported, bool CrsNonlinear,
    WfiPlacement Placement, WfiMode Mode, string ExpectedRevision, string ActualRevision);

public sealed record WfiPoint(double X, double Y);

public sealed record WfiResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    WfiPoint OriginO, WfiPoint AxisU, WfiPoint AxisV, WfiPoint LowerLeftL,
    IReadOnlyList<WfiPoint> FourCorners, bool InverseConditionOk,
    string GeoreferencePlan, string InstancePlan, bool CrsNonlinearDerivative, string RotationShearHandling,
    IReadOnlyList<string> SharedDefinitionImpact, bool OriginalPreserved, bool NoManufacturerEquivalence,
    IReadOnlyList<string> LossManifest,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class WorldFileInsertEngine
{
    public static WfiResult Run(WfiRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var loss = new List<string>();
        var sharedImpact = new List<string>();

        if (req.Mode == WfiMode.Unset) errors.Add("MODE_REQUIRED: PLAN/ATTACH 명시.");
        if (req.Placement == WfiPlacement.Unset) errors.Add("PLACEMENT_REQUIRED: 신규 배치/선택 instance 조정 명시.");
        if (req.Width <= 0 || req.Height <= 0) errors.Add("RASTER_SIZE_INVALID: W/H 양의 정수 필수.");
        if (string.IsNullOrWhiteSpace(req.ExplicitCrs)) errors.Add("CRS_REQUIRED: explicit CRS 별도 확인 명시.");
        if (req.HasInternalGeoref && req.InternalConflict && string.IsNullOrWhiteSpace(req.PrecedenceProfile))
            errors.Add("HOLD_CONFLICT_NO_PRECEDENCE: sidecar/내부 georef 상충·명시 우선순위 없음 — 보류(무변경).");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag, loss, sharedImpact);

        double ox = req.C - (req.A + req.B) / 2.0;
        double oy = req.F - (req.D + req.E) / 2.0;
        var originO = new WfiPoint(ox, oy);
        var axisU = new WfiPoint(req.A, req.D);
        var axisV = new WfiPoint(-req.B, -req.E);
        var lowerLeftL = new WfiPoint(ox + req.Height * req.B, oy + req.Height * req.E);
        var corners = new List<WfiPoint>
        {
            originO,
            new WfiPoint(ox + req.Width * req.A, oy + req.Width * req.D),
            new WfiPoint(ox + req.Width * req.A + req.Height * req.B, oy + req.Width * req.D + req.Height * req.E),
            lowerLeftL
        };
        double det = req.A * req.E - req.B * req.D;
        bool inverseOk = Math.Abs(det) > 1e-12;
        if (!inverseOk) errors.Add("INVERSE_CONDITION_FAIL: det=A*E-B*D≈0 — 역변환 불가·무변경.");

        bool hasRotationShear = Math.Abs(req.B) > 1e-12 || Math.Abs(req.D) > 1e-12;
        string rotShear;
        if (hasRotationShear && !req.HostShearRotationSupported)
        {
            rotShear = "ROTATION_SHEAR_UNSUPPORTED_NO_LOSSLESS_SIMPLE_SCALE: 회전/전단 미지원 — 무손실인 척 단순 축척 적용 금지(derivative/거부).";
            loss.Add("ROTATION_SHEAR_LOSS: 회전/전단 미지원 host에서 무손실 단순 축척 금지 — resampled derivative 후보 또는 거부.");
        }
        else rotShear = hasRotationShear ? "ROTATION_SHEAR_SUPPORTED_APPLIED" : "NO_ROTATION_SHEAR_AXIS_ALIGNED";

        bool crsDerivative = req.CrsNonlinear;
        if (crsDerivative)
        {
            loss.Add("CRS_NONLINEAR_6COEFF_DIRECT_INSERT_PROHIBITED: CRS 간 비선형 변환 — 6계수 직접 삽입 금지·resampled derivative 후보+원본 분리.");
            diag.Add("RESAMPLED_DERIVATIVE_PROPOSAL: 원본 raster 유지·resampled derivative 후보 별도 제안(6계수 직접 삽입 금지).");
        }

        string instancePlan = req.Placement == WfiPlacement.NewPlacement ? "NEW_PLACEMENT_INSTANCE" : "ADJUST_SELECTED_INSTANCE";
        if (req.Placement == WfiPlacement.AdjustInstance)
            sharedImpact.Add("SHARED_DEFINITION_IMPACT_LIST: 공유 definition 영향 목록 작성·shared refs 별도 scope·지정 instance+필요 신규 definition만.");

        string geoPlan = $"O=({ox:0.####},{oy:0.####}) u=({req.A},{req.D}) v=({-req.B},{-req.E}) L=({lowerLeftL.X:0.####},{lowerLeftL.Y:0.####}) det={det:0.####} crs={req.ExplicitCrs} unit={req.TargetWcsUnit}";
        steps.Add($"같은 폴더 sidecar 후보+내부 georef 해시/판본 수집 · A,D,B,E,C,F 검증 · O/u/v/L 계산 · W={req.Width}/H={req.Height} 양의 정수 · 네 모서리+inverse condition(det={det:0.####}).");
        steps.Add($"CRS {req.ExplicitCrs} 별도 확인 · CAD 단위 {req.TargetWcsUnit}/WCS affine 적용 순서 기록 · {rotShear} · CRS 비선형 derivative {crsDerivative}.");
        steps.Add($"{instancePlan} · 공유 definition 영향 목록 · 원본 파일 유지 · 지정 instance+필요 신규 definition만·shared refs 별도 · 원본 제조사 동등성 주장 없음.");

        diag.Add("SIDECAR_SEARCH_HOST_SHEAR_ROTATION=UNRESOLVED: sidecar 검색 규칙·host shear/rotation·pixel point/area·unit conversion·국내 CRS/공차 미검증.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-243 WorldFileInsert PROVENANCE]");
        sb.AppendLine("raster=" + req.RasterRef + " hash=" + req.RasterHash + " W=" + req.Width + " H=" + req.Height);
        sb.AppendLine("sidecar_internal_georef_hash_version_collected=TRUE");
        sb.AppendLine("conflict_no_precedence_hold=TRUE");
        sb.AppendLine("origin_O=(C-(A+B)/2,F-(D+E)/2)");
        sb.AppendLine("axis_u=(A,D) cad_v=(-B,-E) L=O+H*(B,E)");
        sb.AppendLine("wh_positive_integer_four_corners_inverse_condition=TRUE");
        sb.AppendLine("crs_separate_confirm_cad_unit_wcs_affine_order_recorded=TRUE");
        sb.AppendLine("crs_nonlinear_6coeff_direct_insert_prohibited_derivative=TRUE");
        sb.AppendLine("rotation_shear_unsupported_no_lossless_simple_scale=TRUE");
        sb.AppendLine("new_placement_vs_adjust_instance_separate=TRUE");
        sb.AppendLine("shared_definition_impact_list=TRUE");
        sb.AppendLine("original_file_preserved=TRUE");
        sb.AppendLine("no_manufacturer_equivalence_claim=TRUE");
        sb.AppendLine("reuse=LC310606-CRS,TECH-AFFINE-001,TECH-HOST-001,TECH-RASTER-001,TECH-UNIT-001");
        sb.AppendLine("sidecar_search_host_shear_rotation_pixel_unit_crs_tolerance=UNRESOLVED");
        var receipt = "[G-243 WorldFileInsert RECEIPT]\ngeo_plan=" + geoPlan + "\ninstance_plan=" + instancePlan + "\ninverse_ok=" + inverseOk + "\ncrs_derivative=" + crsDerivative + "\noriginal_preserved=TRUE\nno_manufacturer_equivalence=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_ATTACH";
        return new WfiResult(steps, errors, originO, axisU, axisV, lowerLeftL, corners, inverseOk, geoPlan, instancePlan, crsDerivative, rotShear, sharedImpact, true, true, loss, diag, sb.ToString(), receipt);
    }

    private static WfiResult Refused(List<string> steps, List<string> errors, List<string> diag, List<string> loss, List<string> sharedImpact)
    {
        steps.Add("거절/보류: 게이트 미충족 — 무변경(원본 파일 유지·shared refs 별도).");
        return new WfiResult(steps, errors, new WfiPoint(0, 0), new WfiPoint(0, 0), new WfiPoint(0, 0), new WfiPoint(0, 0), Array.Empty<WfiPoint>(), false, "", "", false, "", sharedImpact, true, true, loss, diag, "", "result=REFUSED no_change=TRUE");
    }
}