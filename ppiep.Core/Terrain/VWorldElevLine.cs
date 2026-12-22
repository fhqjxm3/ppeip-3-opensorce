using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum VwlCurveKind { POLYLINE_3D, POLYLINE_2D, LINE, ARC, SPLINE }

public enum VwlSampleMode { VERTEX_ONLY, CONTINUOUS_TERRAIN }

public enum VwlCurvePolicy { BLOCK, RECORD_LOSS }

public enum VwlMissingPolicy { SKIP, BLOCK_ALL }

public enum VwlVertexStatus
{
    PLANNED,
    SKIPPED_NO_RESPONSE,
    SKIPPED_NULL_ELEVATION,
    HELD_CURVE_CONSTRAINT,
    HELD_PARTIAL_BLOCKED
}

public sealed record VwlVertex(string VertexId, double X, double Y, double? ExistingZ, double Bulge);

public sealed record VwlVertexPlan(string VertexId, int Order, VwlVertexStatus Status,
    double X, double Y, double? RawZ, double? DerivedZ, double? PreviousZ, string Detail);

public sealed record VwlRequest(string RevisionExpected, string RevisionActual,
    VwlCurveKind CurveKind, IReadOnlyList<VwlVertex> Vertices, VwlSampleMode SampleMode,
    VwlCurvePolicy CurvePolicy, VwlMissingPolicy MissingPolicy,
    VwgProviderResponse? Response, string ExpectedProvider, string ExpectedDatum,
    string Crs, string Unit, bool EditConsented, double Epsilon);

