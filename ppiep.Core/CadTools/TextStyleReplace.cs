using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum TsMode { Unset, ReplaceStyleRef, EditSharedStyle }
public enum TsScope { Unset, Selected, All, CurrentStyle }
public enum TsInlinePolicy { Unset, KeepInline, StripInline }

public sealed record TsStyle(string Id, string Name, string Revision, string FontFile, bool IsXrefDependent, bool IsLocked);

public sealed record TsObject(string Id, string StyleId, int InlineOverrideCount, bool IsXref, bool IsLocked, string Kind);

public sealed record TsRequest(
    string Revision,
    IReadOnlyList<TsStyle> Styles,
    IReadOnlyList<TsObject> Objects,
    string OldStyleId,
    string TargetStyleId,
    TsMode Mode,
    TsScope Scope,
    IReadOnlyList<string> SelectedObjectIds,
    TsInlinePolicy InlinePolicy,
    string CurrentStyleId);

public sealed record TsRefChange(string ObjectId, string OldStyleId, string NewStyleId, int OverridesStripped, string Kind);

public sealed record TsDefChange(string StyleId, string OldFont, string NewFont, IReadOnlyList<string> ConsumerIds);

public sealed record TsResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<TsRefChange> RefChanges,
    TsDefChange? DefinitionChange,
    IReadOnlyList<string> AffectedObjects,
    IReadOnlyList<string> CandidateObjects,
    IReadOnlyList<string> Diagnostics,
    IReadOnlyList<string> Exclusions,
    string Provenance,
    string Receipt);

