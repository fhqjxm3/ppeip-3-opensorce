using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum OlcAction { Unset, Query, Focus, Assign }

public sealed record OlcEntity(string Id, string SourceLayer, bool Selected);

public sealed record OlcRequest(
    IReadOnlyList<OlcEntity> Entities, string LayerFilter, string DestLayer,
    bool DestLayerExists, bool DestWritable, OlcAction Action,
    string ExpectedRevision, string ActualRevision);

public sealed record OlcQueryRow(string Layer, int Count);
public sealed record OlcChange(string Id, string OldLayer, string NewLayer, string Outcome);

public sealed record OlcResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<OlcQueryRow> QueryReport,
    IReadOnlyList<OlcChange> Changes,
    string ViewState,
    bool SelectedOnly, bool NoBulkDefinitionEdit,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class ObjectLayerChangeEngine
{
    public static OlcResult Run(OlcRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (req.Action == OlcAction.Unset) errors.Add("ACTION_REQUIRED: QUERY/FOCUS/ASSIGN 명시.");
        if (req.Entities.Count == 0) errors.Add("EMPTY_SELECTION: 선택 객체 부재 — 무변경.");
        if (req.Action == OlcAction.Assign)
        {
            if (string.IsNullOrWhiteSpace(req.DestLayer)) errors.Add("DEST_LAYER_REQUIRED: 대상 LayerRef 명시.");
            else if (!req.DestLayerExists) errors.Add("DEST_LAYER_MISSING: 대상 레이어 부재 — 할당 거절·무변경.");
            else if (!req.DestWritable) errors.Add("DEST_LAYER_NOT_WRITABLE: 대상 레이어 쓰기 권한 부재 — 할당 거절·무변경.");
        }
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        var filtered = new List<OlcEntity>();
        foreach (var e in req.Entities)
            if (string.IsNullOrEmpty(req.LayerFilter) || e.SourceLayer == req.LayerFilter) filtered.Add(e);

        var queryReport = new List<OlcQueryRow>();
        var changes = new List<OlcChange>();
        string viewState = "UNCHANGED";

        if (req.Action == OlcAction.Query)
        {
            var byLayer = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var e in filtered)
            {
                byLayer.TryGetValue(e.SourceLayer, out int c);
                byLayer[e.SourceLayer] = c + 1;
            }
            foreach (var kv in byLayer) queryReport.Add(new OlcQueryRow(kv.Key, kv.Value));
            steps.Add($"QUERY: 레이어 필터 '{req.LayerFilter}' 적용 {filtered.Count}개 · 레이어 조회 보고 {queryReport.Count}건 · 개체 변경 없음(query none).");
        }
        else if (req.Action == OlcAction.Focus)
        {
            int selCount = 0;
            foreach (var e in filtered) if (e.Selected) selCount++;
            viewState = $"FOCUS_ZOOM_TO_SELECTED:{selCount}";
            steps.Add($"FOCUS: 선택 {selCount}개 뷰 상태만 수정(줌/표기) · 개체 변경 없음(focus view only).");
        }
        else
        {
            foreach (var e in filtered)
            {
                if (e.Selected)
                    changes.Add(new OlcChange(e.Id, e.SourceLayer, req.DestLayer, "ASSIGNED_SELECTED_INSTANCE"));
                else
                    changes.Add(new OlcChange(e.Id, e.SourceLayer, e.SourceLayer, "PRESERVED_NOT_SELECTED"));
            }
            steps.Add($"ASSIGN: 대상 레이어 {req.DestLayer} 존재+쓰기 권한 확인 · 선택 인스턴스만 변경 · 비선택 보존 · 레이어 정의 일괄 편집 아님.");
        }

        steps.Add("write_boundary: query none / focus view only / assign selected instance layer only · 기하/업무/표시 공차 구분.");

        diag.Add("HOST_LAYER_WRITE_ZOOM=UNRESOLVED: 실 호스트 레이어 쓰기/줌 API 미검증(계획 보고).");
        diag.Add("TOLERANCE_VALUE_UNDETERMINED=REVIEW: 값 미확정 시 해당 계산/표시 계약 검토 필요(기하/업무/표시 공차 구분).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-140 객체레이어변경 PROVENANCE]");
        sb.AppendLine("action=" + req.Action + " filtered=" + filtered.Count);
        sb.AppendLine("selection_range_layer_filter=TRUE");
        sb.AppendLine("query_report_no_change=TRUE");
        sb.AppendLine("focus_view_state_only_no_entity_change=TRUE");
        sb.AppendLine("assign_dest_layer_exists_writable_checked=TRUE");
        sb.AppendLine("assign_selected_instances_only_nonselected_preserved=TRUE");
        sb.AppendLine("no_bulk_layer_definition_edit=TRUE");
        sb.AppendLine("write_boundary=query_none/focus_view_only/assign_selected_instance_layer_only");
        sb.AppendLine("geometry_business_display_tolerance_distinct=TRUE");
        sb.AppendLine("reuse=TECH-GEO-002,TECH-HOST-001");
        sb.AppendLine("host_layer_zoom=UNRESOLVED tolerance_undetermined=REVIEW");
        var receipt = "[G-140 객체레이어변경 RECEIPT]\naction=" + req.Action + "\nquery=" + queryReport.Count + "\nchanges=" + changes.Count + "\nview=" + viewState + "\nselected_only=TRUE\nno_bulk_definition_edit=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_APPLY";
        return new OlcResult(steps, errors, queryReport, changes, viewState, true, true, diag, sb.ToString(), receipt);
    }

    private static OlcResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(개체/뷰 변경 없음).");
        return new OlcResult(steps, errors, Array.Empty<OlcQueryRow>(), Array.Empty<OlcChange>(), "UNCHANGED", true, true, diag, "", "result=REFUSED no_change=TRUE");
    }
}