using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public sealed record MpfSheet(string SheetId, string RouteRevision, string ProfileRevision, string Schema, bool Success);

public sealed record MpfRequest(
    IReadOnlyList<MpfSheet> Sheets, string FrozenSettings, bool QuickMode, bool MultiMode,
    string ExpectedRevision, string ActualRevision);

public sealed record MpfResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> SheetResults, IReadOnlyList<string> SuccessSheets, IReadOnlyList<string> FailedSheets,
    bool BatchSuccessful, string TempViewPlan, bool OriginalWorkbookUnchanged, bool NoFinalDrawingPromotion,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class MultiProfileFastEngine
{
    public static MpfResult Run(MpfRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var sheetResults = new List<string>();
        var successSheets = new List<string>();
        var failedSheets = new List<string>();

        if (req.Sheets == null || req.Sheets.Count == 0) errors.Add("SHEETS_REQUIRED: ordered sheet IDs 명시.");
        if (string.IsNullOrWhiteSpace(req.FrozenSettings)) errors.Add("FROZEN_SETTINGS_REQUIRED: 설정 동결 필수.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag, sheetResults, successSheets, failedSheets);

        string modeDesc = $"QUICK={req.QuickMode} MULTI={req.MultiMode} (independent)";

        foreach (var sh in req.Sheets!)
        {
            if (sh.Success)
            {
                successSheets.Add(sh.SheetId);
                sheetResults.Add($"{sh.SheetId}: OK schema={sh.Schema} route_rev={sh.RouteRevision} profile_rev={sh.ProfileRevision} review_derivative_only");
            }
            else
            {
                failedSheets.Add(sh.SheetId);
                sheetResults.Add($"{sh.SheetId}: FAILED schema={sh.Schema} route_rev={sh.RouteRevision} profile_rev={sh.ProfileRevision}");
            }
        }
        bool batchSuccessful = failedSheets.Count == 0;
        string tempViewPlan = $"TEMP_VIEW common_physical_sample sheets={req.Sheets!.Count} success={successSheets.Count} failed={failedSheets.Count} mode={modeDesc}";

        steps.Add($"멀티종단 빠른 검토용 작성 계획(검토 전용·실 CREATE 없음) · {modeDesc} · 시트별 스키마+revision 고정 후 공통 물리 샘플로 임시 뷰 계획 반환.");
        steps.Add($"오류 시 성공 시트({successSheets.Count})와 실패 시트({failedSheets.Count}) 분리 · failed sheet는 batch 성공 표시 금지(batch_successful={batchSuccessful}).");
        steps.Add("시트별 검토용 파생 종단만 · 최종 도면 승격 금지 · original workbook unchanged · partial results explicitly per sheet · no cross-sheet implicit fallback/source writes.");

        diag.Add("SETTINGS_PERSISTENCE_INITIAL_FOLLOWUP_ABORT_RECOVERY=UNKNOWN: 설정 지속 위치/초기값/후속 시트 중단/복구 동작 미검증·원제품 구현 OUT_OF_SCOPE(계획 보고).");
        if (failedSheets.Count > 0)
            diag.Add($"BATCH_NOT_SUCCESSFUL: 실패 시트 {string.Join(",", failedSheets)} — batch 성공 표시 금지(성공 시트만 파생).");

        var sb = new StringBuilder();
        sb.AppendLine("[C-026 멀티종단Fast PROVENANCE]");
        sb.AppendLine("quick_and_multi_independent=TRUE");
        sb.AppendLine("per_sheet_schema_revision_fixed_common_physical_sample_temp_view=TRUE");
        sb.AppendLine("success_failed_sheet_separated=TRUE");
        sb.AppendLine("failed_sheet_cannot_mark_batch_successful=TRUE");
        sb.AppendLine("original_workbook_unchanged=TRUE");
        sb.AppendLine("per_sheet_review_derivative_only=TRUE");
        sb.AppendLine("no_final_drawing_promotion=TRUE");
        sb.AppendLine("partial_results_explicitly_per_sheet=TRUE");
        sb.AppendLine("no_cross_sheet_implicit_fallback_source_writes=TRUE");
        sb.AppendLine("reuse=TECH-PROFILE-002,TECH-PROFILE-005");
        sb.AppendLine("settings_persistence_initial_followup_abort_recovery=UNKNOWN original_implementation=OUT_OF_SCOPE");
        var receipt = "[C-026 멀티종단Fast RECEIPT]\ntemp_view=" + tempViewPlan + "\nbatch_successful=" + batchSuccessful + "\noriginal_workbook_unchanged=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_REVIEW";
        return new MpfResult(steps, errors, sheetResults, successSheets, failedSheets, batchSuccessful, tempViewPlan, true, true, diag, sb.ToString(), receipt);
    }

    private static MpfResult Refused(List<string> steps, List<string> errors, List<string> diag, List<string> sheetResults, List<string> successSheets, List<string> failedSheets)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(임시 뷰 없음·original workbook unchanged·최종 도면 승격 금지).");
        return new MpfResult(steps, errors, sheetResults, successSheets, failedSheets, false, "", true, true, diag, "", "result=REFUSED no_change=TRUE");
    }
}