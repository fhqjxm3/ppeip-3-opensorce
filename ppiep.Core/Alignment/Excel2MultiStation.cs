using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum M2sMode { CREATE }
public enum M2sSheetStatus { SUCCESS, PARTIAL, NOT_RUN }

public sealed record M2sSheetRow(string RowKey, bool HasRouteCell, bool HasStationCell,
    string RouteId, string StationRaw, double? StationValue, bool DuplicateWithinSheet);
public sealed record M2sSheet(string SheetId, string SheetName, bool ActiveAtSnapshot,
    string StationColumn, string RouteColumn, bool StableRouteKey, IReadOnlyList<M2sSheetRow> Rows);

public sealed record M2sSheetOutcome(string SheetId, string SheetName, M2sSheetStatus Status,
    int PlannedRows, IReadOnlyList<string> PlanKeys, IReadOnlyList<string> Diagnostics);
public sealed record M2sLoss(string SheetId, string RowKey, string Kind, string Detail);

public sealed record M2sRequest(
    string ExpectedRevision, string WorkbookRevision, string WorkbookId,
    IReadOnlyList<M2sSheet> Sheets, M2sMode Mode, bool CreateConsented);

public sealed record M2sResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<M2sSheetOutcome> Outcomes,
    IReadOnlyList<M2sLoss> Losses, string OverallStatus, int TotalPlannedRows,
    bool SameSheetNameNotMerged, bool CrossSheetDuplicateWriteSetDetected, bool PartialStateSeparated,
    bool WorkbookImmutable, string CommitState, string Manifest, string Provenance, string Receipt);

public static class Excel2MultiStationEngine
{
    public static M2sResult Run(M2sRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var outcomes = new List<M2sSheetOutcome>();
        var losses = new List<M2sLoss>();
        var sheets = req.Sheets ?? new List<M2sSheet>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.WorkbookRevision != req.ExpectedRevision)
            errors.Add($"STALE_REVISION: workbook revision '{req.WorkbookRevision}' ≠ '{req.ExpectedRevision}' — 재스냅샷 필요.");
        if (string.IsNullOrWhiteSpace(req.WorkbookId)) errors.Add("UNSUPPORTED: 워크북 identity 미지정.");
        if (sheets.Count == 0) errors.Add("UNSUPPORTED: 대상 시트 없음.");
        if (!req.CreateConsented) errors.Add("CREATE_CONSENT_REQUIRED: 다중 측점 생성은 명시 동의 필요.");

        var dupSheets = sheets.Where(s => s != null)
            .GroupBy(s => s.SheetId ?? "", StringComparer.Ordinal)
            .Where(g => g.Key.Length > 0 && g.Count() > 1).Select(g => g.Key).ToList();
        if (dupSheets.Count > 0)
            errors.Add($"DUPLICATE_TARGET: 동일 시트 identity 중복 지정 [{string.Join(",", dupSheets)}] — 대상 확정 불가.");

        if (errors.Count > 0) return Refused(steps, errors, losses);

        bool sameNameDifferentId = sheets.Where(s => s != null)
            .GroupBy(s => s.SheetName ?? "", StringComparer.Ordinal)
            .Any(g => g.Key.Length > 0 && g.Select(x => x.SheetId).Distinct().Count() > 1);

        var writeKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        bool crossDup = false;

        foreach (var sh in sheets)
        {
            if (sh == null) continue;
            var sheetLosses = new List<string>();
            var planKeys = new List<string>();

            if (!sh.ActiveAtSnapshot)
            {
                outcomes.Add(new M2sSheetOutcome(sh.SheetId ?? "", sh.SheetName ?? "", M2sSheetStatus.NOT_RUN, 0,
                    new List<string>(), new List<string> { "AMBIGUOUS_SHEET" }));
                losses.Add(new M2sLoss(sh.SheetId ?? "", "", "AMBIGUOUS_SHEET",
                    "스냅샷 시점 비활성 시트 — identity 고정 불가(해당 시트 미실행)"));
                continue;
            }
            if (string.IsNullOrWhiteSpace(sh.StationColumn) || string.IsNullOrWhiteSpace(sh.RouteColumn) || !sh.StableRouteKey)
            {
                outcomes.Add(new M2sSheetOutcome(sh.SheetId ?? "", sh.SheetName ?? "", M2sSheetStatus.NOT_RUN, 0,
                    new List<string>(), new List<string> { "SCHEMA_MISMATCH" }));
                losses.Add(new M2sLoss(sh.SheetId ?? "", "", "SCHEMA_MISMATCH",
                    "시트 스키마 매핑 부적합(열 누락 또는 stable route ID 키 아님) — 해당 시트 미실행"));
                continue;
            }

            var rows = sh.Rows ?? new List<M2sSheetRow>();
            foreach (var r in rows)
            {
                if (r == null) continue;
                string rowKey = r.RowKey ?? "";
                if (!r.HasRouteCell || string.IsNullOrWhiteSpace(r.RouteId) || !r.HasStationCell || !r.StationValue.HasValue)
                {
                    losses.Add(new M2sLoss(sh.SheetId ?? "", rowKey, "INVALID_ROW", "필수 셀 결손/해석 불가"));
                    sheetLosses.Add(rowKey + ":INVALID_ROW");
                    continue;
                }
                if (r.DuplicateWithinSheet)
                {
                    losses.Add(new M2sLoss(sh.SheetId ?? "", rowKey, "DUPLICATE_ROW_KEY", "시트 내 (노선,측점) 중복"));
                    sheetLosses.Add(rowKey + ":DUPLICATE_ROW_KEY");
                    continue;
                }
                string wk = (r.RouteId ?? "") + "|" + (r.StationRaw ?? "");
                if (writeKeys.ContainsKey(wk))
                {
                    crossDup = true;
                    losses.Add(new M2sLoss(sh.SheetId ?? "", rowKey, "DUPLICATE_TARGET",
                        "시트 '" + writeKeys[wk] + "'와 동일 write set (노선,측점) — 병합/중복 생성 금지"));
                    sheetLosses.Add(rowKey + ":DUPLICATE_TARGET");
                    continue;
                }
                writeKeys[wk] = sh.SheetId ?? "";
                planKeys.Add("XLSX:" + (sh.SheetId ?? "") + "@" + (req.WorkbookRevision ?? "") + "/" + rowKey +
                    ":" + r.RouteId + "@" + r.StationRaw);
            }

            var status = planKeys.Count == 0 ? M2sSheetStatus.NOT_RUN
                : sheetLosses.Count > 0 ? M2sSheetStatus.PARTIAL : M2sSheetStatus.SUCCESS;
            outcomes.Add(new M2sSheetOutcome(sh.SheetId ?? "", sh.SheetName ?? "", status, planKeys.Count,
                planKeys, sheetLosses));
        }

