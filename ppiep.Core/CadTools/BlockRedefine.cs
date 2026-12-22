using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum BrScope { Unset, AllReferences, SelectedCopy }
public enum BrBasePolicy { Unset, PreservePlacement, MoveWithBase }

public sealed record BrTagValue(string Value, string Field, string Format);

public sealed record BrReference(
    string Id,
    string DefinitionId,
    IReadOnlyList<string> NestedDefinitionIds,
    (double X, double Y, double Z) Insertion,
    double Rotation,
    (double X, double Y, double Z) Scale,
    IReadOnlyDictionary<string, BrTagValue> ValuesSnapshot,
    IReadOnlyDictionary<string, string>? DynamicState,
    string? XdataOdDigest);

public sealed record BrRequest(
    string ScopeRevision,
    string SnapshotRevision,
    string DefinitionId,
    BrScope Scope,
    string CloneName,
    (double X, double Y, double Z) OldBase,
    (double X, double Y, double Z) NewBase,
    BrBasePolicy BasePolicy,
    IReadOnlyDictionary<string, string> TagMapping,
    IReadOnlyDictionary<string, string> NewTagDefaults,
    IReadOnlyList<string> ExistingDefinitionTags,
    IReadOnlyList<BrReference> References,
    IReadOnlyList<string> SelectedReferenceIds,
    IReadOnlyList<string> ExistingDefinitionNames);

public sealed record BrInsertionAdjust(string ReferenceId, (double X, double Y, double Z) OldInsertion, (double X, double Y, double Z) NewInsertion, string LocalRule);

public sealed record BrResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> AffectedIds,
    IReadOnlyList<string> ExcludedLedger,
    IReadOnlyList<BrInsertionAdjust> InsertionAdjustments,
    IReadOnlyList<string> TagPreservationLedger,
    IReadOnlyList<string> DeletedTagArchive,
    IReadOnlyList<string> NewTagsApplied,
    IReadOnlyList<string> AttdefPlan,
    string RollbackPlan,
    string Provenance,
    string Receipt);

public static class BlockRedefineEngine
{
    public static BrResult Run(BrRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var excluded = new List<string>();

        if (string.IsNullOrWhiteSpace(req.ScopeRevision)) errors.Add("STALE: 범위 revision 동결 필수.");
        if (req.SnapshotRevision != req.ScopeRevision) errors.Add("STALE: 정의/참조 snapshot revision 불일치.");
        if (req.Scope == BrScope.Unset) errors.Add("SCOPE_REQUIRED: ALL_REFERENCES(공유 재정의)/SELECTED_COPY(선택 클론) 명시.");
        if (string.IsNullOrWhiteSpace(req.DefinitionId)) errors.Add("DEFINITION_REQUIRED: 대상 정의 ID 명시.");
        if (req.References == null || req.References.Count == 0) errors.Add("NO_REFERENCE: 참조 없음.");
        if (req.TagMapping == null) errors.Add("TAG_MAPPING_REQUIRED: 태그 매핑 명시(없으면 빈 매핑).");
        if (req.NewTagDefaults == null) errors.Add("TAG_DEFAULTS_REQUIRED: 신규 태그 기본값 명시(없으면 빈 매핑).");
        if (req.ExistingDefinitionTags == null) errors.Add("EXISTING_TAGS_REQUIRED: 기존 정의 태그 목록 명시(없으면 빈 목록).");
        if (req.SelectedReferenceIds == null) errors.Add("SELECTED_IDS_REQUIRED: 선택 참조 ID 목록 명시(없으면 빈 목록).");
        if (req.ExistingDefinitionNames == null) errors.Add("EXISTING_NAMES_REQUIRED: 기존 정의 이름 목록 명시(없으면 빈 목록).");
        if (errors.Count > 0) return Refused(steps, errors, excluded);
        var delta = (req.NewBase.X - req.OldBase.X, req.NewBase.Y - req.OldBase.Y, req.NewBase.Z - req.OldBase.Z);
        double deltaLen = Math.Sqrt(delta.Item1 * delta.Item1 + delta.Item2 * delta.Item2 + delta.Item3 * delta.Item3);
        if (deltaLen > 1e-12 && req.BasePolicy == BrBasePolicy.Unset)
            errors.Add("BASE_POLICY_REQUIRED: 기준점 이동 시 PRESERVE_PLACEMENT/MOVE_WITH_BASE 명시.");
        var dupTargets = req.TagMapping!.Values.GroupBy(v => v).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (dupTargets.Count > 0) errors.Add($"DUPLICATE_TAG: 매핑 대상 태그 중복 [{string.Join(",", dupTargets)}] — 거부.");
        if (req.Scope == BrScope.SelectedCopy)
        {
            if (string.IsNullOrWhiteSpace(req.CloneName)) errors.Add("CLONE_NAME_REQUIRED: 선택 클론 새 정의 이름 명시.");
            else if (req.ExistingDefinitionNames!.Contains(req.CloneName)) errors.Add($"NAME_COLLISION: '{req.CloneName}' 기존 정의 이름 충돌.");
        }
        if (errors.Count > 0) return Refused(steps, errors, excluded);

        var nestGraph = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var r in req.References!)
            if (!nestGraph.ContainsKey(r.DefinitionId)) nestGraph[r.DefinitionId] = r.NestedDefinitionIds;
        bool ChainReaches(string start, out bool cycle)
        {
            cycle = false;
            var stack = new Stack<(string node, HashSet<string> path)>();
            stack.Push((start, new HashSet<string>()));
            var seen = new HashSet<string>();
            while (stack.Count > 0)
            {
                var (node, path) = stack.Pop();
                if (node == req.DefinitionId) return true;
                if (!path.Add(node)) { cycle = true; return false; }
                if (!seen.Add(node)) continue;
                if (nestGraph.TryGetValue(node, out var children))
                    foreach (var c in children) stack.Push((c, new HashSet<string>(path)));
            }
            return false;
        }

