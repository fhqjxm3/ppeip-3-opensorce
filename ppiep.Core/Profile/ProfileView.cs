using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum PvwField { GROUND_ELEV, INVERT_ELEV }

public enum PvwMode { DRAFT, EDIT, VIEW, PUBLISH }

public enum PvwAutoSave { UNKNOWN, ON, OFF }

public enum PvwEditState
{
    DRAFT_EDIT,
    PLANNED_WRITE,
    SKIPPED_NON_TARGET,
    SKIPPED_CONFLICT
}

public sealed record PvwDelta(PvwField Field, string StationId, double PhysicalDelta, string Unit, string BasedOnRevision);

public sealed record PvwEdit(PvwField Field, string StationId, double PhysicalDelta, string Unit,
    PvwEditState State, string Detail);

public sealed record PvwRequest(
    string SnapshotId, string SnapshotRevision, string TargetRevision,
    PvwMode Mode, PvwField? TargetField, IReadOnlyList<PvwDelta> Deltas,
    bool DraftDirty, PvwAutoSave AutoSave, bool ZoomChanged, bool LabelChanged,
    string Unit, bool EditConsented);

public sealed record PvwResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<PvwEdit> Edits,
    int DraftCount, int PlannedCount, int SkippedCount,
    bool DraftOnlyInOff, bool TargetFieldOnly, bool ModeSwitchNoFlush, bool DirtyDraftCarried,
    bool ViewOpsNoExcelWrite, bool AutoSaveObservedNotPromised, bool ConflictDetected,
    string CommitState, string DraftReceipt, string SaveReceipt, string RefreshReceipt,
    string Manifest, string Provenance, string Receipt,
    IReadOnlyList<VwgResidual> Residuals, IReadOnlyList<VwgLoss> Losses);

