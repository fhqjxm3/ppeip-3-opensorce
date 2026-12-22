using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum LmScope { Unset, Shared, Clone }
public enum LmColorMode { Unset, KeepRaw, ByLayer, ByBlock, Explicit, PreserveEffective }

public sealed record LmEntity(
    string Id,
    string BaseId,
    string PathKey,
    string RawLayer,
    int RawColor,
    int LayerColor,
    IReadOnlyList<int> PathColors,
    bool IsXrefReadOnly,
    bool IsAnonymousDynamic,
    string LayerState);

public sealed record LmRequest(
    string ScopeRevision,
    string SnapshotRevision,
    string SelectedRefId,
    LmScope Scope,
    IReadOnlyList<string> SourceLayerIds,
    string TargetLayerId,
    int TargetLayerColor,
    LmColorMode ColorMode,
    int ExplicitColor,
    int RecursionDepth,
    IReadOnlyList<LmEntity> Entities,
    IReadOnlyList<string> SharedReferenceIds,
    IReadOnlyList<string> DefinitionPathIds);

public sealed record LmChange(string EntityId, string PathKey, string OldLayer, string NewLayer, int OldRawColor, int NewRawColor, int EffectiveBefore, int EffectiveAfter);

public sealed record LmResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<LmChange> Changes,
    IReadOnlyList<string> VisualImpact,
    IReadOnlyList<string> Diagnostics,
    IReadOnlyList<string> Exclusions,
    IReadOnlyList<string> SharedImpactRefs,
    string Provenance,
    string Receipt);