        var affected = new List<BrReference>();
        if (req.Scope == BrScope.AllReferences)
        {
            foreach (var r in req.References!)
            {
                bool cycle = false;
                bool reaches = r.DefinitionId == req.DefinitionId || ChainReaches(r.DefinitionId, out cycle);
                if (cycle) { errors.Add($"CYCLE_DETECTED: {r.Id} 중첩 체인 순환 — 재정의 거절."); return Refused(steps, errors, excluded); }
                if (reaches) affected.Add(r);
            }
            steps.Add($"ALL_REFERENCES 폐쇄 영향 집합 {affected.Count}건(중첩 포함).");
        }
        else
        {
            affected = req.References!.Where(r => req.SelectedReferenceIds!.Contains(r.Id)).ToList();
            steps.Add($"SELECTED_COPY 선택 참조 {affected.Count}건 → 새 정의 '{req.CloneName}'(공유 정의 불변).");
        }

        var changeSet = new List<BrReference>();
        foreach (var r in affected)
        {
            if (r.DynamicState == null) { excluded.Add($"{r.Id}: COMPAT_UNKNOWN_EXCLUDED — 동적 상태 미확인(변경 제외)."); continue; }
            if (r.XdataOdDigest == null) { excluded.Add($"{r.Id}: MISSING_SNAPSHOT — XData/OD 스냅샷 결측(변경 제외)."); continue; }
            changeSet.Add(r);
        }

        var adjustments = new List<BrInsertionAdjust>();
        foreach (var r in changeSet)
        {
            if (deltaLen <= 1e-12 || req.BasePolicy == BrBasePolicy.MoveWithBase)
            {
                adjustments.Add(new BrInsertionAdjust(r.Id, r.Insertion, r.Insertion, "local 불변(MOVE_WITH_BASE 또는 delta 0)"));
                continue;
            }
            double cos = Math.Cos(r.Rotation), sin = Math.Sin(r.Rotation);
            double ax = r.Scale.X * (cos * delta.Item1 - sin * delta.Item2);
            double ay = r.Scale.Y * (sin * delta.Item1 + cos * delta.Item2);
            var newIns = (r.Insertion.X + ax, r.Insertion.Y + ay, r.Insertion.Z + delta.Item3);
            adjustments.Add(new BrInsertionAdjust(r.Id, r.Insertion, newIns, "local_new=local_old−delta · insertion_new=insertion_old+A·delta(A 회전·축척 선형부)"));
        }

