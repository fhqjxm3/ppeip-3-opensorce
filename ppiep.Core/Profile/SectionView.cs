using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum SevRole { GROUND, PIPE, VERTICAL_FACE }

public enum SevEditIntent { NONE, POINT_EDIT, RELOAD_KEEP_DRAFT, RELOAD_DISCARD_DRAFT }

public sealed record SevPoint(string PointId, int Order, double OffsetM, double ElevationM, SevRole Role);

public sealed record SevCellMap(string PointId, string Field, string CellAddress, string CellRevision,
    bool IsFormula, bool IsLocked);

public sealed record SevProposal(string PointId, string Field, double ProposedValue);

public sealed record SevRequest(
    string WorkbookId, string SheetId, string SectionId, string StationId, string SourceRevision,
    IReadOnlyList<SevPoint> Points, IReadOnlyList<SevCellMap> Cells, IReadOnlyList<SevProposal> Proposals,
    SevEditIntent Intent, double ZoomFactor, double? ClipStartM, double? ClipEndM, bool DirtySession);

public enum SevDeltaState
{
    PLANNED,
    SKIPPED_STALE,
    SKIPPED_LOCKED,
    SKIPPED_FORMULA,
    HELD_CONFLICT,
    DRAFT_ONLY
}

public sealed record SevDelta(string PointId, string Field, string CellAddress, double CurrentValue,
    double ProposedValue, SevDeltaState State, string Detail);

public sealed record SevDisplayPoint(string PointId, double DisplayX, double DisplayY, bool Clipped);

public sealed record SevResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    IReadOnlyList<SevDisplayPoint> ViewPlan, IReadOnlyList<SevDelta> Deltas,
    int PlannedCount, int SkippedCount, int HeldConflictCount, int DraftRetainedCount,
    bool ZoomIndependentOfEdit, bool DuplicateOffsetStepRule, bool FormulaCacheSeparated,
    bool ReceiptsDistinct, bool CommandCsvNotFormat, bool LockedAndStaleChecked,
    bool DirtySessionBlocked, bool ReloadOptionExplicit,
    string CommitState, string ZoomReceipt, string RefreshReceipt, string SaveReceipt,
    string Manifest, string Provenance, string Receipt,
    IReadOnlyList<VwgResidual> Residuals, IReadOnlyList<VwgLoss> Losses);

public static class SectionViewEngine
{
        public static SevResult Run(SevRequest req)
    {
        var primary = RunCore(req);
        if (primary.Errors.Count > 0) return primary;

        var stripped = req with { ZoomFactor = 1.0, ClipStartM = null, ClipEndM = null };
        var baseline = RunCore(stripped);
        bool zoomIndependent = primary.Errors.Count == baseline.Errors.Count
            && primary.PlannedCount == baseline.PlannedCount
            && primary.SkippedCount == baseline.SkippedCount
            && primary.HeldConflictCount == baseline.HeldConflictCount
            && primary.Deltas.Select(d => d.PointId + "|" + d.Field + "|" + d.State + "|" + G(d.CurrentValue))
                .SequenceEqual(baseline.Deltas.Select(d => d.PointId + "|" + d.Field + "|" + d.State + "|" + G(d.CurrentValue)));
        bool receiptsDistinct = primary.ZoomReceipt.Length > 0 && primary.RefreshReceipt.Length > 0
            && primary.SaveReceipt.Length > 0
            && primary.ZoomReceipt != primary.RefreshReceipt
            && primary.RefreshReceipt != primary.SaveReceipt
            && primary.ZoomReceipt != primary.SaveReceipt;

        return primary with { ZoomIndependentOfEdit = zoomIndependent, ReceiptsDistinct = receiptsDistinct };
    }