public static class TextStyleReplaceEngine
{
    public static TsResult Run(TsRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var excl = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: revision 동결 필수.");
        if (req.Mode == TsMode.Unset) errors.Add("MODE_REQUIRED: REPLACE_STYLE_REF(참조만)/EDIT_SHARED_STYLE(정의) 명시 분리.");
        if (req.Scope == TsScope.Unset) errors.Add("SCOPE_REQUIRED: SELECTED/ALL/CURRENT_STYLE 명시.");
        if (req.InlinePolicy == TsInlinePolicy.Unset) errors.Add("INLINE_POLICY_REQUIRED: KEEP_INLINE/STRIP_INLINE 명시.");
        if (string.IsNullOrWhiteSpace(req.OldStyleId)) errors.Add("OLD_STYLE_REQUIRED: 이전 스타일 ID 명시.");
        if (string.IsNullOrWhiteSpace(req.TargetStyleId)) errors.Add("TARGET_STYLE_REQUIRED: 대상 스타일 ID 명시.");
        if (req.Styles == null || req.Objects == null) errors.Add("SNAPSHOT_REQUIRED: 스타일/객체 스냅샷 필수.");
        if (errors.Count > 0) return Refused(steps, errors, diag, excl);

        var old = req.Styles!.FirstOrDefault(s => s.Id == req.OldStyleId);
        var target = req.Styles!.FirstOrDefault(s => s.Id == req.TargetStyleId);
        if (old == null) errors.Add($"OLD_STYLE_MISSING: '{req.OldStyleId}' 부재.");
        if (target == null) errors.Add($"TARGET_STYLE_MISSING: '{req.TargetStyleId}' 부재.");
        if (old != null && old.Revision != req.Revision) errors.Add("STALE_REVISION: 원본 스타일 revision 불일치.");
        if (target != null && target.Revision != req.Revision) errors.Add("STALE_REVISION: 대상 스타일 revision 불일치.");
        if (target != null && target.IsXrefDependent) errors.Add("TARGET_XREF_DEPENDENT: xref 의존 스타일 대상 거절.");
        if (target != null && target.IsLocked) errors.Add("TARGET_LOCKED: 잠금 스타일 대상 거절.");
        if (errors.Count > 0) return Refused(steps, errors, diag, excl);

        var oldStyle = old!;
        var sameName = req.Styles!.Where(s => s.Name == oldStyle.Name && s.Id != oldStyle.Id).ToList();
        if (sameName.Count > 0)
            diag.Add($"SAME_NAME_DIFFERENT_ID: '{oldStyle.Name}' 동명 정의 {sameName.Count}건 — ID '{oldStyle.Id}'만 식별(오인 방지).");

        if (req.OldStyleId == req.TargetStyleId)
        {
            steps.Add("old==target — 무변경.");
            return new TsResult(steps, errors, Array.Empty<TsRefChange>(), null, Array.Empty<string>(), Array.Empty<string>(), diag, excl,
                "", "result=NO_CHANGE old_equals_target=TRUE");
        }

        var candidates = req.Objects!.Where(o => o.StyleId == req.OldStyleId).ToList();
        var candidateIds = candidates.Select(o => o.Id).ToList();
        IEnumerable<TsObject> scoped = req.Scope switch
        {
            TsScope.Selected => candidates.Where(o => req.SelectedObjectIds.Contains(o.Id)),
            TsScope.CurrentStyle => candidates.Where(o => o.StyleId == req.CurrentStyleId),
            _ => candidates
        };
        var scopedList = scoped.ToList();

        var refChanges = new List<TsRefChange>();
        var affected = new List<string>();
        TsDefChange? defChange = null;

        if (req.Mode == TsMode.ReplaceStyleRef)
        {
            foreach (var o in scopedList)
            {
                if (o.IsXref) { excl.Add($"{o.Id}: XREF_OBJECT_EXCLUDED"); continue; }
                if (o.IsLocked) { excl.Add($"{o.Id}: LOCKED_OBJECT_EXCLUDED"); continue; }
                int stripped = 0;
                if (o.InlineOverrideCount > 0)
                {
                    if (req.InlinePolicy == TsInlinePolicy.KeepInline)
                        diag.Add($"{o.Id}: INLINE_KEPT — override {o.InlineOverrideCount}건 유지·유효 glyph 불변 가능(별도 보고).");
                    else
                    {
                        stripped = o.InlineOverrideCount;
                        diag.Add($"{o.Id}: INLINE_STRIPPED — override {stripped}건 제거·스타일 적용(명시).");
                    }
                }
                refChanges.Add(new TsRefChange(o.Id, req.OldStyleId!, req.TargetStyleId!, stripped, o.Kind));
                affected.Add(o.Id);
            }
            steps.Add($"REPLACE_STYLE_REF: 참조 교체 {refChanges.Count}건(후보 {candidateIds.Count}건 중 범위 {scopedList.Count}건) · 공유 정의 불변");
        }
        else
        {
            var consumers = candidates.Where(o => !o.IsXref && !o.IsLocked).Select(o => o.Id).ToList();
            foreach (var o in candidates.Where(o => o.IsXref || o.IsLocked))
                excl.Add($"{o.Id}: {(o.IsXref ? "XREF" : "LOCKED")}_OBJECT_EXCLUDED");
            defChange = new TsDefChange(old!.Id, old.FontFile, target!.FontFile, consumers);
            affected.AddRange(consumers);
            steps.Add($"EDIT_SHARED_STYLE: 정의 '{old.Name}' 폰트 {old.FontFile}→{target.FontFile} · 소비처 {consumers.Count}건 영향 · 참조 불변");
            if (req.Scope != TsScope.All)
                diag.Add("DEFINITION_EDIT_SCOPE: 정의 편집은 공유 소비처 전체 영향 — 범위 선택과 무관(별도 동작).");
        }

        if (affected.Count != scopedList.Count && req.Mode == TsMode.ReplaceStyleRef)
            diag.Add($"IMPACT_DIFF: 범위 {scopedList.Count}건 vs 실제 영향 {affected.Count}건(제외 {excl.Count}건).");
        diag.Add("GLYPH_RENDERING_UNKNOWN: 실제 glyph 렌더링/regeneration 호스트 미검증 — 별도 보고(성공 단정 금지).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-211 TextStyleReplace PROVENANCE]");
        sb.AppendLine($"mode={req.Mode} scope={req.Scope} inline={req.InlinePolicy} old={req.OldStyleId} target={req.TargetStyleId}");
        sb.AppendLine($"candidates={candidateIds.Count} affected={affected.Count} ref_changes={refChanges.Count} definition_change={(defChange != null ? 1 : 0)}");
        sb.AppendLine("reference_rebind_vs_definition_edit_separated=TRUE");
        sb.AppendLine("same_name_not_identity_id_only=TRUE");
        sb.AppendLine("inline_override_policy_explicit=TRUE");
        sb.AppendLine("xref_locked_stale_unchanged=TRUE");
        sb.AppendLine("glyph_rendering=UNKNOWN");
        sb.AppendLine("zwcad_override_scope_regeneration=UNRESOLVED");
        var receipt = $"[G-211 TextStyleReplace RECEIPT]\nref_changes={refChanges.Count}\ndefinition_changes={(defChange != null ? 1 : 0)}\naffected={affected.Count}\nundo=SINGLE\ncommit_gate=MODE_SCOPE_CONSENT_THEN_APPLY";
        return new TsResult(steps, errors, refChanges, defChange, affected, candidateIds, diag, excl, sb.ToString(), receipt);
    }

    private static TsResult Refused(List<string> steps, List<string> errors, List<string> diag, List<string> excl)
    {
        steps.Add("거절: 게이트 미충족 — 무변경.");
        return new TsResult(steps, errors, Array.Empty<TsRefChange>(), null, Array.Empty<string>(), Array.Empty<string>(), diag, excl, "", "result=REFUSED no_change=TRUE");
    }
}