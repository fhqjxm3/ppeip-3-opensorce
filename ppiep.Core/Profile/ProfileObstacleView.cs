using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum ObvIntent { QUERY, LOCATE, EDIT }
public enum ObvEditAction { NONE, HIDE, REMOVE_RECORD, DELETE_SOURCE }

public sealed record ObvObstacle(string ObstacleId, string OccurrenceId, double Station, double Offset,
    string ObjectKind, string CadHandle);
public sealed record ObvRow(string RecordId, string ObstacleId);
public sealed record ObvLocate(string RecordId, string OccurrenceId, string CadHandle, string Detail);
public sealed record ObvDiagnostic(string Target, string Kind, string Detail);
public sealed record ObvLoss(string Kind, string Detail);

public sealed record ObvRequest(
    string ExpectedViewRevision, string ViewRevision, string RouteId,
    bool ColumnsExplicit, IReadOnlyList<string> DisplayColumns, string ColumnSchemaCandidate,
    IReadOnlyList<ObvObstacle> Obstacles, IReadOnlyList<ObvRow> Rows, IReadOnlyList<string> SelectedRecordIds,
    ObvIntent Intent, ObvEditAction EditAction, bool DeleteScopeExplicit, string DeleteScopeText);

public sealed record ObvResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<ObvRow> ReadOnlyList,
    IReadOnlyList<ObvLocate> Locates, IReadOnlyList<ObvDiagnostic> Diagnostics, IReadOnlyList<ObvLoss> Loss,
    bool RowNotObjectIdentity, bool LocateUsesOccurrence, bool HideRemoveDeleteDistinct,
    bool ColumnSchemaNotInferred, string EditPlan, string CommitState, string Manifest, string Provenance, string Receipt);