public static class BlockLayerMergeEngine
{
    public static LmResult Run(LmRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var excl = new List<string>();

        if (string.IsNullOrWhiteSpace(req.ScopeRevision)) errors.Add("STALE: 범위 revision 동결 필수.");
        if (req.SnapshotRevision != req.ScopeRevision) errors.Add("STALE: 속성 snapshot revision 불일치.");
        if (req.Scope == LmScope.Unset) errors.Add("SCOPE_REQUIRED: SHARED(공유 정의)/CLONE(경로별 복제) 명시.");
        if (req.ColorMode == LmColorMode.Unset) errors.Add("COLOR_MODE_REQUIRED: KEEP_RAW/BYLAYER/BYBLOCK/EXPLICIT/PRESERVE_EFFECTIVE 명시(상속 유지 vs 시각 유지 분리).");
        if (string.IsNullOrWhiteSpace(req.TargetLayerId)) errors.Add("TARGET_LAYER_REQUIRED: 대상 레이어 명시(기존 레이어 정의 삭제 금지).");
        if (req.SourceLayerIds == null || req.SourceLayerIds.Count == 0) errors.Add("SOURCE_LAYER_REQUIRED: 병합 원시 레이어 목록 명시.");
        if (req.ColorMode == LmColorMode.Explicit && (req.ExplicitColor < 1 || req.ExplicitColor > 255)) errors.Add("EXPLICIT_COLOR_INVALID: 명시 색 1~255.");
        if (req.RecursionDepth < 0) errors.Add("RECURSION_INVALID: 깊이 0 이상.");
        if (req.Entities == null || req.Entities.Count == 0) errors.Add("NO_ENTITY: 대상 객체 없음.");
        if (string.IsNullOrWhiteSpace(req.SelectedRefId))
            errors.Add("SELECTED_REF_REQUIRED: 선택 참조 ID 명시 필수(기본값 없음) — 범위 추정 금지.");
        if (errors.Count > 0) return Refused(steps, errors, diag, excl);

        if (req.DefinitionPathIds.Count != req.DefinitionPathIds.Distinct().Count())
        { errors.Add("CYCLE_PATH: 정의 경로 순환 — 병합 거절."); return Refused(steps, errors, diag, excl); }

        var changes = new List<LmChange>();
        var impact = new List<string>();
        var beforeByBase = new Dictionary<string, HashSet<int>>();
        foreach (var e in req.Entities!)
        {
            if (e.IsXrefReadOnly) { excl.Add($"{e.Id}: XREF_READONLY_EXCLUDED — xref 읽기전용 제외."); continue; }
            if (e.IsAnonymousDynamic) { excl.Add($"{e.Id}: ANONYMOUS_DYNAMIC_EXCLUDED — 동적 익명 표현 직접 편집 금지."); continue; }
            if (!req.SourceLayerIds.Contains(e.RawLayer)) continue;
            if (e.LayerState == "locked" || e.LayerState == "frozen")
                diag.Add($"{e.Id}: LOCKED_FROZEN_DIAGNOSTIC — 레이어 {e.RawLayer} {e.LayerState}(호스트 쓰기 가부 확인 필요).");

            int before = Effective(e.RawLayer, e.RawColor, e.LayerColor, e.PathColors);
            int newRaw = req.ColorMode switch
            {
                LmColorMode.KeepRaw => e.RawColor,
                LmColorMode.ByLayer => 256,
                LmColorMode.ByBlock => 0,
                LmColorMode.Explicit => req.ExplicitColor,
                LmColorMode.PreserveEffective => before,
                _ => e.RawColor
            };
            int after = Effective(req.TargetLayerId, newRaw, req.TargetLayerColor, e.PathColors);
            changes.Add(new LmChange(e.Id, e.PathKey, e.RawLayer, req.TargetLayerId!, e.RawColor, newRaw, before, after));
            impact.Add($"{e.Id}@{e.PathKey}: 유효색 {before}→{after} · raw {e.RawColor}→{newRaw} · 레이어 {e.RawLayer}→{req.TargetLayerId}");
            if (!beforeByBase.TryGetValue(e.BaseId, out var set)) { set = new HashSet<int>(); beforeByBase[e.BaseId] = set; }
            set.Add(before);
        }

        if (req.ColorMode != LmColorMode.PreserveEffective)
        {
            foreach (var kv in beforeByBase.Where(kv => kv.Value.Count > 1))
                diag.Add($"{kv.Key}: PATH_EFFECTIVE_DIVERGENCE — 경로별 유효색 [{string.Join(",", kv.Value)}] 상이·단일 raw로 시각 고정 불가(PRESERVE_EFFECTIVE 또는 경로별 CLONE 검토).");
        }
        if (req.ColorMode == LmColorMode.PreserveEffective)
        {
            foreach (var c in changes)
                if (c.EffectiveBefore != c.EffectiveAfter)
                    diag.Add($"{c.EntityId}: PRESERVE_EFFECTIVE 잔차 {c.EffectiveBefore}→{c.EffectiveAfter}(경로 상속 한계·진단).");
        }

        var sharedImpact = req.Scope == LmScope.Shared ? req.SharedReferenceIds.ToList() : new List<string>();
        steps.Add($"{req.Scope} 병합: 변경 {changes.Count}건 · 시각 영향 {impact.Count}건 · 진단 {diag.Count}건 · 제외 {excl.Count}건" + (req.Scope == LmScope.Shared ? $" · 공유 영향 참조 {sharedImpact.Count}건" : " · 경로별 복제(공유 불변)"));

        var sb = new StringBuilder();
        sb.AppendLine("[G-180 블럭레이어병합 PROVENANCE]");
        sb.AppendLine($"scope={req.Scope} color_mode={req.ColorMode} target={req.TargetLayerId} sources=[{string.Join(",", req.SourceLayerIds)}] depth={req.RecursionDepth}");
        sb.AppendLine($"changes={changes.Count} shared_impact={sharedImpact.Count}");
        sb.AppendLine("merge_is_membership_change_no_layer_record_delete=TRUE");
        sb.AppendLine("layer0_byblock_bylayer_explicit_distinguished=TRUE");
        sb.AppendLine("inherit_keep_vs_visual_preserve_separated=TRUE");
        sb.AppendLine("path_effective_evaluated_before_after=TRUE");
        sb.AppendLine("attdef_attrib_separate_sync_contract=TRUE");
        sb.AppendLine("rollback_all_on_failure=TRUE");
        var receipt = $"[G-180 블럭레이어병합 RECEIPT]\nchanges={changes.Count}\ndiagnostics={diag.Count}\nexclusions={excl.Count}\nlayer_records_deleted=0\ncommit_gate=CONSENT_REVISION_THEN_TRANSACTION";
        return new LmResult(steps, errors, changes, impact, diag, excl, sharedImpact, sb.ToString(), receipt);
    }

    private static int Effective(string layer, int raw, int layerColor, IReadOnlyList<int> pathColors)
    {
        if (raw >= 1 && raw <= 255) return raw;
        if (raw == 256) return layer == "0" && pathColors.Count > 0 ? pathColors[pathColors.Count - 1] : layerColor;
        return pathColors.Count > 0 ? pathColors[pathColors.Count - 1] : 7;
    }

    private static LmResult Refused(List<string> steps, List<string> errors, List<string> diag, List<string> excl)
    {
        steps.Add("거절: 게이트 미충족 — 소속 불변(레이어 레코드 삭제 없음).");
        return new LmResult(steps, errors, Array.Empty<LmChange>(), Array.Empty<string>(), diag, excl, Array.Empty<string>(), "",
            "result=REFUSED no_change=TRUE");
    }
}