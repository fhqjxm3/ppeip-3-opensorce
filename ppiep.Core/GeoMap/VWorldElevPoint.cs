using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum VpeMode { DISPLAY, EDIT }

public enum VpeVerticalState { RESOLVED, DATUM_UNRESOLVED_RAW_ONLY, UNIT_UNRESOLVED_RAW_ONLY }

public sealed record VpePoint(string SampleId, double X, double Y, double? Elevation, string Datum, string Unit);

public sealed record VpeElevationResponse(string ProviderClaimed, string SnapshotId, string Datum, string Unit,
    IReadOnlyList<VpePoint> Points);

public sealed record VpeChangeSet(string TargetId, double PreviousZ, double NewZ, string Unit, string Datum);

public sealed record VpeRequest(
    double PointX, double PointY, string Crs,
    string TargetRevisionExpected, string TargetRevisionActual, string? TargetId, double? TargetPreviousZ,
    string TargetUnit, string ExpectedDatum, VpeElevationResponse? Response, string ExpectedProvider,
    VpeMode Mode, bool EditConsented, double Epsilon);

public sealed record VpeResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    double? RawElevation, double? NormalizedElevation, string DisplayText, string RawUnit, string TargetUnit,
    string Datum, VpeVerticalState VerticalState, bool VerticalGatePassed, VpeChangeSet? ChangeSet,
    bool ZeroAndNegativePreserved, bool DisplayEditSeparated, bool TargetOnlyWriteScope,
    bool RealProviderCallMade, string CommitState, string Manifest, string Provenance, string Receipt,
    IReadOnlyList<VwgResidual> Residuals, IReadOnlyList<VwgLoss> Losses);

