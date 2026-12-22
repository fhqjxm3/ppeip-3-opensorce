using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum XlValueType { String, Integer, Real }

public sealed record XlTypedValue(int DxfCode, XlValueType Type, string Value);

public sealed record XlAppData(string AppId, IReadOnlyList<XlTypedValue> Values);

public sealed record XlEntity(
    string Id,
    string CurrentLayer,
    IReadOnlyList<XlAppData> XData,
    bool IsXrefReadOnly,
    bool IsLocked);

public sealed record XlRule(
    string RuleId,
    string AppId,
    int FieldCode,
    XlValueType Type,
    string MatchValue,
    string TargetLayer,
    int Priority,
    int? MultiValueIndex);

public sealed record XlRequest(
    string Revision,
    IReadOnlyList<XlEntity> Entities,
    IReadOnlyList<XlRule> Rules,
    IReadOnlyList<string> LockedLayers,
    bool CollisionPriorityExplicit);

public sealed record XlChange(string EntityId, string OldLayer, string NewLayer, string RuleId, string MatchedValue);

public sealed record XlPreserve(string EntityId, string AppId, int ValueCount);

public sealed record XlResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<XlChange> Changes,
    IReadOnlyList<XlPreserve> XDataPreserved,
    IReadOnlyList<string> Diagnostics,
    IReadOnlyList<string> Exclusions,
    string Provenance,
    string Receipt);

public static class XData2LayerEngine
{
    public static XlResult Run(XlRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var excl = new List<string>();
        var preserve = new List<XlPreserve>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: revision 동결 필수.");
        if (req.Rules == null || req.Rules.Count == 0) errors.Add("MAPPING_REQUIRED: 명시 매핑 규칙 테이블 필수(자동 첫 매칭 금지).");
        if (req.Entities == null || req.Entities.Count == 0) errors.Add("NO_ENTITY: 대상 객체 없음.");
        if (errors.Count > 0) return Refused(steps, errors, diag, excl, preserve);

        var changes = new List<XlChange>();
        foreach (var e in req.Entities!)
        {
            foreach (var app in e.XData)
                preserve.Add(new XlPreserve(e.Id, app.AppId, app.Values.Count));

            if (e.IsXrefReadOnly) { excl.Add($"{e.Id}: XREF_READONLY_EXCLUDED"); continue; }
            if (e.IsLocked) { excl.Add($"{e.Id}: LOCKED_OBJECT_EXCLUDED"); continue; }

            var candidates = new List<(XlRule Rule, string Value)>();
            foreach (var rule in req.Rules!)
            {
                var app = e.XData.FirstOrDefault(a => a.AppId == rule.AppId);
                if (app == null) { diag.Add($"{e.Id}/{rule.RuleId}: APPID_MISSING — '{rule.AppId}' 부재."); continue; }
                var fields = app.Values.Where(v => v.DxfCode == rule.FieldCode).ToList();
                if (fields.Count == 0) { diag.Add($"{e.Id}/{rule.RuleId}: FIELD_MISSING — 코드 {rule.FieldCode} 부재."); continue; }
                var typed = fields.Where(v => v.Type == rule.Type).ToList();
                if (typed.Count == 0) { diag.Add($"{e.Id}/{rule.RuleId}: TYPE_MISMATCH — 기대 {rule.Type} 실측 [{string.Join(",", fields.Select(f => f.Type))}]."); continue; }
                var matches = typed.Where(v => v.Value == rule.MatchValue).ToList();
                if (matches.Count == 0) continue;
                if (matches.Count > 1)
                {
                    if (rule.MultiValueIndex == null) { errors.Add($"{e.Id}/{rule.RuleId}: MULTI_VALUE — 동일 값 {matches.Count}건·명시 선택 인덱스 필수."); continue; }
                    if (rule.MultiValueIndex < 0 || rule.MultiValueIndex >= matches.Count) { errors.Add($"{e.Id}/{rule.RuleId}: MULTI_INDEX_INVALID — 범위 외."); continue; }
                    candidates.Add((rule, matches[rule.MultiValueIndex.Value].Value));
                }
                else candidates.Add((rule, matches[0].Value));
            }
            if (candidates.Count == 0) continue;

            var distinctTargets = candidates.Select(c => c.Rule.TargetLayer).Distinct().ToList();
            XlRule chosen;
            if (distinctTargets.Count > 1)
            {
                if (!req.CollisionPriorityExplicit) { errors.Add($"{e.Id}: COLLISION — 상이 레이어 [{string.Join(",", distinctTargets)}]·명시 우선순위 필수."); continue; }
                chosen = candidates.OrderBy(c => c.Rule.Priority).First().Rule;
                diag.Add($"{e.Id}: COLLISION_RESOLVED_BY_PRIORITY — '{chosen.TargetLayer}' 선택(명시 우선순위).");
            }
            else chosen = candidates[0].Rule;

            if (req.LockedLayers.Contains(chosen.TargetLayer)) { errors.Add($"{e.Id}: LAYER_LOCKED — 대상 '{chosen.TargetLayer}' 잠금."); continue; }
            if (chosen.TargetLayer == e.CurrentLayer) { diag.Add($"{e.Id}: ALREADY_ON_TARGET — 변경 없음."); continue; }
            changes.Add(new XlChange(e.Id, e.CurrentLayer, chosen.TargetLayer, chosen.RuleId, candidates.First(c => c.Rule.RuleId == chosen.RuleId).Value));
        }

        steps.Add($"레이어 소속 변경 계획 {changes.Count}건 · XData 보존 {preserve.Count}건(전량 불변) · 진단 {diag.Count}건 · 제외 {excl.Count}건");
        var sb = new StringBuilder();
        sb.AppendLine("[G-201 XData2Layer PROVENANCE]");
        sb.AppendLine($"rules={req.Rules!.Count} entities={req.Entities!.Count} changes={changes.Count}");
        sb.AppendLine("patch_id=PATCH310603-G-201");
        sb.AppendLine("original_product_behavior=UNKNOWN");
        sb.AppendLine("title_body_conflict_patch_retained=TRUE");
        sb.AppendLine("explicit_mapping_only_no_auto_first_match=TRUE");
        sb.AppendLine("multi_value_explicit_index_required=TRUE");
        sb.AppendLine("collision_explicit_priority_required=TRUE");
        sb.AppendLine("typed_value_checked_string_integer_real=TRUE");
        sb.AppendLine("xdata_unchanged=TRUE");
        sb.AppendLine("selected_entity_layer_only=TRUE");
        var receipt = $"[G-201 XData2Layer RECEIPT]\nchanges={changes.Count}\nxdata_preserved={preserve.Count}\nxdata_unchanged=TRUE\nunrelated_changes=0\nundo=SINGLE\ncommit_gate=MAPPING_CONSENT_THEN_ASSIGN";
        return new XlResult(steps, errors, changes, preserve, diag, excl, sb.ToString(), receipt);
    }

    private static XlResult Refused(List<string> steps, List<string> errors, List<string> diag, List<string> excl, List<XlPreserve> preserve)
    {
        steps.Add("거절: 게이트 미충족 — 소속 불변·XData 불변.");
        return new XlResult(steps, errors, Array.Empty<XlChange>(), preserve, diag, excl, "", "result=REFUSED no_change=TRUE xdata_unchanged=TRUE");
    }
}