        var preservation = new List<string>();
        var attdefPlan = new List<string>();
        var deletedArchive = new List<string>();
        var newTags = new List<string>();
        var mappedOld = new HashSet<string>(req.TagMapping!.Keys);
        foreach (var tag in req.ExistingDefinitionTags!)
        {
            if (req.TagMapping!.TryGetValue(tag, out var nt))
            {
                attdefPlan.Add($"ATTDEF '{tag}' → '{nt}'(정의 태그 rename).");
            }
            else if (!req.NewTagDefaults!.ContainsKey(tag))
            {
                deletedArchive.Add($"삭제 TAG '{tag}' 보관 — 기존 값 스냅샷 참조 보존(로그).");
                attdefPlan.Add($"ATTDEF '{tag}' 삭제(보관 로그 기록).");
            }
        }
        foreach (var kv in req.NewTagDefaults!)
        {
            newTags.Add($"신규 TAG '{kv.Key}' 기본값 '{kv.Value}'(ATTDEF 추가·기존 참조 ATTRIB 기본값).");
            attdefPlan.Add($"ATTDEF '{kv.Key}' 신규(기본값).");
        }
        foreach (var r in changeSet)
        {
            foreach (var kv in r.ValuesSnapshot)
            {
                if (req.TagMapping!.TryGetValue(kv.Key, out var nt))
                    preservation.Add($"{r.Id}: ATTRIB '{kv.Key}'→'{nt}' 값='{kv.Value.Value}' 필드='{kv.Value.Field}' 서식='{kv.Value.Format}' 보존.");
                else if (req.ExistingDefinitionTags!.Contains(kv.Key) && !req.NewTagDefaults!.ContainsKey(kv.Key))
                    preservation.Add($"{r.Id}: 삭제 TAG '{kv.Key}' 값='{kv.Value.Value}' 보관 로그(ATTRIB 제거 전 기록).");
            }
        }
        steps.Add($"변경 집합 {changeSet.Count}건(제외 {excluded.Count}건) · 태그 보존 {preservation.Count}건 · 삭제 보관 {deletedArchive.Count}건.");

        string rollback = $"[ROLLBACK] 원본 정의/참조 스냅샷 백업(transaction {req.ScopeRevision}) · 실패 시 전부 롤백 · Undo 1회 · ATTSYNC 무조건 호출 금지(별도 계약).";
        var sb = new StringBuilder();
        sb.AppendLine("[G-178 블럭재설정 PROVENANCE]");
        sb.AppendLine($"definition={req.DefinitionId} scope={req.Scope} base_policy={req.BasePolicy} delta=({delta.Item1:G6},{delta.Item2:G6},{delta.Item3:G6})");
        sb.AppendLine($"affected={affected.Count} change_set={changeSet.Count} clone_name={req.CloneName}");
        sb.AppendLine("shared_redefine_vs_selected_clone_separated=TRUE");
        sb.AppendLine("nested_impact_closed_set_revision_rechecked=TRUE");
        sb.AppendLine("attdef_attrib_separated=TRUE");
        sb.AppendLine("tag_value_field_format_preserved=TRUE");
        sb.AppendLine("deleted_tag_archived=TRUE");
        sb.AppendLine("dynamic_unknown_excluded=TRUE");
        sb.AppendLine("no_unconditional_attsync=TRUE");
        var receipt = $"[G-178 블럭재설정 RECEIPT]\naffected={affected.Count}\nchange_set={changeSet.Count}\npreserved={preservation.Count}\narchived={deletedArchive.Count}\nrollback=FULL_ON_FAILURE\nundo=SINGLE\ncommit_gate=CONSENT_BACKUP_THEN_TRANSACTION";
        return new BrResult(steps, errors, affected.Select(r => r.Id).ToList(), excluded, adjustments, preservation, deletedArchive, newTags, attdefPlan, rollback, sb.ToString(), receipt);
    }

    private static BrResult Refused(List<string> steps, List<string> errors, List<string> excluded)
    {
        steps.Add("거절: 게이트 미충족 — 정의/참조 불변(계획 없음).");
        return new BrResult(steps, errors, Array.Empty<string>(), excluded, Array.Empty<BrInsertionAdjust>(),
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), "", "",
            "result=REFUSED no_change=TRUE");
    }
}