public static class ProviderElevationPointEngine
{
    public static VpeResult Run(VpeRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var residuals = new List<VwgResidual>();
        var losses = new List<VwgLoss>();

        if (string.IsNullOrWhiteSpace(req.Crs)) errors.Add("CRS_UNRESOLVED: 점 CRS 미확인.");
        if (string.IsNullOrWhiteSpace(req.TargetUnit)) errors.Add("UNIT_UNSPECIFIED: 목표 단위 미명시.");
        if (string.IsNullOrWhiteSpace(req.ExpectedDatum)) errors.Add("DATUM_UNRESOLVED: 기대 수직기준 미확인.");
        if (req.Mode == VpeMode.EDIT)
        {
            if (string.IsNullOrWhiteSpace(req.TargetRevisionExpected) || req.TargetRevisionActual != req.TargetRevisionExpected)
                errors.Add($"STALE: 소비자 target revision '{req.TargetRevisionActual}' ≠ '{req.TargetRevisionExpected}'.");
            if (string.IsNullOrWhiteSpace(req.TargetId))
                errors.Add("TARGET_UNSPECIFIED: EDIT 모드인데 쓰기 대상이 없음.");
        }
        if (req.Response == null)
            errors.Add("NO_PROVIDER_RESPONSE: 공급자 스냅샷 미주입 — 실호출하지 않음(값 날조 금지).");
        if (errors.Count > 0) return Refused(errors);

        var resp = req.Response!;
        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-6;

        if (!string.Equals(resp.ProviderClaimed, req.ExpectedProvider, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"PROVIDER_MISMATCH: 응답 '{resp.ProviderClaimed}' ≠ 기대 '{req.ExpectedProvider}' — 브랜드≠정체성.");
            return Refused(errors);
        }

        steps.Add("선택점 (" + G(req.PointX) + "," + G(req.PointY) + ") · CRS " + req.Crs + " · 스냅샷 " + resp.SnapshotId +
                  " 고정 — 원시값과 정규화값을 별도 필드로 기록.");
        steps.Add(req.Mode == VpeMode.DISPLAY
            ? "모드 DISPLAY: 표시 문자열만 만들고 CAD Z 쓰기 계획·ChangeSet은 만들지 않는다."
            : "모드 EDIT: 수직기준 게이트(TECH-VERTICAL-001)를 통과할 때만 대상 1개 ChangeSet 생성.");

        var hit = resp.Points?.FirstOrDefault(p =>
            Math.Abs(p.X - req.PointX) <= eps && Math.Abs(p.Y - req.PointY) <= eps);
        if (hit == null)
        {
            errors.Add("ANCHOR_NO_RESPONSE: 선택점과 일치하는 표고 표본 없음 — 추정·보간 금지.");
            return Refused(errors);
        }
        if (hit.Elevation == null)
        {
            residuals.Add(new VwgResidual("ELEVATION_NULL", hit.SampleId, "공급자 null(실패) — 0 대체 금지, 정규화 없음"));
            losses.Add(new VwgLoss(hit.SampleId, "NO_VALUE", "표고 값 없음 — 표시·ChangeSet 생성 안 함"));
        }

        bool datumOk = string.Equals(hit.Datum, req.ExpectedDatum, StringComparison.OrdinalIgnoreCase)
            && string.Equals(resp.Datum, req.ExpectedDatum, StringComparison.OrdinalIgnoreCase);
        bool unitOk = string.Equals(hit.Unit, req.TargetUnit, StringComparison.OrdinalIgnoreCase)
            && string.Equals(resp.Unit, req.TargetUnit, StringComparison.OrdinalIgnoreCase);
        var vertical = hit.Elevation == null
            ? VpeVerticalState.DATUM_UNRESOLVED_RAW_ONLY
            : !datumOk ? VpeVerticalState.DATUM_UNRESOLVED_RAW_ONLY
            : !unitOk ? VpeVerticalState.UNIT_UNRESOLVED_RAW_ONLY
            : VpeVerticalState.RESOLVED;

        if (!datumOk)
            residuals.Add(new VwgResidual("DATUM_MISMATCH_RAW_ONLY", hit.SampleId,
                "표본 datum '" + hit.Datum + "' / 스냅샷 '" + resp.Datum + "' ≠ 기대 '" + req.ExpectedDatum +
                "' — 원시 참조만 유지, 정규화·쓰기 금지"));
        if (datumOk && !unitOk)
            residuals.Add(new VwgResidual("UNIT_MISMATCH_RAW_ONLY", hit.SampleId,
                "표본 단위 '" + hit.Unit + "' ≠ 목표 '" + req.TargetUnit + "' — 변환 계수 미검증, 원시 참조만 유지"));

        bool gate = vertical == VpeVerticalState.RESOLVED;
        double? raw = hit.Elevation;
        double? normalized = gate ? raw : null;

        bool zeroNegPreserved = raw == null || (normalized == null || normalized == raw);
        if (raw == 0) residuals.Add(new VwgResidual("ZERO_PRESERVED", hit.SampleId, "표고 0을 결측으로 바꾸지 않고 그대로 보존"));
        if (raw < 0) residuals.Add(new VwgResidual("NEGATIVE_PRESERVED", hit.SampleId, "음수 표고를 0으로 올리지 않고 그대로 보존"));

        string display = raw == null ? "NULL" : raw.Value.ToString("G15", CultureInfo.InvariantCulture);

        VpeChangeSet? change = null;
        bool editReady = req.Mode == VpeMode.EDIT && req.EditConsented && gate && raw != null;
        if (editReady)
        {
            if (req.TargetPreviousZ == null)
                residuals.Add(new VwgResidual("PREVIOUS_Z_UNKNOWN", req.TargetId!,
                    "대상 기존 Z 미확인 — ChangeSet.previous_z는 NOT_KNOWN으로 두고 readback으로 확인해야 함"));
            change = new VpeChangeSet(req.TargetId!, req.TargetPreviousZ ?? double.NaN, raw!.Value,
                req.TargetUnit, req.ExpectedDatum);
            steps.Add("ChangeSet 생성: 대상 " + req.TargetId + " 의 Z만 " + G(raw.Value) + " " + req.TargetUnit + " 로 변경 계획(다른 대상·형상 불변).");
        }
        else if (req.Mode == VpeMode.EDIT && !gate)
            residuals.Add(new VwgResidual("EDIT_BLOCKED_VERTICAL_GATE", req.TargetId ?? "NONE",
                "수직기준 미확정 — TECH-VERTICAL-001 통과 전 쓰기 금지(ChangeSet 없음)"));
        else if (req.Mode == VpeMode.EDIT && !req.EditConsented)
            residuals.Add(new VwgResidual("EDIT_BLOCKED_NO_CONSENT", req.TargetId ?? "NONE",
                "동의 없음 — ChangeSet 없이 계획만"));

        losses.Add(new VwgLoss(resp.SnapshotId, "NO_REAL_CALL", "공급자 실호출 없음(스냅샷 주입만) — 실제 표고 미검증"));
        losses.Add(new VwgLoss(resp.SnapshotId, "VWORLD3D_BASIS_UNCONFIRMED",
            "실제 VWorld 3D 표고 기준·이용 권리 미확보 — 정확도 주장 없음"));
        if (req.Mode == VpeMode.DISPLAY)
            losses.Add(new VwgLoss(req.TargetId ?? "NONE", "DISPLAY_ONLY_NO_WRITE", "DISPLAY 모드 — CAD Z 갱신 계획 없음"));
        if (req.Mode == VpeMode.EDIT)
            losses.Add(new VwgLoss(req.TargetId ?? "NONE", "CAD_Z_UPDATE_SEPARATE",
                "CAD Z 갱신은 ChangeSet 별도 단계 — 실제 쓰기·readback NOT_RUN"));

        residuals.Add(new VwgResidual("VERTICAL_GATE_" + vertical, resp.SnapshotId,
            gate ? "datum·단위 확정 — 정규화 허용" : "미확정 — 원시 참조만 유지"));
        residuals.Add(new VwgResidual("DISPLAY_EDIT_SEPARATED", resp.SnapshotId,
            "표시 문자열 " + (req.Mode == VpeMode.DISPLAY ? "생성 · 쓰기 없음" : "과 ChangeSet 분리")));

        string commitState = change != null ? "NOT_APPLIED(changeset only)"
            : req.Mode == VpeMode.DISPLAY ? "DISPLAY_ONLY(no write)" : "NOT_APPLIED(no changeset)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-267 VWELEV PROVENANCE]");
        prov.AppendLine("raw_and_normalized_recorded_separately=TRUE");
        prov.AppendLine("datum_or_unit_unresolved_keeps_raw_only=TRUE");
        prov.AppendLine("zero_and_negative_preserved=TRUE");
        prov.AppendLine("vertical_gate_before_write=TRUE");
        prov.AppendLine("display_and_edit_separated=TRUE");
        prov.AppendLine("target_only_write_scope=TRUE");
        prov.AppendLine("cad_z_update_is_separate_step=TRUE");
        prov.AppendLine("real_provider_call_made=FALSE");
        prov.AppendLine("vworld3d_basis_unconfirmed=TRUE");
        prov.AppendLine("write_scope=SELECTED_POINT_Z_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-VERTICAL-001|G06-T06|G06-T07|T-11|T-17");

