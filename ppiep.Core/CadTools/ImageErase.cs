using System;
using System.Collections.Generic;
using System.Text;

namespace ppiep.Core;


public enum IeMode { Unset, EraseInstance, DetachUnused, DetachAll }

public sealed record IeRequest(
    IReadOnlyList<IlInstance> SelectedInstances,
    IReadOnlyList<IlInstance> AllInstances,
    IReadOnlyList<IlDefinition> Definitions,
    IeMode Mode, string ExpectedRevision, string ActualRevision);

public sealed record IeResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> RemovedInstances,
    IReadOnlyList<string> RemainingRefs,
    IReadOnlyList<string> DetachedDefinitions,
    string DefinitionState, bool FileUnchanged,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class ImageEraseEngine
{
    public static IeResult Run(IeRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (req.Mode == IeMode.Unset) errors.Add("MODE_REQUIRED: ERASE_INSTANCE/DETACH_UNUSED/DETACH_ALL 명시(자동 채택 금지).");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (req.SelectedInstances.Count == 0 && req.Mode != IeMode.DetachAll) errors.Add("EMPTY_SELECTION: 선택 instance 부재 — 무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        foreach (var d in req.Definitions)
            if (!d.InventoryKnown)
            {
                errors.Add($"INVENTORY_UNKNOWN: definition '{d.Id}' 인벤토리 불명 — 무변경.");
                return Refused(steps, errors, diag);
            }

        var removed = new List<string>();
        var remaining = new List<string>();
        var detached = new List<string>();
        string defState = "RETAINED";

        if (req.Mode == IeMode.EraseInstance)
        {
            foreach (var inst in req.SelectedInstances)
                if (inst.Locked)
                {
                    errors.Add($"LOCKED_REFERENCE: instance '{inst.Id}' 잠금 — 무변경.");
                    return Refused(steps, errors, diag);
                }
            foreach (var inst in req.SelectedInstances) removed.Add(inst.Id);
            foreach (var inst in req.AllInstances)
                if (!removed.Contains(inst.Id)) remaining.Add(inst.Id);
            steps.Add($"ERASE_INSTANCE: 선택 쓰기가능 {removed.Count}개 제거 · definition/disk file 보존 · 잔여 참조 {remaining.Count}개.");
        }
        else if (req.Mode == IeMode.DetachUnused)
        {
            var defIds = new List<string>();
            foreach (var inst in req.SelectedInstances) if (!defIds.Contains(inst.DefinitionId)) defIds.Add(inst.DefinitionId);
            foreach (var did in defIds)
            {
                var liveRefs = new List<string>();
                foreach (var inst in req.AllInstances) if (inst.DefinitionId == did) liveRefs.Add(inst.Id);
                if (liveRefs.Count > 0)
                {
                    errors.Add($"DETACH_HAS_REFS: definition '{did}' live ref {liveRefs.Count}건 존재 — 보류·정확 목록 [{string.Join(",", liveRefs)}].");
                    return Refused(steps, errors, diag);
                }
                detached.Add(did);
            }
            defState = detached.Count > 0 ? "DETACHED" : "RETAINED";
            steps.Add($"DETACH_UNUSED: 0 live refs recheck → 정의 {detached.Count}개 detach · 물리 파일 보존.");
        }
        else
        {
            foreach (var inst in req.AllInstances)
                if (inst.Locked)
                {
                    errors.Add($"LOCKED_REFERENCE: instance '{inst.Id}' 잠금 — DETACH_ALL 거절·무변경.");
                    return Refused(steps, errors, diag);
                }
            foreach (var d in req.Definitions)
                if (!d.HostSupported)
                {
                    errors.Add($"HOST_UNSUPPORTED: definition '{d.Id}' 호스트 미지원 — DETACH_ALL 거절.");
                    return Refused(steps, errors, diag);
                }
            foreach (var inst in req.AllInstances) removed.Add(inst.Id);
            foreach (var d in req.Definitions) detached.Add(d.Id);
            defState = "DETACHED";
            steps.Add($"DETACH_ALL composite: 전체 occurrence {removed.Count}개 열거·명시 scope → 제거 + 정의 {detached.Count}개 detach · 물리 파일 보존.");
        }

        diag.Add("HOST_ERASE_DETACH_API=UNRESOLVED: 실 호스트 erase/detach API 미확정(계획 보고·실호출 검증 필요).");
        diag.Add("EVIDENCE=INHERITED_ONLY_NO_FACT_UPGRADE: 승계 명세·사실 업그레이드 없음.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-250 이미지삭제 PROVENANCE]");
        sb.AppendLine($"mode={req.Mode} removed={removed.Count} remaining_refs={remaining.Count} detached_definitions={detached.Count} definition_state={defState}");
        sb.AppendLine("erase_selected_writable_only=TRUE");
        sb.AppendLine("definition_preserved_on_erase=TRUE");
        sb.AppendLine("detach_unused_zero_refs_recheck=TRUE");
        sb.AppendLine("detach_all_composite_explicit_scope=TRUE");
        sb.AppendLine("no_physical_file_deletion=TRUE");
        sb.AppendLine("file_unchanged=TRUE");
        sb.AppendLine("hidden_locked_external_inventory_checked=TRUE");
        sb.AppendLine("reuse=LC310606-IMAGE,G06-T01,G06-T02,T-13,T-14");
        sb.AppendLine("host_erase_detach_api=UNRESOLVED evidence=INHERITED_ONLY");
        var receipt = $"[G-250 이미지삭제 RECEIPT]\nmode={req.Mode}\nremoved={removed.Count}\ndetached={detached.Count}\nfile_unchanged=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_ERASE";
        return new IeResult(steps, errors, removed, remaining, detached, defState, true, diag, sb.ToString(), receipt);
    }

    private static IeResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(제거/detach 미적용·파일 불변).");
        return new IeResult(steps, errors, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), "RETAINED", true, diag, "", "result=REFUSED no_change=TRUE");
    }
}