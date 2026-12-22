using System;
using System.Collections.Generic;
using System.Text;

namespace ppiep.Core;


public sealed record IuRequest(
    IReadOnlyList<IlInstance> SelectedInstances,
    IReadOnlyList<IlInstance> AllInstances,
    IReadOnlyList<IlDefinition> Definitions,
    string ExpectedRevision, string ActualRevision);

public sealed record IuDefResult(string DefinitionId, string FileRef, string Outcome, IlDefState BeforeState, IlDefState AfterState,
    IReadOnlyList<string> AffectedInstances, bool DisplayChanged, bool PlacementPathPreserved);

public sealed record IuResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<IuDefResult> Definitions,
    int UniqueDefinitions, int TotalAffectedInstances,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class ImageUnloadEngine
{
    public static IuResult Run(IuRequest req)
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
        steps.Add($"선택 instance {req.SelectedInstances.Count}개 → 고유 definition {defIds.Count}개 dedup(정의별 1회 unload).");

        var results = new List<IuDefResult>();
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
                results.Add(new IuDefResult(did, def?.FileRef ?? "", "INVENTORY_UNKNOWN", IlDefState.Loaded, IlDefState.Loaded, affected, false, true));
                errors.Add($"INVENTORY_UNKNOWN: definition '{did}' 인벤토리 불명 — 무변경.");
                continue;
            }
            if (def.CurrentState == IlDefState.Unloaded)
            {
                results.Add(new IuDefResult(did, def.FileRef, "NO_CHANGE", IlDefState.Unloaded, IlDefState.Unloaded, affected, false, true));
                steps.Add($"definition {did}: 이미 UNLOADED → NO_CHANGE(영향 instance {affected.Count}).");
                continue;
            }
            if (!def.HostSupported)
            {
                results.Add(new IuDefResult(did, def.FileRef, "HOST_UNSUPPORTED", IlDefState.Loaded, IlDefState.Loaded, affected, false, true));
                errors.Add($"HOST_UNSUPPORTED: definition '{did}' 호스트 미지원 — 무변경.");
                continue;
            }
            bool anyLocked = false;
            foreach (var inst in req.AllInstances) if (inst.DefinitionId == did && inst.Locked) anyLocked = true;
            if (anyLocked)
            {
                results.Add(new IuDefResult(did, def.FileRef, "LOCKED_REFERENCE", IlDefState.Loaded, IlDefState.Loaded, affected, false, true));
                errors.Add($"LOCKED_REFERENCE: definition '{did}' 잠금 참조 — 무변경.");
                continue;
            }
            results.Add(new IuDefResult(did, def.FileRef, "UNLOADED", IlDefState.Loaded, IlDefState.Unloaded, affected, false, true));
            steps.Add($"definition {did}: LOADED→UNLOADED(resource state만) · 영향 instance {affected.Count} · 배치/path/외관 보존 · 표시 불변(hide 아님).");
        }
        diag.Add("HOST_UNLOAD_API=UNRESOLVED: 실 호스트 image definition unload API 미확정(계획 보고·실호출 검증 필요).");
        diag.Add("EVIDENCE=INHERITED_ONLY_NO_FACT_UPGRADE: 승계 명세·사실 업그레이드 없음.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-249 이미지언로드 PROVENANCE]");
        sb.AppendLine($"selected_instances={req.SelectedInstances.Count} unique_definitions={defIds.Count} total_affected={totalAffected}");
        sb.AppendLine("definition_unload_once=TRUE");
        sb.AppendLine("unload_not_per_instance_hide=TRUE");
        sb.AppendLine("placement_path_appearance_preserved=TRUE");
        sb.AppendLine("geometry_path_file_preserved=TRUE");
        sb.AppendLine("display_state_unchanged=TRUE");
        sb.AppendLine("no_change_when_already_unloaded=TRUE");
        sb.AppendLine("no_disk_file_deletion=TRUE");
        sb.AppendLine("reuse=LC310606-IMAGE,G06-T01,G06-T02,T-13,T-14");
        sb.AppendLine("host_unload_api=UNRESOLVED evidence=INHERITED_ONLY");
        var receipt = $"[G-249 이미지언로드 RECEIPT]\nunique_definitions={defIds.Count}\ntotal_affected={totalAffected}\ndisplay_changed=FALSE\nplacement_path_preserved=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_UNLOAD";
        return new IuResult(steps, errors, results, defIds.Count, totalAffected, diag, sb.ToString(), receipt);
    }

    private static IuResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(resource 미언로드).");
        return new IuResult(steps, errors, Array.Empty<IuDefResult>(), 0, 0, diag, "", "result=REFUSED no_change=TRUE");
    }
}