        var manifest = "[VWELEV MANIFEST]\npoint=(" + G(req.PointX) + "," + G(req.PointY) + ")" +
            "\ncrs=" + req.Crs + "\nmode=" + req.Mode +
            "\nsnapshot=" + resp.SnapshotId + "\nprovider=" + resp.ProviderClaimed +
            "\nsnapshot_datum=" + resp.Datum + "\nsnapshot_unit=" + resp.Unit +
            "\nsample=" + hit.SampleId + "\nsample_datum=" + hit.Datum + "\nsample_unit=" + hit.Unit +
            "\nexpected_datum=" + req.ExpectedDatum + "\ntarget_unit=" + req.TargetUnit +
            "\ntarget=" + (req.TargetId ?? "NONE") + "\nraw=" + (raw?.ToString("G15", CultureInfo.InvariantCulture) ?? "NULL") +
            "\nnormalized=" + (normalized?.ToString("G15", CultureInfo.InvariantCulture) ?? "NULL") +
            "\nvertical_state=" + vertical + "\ngate=" + gate +
            "\nchangeset=" + (change == null ? "NONE" : "ONE") +
            "\ncommit_state=" + commitState;

        var receipt = "[G-267 VWELEV RECEIPT]\npoint=(" + G(req.PointX) + "," + G(req.PointY) + ")" +
            "\nmode=" + req.Mode + "\nraw=" + (raw?.ToString("G15", CultureInfo.InvariantCulture) ?? "NULL") +
            "\nnormalized=" + (normalized?.ToString("G15", CultureInfo.InvariantCulture) ?? "NULL") +
            "\nvertical_gate=" + gate +
            "\nchangesets=" + (change == null ? 0 : 1) +
            "\nwrite_scope=SELECTED_POINT_Z_ONLY" +
            "\nother_objects_modified=FALSE\ngeometry_modified=FALSE" +
            "\nreal_provider_call_made=FALSE" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_Z_AND_RESTORE_PREVIOUS_BY_RECEIPT";

        return new VpeResult(steps, errors, raw, normalized, display, hit.Unit, req.TargetUnit,
            hit.Datum, vertical, gate, change, zeroNegPreserved,
            true, true, false, commitState, manifest, prov.ToString(), receipt, residuals, losses);
    }

    private static string G(double v) => v.ToString("G9", CultureInfo.InvariantCulture);

    private static VpeResult Refused(List<string> errors) =>
        new(new List<string>(), errors, null, null, "", "", "", "", VpeVerticalState.DATUM_UNRESOLVED_RAW_ONLY,
            false, null, true, true, true, false, "REFUSED", "", "result=REFUSED no_change=TRUE", "",
            new List<VwgResidual>(), new List<VwgLoss>());
}