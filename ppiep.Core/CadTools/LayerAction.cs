using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum LaAction { Create, On, Off, DeleteUnused, DeleteWithContent, Merge }

public sealed record LaLayer(
    string LayerId,
    string Name,
    string Revision,
    bool IsCurrent,
    bool IsReserved,
    bool IsXrefOwned,
    bool IsLocked,
    bool IsFrozen,
    bool IsOff,
    int EntityCount,
    int BlockRefCount,
    int StyleRefCount,
    int ViewportOverrideCount,
    int UnknownProxyCount,
    bool GraphComplete);

public sealed record LaRequest(
    IReadOnlyList<LaLayer> Layers,
    string GraphRevision,
    LaAction Action,
    string NewLayerName,
    string ReplacementLayerId,
    bool ContentDeleteApproved,
    IReadOnlyList<string> ExistingLayerNames);

public sealed record LaPlanItem(string LayerId, string Name, string Status, string Detail, int AffectedEntities);

public sealed record LaResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<LaPlanItem> Plan,
    string CurrentLayerChange,
    string Provenance,
    string Receipt);

public static class LayerActionEngine
{
    public static LaResult Run(LaRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.GraphRevision)) errors.Add("STALE_USAGE_GRAPH: 그래프 revision 동결 필수.");
        if (req.Action == LaAction.Merge)
        { errors.Add("MERGE_DEFERRED: merge는 별도 명시 모드(미구현 — 정직 거절)."); return Empty(steps, errors); }
        if (req.Action == LaAction.Create)
        {
            if (string.IsNullOrWhiteSpace(req.NewLayerName)) errors.Add("NAME_REQUIRED: 생성 레이어 이름 명시.");
            else if (req.ExistingLayerNames.Contains(req.NewLayerName)) errors.Add($"LAYER_EXISTS: '{req.NewLayerName}' 이미 존재(중복 생성 금지).");
            if (errors.Count > 0) return Empty(steps, errors);
            var item = new LaPlanItem("new", req.NewLayerName, "CREATE", "신규 레이어 정의(엔티티 0).", 0);
            steps.Add($"생성 계획: '{req.NewLayerName}'(기존 이름 충돌 없음).");
            return new LaResult(steps, errors, new[] { item }, "UNCHANGED",
                BuildProvenance(req, new[] { item }, "UNCHANGED"), BuildReceipt(req, new[] { item }, "UNCHANGED"));
        }
        if (req.Layers == null || req.Layers.Count == 0) errors.Add("LAYER_REQUIRED: 대상 레이어 1건 이상.");
        if (errors.Count > 0) return Empty(steps, errors);

        LaLayer? replacement = null;
        bool needsReplacement = req.Layers!.Any(l => l.IsCurrent) &&
            (req.Action == LaAction.DeleteUnused || req.Action == LaAction.DeleteWithContent);
        if (needsReplacement)
        {
            if (string.IsNullOrWhiteSpace(req.ReplacementLayerId))
            { errors.Add("CURRENT_LAYER: 현재 레이어 삭제는 명시 대체 레이어 필수(자동 선택 금지)."); return Empty(steps, errors); }
            replacement = req.Layers!.FirstOrDefault(l => l.LayerId == req.ReplacementLayerId);
            if (replacement == null)
            { errors.Add("CURRENT_LAYER: 대체 레이어가 스냅샷에 없음(유효 레이어 명시 필수)."); return Empty(steps, errors); }
        }

        var plan = new List<LaPlanItem>();
        string currentChange = "UNCHANGED";
        foreach (var l in req.Layers!)
        {
            if (l.Revision != req.GraphRevision)
            { errors.Add($"STALE_USAGE_GRAPH: 레이어 {l.Name} revision 불일치."); plan.Add(new LaPlanItem(l.LayerId, l.Name, "STALE", "", 0)); continue; }

            if (req.Action == LaAction.On || req.Action == LaAction.Off)
            {
                bool off = req.Action == LaAction.Off;
                string detail = off ? "끄기만(삭제/동결 아님)." : "켜기만.";
                if (off && l.IsCurrent) detail += " CURRENT_LAYER_OFF_WARNING(현재 레이어 끄기 — 호스트 경고 가능).";
                if (off && l.IsFrozen) detail += " 동결 상태는 별도(끄기가 동결 해제/설정 아님).";
                plan.Add(new LaPlanItem(l.LayerId, l.Name, off ? "OFF" : "ON", detail, 0));
                continue;
            }

            if (l.IsReserved)
            { errors.Add($"RESERVED_LAYER: '{l.Name}' 예약 레이어 삭제 불가."); plan.Add(new LaPlanItem(l.LayerId, l.Name, "RESERVED", "", 0)); continue; }
            if (l.IsXrefOwned)
            { errors.Add($"XREF_OWNED: '{l.Name}' xref 소속 레이어 삭제 불가."); plan.Add(new LaPlanItem(l.LayerId, l.Name, "XREF_OWNED", "", 0)); continue; }
            if (l.IsLocked)
            { errors.Add($"LAYER_LOCKED: '{l.Name}' 잠금 레이어 삭제 불가(호스트 capability 미검증)."); plan.Add(new LaPlanItem(l.LayerId, l.Name, "LOCKED", "", 0)); continue; }
            if (!l.GraphComplete || l.UnknownProxyCount > 0)
            { errors.Add($"STALE_USAGE_GRAPH: '{l.Name}' 그래프 미완/미지 프록시 {l.UnknownProxyCount}건 — 미지 사용은 0이 아님(삭제 거절)."); plan.Add(new LaPlanItem(l.LayerId, l.Name, "UNKNOWN_USAGE", "", 0)); continue; }
            int refs = l.EntityCount + l.BlockRefCount + l.StyleRefCount + l.ViewportOverrideCount;
            if (req.Action == LaAction.DeleteUnused && refs > 0)
            { errors.Add($"LAYER_IN_USE: '{l.Name}' 참조 {refs}건(엔티티 {l.EntityCount}·블록 {l.BlockRefCount}·스타일 {l.StyleRefCount}·VP {l.ViewportOverrideCount}) — 빈 레이어만 삭제."); plan.Add(new LaPlanItem(l.LayerId, l.Name, "IN_USE", "", refs)); continue; }
            if (req.Action == LaAction.DeleteWithContent)
            {
                if (!req.ContentDeleteApproved)
                { errors.Add("UNSET_MODE: 콘텐츠 삭제는 별도 명시 승인 필수(레이어 정의 삭제≠콘텐츠 삭제)."); plan.Add(new LaPlanItem(l.LayerId, l.Name, "UNAPPROVED", "", refs)); continue; }
            }
            if (l.IsCurrent)
            {
                if (replacement == null || replacement.IsLocked || replacement.IsReserved || replacement.LayerId == l.LayerId)
                { errors.Add($"CURRENT_LAYER: 대체 레이어 무효(쓰기 가능·비예약·비대상 필수)."); plan.Add(new LaPlanItem(l.LayerId, l.Name, "CURRENT_INVALID", "", refs)); continue; }
                currentChange = $"{l.Name} → {replacement.Name}(명시 대체)";
                plan.Add(new LaPlanItem(l.LayerId, l.Name, req.Action == LaAction.DeleteUnused ? "DELETE_UNUSED" : "DELETE_CONTENT", $"현재 레이어 이동 {replacement.Name} 후 삭제 · 영향 엔티티 {l.EntityCount}.", l.EntityCount));
                continue;
            }
            plan.Add(new LaPlanItem(l.LayerId, l.Name, req.Action == LaAction.DeleteUnused ? "DELETE_UNUSED" : "DELETE_CONTENT",
                req.Action == LaAction.DeleteUnused ? "빈 레이어 삭제(참조 0 검증)." : $"콘텐츠 삭제 명시 승인 · 영향 엔티티 {l.EntityCount} · 블록 변동 기록 · 전체 rollback(트랜잭션 abort).", l.EntityCount));
        }

        if (errors.Count > 0)
            return new LaResult(steps, errors, plan, "UNCHANGED", "", "result=REFUSED changeset_withheld=TRUE");

        int okCount = plan.Count(p => p.Status is "OFF" or "ON" or "DELETE_UNUSED" or "DELETE_CONTENT");
        steps.Add($"동작 {req.Action} · 대상 {req.Layers.Count} · 계획 {okCount}건 · 현재 레이어 변경 {currentChange}.");
        steps.Add("OFF는 삭제/동결 아님·미지 사용≠0·레이어 정의 삭제≠콘텐츠 삭제·비대상 상태 불변·단일 트랜잭션(실패 abort).");

        return new LaResult(steps, errors, plan, currentChange,
            BuildProvenance(req, plan, currentChange), BuildReceipt(req, plan, currentChange));
    }

    private static string BuildProvenance(LaRequest req, IReadOnlyList<LaPlanItem> plan, string currentChange)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-141 레이어명령 PROVENANCE]");
        sb.AppendLine($"action={req.Action} graph_revision={req.GraphRevision} content_approved={req.ContentDeleteApproved} replacement={req.ReplacementLayerId}");
        foreach (var p in plan)
            sb.AppendLine($"layer {p.LayerId} '{p.Name}': {p.Status} affected={p.AffectedEntities} {p.Detail}");
        sb.AppendLine($"current_layer_change={currentChange}");
        sb.AppendLine("off_never_deletes_or_freezes=TRUE");
        sb.AppendLine("definition_delete_not_content_delete=TRUE");
        sb.AppendLine("unknown_usage_not_zero=TRUE");
        sb.AppendLine("current_retained_unless_explicit=TRUE");
        sb.AppendLine("reserved_current_xref_locked_gates=TRUE");
        sb.AppendLine("merge=MERGE_DEFERRED");
        sb.AppendLine("rollback=TX_ABORT_NO_SUCCESS_CLAIM");
        return sb.ToString();
    }

    private static LaResult Empty(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족 — 레이어 불변(무변경).");
        return new LaResult(steps, errors, Array.Empty<LaPlanItem>(), "UNCHANGED", "", "result=REFUSED layers_immutable=TRUE");
    }

    private static string BuildReceipt(LaRequest req, IReadOnlyList<LaPlanItem> plan, string currentChange)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-141 레이어명령 RECEIPT]");
        sb.AppendLine($"action={req.Action}");
        sb.AppendLine($"targets={req.Layers?.Count ?? 0}");
        sb.AppendLine($"planned={plan.Count(p => p.Status is "OFF" or "ON" or "DELETE_UNUSED" or "DELETE_CONTENT" or "CREATE")}");
        sb.AppendLine($"current_layer_change={currentChange}");
        sb.AppendLine($"content_delete_approved={req.ContentDeleteApproved}");
        sb.AppendLine("off_never_deletes_or_freezes=TRUE");
        sb.AppendLine("unknown_usage_not_zero=TRUE");
        sb.AppendLine("non_target_states_immutable=TRUE");
        sb.AppendLine("commit_gate=SINGLE_TX_VERIFY_THEN_COMMIT");
        sb.AppendLine("viewport_and_dimstyle_layer_graph=HOST_CAPABILITY_PENDING (미완 시 삭제 거절)");
        return sb.ToString();
    }
}