public static class ProfileObstacleViewEngine
{
    public static ObvResult Run(ObvRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var list = new List<ObvRow>();
        var locates = new List<ObvLocate>();
        var diags = new List<ObvDiagnostic>();
        var loss = new List<ObvLoss>();
        var obstacles = req.Obstacles ?? new List<ObvObstacle>();
        var rows = req.Rows ?? new List<ObvRow>();

        if (string.IsNullOrWhiteSpace(req.ExpectedViewRevision) || req.ViewRevision != req.ExpectedViewRevision)
            errors.Add($"STALE_VIEW: view revision '{req.ViewRevision}' ≠ '{req.ExpectedViewRevision}' — 재조회 필요.");
        if (!req.ColumnsExplicit || (req.DisplayColumns?.Count ?? 0) == 0)
        {
            errors.Add("UNSUPPORTED: 표시 열 스키마 미명시 — 열 추론 금지(설정 후보로만 기록).");
            loss.Add(new ObvLoss("COLUMN_SCHEMA_CONFIG_CANDIDATE",
                "열 타입·순서 미확정 — 설정 후보(column_schema_candidate=" + (string.IsNullOrWhiteSpace(req.ColumnSchemaCandidate) ? "UNKNOWN" : req.ColumnSchemaCandidate) + ")"));
        }
        if (rows.Count == 0) errors.Add("UNSUPPORTED: 지장물 목록 레코드 없음.");

        var byObstacle = obstacles.GroupBy(o => o.ObstacleId).Where(g => g.Count() > 1).ToList();
        foreach (var g in byObstacle)
            if (g.Any(o => string.IsNullOrWhiteSpace(o.OccurrenceId)))
                errors.Add($"AMBIGUOUS_OCCURRENCE: 지장물 '{g.Key}' occurrence 미식별 — locate 불가(목록 행만으로 특정 금지).");

        if (req.EditAction == ObvEditAction.DELETE_SOURCE && (!req.DeleteScopeExplicit || string.IsNullOrWhiteSpace(req.DeleteScopeText)))
            errors.Add("UNKNOWN_DELETE_SCOPE: 원본 삭제는 잠금/영속 범위 명시 필요 — 기본은 숨김만.");

        if (errors.Count > 0) return Refused(steps, errors, diags, loss);

        list.AddRange(rows);
        foreach (var r in rows)
            if (!obstacles.Any(o => o.ObstacleId == r.ObstacleId))
                diags.Add(new ObvDiagnostic(r.RecordId, "ROW_WITHOUT_OCCURRENCE",
                    $"레코드 '{r.RecordId}'에 대응 occurrence 없음 — 목록 행은 CAD 객체를 특정하지 않음"));

        foreach (var rid in req.SelectedRecordIds ?? new List<string>())
        {
            var row = rows.FirstOrDefault(r => r.RecordId == rid);
            if (row == null) { diags.Add(new ObvDiagnostic(rid, "ROW_NOT_FOUND", "선택 레코드가 목록에 없음")); continue; }
            var occ = obstacles.Where(o => o.ObstacleId == row.ObstacleId && !string.IsNullOrWhiteSpace(o.OccurrenceId)).ToList();
            if (occ.Count != 1)
            {
                diags.Add(new ObvDiagnostic(rid, "AMBIGUOUS_OCCURRENCE", $"occurrence 후보 {occ.Count}건 — locate 불가"));
                continue;
            }
            var o0 = occ[0];
            locates.Add(new ObvLocate(rid, o0.OccurrenceId, o0.CadHandle,
                "station " + o0.Station.ToString("F3", CultureInfo.InvariantCulture) +
                " · offset " + o0.Offset.ToString("F3", CultureInfo.InvariantCulture) +
                " · " + o0.ObjectKind + " (읽기 전용 이동)"));
        }

        string editPlan = "NONE(read-only)";
        switch (req.EditAction)
        {
            case ObvEditAction.HIDE:
                editPlan = "HIDE_LABEL_ONLY(기본·원본/목록 레코드 보존)";
                break;
            case ObvEditAction.REMOVE_RECORD:
                editPlan = "REMOVE_LIST_RECORD_ONLY(원본 CAD 객체 보존)";
                break;
            case ObvEditAction.DELETE_SOURCE:
                editPlan = "DELETE_SOURCE_CANDIDATE(범위 '" + req.DeleteScopeText + "' — 별도 승인·참조 영향 보고)";
                break;
        }

        steps.Add($"종단지장물보기({req.Intent}) · route '{req.RouteId}' · view rev {req.ViewRevision} · 지장물 {obstacles.Count} · 목록 레코드 {list.Count} · locate {locates.Count} · 열 {(req.DisplayColumns?.Count ?? 0)}종.");
        steps.Add("목록 행은 CAD 객체를 단독 특정하지 않음 · locate는 occurrence 사용 · 위치 이동은 읽기 전용.");
        steps.Add("숨김/목록 레코드 제거/원본 삭제는 **별개 의도**로 분리(기본 숨김) · 계획: " + editPlan);
        steps.Add("표시 항목(열 타입·순서·단위) 미확정 → 설정 후보로만 기록(추론 금지).");

        string commitState = req.Intent == ObvIntent.QUERY ? "READ_ONLY(query)" :
            req.Intent == ObvIntent.LOCATE ? "READ_ONLY(locate)" :
            (req.EditAction == ObvEditAction.NONE ? "READ_ONLY(edit intent, action NONE)" : "NOT_APPLIED(plan only)");

        var prov = new StringBuilder();
        prov.AppendLine("[C-018 종단지장물보기 PROVENANCE]");
        prov.AppendLine("row_does_not_identify_cad_object=TRUE");
        prov.AppendLine("locate_uses_occurrence=TRUE");
        prov.AppendLine("hide_remove_delete_distinct=TRUE");
        prov.AppendLine("default_action_is_hide_only=TRUE");
        prov.AppendLine("column_schema_not_inferred=TRUE");
        prov.AppendLine("locate_is_read_only=TRUE");
        prov.AppendLine("unknowns=COLUMN_TYPES|UNITS|STORAGE|OBJECT_ID|PERSISTENCE_SCOPE (미확인 유지)");
        prov.AppendLine("candidate_contract=33-11-NEW-001");

        var manifest = "[PROFILEOBSTACLEVIEW MANIFEST]\nintent=" + req.Intent + "\nroute=" + req.RouteId +
            "\nview_rev=" + req.ViewRevision + "\nobstacles=" + obstacles.Count + "\nrows=" + list.Count +
            "\nlocates=" + locates.Count + "\ncolumns=" + string.Join(",", req.DisplayColumns ?? new List<string>()) +
            "\nedit_action=" + req.EditAction + "\ndelete_scope=" + (req.DeleteScopeExplicit ? req.DeleteScopeText : "NONE") +
            "\ndiagnostics=" + diags.Count;

        var receipt = "[C-018 종단지장물보기 RECEIPT]\nwrite_scope=HIDE_OR_LIST_RECORD_OR_EXPLICIT_DELETE_SEPARATED" +
            "\nedit_action=" + req.EditAction + "\nsource_objects_modified=FALSE(plan only)" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_RESTORE_HIDDEN_STATE_OR_RETRY_BY_RECEIPT";

        return new ObvResult(steps, errors, list, locates, diags, loss, true, true, true, true,
            editPlan, commitState, manifest, prov.ToString(), receipt);
    }

    private static ObvResult Refused(List<string> steps, List<string> errors, List<ObvDiagnostic> diags,
        List<ObvLoss> loss) =>
        new(steps, errors, new List<ObvRow>(), new List<ObvLocate>(), diags, loss, true, true, true, true,
            "REFUSED", "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}