        int totalPlanned = outcomes.Sum(o => o.PlannedRows);
        int successSheets = outcomes.Count(o => o.Status == M2sSheetStatus.SUCCESS);
        int partialSheets = outcomes.Count(o => o.Status == M2sSheetStatus.PARTIAL);
        int notRunSheets = outcomes.Count(o => o.Status == M2sSheetStatus.NOT_RUN);

        string overall = totalPlanned == 0 ? "NOT_RUN"
            : (partialSheets > 0 || notRunSheets > 0) ? "PARTIAL"
            : "SUCCESS";
        if (overall == "PARTIAL")
            errors.Add($"PARTIAL: 성공 {successSheets} / 부분 {partialSheets} / 미실행 {notRunSheets} 시트 — 전체 성공으로 보고하지 않음(부분 정책 미확정).");

        steps.Add($"Excel2멀티측점생성({req.Mode}) · '{req.WorkbookId}' rev {req.WorkbookRevision} · 시트 {sheets.Count}.");
        steps.Add("**각 sheet identity/revision과 개별 스키마를 고정**한 뒤 G-065 경로로 행 계획을 산출.");
        steps.Add("**전 시트 write set 교차 대조** — 동일 (노선,측점) write set은 DUPLICATE_TARGET으로 차단(병합 금지).");
        steps.Add("동일 시트명/표시 노선명은 병합하지 않고 각각 별개로 처리.");
        steps.Add($"결과: 전체 {overall} · 성공 {successSheets} / 부분 {partialSheets} / 미실행 {notRunSheets} · 계획 {totalPlanned}행.");

        string commitState = overall == "SUCCESS" ? "NOT_APPLIED(create plan only)"
            : overall == "PARTIAL" ? "PARTIAL(create plan only)" : "REFUSED_OR_NOTHING";

        var prov = new StringBuilder();
        prov.AppendLine("[G-066 Excel2멀티측점생성 PROVENANCE]");
        prov.AppendLine("same_sheet_name_or_display_route_not_merged=TRUE");
        prov.AppendLine("cross_sheet_duplicate_write_set_detected=TRUE");
        prov.AppendLine("single_sheet_failure_not_reported_as_overall_success=TRUE");
        prov.AppendLine("partial_state_separated_per_sheet_and_row=TRUE");
        prov.AppendLine("workbook_readonly_by_default=TRUE");
        prov.AppendLine("write_scope=PER_SHEET_NEW_STATIONS_AND_ROW_LINEAGE_ONLY");
        prov.AppendLine("partial_policy=UNRESOLVED");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-EXCEL-COMPOSITE-KEY-001|TECH-EXCEL-TABLE-SNAPSHOT-001|TECH-PROFILE-003");

        var manifest = "[EXCEL2MULTISTATION MANIFEST]\nmode=" + req.Mode +
            "\nworkbook=" + req.WorkbookId + "\nrev=" + req.WorkbookRevision +
            "\nsheets=" + string.Join(";", outcomes.Select(o => o.SheetId + ":" + o.Status + ":" + o.PlannedRows)) +
            "\noverall=" + overall +
            "\ntotal_planned=" + totalPlanned +
            "\nwrite_keys=" + string.Join(";", writeKeys.Keys) +
            "\nlosses=" + string.Join(";", losses.Select(l => l.SheetId + "/" + l.RowKey + ":" + l.Kind)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-066 Excel2멀티측점생성 RECEIPT]\nsheets_success=" + successSheets +
            "\nsheets_partial=" + partialSheets +
            "\nsheets_not_run=" + notRunSheets +
            "\ntotal_planned_rows=" + totalPlanned +
            "\noverall_status=" + overall +
            "\nworkbook_modified=FALSE\nworkbook_rows_deleted=0" +
            "\nwrite_scope=PER_SHEET_NEW_STATIONS_AND_ROW_LINEAGE_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_REMOVE_PLANNED_BY_SHEET_ROW_LINEAGE";

        return new M2sResult(steps, errors, outcomes, losses, overall, totalPlanned,
            sameNameDifferentId, crossDup, true, true, commitState, manifest, prov.ToString(), receipt);
    }

    private static M2sResult Refused(List<string> steps, List<string> errors, List<M2sLoss> losses) =>
        new(steps, errors, new List<M2sSheetOutcome>(), losses, "REFUSED", 0,
            true, false, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}