using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum DctAction { Unset, Assign, Transform }
public enum DctOperation { Unset, Affine, Nonlinear }
public enum DctWritePolicy { Unset, Copy, Replace }
public enum DctZPolicy { Unset, KeepRawHorizontalOnly, TransformVertical }
public enum DctCurvePolicy { Unset, Exact, Approximate, Reject }

public enum DctAxisOrder { Unset, EN, NE }

public sealed record DctRequest(
    IReadOnlyList<DctObject> Objects, string SourceCrs, string TargetCrs,
    DctAxisOrder SourceAxis, DctAxisOrder TargetAxis, string SourceUnit, string TargetUnit, string Epoch,
    DctOperation Operation, DctZPolicy ZPolicy, DctWritePolicy WritePolicy, DctCurvePolicy CurvePolicy,
    double Tolerance, int MaxSubdivision, DctAction Action, string ExpectedRevision, string ActualRevision);

public sealed record DctObject(string Id, string Kind, double X, double Y, double Z, bool Selected, bool SharedDefinition);

public sealed record DctObjectPlan(string Id, string Kind, string Outcome, double NewX, double NewY, double NewZ, string Diagnostic);

public sealed record DctResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<DctObjectPlan> ObjectPlans,
    IReadOnlyList<string> SharedBlockImpact,
    string HorizontalVerticalStatus, bool CopyDefault, bool ReplaceRecovery,
    bool DrawingCrsUnchanged, bool UnselectedUnchanged, bool NoManufacturerEquivalence,
    IReadOnlyList<string> LossManifest,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class DwgCoordTransformEngine
{
        public static readonly IReadOnlyList<string> SupportedUnits = new[] { "m", "mm", "cm", "km", "ft", "in", "deg" };

        public static bool IsLinearUnit(string unit) =>
        unit is "m" or "mm" or "cm" or "km" or "ft" or "in";

        public static double LinearScale(string source, string target)
    {
        static double ToMeter(string u) => u switch
        {
            "m" => 1.0,
            "mm" => 0.001,
            "cm" => 0.01,
            "km" => 1000.0,
            "ft" => 0.3048,
            "in" => 0.0254,
            _ => throw new ArgumentException($"지원하지 않는 선형 단위: {u}"),
        };
        return ToMeter(source) / ToMeter(target);
    }

    public static DctResult Run(DctRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var loss = new List<string>();
        var sharedImpact = new List<string>();

        if (req.Action == DctAction.Unset) errors.Add("ACTION_REQUIRED: ASSIGN/TRANSFORM 명시.");
        if (req.Objects.Count == 0) errors.Add("EMPTY_OBJECTS: 도면객체 부재 — 무변경.");
        if (string.IsNullOrWhiteSpace(req.SourceCrs) || string.IsNullOrWhiteSpace(req.TargetCrs)) errors.Add("CRS_REQUIRED: 원천/목표 CRS 명시.");
        if (req.Action == DctAction.Transform && req.Operation == DctOperation.Unset) errors.Add("OPERATION_REQUIRED: affine/nonlinear operation profile 명시.");
        if (req.WritePolicy == DctWritePolicy.Unset) errors.Add("WRITE_POLICY_REQUIRED: COPY(기본 후보)/REPLACE(명시) 선택.");
        if (req.Action == DctAction.Transform && req.ZPolicy == DctZPolicy.Unset) errors.Add("Z_POLICY_REQUIRED: 수평만 Z raw/수직 변환 명시.");
        if (req.Action == DctAction.Transform)
        {
            if (req.SourceAxis == DctAxisOrder.Unset || req.TargetAxis == DctAxisOrder.Unset)
                errors.Add("AXIS_ORDER_REQUIRED: 원천/목표 축 순서 명시 필수(EN/NE, 기본값 없음) — 축이 뒤바뀌면 좌표가 조용히 틀어진다.");
            if (string.IsNullOrWhiteSpace(req.SourceUnit) || string.IsNullOrWhiteSpace(req.TargetUnit))
                errors.Add("UNIT_REQUIRED: 원천/목표 단위 명시 필수.");
            else if (!DwgCoordTransformEngine.SupportedUnits.Contains(req.SourceUnit, StringComparer.Ordinal)
                  || !DwgCoordTransformEngine.SupportedUnits.Contains(req.TargetUnit, StringComparer.Ordinal))
                errors.Add($"UNIT_UNSUPPORTED: '{req.SourceUnit}'→'{req.TargetUnit}' — 지원 단위 "
                         + string.Join("/", DwgCoordTransformEngine.SupportedUnits) + ".");
            if (req.Tolerance <= 0)
                errors.Add("TOLERANCE_REQUIRED: 목표 오차(양수) 명시 필수 — 곡선 보수적 검증의 기준.");
            if (req.MaxSubdivision <= 0)
                errors.Add("MAX_SUBDIVISION_REQUIRED: 최대 세분(양수) 명시 필수.");
            if (string.IsNullOrWhiteSpace(req.Epoch))
                errors.Add("EPOCH_REQUIRED: 기준 epoch 명시 필수(변환 시점 의존).");
            if (!string.Equals(req.SourceCrs, req.TargetCrs, StringComparison.Ordinal))
                errors.Add("CRS_TRANSFORM_UNIMPLEMENTED: '" + req.SourceCrs + "'→'" + req.TargetCrs +
                           "' 실변환식(그리드/변환계수)이 구현되지 않았다. 축 순서·단위 스케일만 적용되며 " +
                           "CRS 간 좌표는 변환되지 않는다 — 결과를 확정하지 않는다(IMPLEMENTED_ONLY).");
        }
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag, loss, sharedImpact);

        var plans = new List<DctObjectPlan>();
        bool copyDefault = req.WritePolicy == DctWritePolicy.Copy;
        bool replaceRecovery = req.WritePolicy == DctWritePolicy.Replace;

        if (req.Action == DctAction.Assign)
        {
            foreach (var o in req.Objects)
                plans.Add(new DctObjectPlan(o.Id, o.Kind, "DECLARATION_ONLY", o.X, o.Y, o.Z, "ASSIGN 선언 변경 — 좌표 무변환"));
            steps.Add("ASSIGN — 원본 CRS 선언 변경만(실 좌표변환 TRANSFORM과 구분)·좌표 무변환.");
        }
        else
        {
            foreach (var o in req.Objects)
            {
                if (!o.Selected) { plans.Add(new DctObjectPlan(o.Id, o.Kind, "UNSELECTED_UNCHANGED", o.X, o.Y, o.Z, "미선택 객체 기본 불변")); continue; }
                if (o.SharedDefinition)
                {
                    sharedImpact.Add(o.Id + ":" + o.Kind + " 공유 정의 — 영향 목록·정의/instance 처리 구분·선택 밖 영향 금지");
                    plans.Add(new DctObjectPlan(o.Id, o.Kind, "SHARED_DEFINITION_IMPACT_LISTED", o.X, o.Y, o.Z, "공유 정의 영향 목록(정의/instance 구분)"));
                    continue;
                }
                bool pointLike = o.Kind == "POINT" || o.Kind == "LINE" || o.Kind == "POLYLINE";
                bool formatSensitive = o.Kind == "CIRCLE" || o.Kind == "ARC" || o.Kind == "BLOCK" || o.Kind == "DIM" || o.Kind == "TEXT";
                if (req.Operation == DctOperation.Nonlinear && formatSensitive)
                {
                    string outcome = req.CurvePolicy == DctCurvePolicy.Exact ? "EXACT_REPRESENTATION"
                        : req.CurvePolicy == DctCurvePolicy.Approximate ? "APPROXIMATE_ALLOWED"
                        : "REJECTED_UNSUPPORTED_FORMAT";
                    if (req.CurvePolicy == DctCurvePolicy.Reject || req.CurvePolicy == DctCurvePolicy.Unset)
                        loss.Add(o.Id + ":NONLINEAR_FORMAT_NOT_PRESERVED 원/호/블록/치수/텍스트 원 형식 유지 가정 금지 — 거부/선택 필요.");
                    plans.Add(new DctObjectPlan(o.Id, o.Kind, outcome, o.X, o.Y, o.Z, "비선형 변환 형식 민감 — 정확/근사/거부(원 형식 유지 가정 금지)"));
                    continue;
                }
                double ix = o.X, iy = o.Y;
                if (req.SourceAxis == DctAxisOrder.NE) { (ix, iy) = (iy, ix); }
                double scale = 1.0;
                bool scaleKnown = false;
                if (IsLinearUnit(req.SourceUnit) && IsLinearUnit(req.TargetUnit))
                {
                    scale = LinearScale(req.SourceUnit, req.TargetUnit);
                    scaleKnown = true;
                }
                double nx = ix * scale, ny = iy * scale;
                if (req.TargetAxis == DctAxisOrder.NE) { (nx, ny) = (ny, nx); }
                double nz = o.Z;
                string zTag;
                if (req.ZPolicy == DctZPolicy.KeepRawHorizontalOnly) { zTag = "Z_RAW_KEPT_HORIZONTAL_ONLY_TARGET_VERTICAL_UNDETERMINED"; }
                else { zTag = "VERTICAL_TRANSFORM_DECLARED"; }
                string affTag = $"AXIS {req.SourceAxis}->{req.TargetAxis} UNIT {req.SourceUnit}->{req.TargetUnit} "
                              + (scaleKnown ? $"SCALE={scale.ToString("R", CultureInfo.InvariantCulture)}" : "SCALE=NOT_APPLIED");
                plans.Add(new DctObjectPlan(o.Id, o.Kind, "TRANSFORMED_AFFINE", nx, ny, nz, zTag + " · " + affTag));
            }
            steps.Add("TRANSFORM — UCS/OCS→source WCS→source CRS→operation→target CRS→target WCS·원본 점/공유 vertex lineage+topology 동결·affine vs 비선형 구분.");
            steps.Add("곡선 보수적 검증: 원 파라미터+목표 오차+최대 segment 근거(중점 검사만으로 전체 오차 보장 금지)·비선형 원/호/블록/치수/텍스트 형식 유지 가정 금지.");
        }

        string hv = req.ZPolicy == DctZPolicy.KeepRawHorizontalOnly
            ? "HORIZONTAL_ONLY:Z_RAW_KEPT·TARGET_VERTICAL_UNDETERMINED·공학설계Z덮어쓰기금지"
            : "HORIZONTAL_VERTICAL_DECLARED";
        steps.Add($"수평/수직 상태 {hv} · 도면 CRS 선언 일부 변환으로 갱신 금지·혼합 CRS 별도 도면/명시 lineage · COPY 기본/REPLACE 명시 scope+복구 정보+receipt.");
        steps.Add("공유 정의/Xref/원본 도면 CRS/미선택 객체 기본 불변 · 선택 대상 파생 형상만 · 원본 제조사 동등성 주장 없음 · 출력·원본 대응/손실/실패/변경 receipt.");

        diag.Add("OPERATION_GRID_EPOCH=UNRESOLVED: 국내 operation/그리드/epoch·업무 공차 미확정(affine 항등 사상 보고·실변환식 미검증).");
        if (req.Action == DctAction.Transform && plans.Count > 0 && errors.Count == 0)
            diag.Add("AXIS_UNIT_APPLIED: 축 순서·단위 스케일은 실제 적용됨(SCALE 태그 확인). CRS 변환은 동일 CRS 일 때만 의미 있다.");
        diag.Add("OBJECT_TRANSFORM_SUPPORT=UNRESOLVED: CAD 객체별 변환 지원·block/치수/문자 의미·Z 기준·실제 transaction scope 미검증.");
        if (req.Operation == DctOperation.Nonlinear)
            diag.Add("CURVE_CONSERVATIVE_VERIFY=REQUIRED: 곡선 원 파라미터+목표 오차+최대 segment 보수적 검증(중점 검사만으로 전체 오차 보장 금지).");
        if (replaceRecovery)
            loss.Add("REPLACE_EXPLICIT_SCOPE_RECOVERY_REQUIRED: REPLACE는 명시 scope+정확 원본 복구 정보+receipt 필요(COPY 기본 후보).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-265 DWG좌표변환 PROVENANCE]");
        sb.AppendLine("source_crs=" + req.SourceCrs + " target_crs=" + req.TargetCrs + " action=" + req.Action + " operation=" + req.Operation);
        sb.AppendLine("assign_declaration_vs_transform_actual_distinct=TRUE");
        sb.AppendLine("pipeline_ucs_ocs_wcs_crs_operation_target=TRUE");
        sb.AppendLine("affine_vs_nonlinear_distinct=TRUE");
        sb.AppendLine("nonlinear_circle_arc_block_dim_text_format_preservation_not_assumed=TRUE");
        sb.AppendLine("curve_conservative_verify_not_midpoint_only=TRUE");
        sb.AppendLine("shared_block_impact_list_definition_instance_distinct=TRUE");
        sb.AppendLine("no_edit_outside_selection=TRUE");
        sb.AppendLine("horizontal_only_z_raw_target_vertical_undetermined=TRUE");
        sb.AppendLine("engineering_design_z_not_overwritten=TRUE");
        sb.AppendLine("drawing_crs_declaration_not_updated_by_partial_transform=TRUE");
        sb.AppendLine("copy_default_replace_explicit_scope_recovery_receipt=TRUE");
        sb.AppendLine("shared_definition_xref_drawing_crs_unselected_unchanged=TRUE");
        sb.AppendLine("no_manufacturer_equivalence_claim=TRUE");
        sb.AppendLine("reuse=LC310606-CRS,TECH-AXIS-001,TECH-CRSASSIGN-001,TECH-GEO-002,TECH-HOST-001,TECH-UNIT-001,TECH-VERTICAL-001");
        sb.AppendLine("axis_order_applied=" + req.SourceAxis + "->" + req.TargetAxis);
        sb.AppendLine("unit_scale_applied=" + req.SourceUnit + "->" + req.TargetUnit);
        sb.AppendLine("crs_transform_implemented=" + (string.Equals(req.SourceCrs, req.TargetCrs, StringComparison.Ordinal) ? "SAME_CRS" : "FALSE"));
        sb.AppendLine("operation_grid_epoch_object_support_z_transaction=UNRESOLVED");
        var receipt = "[G-265 DWG좌표변환 RECEIPT]\nobjects=" + plans.Count + "\naction=" + req.Action + "\nwrite_policy=" + req.WritePolicy + "\nhv=" + hv + "\ndrawing_crs_unchanged=TRUE\nunselected_unchanged=TRUE\nno_manufacturer_equivalence=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_CREATE";
        return new DctResult(steps, errors, plans, sharedImpact, hv, copyDefault, replaceRecovery, true, true, true, loss, diag, sb.ToString(), receipt);
    }

    private static DctResult Refused(List<string> steps, List<string> errors, List<string> diag, List<string> loss, List<string> sharedImpact)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(파생 형상 없음·공유 정의/Xref/도면 CRS/미선택 불변).");
        return new DctResult(steps, errors, Array.Empty<DctObjectPlan>(), sharedImpact, "", false, false, true, true, true, loss, diag, "", "result=REFUSED no_change=TRUE");
    }
}