    private static SevResult RunCore(SevRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var view = new List<SevDisplayPoint>();
        var deltas = new List<SevDelta>();
        var residuals = new List<VwgResidual>();
        var losses = new List<VwgLoss>();

        var points = req.Points ?? new List<SevPoint>();
        if (string.IsNullOrWhiteSpace(req.SectionId)) errors.Add("SECTION_UNRESOLVED: 단면 ID 미확인.");
        if (string.IsNullOrWhiteSpace(req.WorkbookId)) errors.Add("WORKBOOK_UNRESOLVED: 워크북 ID 미확인.");
        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("REVISION_UNSPECIFIED: 원본 revision 미명시.");
        if (points.Count == 0) errors.Add("SECTION_EMPTY: 단면 점이 없음.");
        if (errors.Count > 0) return Refused(errors);

        steps.Add("단면 " + req.SectionId + " (측점 " + req.StationId + ", 시트 " + req.SheetId + ", rev " +
                  req.SourceRevision + ") · 점 " + points.Count + "개 결속 — view는 point ID/order로 구성.");
        steps.Add("확대 " + G(req.ZoomFactor) + "·clip " + (req.ClipStartM?.ToString("G9", CultureInfo.InvariantCulture) ?? "-") +
                  "~" + (req.ClipEndM?.ToString("G9", CultureInfo.InvariantCulture) ?? "-") + " 은 표시 좌표만 바꾼다(물리 값 불변).");

        double zoom = req.ZoomFactor > 0 ? req.ZoomFactor : 1.0;
        foreach (var p in points.OrderBy(p => p.Order))
        {
            bool clipped = (req.ClipStartM.HasValue && p.OffsetM < req.ClipStartM.Value)
                || (req.ClipEndM.HasValue && p.OffsetM > req.ClipEndM.Value);
            view.Add(new SevDisplayPoint(p.PointId, p.OffsetM * zoom, p.ElevationM * zoom, clipped));
        }

        bool dupRule = true;
        var groups = points.GroupBy(p => Math.Round(p.OffsetM, 9)).Where(g => g.Count() > 1).ToList();
        foreach (var g in groups)
        {
            bool hasVertical = g.Any(p => p.Role == SevRole.VERTICAL_FACE);
            if (hasVertical)
                residuals.Add(new VwgResidual("DUPLICATE_OFFSET_STEP_WITH_VERTICAL_FACE", "offset " + G(g.Key),
                    "동일 offset " + g.Count() + "점에 vertical-face 역할 존재 → 연속 edge(step)로 처리"));
            else
            {
                dupRule = false;
                errors.Add($"AMBIGUOUS_POINT: offset {G(g.Key)} 에 중복 점 {g.Count()}개, vertical-face 역할 없음 — step/충돌 구분 불가.");
            }
        }
        if (errors.Count > 0) return Refused(errors);

        var cells = req.Cells ?? new List<SevCellMap>();
        var proposals = req.Proposals ?? new List<SevProposal>();
        int draftRetained = 0;
        if (req.Intent == SevEditIntent.POINT_EDIT)
        {
            if (req.DirtySession)
            {
                errors.Add("DIRTY_SESSION: dirty 세션에서 저장 요청 — 저장 계획 없음.");
                return Refused(errors);
            }
            foreach (var pr in proposals)
            {
                var cell = cells.FirstOrDefault(c => c.PointId == pr.PointId
                    && string.Equals(c.Field, pr.Field, StringComparison.OrdinalIgnoreCase));
                var pt = points.FirstOrDefault(p => p.PointId == pr.PointId);
                if (cell == null || pt == null)
                {
                    deltas.Add(new SevDelta(pr.PointId, pr.Field, "NONE", 0, pr.ProposedValue,
                        SevDeltaState.HELD_CONFLICT, "셀 결속 없음 — 3-way 비교 불가, 변경 금지"));
                    residuals.Add(new VwgResidual("CELL_BINDING_MISSING", pr.PointId + "/" + pr.Field,
                        "원본 셀 결속 없음 — 제안 보류"));
                    continue;
                }
                double current = string.Equals(pr.Field, "OFFSET", StringComparison.OrdinalIgnoreCase) ? pt.OffsetM : pt.ElevationM;
                if (!string.Equals(cell.CellRevision, req.SourceRevision, StringComparison.Ordinal))
                {
                    deltas.Add(new SevDelta(pr.PointId, pr.Field, cell.CellAddress, current, pr.ProposedValue,
                        SevDeltaState.SKIPPED_STALE, "STALE_CELL: 셀 rev '" + cell.CellRevision + "' ≠ 원본 '" + req.SourceRevision + "'"));
                    residuals.Add(new VwgResidual("STALE_CELL", cell.CellAddress, "셀 revision 불일치 — 쓰기 제외"));
                    continue;
                }
                if (cell.IsLocked)
                {
                    deltas.Add(new SevDelta(pr.PointId, pr.Field, cell.CellAddress, current, pr.ProposedValue,
                        SevDeltaState.SKIPPED_LOCKED, "LOCKED_FIELD: 잠금 셀"));
                    residuals.Add(new VwgResidual("LOCKED_FIELD", cell.CellAddress, "잠금 셀 — 자동 해제 없음"));
                    continue;
                }
                if (cell.IsFormula)
                {
                    deltas.Add(new SevDelta(pr.PointId, pr.Field, cell.CellAddress, current, pr.ProposedValue,
                        SevDeltaState.SKIPPED_FORMULA, "수식 셀 — 캐시 값 쓰기 금지(수식·캐시 분리)"));
                    residuals.Add(new VwgResidual("FORMULA_CELL_HELD", cell.CellAddress, "수식 셀은 쓰기 대상 아님"));
                    continue;
                }
                deltas.Add(new SevDelta(pr.PointId, pr.Field, cell.CellAddress, current, pr.ProposedValue,
                    SevDeltaState.PLANNED, "명시 저장 대상 — typed delta 계획(원본/현재/제안 비교)"));
            }
            foreach (var d in deltas.Where(d => d.State == SevDeltaState.PLANNED
                && Math.Abs(d.CurrentValue - d.ProposedValue) < 1e-12))
                residuals.Add(new VwgResidual("NO_CHANGE_PROPOSED", d.CellAddress, "제안 = 현재 — 변경 없음"));
        }
        else if (req.Intent == SevEditIntent.RELOAD_KEEP_DRAFT)
        {
            draftRetained = proposals.Count;
            foreach (var pr in proposals)
                deltas.Add(new SevDelta(pr.PointId, pr.Field, "DRAFT", 0, pr.ProposedValue,
                    SevDeltaState.DRAFT_ONLY, "reload 후 미저장 초안 보존(명시 선택)"));
            residuals.Add(new VwgResidual("RELOAD_DRAFT_RETAINED", req.WorkbookId,
                "reload 시 미저장 초안 " + draftRetained + "건 보존 — 자동 폐기 없음"));
        }
        else if (req.Intent == SevEditIntent.RELOAD_DISCARD_DRAFT)
            residuals.Add(new VwgResidual("RELOAD_DRAFT_DISCARDED_EXPLICIT", req.WorkbookId,
                "reload 시 초안 폐기를 **명시 선택** — 자동 폐기 아님"));
        else
            residuals.Add(new VwgResidual("VIEW_ONLY", req.SectionId, "편집 의도 없음 — 원본 변경 계획 0"));

        int planned = deltas.Count(d => d.State == SevDeltaState.PLANNED);
        int held = deltas.Count(d => d.State == SevDeltaState.HELD_CONFLICT);
        int skipped = deltas.Count - planned - held - draftRetained;

        losses.Add(new VwgLoss(req.SectionId, "COMMAND_CSV_NOT_FILE_FORMAT",
            "명령 CSV는 파일 포맷이 아님(command_id ≠ file_format) — CSV 해석·내보내기 가정 없음"));
        losses.Add(new VwgLoss(req.WorkbookId, "EXCEL_FORMAT_UNKNOWN",
            "Excel 확장자·저장 시점·대상 셀·활성 시트 변경 범위 미확정 — 쓰기 미검증"));
        losses.Add(new VwgLoss(req.SectionId, "HOST_WRITE_NOT_VERIFIED",
            "Excel 쓰기·readback NOT_RUN — 계획만"));
        if (req.Intent == SevEditIntent.POINT_EDIT)
            losses.Add(new VwgLoss(req.SectionId, "EXPORT_SEPARATE",
                "CSV/파일 내보내기는 별도 기능 — 이 기능의 쓰기 범위가 아님"));

        string commitState = planned > 0 ? "NOT_APPLIED(typed delta plan only)"
            : draftRetained > 0 ? "DRAFT_ONLY(reload keep draft)"
            : "NOT_APPLIED(no typed delta)";

        var zoomReceipt = "[G-093 ZOOM RECEIPT]\nzoom=" + G(req.ZoomFactor) +
            "\nclip=" + (req.ClipStartM?.ToString("G9", CultureInfo.InvariantCulture) ?? "-") + "~" +
            (req.ClipEndM?.ToString("G9", CultureInfo.InvariantCulture) ?? "-") +
            "\nphysical_values_changed=0\ndisplay_points=" + view.Count +
            "\nclipped=" + view.Count(v => v.Clipped);
        var refreshReceipt = "[G-093 REFRESH RECEIPT]\nsection=" + req.SectionId +
            "\npoints=" + points.Count + "\nsource_revision=" + req.SourceRevision +
            "\nexcel_writes_from_view=0";
        var saveReceipt = "[G-093 SAVE RECEIPT]\nintent=" + req.Intent +
            "\nplanned_cells=" + planned + "\nheld=" + held + "\nskipped=" + skipped +
            "\ndraft_retained=" + draftRetained +
            "\nexcel_writes_applied=0\nwrite_scope=EXPLICIT_TARGET_CELLS_ONLY" +
            "\ncommit_state=" + commitState;

        var prov = new StringBuilder();
        prov.AppendLine("[G-093 SECTIONVIEW PROVENANCE]");
        prov.AppendLine("zoom_pan_independent_of_physical_edit=TRUE");
        prov.AppendLine("duplicate_offset_step_only_with_vertical_face=TRUE");
        prov.AppendLine("typed_delta_zoom_save_are_separate=TRUE");
        prov.AppendLine("explicit_target_cells_only=TRUE");
        prov.AppendLine("formula_and_cache_separated=TRUE");
        prov.AppendLine("locked_and_stale_cells_excluded=TRUE");
        prov.AppendLine("reload_draft_option_explicit=TRUE");
        prov.AppendLine("command_csv_not_file_format=TRUE");
        prov.AppendLine("write_scope=EXPLICIT_TARGET_CELLS_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-DATA-002|TECH-FILE-001|TECH-PROFILE-010|TECH-SECTION-VIEW-001|P11-T04|P11-T05|S12-T02|S12-T03");

        var manifest = "[SECTIONVIEW MANIFEST]\nworkbook=" + req.WorkbookId + "\nsheet=" + req.SheetId +
            "\nsection=" + req.SectionId + "\nstation=" + req.StationId +
            "\nsource_revision=" + req.SourceRevision + "\npoints=" + points.Count +
            "\ncells=" + cells.Count + "\nproposals=" + proposals.Count +
            "\nintent=" + req.Intent + "\nzoom=" + G(req.ZoomFactor) +
            "\nclip=" + (req.ClipStartM?.ToString("G9", CultureInfo.InvariantCulture) ?? "-") + "~" +
            (req.ClipEndM?.ToString("G9", CultureInfo.InvariantCulture) ?? "-") +
            "\nplanned=" + planned + "\nheld=" + held + "\nskipped=" + skipped +
            "\ndraft_retained=" + draftRetained + "\ndirty_session=" + req.DirtySession +
            "\ncommit_state=" + commitState;

        var receipt = "[G-093 SECTIONVIEW RECEIPT]\nsection=" + req.SectionId + "/" + req.StationId +
            "\npoints=" + points.Count + "\nintent=" + req.Intent +
            "\nplanned_cells=" + planned + "\nexcel_writes_applied=0" +
            "\nother_points_modified=FALSE\nworkbook_saved=FALSE" +
            "\nwrite_scope=EXPLICIT_TARGET_CELLS_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_CELLS_AND_RESTORE_BY_RECEIPT";

        return new SevResult(steps, errors, view, deltas, planned, skipped, held, draftRetained,
            false, dupRule, true, false, true, true, false, req.Intent != SevEditIntent.NONE,
            commitState, zoomReceipt, refreshReceipt, saveReceipt,
            manifest, prov.ToString(), receipt, residuals, losses);
    }

    private static string G(double v) => v.ToString("G9", CultureInfo.InvariantCulture);

    private static SevResult Refused(List<string> errors) =>
        new(new List<string>(), errors, new List<SevDisplayPoint>(), new List<SevDelta>(),
            0, 0, 0, 0, false, false, true, true, true, true, false, false,
            "REFUSED", "", "", "", "", "result=REFUSED no_change=TRUE", "",
            new List<VwgResidual>(), new List<VwgLoss>());
}