public static class ProfileViewEngine
{
    public static PvwResult Run(PvwRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var edits = new List<PvwEdit>();
        var residuals = new List<VwgResidual>();
        var losses = new List<VwgLoss>();

        if (string.IsNullOrWhiteSpace(req.SnapshotId)) errors.Add("SNAPSHOT_UNRESOLVED: 결속된 Excel 스냅샷 미확인.");
        if (string.IsNullOrWhiteSpace(req.Unit)) errors.Add("UNIT_UNSPECIFIED: 변화량 단위 미명시(TECH-UNIT-001).");
        if (req.Mode == PvwMode.EDIT && req.TargetField == null)
            errors.Add("TARGET_FIELD_UNSPECIFIED: ON(EDIT) 모드인데 대상 필드(지반고/관저고) 미명시.");
        if (errors.Count > 0) return Refused(errors);

        bool writeMode = req.Mode == PvwMode.EDIT;
        bool revisionConflict = !string.IsNullOrWhiteSpace(req.TargetRevision)
            && !string.Equals(req.SnapshotRevision, req.TargetRevision, StringComparison.Ordinal);

        steps.Add("스냅샷 " + req.SnapshotId + " (rev " + req.SnapshotRevision + ") 결속 · 모드 " + req.Mode +
                  " · 대상 필드 " + (req.TargetField?.ToString() ?? "NONE") + " · 단위 " + req.Unit + ".");
        steps.Add(req.Mode == PvwMode.DRAFT
            ? "OFF(DRAFT): delta는 draft에만 반영 — Excel 셀/파일 쓰기 계획 없음."
            : req.Mode == PvwMode.EDIT
                ? "ON(EDIT): 대상 필드만 revision-bound 변경 계획 — 다른 필드는 계획에서 제외."
                : req.Mode + ": 화면 표시 전용 — Excel 쓰기 없음(줌·라벨 변경 포함).");

        if (revisionConflict)
        {
            errors.Add($"REVISION_CONFLICT: 스냅샷 rev '{req.SnapshotRevision}' ≠ 대상 rev '{req.TargetRevision}' — 변경 계획 없음(충돌 병합 필요).");
            return Refused(errors);
        }

        var deltas = req.Deltas ?? new List<PvwDelta>();
        foreach (var d in deltas)
        {
            if (!string.Equals(d.Unit, req.Unit, StringComparison.OrdinalIgnoreCase))
            {
                residuals.Add(new VwgResidual("DELTA_UNIT_MISMATCH", d.StationId,
                    "delta 단위 '" + d.Unit + "' ≠ 선언 단위 '" + req.Unit + "' — 변환 계수 미검증으로 계획 제외"));
                edits.Add(new PvwEdit(d.Field, d.StationId, d.PhysicalDelta, d.Unit, PvwEditState.SKIPPED_CONFLICT,
                    "단위 불일치 — 계획 제외"));
                continue;
            }
            if (!string.IsNullOrWhiteSpace(d.BasedOnRevision)
                && !string.Equals(d.BasedOnRevision, req.SnapshotRevision, StringComparison.Ordinal))
            {
                residuals.Add(new VwgResidual("DELTA_REVISION_CONFLICT", d.StationId,
                    "delta 근거 rev '" + d.BasedOnRevision + "' ≠ 스냅샷 '" + req.SnapshotRevision + "' — 계획 제외"));
                edits.Add(new PvwEdit(d.Field, d.StationId, d.PhysicalDelta, d.Unit, PvwEditState.SKIPPED_CONFLICT,
                    "delta 근거 revision 불일치"));
                continue;
            }
            if (req.Mode == PvwMode.DRAFT)
            {
                edits.Add(new PvwEdit(d.Field, d.StationId, d.PhysicalDelta, d.Unit, PvwEditState.DRAFT_EDIT,
                    "draft에만 반영 — Excel 영속 없음"));
                continue;
            }
            if (!writeMode)
            {
                edits.Add(new PvwEdit(d.Field, d.StationId, d.PhysicalDelta, d.Unit, PvwEditState.SKIPPED_NON_TARGET,
                    req.Mode + " 모드 — 편집 자체가 없음"));
                continue;
            }
            if (!req.EditConsented)
            {
                edits.Add(new PvwEdit(d.Field, d.StationId, d.PhysicalDelta, d.Unit, PvwEditState.SKIPPED_CONFLICT,
                    "CONSENT_REQUIRED: 편집 동의 없음 — 계획 보류"));
                continue;
            }
            if (req.TargetField != null && d.Field != req.TargetField.Value)
            {
                edits.Add(new PvwEdit(d.Field, d.StationId, d.PhysicalDelta, d.Unit, PvwEditState.SKIPPED_NON_TARGET,
                    "대상 필드(" + req.TargetField + ") 아님 — 계획 제외"));
                continue;
            }
            edits.Add(new PvwEdit(d.Field, d.StationId, d.PhysicalDelta, d.Unit, PvwEditState.PLANNED_WRITE,
                "대상 필드 revision-bound 변경 계획"));
        }

        int draftCount = edits.Count(e => e.State == PvwEditState.DRAFT_EDIT);
        int planned = edits.Count(e => e.State == PvwEditState.PLANNED_WRITE);
        int skipped = edits.Count - draftCount - planned;
        if (writeMode && !req.EditConsented)
            residuals.Add(new VwgResidual("CONSENT_REQUIRED", req.SnapshotId,
                "EDIT 모드이나 EditConsented(편집 동의) 없음 — Excel 쓰기 계획 0건(CONSENT_REQUIRED)"));

        bool dirtyCarried = req.DraftDirty && !writeMode;
        if (dirtyCarried)
            residuals.Add(new VwgResidual("DIRTY_DRAFT_NOT_FLUSHED", req.SnapshotId,
                "모드 " + req.Mode + " 전환에서 dirty draft " + draftCount + "건을 자동 저장하지 않고 이월"));

        bool viewOps = req.ZoomChanged || req.LabelChanged;
        if (viewOps)
            residuals.Add(new VwgResidual("VIEW_OPS_NO_EXCEL_WRITE", req.SnapshotId,
                "줌 " + req.ZoomChanged + " · 라벨 " + req.LabelChanged + " — 화면만 갱신, Excel 쓰기 0"));

        if (req.AutoSave == PvwAutoSave.UNKNOWN)
            residuals.Add(new VwgResidual("AUTOSAVE_STATE_UNKNOWN", req.SnapshotId,
                "호스트 AutoSave 상태 미확인 — 비활성 보장 없음(AUTOSAVE_UNKNOWN)"));

        losses.Add(new VwgLoss(req.SnapshotId, "OFF_CELL_EFFECT_UNKNOWN",
            "원제품 OFF 모드의 실제 셀/파일 변경·조정량 단위 UNKNOWN — draft를 영속으로 주장하지 않음"));
        losses.Add(new VwgLoss(req.SnapshotId, "HOST_WRITE_NOT_VERIFIED",
            "Excel 쓰기·readback NOT_RUN — 계획만"));
        if (req.AutoSave != PvwAutoSave.OFF)
            losses.Add(new VwgLoss(req.SnapshotId, "AUTOSAVE_NOT_DISABLED",
                "AutoSave " + req.AutoSave + " — 저장 시점을 보장하지 않음(관측만)"));

        string commitState = planned > 0 ? "NOT_APPLIED(revision-bound plan only)"
            : writeMode && !req.EditConsented ? "DRAFT_ONLY(CONSENT_REQUIRED: 편집 동의 없음)"
            : draftCount > 0 ? "DRAFT_ONLY(no persistence)" : "NOT_APPLIED(no edit)";

        var draftReceipt = "[G-073 DRAFT RECEIPT]\nmode=" + req.Mode + "\ndraft_edits=" + draftCount +
            "\nexcel_writes=0\ndraft_dirty_before=" + req.DraftDirty +
            "\ndraft_carried_over=" + (dirtyCarried ? draftCount : 0);
        var saveReceipt = planned > 0
            ? "[G-073 SAVE RECEIPT]\ntarget_field=" + req.TargetField + "\nplanned_writes=" + planned +
              "\nwrite_scope=TARGET_FIELD_ONLY\nbased_on_revision=" + req.SnapshotRevision +
              "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN"
            : "[G-073 SAVE RECEIPT]\nplanned_writes=0\n(excel 쓰기 계획 없음)";
        var refreshReceipt = "[G-073 REFRESH RECEIPT]\nview_refresh=" + (viewOps || req.Mode != PvwMode.DRAFT) +
            "\nzoom_changed=" + req.ZoomChanged + "\nlabel_changed=" + req.LabelChanged +
            "\nexcel_writes_from_view=0";

        var prov = new StringBuilder();
        prov.AppendLine("[G-073 PROFILEVIEW PROVENANCE]");
        prov.AppendLine("off_edits_draft_only=TRUE");
        prov.AppendLine("on_only_target_field=TRUE");
        prov.AppendLine("mode_switch_never_flushes_dirty_draft=TRUE");
        prov.AppendLine("view_zoom_label_no_excel_write=TRUE");
        prov.AppendLine("host_autosave_observed_not_promised=TRUE");
        prov.AppendLine("revision_conflict_blocks_plan=TRUE");
        prov.AppendLine("separate_refresh_and_save_receipts=TRUE");
        prov.AppendLine("physically_delta_based=TRUE");
        prov.AppendLine("write_scope=TARGET_FIELD_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-DATA-001|TECH-DATA-002|TECH-SYNC-PROFILE-001|TECH-UNIT-001|P11-T04|P11-T05");

        var manifest = "[PROFILEVIEW MANIFEST]\nsnapshot=" + req.SnapshotId +
            "\nsnapshot_revision=" + req.SnapshotRevision + "\ntarget_revision=" + req.TargetRevision +
            "\nmode=" + req.Mode + "\ntarget_field=" + (req.TargetField?.ToString() ?? "NONE") +
            "\nunit=" + req.Unit + "\ndeltas=" + deltas.Count +
            "\ndraft=" + draftCount + "\nplanned=" + planned + "\nskipped=" + skipped +
            "\ndraft_dirty=" + req.DraftDirty + "\nautosave=" + req.AutoSave +
            "\nzoom=" + req.ZoomChanged + "\nlabel=" + req.LabelChanged +
            "\ncommit_state=" + commitState;

        var receipt = "[G-073 PROFILEVIEW RECEIPT]\nmode=" + req.Mode +
            "\nsnapshot=" + req.SnapshotId + "\ndraft_edits=" + draftCount + "\nplanned_writes=" + planned +
            "\nexcel_writes_applied=0\nother_fields_modified=FALSE\nworkbook_saved=FALSE" +
            "\nhost_autosave=" + req.AutoSave + "(관측값·비활성 보장 아님)" +
            "\nwrite_scope=TARGET_FIELD_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_CELLS_AND_RESTORE_BY_RECEIPT";

        int plannedWithoutViewOps = req.Mode == PvwMode.EDIT && req.EditConsented && req.TargetField != null
            ? deltas.Count(d => d.Field == req.TargetField.Value
                && string.Equals(d.Unit, req.Unit, StringComparison.OrdinalIgnoreCase)
                && (string.IsNullOrWhiteSpace(d.BasedOnRevision)
                    || string.Equals(d.BasedOnRevision, req.SnapshotRevision, StringComparison.Ordinal)))
            : 0;
        bool viewOpsNoWrite = !viewOps
            || (planned == plannedWithoutViewOps && refreshReceipt.Contains("excel_writes_from_view=0"));
        bool autoSaveObserved = receipt.Contains("(관측값·비활성 보장 아님)");

        return new PvwResult(steps, errors, edits, draftCount, planned, skipped,
            req.Mode == PvwMode.DRAFT && planned == 0,
            edits.Where(e => e.State == PvwEditState.PLANNED_WRITE).All(e => e.Field == req.TargetField)
                && planned == plannedWithoutViewOps,
            true, dirtyCarried, viewOpsNoWrite, autoSaveObserved,
            false, commitState, draftReceipt, saveReceipt, refreshReceipt,
            manifest, prov.ToString(), receipt, residuals, losses);
    }

    private static PvwResult Refused(List<string> errors) =>
        new(new List<string>(), errors, new List<PvwEdit>(), 0, 0, 0,
            false, false, true, false, true, true, true,
            "REFUSED", "", "", "", "", "result=REFUSED no_change=TRUE", "",
            new List<VwgResidual>(), new List<VwgLoss>());

}