using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum X2sMode { CREATE }
public enum X2sCellKind { RAW, NUMBER, FORMULA }
public enum X2sKeyKind { UNSPECIFIED, STABLE_ROUTE_ID, DISPLAY_NAME }

public sealed record X2sCell(string Column, string RawText, X2sCellKind Kind, bool CacheFresh,
    double? CachedNumber);
public sealed record X2sRow(string RowKey, IReadOnlyList<X2sCell> Cells,
    IReadOnlyList<string> RouteCandidates, bool MultiValuedInverse);
public sealed record X2sMapping(string StationColumn, string RouteColumn, X2sKeyKind KeyKind);

public sealed record X2sStationPlan(string RowKey, string RouteId, string StationRaw, double StationValue,
    string Lineage, string Detail);
public sealed record X2sLoss(string RowKey, string Kind, string Detail);

public sealed record X2sRequest(
    string ExpectedRevision, string WorkbookRevision, string WorkbookId, string SheetId,
    string ActiveSheetIdAtSnapshot, X2sMapping Mapping, IReadOnlyList<X2sRow> Rows,
    X2sMode Mode, bool CreateConsented);

public sealed record X2sResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<X2sStationPlan> Plans,
    IReadOnlyList<X2sLoss> Losses, string SnapshotId, bool SnapshotIdentityFixed, bool DisplayStringKeyForbidden,
    bool WorkbookImmutable, bool CellsVerbatimPreserved, bool CommandMappingUnresolved,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class Excel2StationEngine
{
    public static X2sResult Run(X2sRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var plans = new List<X2sStationPlan>();
        var losses = new List<X2sLoss>();
        var rows = req.Rows ?? new List<X2sRow>();
        var map = req.Mapping ?? new X2sMapping("", "", X2sKeyKind.UNSPECIFIED);
        string snapshotId = (req.WorkbookId ?? "") + "#" + (req.SheetId ?? "") + "@" + (req.WorkbookRevision ?? "");

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.WorkbookRevision != req.ExpectedRevision)
            errors.Add($"STALE_REVISION: workbook revision '{req.WorkbookRevision}' ≠ '{req.ExpectedRevision}' — 재스냅샷 필요.");
        if (string.IsNullOrWhiteSpace(req.WorkbookId) || string.IsNullOrWhiteSpace(req.SheetId))
            errors.Add("UNSUPPORTED: workbook/sheet identity 미지정.");
        if (!string.Equals(req.ActiveSheetIdAtSnapshot, req.SheetId, StringComparison.Ordinal))
            errors.Add($"AMBIGUOUS_SHEET: 스냅샷 시점 활성 시트 '{req.ActiveSheetIdAtSnapshot}' ≠ 대상 '{req.SheetId}' — 시트 전환 후 identity 고정 불가.");
        if (map.KeyKind == X2sKeyKind.UNSPECIFIED)
            errors.Add("UNSUPPORTED: 매핑 키 종류 미명시 — stable route ID/역상 매핑 필요.");
        else if (map.KeyKind == X2sKeyKind.DISPLAY_NAME)
            errors.Add("DISPLAY_STRING_KEY_FORBIDDEN: 표시 문자열을 키로 사용 금지 — stable route ID 기준 매핑.");
        if (string.IsNullOrWhiteSpace(map.StationColumn) || string.IsNullOrWhiteSpace(map.RouteColumn))
            errors.Add("UNSUPPORTED: 측점/노선 열 매핑 미명시.");
        if (!req.CreateConsented) errors.Add("CREATE_CONSENT_REQUIRED: 측점 생성은 명시 동의 필요.");

        if (errors.Count > 0) return Refused(steps, errors, losses, snapshotId);

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var r in rows)
        {
            if (r == null) continue;
            string rowKey = r.RowKey ?? "";
            var cells = r.Cells ?? new List<X2sCell>();
            var stationCell = cells.FirstOrDefault(c => c != null && c.Column == map.StationColumn);
            var routeCell = cells.FirstOrDefault(c => c != null && c.Column == map.RouteColumn);

            if (routeCell == null || string.IsNullOrWhiteSpace(routeCell.RawText))
            {
                losses.Add(new X2sLoss(rowKey, "INVALID_ROW", "노선 ID 셀 없음/공백 — 행 제외"));
                continue;
            }
            if (r.RouteCandidates != null && r.RouteCandidates.Count > 1)
            {
                losses.Add(new X2sLoss(rowKey, "AMBIGUOUS_ROUTE",
                    "복수 route 후보(" + string.Join("/", r.RouteCandidates) + ") — 임의 선택 금지"));
                continue;
            }
            if (r.MultiValuedInverse)
            {
                losses.Add(new X2sLoss(rowKey, "MULTI_VALUED_INVERSE",
                    "다가 역상 — 단일 측점으로 확정 불가(명시 상태로 보고)"));
                continue;
            }
            if (stationCell == null)
            {
                losses.Add(new X2sLoss(rowKey, "INVALID_ROW", "측점 셀 없음"));
                continue;
            }
            if (stationCell.Kind == X2sCellKind.FORMULA && !stationCell.CacheFresh)
            {
                losses.Add(new X2sLoss(rowKey, "CACHE_STALE",
                    "수식 캐시가 오래됨 — 계산 전 값 사용 금지(명시 상태)"));
                continue;
            }
            double value;
            double? candidate = stationCell.CachedNumber;
            if (stationCell.Kind == X2sCellKind.FORMULA)
            {
                if (!candidate.HasValue)
                {
                    losses.Add(new X2sLoss(rowKey, "INVALID_ROW", "수식 셀에 캐시 값 없음"));
                    continue;
                }
                value = candidate.Value;
            }
            else if (!double.TryParse(stationCell.RawText, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            {
                losses.Add(new X2sLoss(rowKey, "INVALID_ROW",
                    $"측점 값 '{stationCell.RawText}' 해석 불가 — 재해석 금지"));
                continue;
            }

            string dedupKey = (routeCell.RawText ?? "") + "|" + stationCell.RawText;
            if (!seenKeys.Add(dedupKey))
            {
                losses.Add(new X2sLoss(rowKey, "DUPLICATE_ROW_KEY",
                    "동일 (노선,측점 원문) 키 중복 — 대상별 계획 불가"));
                continue;
            }

            plans.Add(new X2sStationPlan(rowKey, routeCell.RawText ?? "", stationCell.RawText ?? "", value,
                "XLSX:" + snapshotId + "/" + rowKey,
                "원문 '" + (stationCell.RawText ?? "") + "' / 형 " + stationCell.Kind +
                (stationCell.Kind == X2sCellKind.FORMULA ? "(캐시 " + value.ToString("G9", CultureInfo.InvariantCulture) + ")" : "")));
        }

        steps.Add($"Excel2측점생성({req.Mode}) · '{req.WorkbookId}'[{req.SheetId}] rev {req.WorkbookRevision} · snapshot '{snapshotId}' · 행 {rows.Count}.");
        steps.Add("**활성 workbook/sheet identity와 revision을 즉시 스냅샷** — 이후 시트가 바뀌어도 이 snapshot을 고정.");
        steps.Add("열별 **원문/형/수식/캐시를 보존** — 수식은 캐시가 신선할 때만 값 사용, 아니면 CACHE_STALE.");
        steps.Add("**stable route ID 기준** 매핑(표시 문자열 키 금지) · 복수 route 후보/다가 역상은 **명시 상태**로 보고.");
        steps.Add("row_key 중복을 먼저 검토한 뒤 대상별 계획 · 원본 workbook 불변, 명령 매핑 차이는 미확정 유지.");

        string commitState = plans.Count > 0 ? "NOT_APPLIED(create plan only)" : "NOTHING_TO_CREATE";

        var prov = new StringBuilder();
        prov.AppendLine("[G-065 Excel2측점생성 PROVENANCE]");
        prov.AppendLine("snapshot_identity_fixed_across_sheet_switch=TRUE");
        prov.AppendLine("display_string_key_forbidden=TRUE");
        prov.AppendLine("command_mapping_difference=UNRESOLVED");
        prov.AppendLine("cell_raw_type_formula_cache_preserved=TRUE");
        prov.AppendLine("cache_freshness_reported_explicitly=TRUE");
        prov.AppendLine("workbook_readonly_by_default=TRUE");
        prov.AppendLine("write_scope=NEW_STATIONS_AND_ROW_LINEAGE_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-EXCEL-COMPOSITE-KEY-001|TECH-EXCEL-TABLE-SNAPSHOT-001|TECH-PROFILE-003");

        var manifest = "[EXCEL2STATION MANIFEST]\nmode=" + req.Mode +
            "\nworkbook=" + req.WorkbookId + "\nsheet=" + req.SheetId +
            "\nsnapshot=" + snapshotId +
            "\nkey_kind=" + map.KeyKind + "\nstation_col=" + map.StationColumn + "\nroute_col=" + map.RouteColumn +
            "\nrows=" + rows.Count +
            "\nplans=" + string.Join(";", plans.Select(p => p.RowKey + ":" + p.RouteId + "@" + p.StationRaw)) +
            "\nlosses=" + string.Join(";", losses.Select(l => l.RowKey + ":" + l.Kind)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-065 Excel2측점생성 RECEIPT]\nstation_plans=" + plans.Count +
            "\nworkbook_modified=FALSE\nworkbook_rows_deleted=0" +
            "\nrow_lineage_records=" + plans.Count +
            "\nwrite_scope=NEW_STATIONS_AND_ROW_LINEAGE_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_REMOVE_PLANNED_STATIONS_BY_ROW_LINEAGE";

        return new X2sResult(steps, errors, plans, losses, snapshotId, true, true, true, true, true,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static X2sResult Refused(List<string> steps, List<string> errors, List<X2sLoss> losses, string snapshotId) =>
        new(steps, errors, new List<X2sStationPlan>(), losses, snapshotId, true, true, true, true, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}