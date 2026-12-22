using System;
using System.Collections.Generic;
using System.Text;

namespace ppiep.Core;


public enum IlDefState { Unloaded, Loaded }

public sealed record IlInstance(string Id, string DefinitionId, bool Visible, bool Locked, bool Nested, bool InScope);

public sealed record IlDefinition(string Id, string FileRef, bool FileAccessible, IlDefState CurrentState, bool HostSupported, bool InventoryKnown);

public sealed record IlRequest(
    IReadOnlyList<IlInstance> SelectedInstances,
    IReadOnlyList<IlInstance> AllInstances,
    IReadOnlyList<IlDefinition> Definitions,
    string ExpectedRevision, string ActualRevision);

public sealed record IlDefResult(string DefinitionId, string FileRef, string Outcome, IlDefState BeforeState, IlDefState AfterState,
    IReadOnlyList<string> AffectedInstances, bool DisplayChanged);

public sealed record IlResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<IlDefResult> Definitions,
    int UniqueDefinitions, int TotalAffectedInstances,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class ImageLoadEngine
{
    public static IlResult Run(IlRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (req.SelectedInstances.Count == 0) errors.Add("EMPTY_SELECTION: 선택 instance 부재 — 무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        var defIds = new List<string>();
        foreach (var inst in req.SelectedInstances)
            if (!defIds.Contains(inst.DefinitionId)) defIds.Add(inst.DefinitionId);
        steps.Add($"선택 instance {req.SelectedInstances.Count}개 → 고유 definition {defIds.Count}개 dedup.");

        var results = new List<IlDefResult>();
        int totalAffected = 0;
        foreach (var did in defIds)
        {
            IlDefinition? def = null;
            foreach (var d in req.Definitions) if (d.Id == did) { def = d; break; }
            var affected = new List<string>();
            foreach (var inst in req.AllInstances) if (inst.DefinitionId == did) affected.Add(inst.Id);
            totalAffected += affected.Count;

            if (def == null || !def.InventoryKnown)
            {
                results.Add(new IlDefResult(did, def?.FileRef ?? "", "INVENTORY_UNKNOWN", IlDefState.Unloaded, IlDefState.Unloaded, affected, false));
                errors.Add($"INVENTORY_UNKNOWN: definition '{did}' 인벤토리 불명 — 무변경.");
                continue;
            }
            if (def.CurrentState == IlDefState.Loaded)
            {
                results.Add(new IlDefResult(did, def.FileRef, "NO_CHANGE", IlDefState.Loaded, IlDefState.Loaded, affected, false));
                steps.Add($"definition {did}: 이미 LOADED → NO_CHANGE(영향 instance {affected.Count}).");
                continue;
            }
            if (!def.FileAccessible)
            {
                results.Add(new IlDefResult(did, def.FileRef, "FILE_MISSING", IlDefState.Unloaded, IlDefState.Unloaded, affected, false));
                errors.Add($"FILE_MISSING: definition '{did}' 파일 접근 실패 — 이전 상태 보존.");
                continue;
            }
            if (!def.HostSupported)
            {
                results.Add(new IlDefResult(did, def.FileRef, "HOST_UNSUPPORTED", IlDefState.Unloaded, IlDefState.Unloaded, affected, false));
                errors.Add($"HOST_UNSUPPORTED: definition '{did}' 호스트 미지원 — 무변경.");
                continue;
            }
            bool anyLocked = false;
            foreach (var inst in req.AllInstances) if (inst.DefinitionId == did && inst.Locked) anyLocked = true;
            if (anyLocked)
            {
                results.Add(new IlDefResult(did, def.FileRef, "LOCKED_REFERENCE", IlDefState.Unloaded, IlDefState.Unloaded, affected, false));
                errors.Add($"LOCKED_REFERENCE: definition '{did}' 잠금 참조 — 무변경.");
                continue;
            }
            results.Add(new IlDefResult(did, def.FileRef, "LOADED", IlDefState.Unloaded, IlDefState.Loaded, affected, false));
            steps.Add($"definition {did}: UNLOADED→LOADED(resource load) · 영향 instance {affected.Count}(숨김/중첩 포함) · 표시 불변(LOAD≠VISIBLE).");
        }
        diag.Add("HOST_LOAD_API=UNRESOLVED: 실 호스트 image definition load API 미확정(계획 보고·실호출 검증 필요).");
        diag.Add("DISPLAY_POLICY=UNRESOLVED: 인스턴스별 표시(숨김) 정책 미확정 — LOAD는 표시 변경 아님.");
        diag.Add("EVIDENCE=INHERITED_ONLY_NO_FACT_UPGRADE: 승계 명세·사실 업그레이드 없음·validation NOT_RUN.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-248 이미지로드 PROVENANCE]");
        sb.AppendLine($"selected_instances={req.SelectedInstances.Count} unique_definitions={defIds.Count} total_affected={totalAffected}");
        sb.AppendLine("definition_level_dedup=TRUE");
        sb.AppendLine("load_not_visible=TRUE");
        sb.AppendLine("display_separate_policy=TRUE");
        sb.AppendLine("file_failure_retains_prior_state=TRUE");
        sb.AppendLine("full_inventory_hidden_locked_nested_outscope=TRUE");
        sb.AppendLine("no_change_when_already_loaded=TRUE");
        sb.AppendLine("no_disk_file_deletion=TRUE");
        sb.AppendLine("reuse=LC310606-IMAGE,G06-T01,G06-T02,T-13,T-14");
        sb.AppendLine("host_load_api=UNRESOLVED evidence=INHERITED_ONLY");
        var receipt = $"[G-248 이미지로드 RECEIPT]\nunique_definitions={defIds.Count}\ntotal_affected={totalAffected}\ndisplay_changed=FALSE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_LOAD";
        return new IlResult(steps, errors, results, defIds.Count, totalAffected, diag, sb.ToString(), receipt);
    }

    private static IlResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(resource 미로드).");
        return new IlResult(steps, errors, Array.Empty<IlDefResult>(), 0, 0, diag, "", "result=REFUSED no_change=TRUE");
    }
}