public sealed record VwlResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<VwlVertexPlan> Plans,
    IReadOnlyList<VwgResidual> Residuals, IReadOnlyList<VwgLoss> Losses,
    int VertexCount, int PlannedCount, int MissingCount, int HeldCount,
    bool XyOrderPreserved, bool MissingNotFilled, bool CurveConstraintDiagnosed,
    bool VertexVsContinuousSeparated, bool ShapeLossRecorded, bool DatumHeld,
    bool Partial, bool CompleteResult, bool RealProviderCallMade,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class VWorldElevLineEngine
{
    public static VwlResult Run(VwlRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var plans = new List<VwlVertexPlan>();
        var residuals = new List<VwgResidual>();
        var losses = new List<VwgLoss>();

        if (req.Vertices == null || req.Vertices.Count == 0)
        {
            errors.Add("VERTEX_LIST_EMPTY: 정점이 없음 — Z 계획을 만들 수 없음.");
            return Refused(errors);
        }
        if (string.IsNullOrWhiteSpace(req.RevisionExpected) || req.RevisionActual != req.RevisionExpected)
            errors.Add($"STALE: 개체 revision '{req.RevisionActual}' ≠ '{req.RevisionExpected}'.");
        if (req.Vertices.GroupBy(v => v.VertexId).Any(g => g.Count() > 1))
            errors.Add("VERTEX_ID_DUPLICATE: 정점 ID가 중복 — 순서·대응을 확정할 수 없음.");
        if (string.IsNullOrWhiteSpace(req.Unit)) errors.Add("UNIT_UNSPECIFIED: Z 단위 미명시.");
        if (string.IsNullOrWhiteSpace(req.Crs)) errors.Add("CRS_UNRESOLVED: CRS 미확인.");
        if (string.IsNullOrWhiteSpace(req.ExpectedDatum)) errors.Add("DATUM_UNRESOLVED: 기대 수직기준 미확인.");
        if (req.Response == null)
            errors.Add("NO_PROVIDER_RESPONSE: 공급자 응답 미주입 — 실호출하지 않음(값 날조 금지).");
        if (errors.Count > 0) return Refused(errors);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-6;
        var resp = req.Response!;

        if (!string.Equals(resp.ProviderClaimed, req.ExpectedProvider, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"PROVIDER_MISMATCH: 응답 '{resp.ProviderClaimed}' ≠ 기대 '{req.ExpectedProvider}' — 브랜드≠정체성.");
            return Refused(errors);
        }

        steps.Add("개체 종류 " + req.CurveKind + " · 정점 " + req.Vertices.Count + "개 — 정점 ID/XY/순서를 원본 그대로 기록(XY·순서는 쓰기 범위 아님).");

        bool curveConstrained = false;
        string constraintKind = "";
        if (req.CurveKind == VwlCurveKind.ARC)
        { curveConstrained = true; constraintKind = "ARC_NOT_PLANAR_CONVERSION_LOSS"; }
        else if (req.CurveKind == VwlCurveKind.SPLINE)
        { curveConstrained = true; constraintKind = "SPLINE_CONTROL_POINTS_NOT_VERTICES"; }
        else if (req.CurveKind == VwlCurveKind.POLYLINE_2D && req.Vertices.Any(v => Math.Abs(v.Bulge) > eps))
        { curveConstrained = true; constraintKind = "BULGE_NOT_REPRESENTABLE_IN_3D"; }
        else if (req.CurveKind == VwlCurveKind.POLYLINE_2D)
        { curveConstrained = true; constraintKind = "PLANAR_POLYLINE_Z_CONVERSION_LOSS"; }

        bool blockByCurve = curveConstrained && req.CurvePolicy == VwlCurvePolicy.BLOCK;
        if (curveConstrained)
        {
            if (blockByCurve)
                errors.Add(constraintKind + ": 곡선 형식 제약으로 Z 입력 차단(비평면 결과 지원 안 함).");
            else
            {
                losses.Add(new VwgLoss(req.CurveKind.ToString(), constraintKind,
                    "형상 변환 손실 후보 — 정점 Z 계획과 별도로 기록(형상은 변환하지 않음)"));
                residuals.Add(new VwgResidual("CURVE_CONSTRAINT_DIAGNOSED", req.CurveKind.ToString(), constraintKind));
            }
        }

        if (req.SampleMode == VwlSampleMode.CONTINUOUS_TERRAIN)
            residuals.Add(new VwgResidual("CONTINUOUS_TERRAIN_NOT_AVAILABLE", "#" + req.RevisionActual,
                "연속 지형 투영 응답 미제공 — 정점 표본으로 자동 대체하지 않음(모드 분리 유지)"));
        else
            residuals.Add(new VwgResidual("VERTEX_SAMPLING_ONLY", "#" + req.RevisionActual,
                "정점별 표본만 사용 — 중간 지형 추종은 별도 모드"));

        if (blockByCurve) return Refused(errors);

        bool staleDatum = !string.Equals(resp.Datum, req.ExpectedDatum, StringComparison.OrdinalIgnoreCase);

        int order = 0;
        foreach (var v in req.Vertices)
        {
            var hit = resp.Points.FirstOrDefault(p =>
                Math.Abs(p.RequestedX - v.X) <= eps && Math.Abs(p.RequestedY - v.Y) <= eps);

            if (staleDatum)
            {
                plans.Add(new VwlVertexPlan(v.VertexId, order++, VwlVertexStatus.HELD_PARTIAL_BLOCKED,
                    v.X, v.Y, null, null, v.ExistingZ,
                    "응답 datum '" + resp.Datum + "' ≠ 기대 '" + req.ExpectedDatum + "' — Z 반영 보류"));
                continue;
            }
            if (hit == null)
            {
                plans.Add(new VwlVertexPlan(v.VertexId, order++, VwlVertexStatus.SKIPPED_NO_RESPONSE,
                    v.X, v.Y, null, null, v.ExistingZ, "해당 정점 응답 없음 — 결측(0/평균 대체 금지)"));
                continue;
            }
            if (hit.Elevation == null)
            {
                plans.Add(new VwlVertexPlan(v.VertexId, order++, VwlVertexStatus.SKIPPED_NULL_ELEVATION,
                    v.X, v.Y, null, null, v.ExistingZ, "공급자 null(실패) — 결측(0 대체 금지)"));
                continue;
            }
            double raw = hit.Elevation!.Value;
            plans.Add(new VwlVertexPlan(v.VertexId, order++, VwlVertexStatus.PLANNED,
                v.X, v.Y, raw, raw, v.ExistingZ, "Z 변경 계획(원본 XY·순서 유지)"));
        }

        int missing = plans.Count(p => p.Status == VwlVertexStatus.SKIPPED_NO_RESPONSE
            || p.Status == VwlVertexStatus.SKIPPED_NULL_ELEVATION);
        if (staleDatum) residuals.Add(new VwgResidual("DATUM_MISMATCH_HELD", "#" + req.RevisionActual,
            "응답 datum '" + resp.Datum + "' ≠ 기대 '" + req.ExpectedDatum + "' — 전 정점 Z 반영 보류"));

        bool blockedByMissing = req.MissingPolicy == VwlMissingPolicy.BLOCK_ALL && missing > 0;
        if (blockedByMissing)
        {
            plans.Clear();
            order = 0;
            foreach (var v in req.Vertices)
                plans.Add(new VwlVertexPlan(v.VertexId, order++, VwlVertexStatus.HELD_PARTIAL_BLOCKED,
                    v.X, v.Y, null, null, v.ExistingZ,
                    "결측 " + missing + "건 — BLOCK_ALL 방침으로 전체 Z 계획 보류"));
            residuals.Add(new VwgResidual("PARTIAL_BLOCKED_BY_POLICY", "#" + req.RevisionActual,
                "결측 " + missing + "건 · 방침 BLOCK_ALL — 부분 적용하지 않음"));
        }
        else if (missing > 0)
        {
            residuals.Add(new VwgResidual("MISSING_VERTICES_SKIPPED", "#" + req.RevisionActual,
                "결측 " + missing + "건 — 자동 채움 없이 해당 정점만 보류"));
        }

        int planned = plans.Count(p => p.Status == VwlVertexStatus.PLANNED);
        int held = plans.Count(p => p.Status == VwlVertexStatus.HELD_PARTIAL_BLOCKED || p.Status == VwlVertexStatus.HELD_CURVE_CONSTRAINT);
        bool xyOrder = plans.Count == req.Vertices.Count
            && plans.Select((p, i) => p.Order == i).All(b => b)
            && plans.Zip(req.Vertices, (p, v) => p.VertexId == v.VertexId
                && Math.Abs(p.X - v.X) <= 0 && Math.Abs(p.Y - v.Y) <= 0).All(b => b);
        bool missingNotFilled = plans.All(p => p.Status == VwlVertexStatus.PLANNED || p.DerivedZ == null);
        bool partial = planned > 0 && planned < req.Vertices.Count;
        bool complete = !staleDatum && !blockedByMissing && planned == req.Vertices.Count;

        losses.Add(new VwgLoss("#" + req.RevisionActual, "NO_REAL_CALL", "공급자 실호출 없음(응답 주입만) — 실제 고도 미검증"));
        losses.Add(new VwgLoss("#" + req.RevisionActual, "PLAN_NOT_WRITE", "정점 Z 계획만 생성 — 실제 Z 쓰기·readback NOT_RUN"));
        losses.Add(new VwgLoss("#" + req.RevisionActual, "XY_AND_SHAPE_KEPT", "XY·순서·형상은 변환하지 않음(형상 변환 손실은 후보로만 기록)"));
        if (partial)
            losses.Add(new VwgLoss("#" + req.RevisionActual, "PARTIAL_NOT_WHOLE",
                "정점 " + req.Vertices.Count + " 중 계획 " + planned + "건 — 부분 결과를 전체로 표기하지 않음"));

        residuals.Add(new VwgResidual("XY_ORDER_PRESERVED", "#" + req.RevisionActual,
            "정점 " + plans.Count + "개의 XY·순서를 원본과 동일하게 승계"));
        residuals.Add(new VwgResidual("NO_AUTO_FILL", "#" + req.RevisionActual, "결측 자동 0/평균 채움 금지 확인"));
        if (req.SampleMode == VwlSampleMode.VERTEX_ONLY)
            residuals.Add(new VwgResidual("SAMPLE_MODE_SEPARATED", "#" + req.RevisionActual,
                "VERTEX_ONLY — 연속 지형 투영과 분리"));

        if (!req.EditConsented)
            residuals.Add(new VwgResidual("CONSENT_REQUIRED", "#" + req.RevisionActual,
                "정점 Z 편집 동의(EditConsented) 없음 — Z 계획 미승인(DRAFT_ONLY)"));

        string commitState = planned == 0 ? "NOT_APPLIED(no planned vertex)"
            : req.EditConsented ? "NOT_APPLIED(vertex z plan only)"
            : "DRAFT_ONLY(CONSENT_REQUIRED: Z 편집 동의 없음)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-268 VWELEVLINE PROVENANCE]");
        prov.AppendLine("xy_and_order_preserved=TRUE");
        prov.AppendLine("curve_constraint_diagnosed=TRUE");
        prov.AppendLine("vertex_sampling_and_continuous_terrain_separate=TRUE");
        prov.AppendLine("missing_values_not_filled=TRUE");
        prov.AppendLine("shape_conversion_loss_recorded_separately=TRUE");
        prov.AppendLine("selected_vertex_z_only=TRUE");
        prov.AppendLine("datum_mismatch_holds_update=TRUE");
        prov.AppendLine("real_provider_call_made=FALSE");
        prov.AppendLine("write_scope=SELECTED_VERTEX_Z_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-VERTICAL-001|G03-T01|G06-T06|G06-T07|TER-T06");

        var manifest = "[VWELEVLINE MANIFEST]\nrevision=" + req.RevisionActual +
            "\ncurve_kind=" + req.CurveKind + "\nvertices=" + req.Vertices.Count +
            "\nsample_mode=" + req.SampleMode + "\ncurve_policy=" + req.CurvePolicy +
            "\nmissing_policy=" + req.MissingPolicy +
            "\nresponse_datum=" + resp.Datum + "\nexpected_datum=" + req.ExpectedDatum +
            "\ncrs=" + req.Crs + "\nunit=" + req.Unit +
            "\nplanned=" + planned + "\nmissing=" + missing + "\nheld=" + held +
            "\ndatum_held=" + staleDatum + "\ncurve_constraint=" + (curveConstrained ? constraintKind : "NONE") +
            "\ncomplete=" + complete + "\ncommit_state=" + commitState;

        var receipt = "[G-268 VWELEVLINE RECEIPT]\nrevision=" + req.RevisionActual +
            "\nedit_consented=" + (req.EditConsented ? "TRUE" : "FALSE") +
            "\nvertices=" + req.Vertices.Count + "\nz_writes_planned=" + (req.EditConsented ? planned : 0) + "\nz_writes_applied=0" +
            "\nmissing=" + missing + "\nxy_modified=FALSE\norder_modified=FALSE\nshape_modified=FALSE" +
            "\ndatum_held=" + staleDatum + "\nreal_provider_call_made=FALSE" +
            "\nwrite_scope=SELECTED_VERTEX_Z_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_VERTEX_Z_AND_RESTORE_PREVIOUS_BY_RECEIPT";

        return new VwlResult(steps, errors, plans, residuals, losses,
            req.Vertices.Count, planned, missing, held,
            xyOrder, missingNotFilled, curveConstrained,
            req.SampleMode == VwlSampleMode.VERTEX_ONLY, curveConstrained, staleDatum,
            partial, complete, false,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static string G(double v) => v.ToString("G9", CultureInfo.InvariantCulture);

    private static VwlResult Refused(List<string> errors) =>
        new(new List<string>(), errors, new List<VwlVertexPlan>(), new List<VwgResidual>(), new List<VwgLoss>(),
            0, 0, 0, 0, false, true, false, false, false, false, false, false, false,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}