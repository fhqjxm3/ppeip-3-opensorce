using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum BnScope { Unset, Definition, SelectedClone }
public enum BnNamePolicy { Unset, OrdinalIgnoreCase, Ordinal, UnicodeNormalized }
public enum BnConflictPolicy { Unset, Reject, ChooseNew }

public sealed record BnRef(string Id, string DefinitionId, IReadOnlyList<string> NestedDefinitionIds);

public sealed record BnRequest(
    string ScopeRevision,
    string SnapshotRevision,
    string DefinitionId,
    string EffectiveName,
    string ProposedName,
    string AlternativeName,
    BnScope Scope,
    BnNamePolicy NamePolicy,
    BnConflictPolicy ConflictPolicy,
    IReadOnlyList<string> ExistingNames,
    IReadOnlyList<BnRef> References,
    IReadOnlyList<string> SelectedRefIds,
    bool IsAnonymousDynamic,
    bool IsXrefDependent,
    bool IsSystemDefinition,
    IReadOnlyList<string> ExternalNameRefs);

public sealed record BnResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    string FinalName,
    bool CaseOnlyChange,
    IReadOnlyList<string> AffectedIds,
    IReadOnlyList<string> ExternalImpactLog,
    string Provenance,
    string Receipt);

public static class BlockRenameEngine
{
    public static BnResult Run(BnRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var external = new List<string>();

        if (string.IsNullOrWhiteSpace(req.ScopeRevision)) errors.Add("STALE: 범위 revision 동결 필수.");
        if (req.SnapshotRevision != req.ScopeRevision) errors.Add("STALE: 이름 snapshot revision 불일치.");
        if (req.Scope == BnScope.Unset) errors.Add("SCOPE_REQUIRED: DEFINITION(공유 rename)/SELECTED_CLONE(선택 복제·재연결) 명시.");
        if (req.NamePolicy == BnNamePolicy.Unset) errors.Add("NAME_POLICY_REQUIRED: 호스트 이름 동등성 비교기 명시(ORDINAL_IGNORE_CASE/ORDINAL/UNICODE_NORMALIZED).");
        if (req.ConflictPolicy == BnConflictPolicy.Unset) errors.Add("CONFLICT_POLICY_REQUIRED: REJECT/CHOOSE_NEW 명시(암묵 병합 금지).");
        if (string.IsNullOrWhiteSpace(req.ProposedName)) errors.Add("NAME_REQUIRED: 제안 이름 명시.");
        if (string.IsNullOrWhiteSpace(req.DefinitionId) || string.IsNullOrWhiteSpace(req.EffectiveName)) errors.Add("DEFINITION_REQUIRED: 정의 ID/현재 이름 명시.");
        if (req.IsAnonymousDynamic) errors.Add("EXCLUDED_DEFINITION: 익명 동적 표현 이름 — 영속 키 아님(조건부 동적 원정의만·미지원 거절).");
        if (req.IsXrefDependent) errors.Add("EXCLUDED_DEFINITION: xref 외부 종속 정의 — 이름 변경 제외.");
        if (req.IsSystemDefinition) errors.Add("EXCLUDED_DEFINITION: 시스템 정의(*Model_Space 등) — 제외.");
        if (errors.Count > 0) return Refused(steps, errors, external);

        StringComparer comparer = req.NamePolicy switch
        {
            BnNamePolicy.Ordinal => StringComparer.Ordinal,
            BnNamePolicy.OrdinalIgnoreCase => StringComparer.OrdinalIgnoreCase,
            _ => StringComparer.OrdinalIgnoreCase
        };
        bool EqualsPolicy(string a, string b)
        {
            if (req.NamePolicy == BnNamePolicy.UnicodeNormalized)
                return comparer.Equals(a.Normalize(NormalizationForm.FormC), b.Normalize(NormalizationForm.FormC));
            return comparer.Equals(a, b);
        }

        string final = req.ProposedName!;
        bool caseOnly = StringComparer.OrdinalIgnoreCase.Equals(req.EffectiveName, final) && !StringComparer.Ordinal.Equals(req.EffectiveName, final);
        var collisions = req.ExistingNames.Where(n => !StringComparer.Ordinal.Equals(n, req.EffectiveName) && EqualsPolicy(n, final)).ToList();
        if (collisions.Count > 0 && !caseOnly)
        {
            if (req.ConflictPolicy == BnConflictPolicy.Reject)
            { errors.Add($"NAME_COLLISION: '{final}' 호스트 동등성 충돌 [{string.Join(",", collisions)}] — 거부(암묵 병합 금지)."); return Refused(steps, errors, external); }
            if (string.IsNullOrWhiteSpace(req.AlternativeName))
            { errors.Add("NEW_NAME_REQUIRED: CHOOSE_NEW 정책 — 대안 이름 명시 필수."); return Refused(steps, errors, external); }
            final = req.AlternativeName!;
            var altCollisions = req.ExistingNames.Where(n => !StringComparer.Ordinal.Equals(n, req.EffectiveName) && EqualsPolicy(n, final)).ToList();
            if (altCollisions.Count > 0)
            { errors.Add($"NAME_COLLISION: 대안 '{final}'도 충돌 [{string.Join(",", altCollisions)}] — 거부."); return Refused(steps, errors, external); }
            steps.Add($"충돌 → 대안 이름 '{final}' 채택(명시 선택·암묵 병합 없음).");
        }
        if (caseOnly) steps.Add($"CASE_ONLY_CHANGE: '{req.EffectiveName}' → '{final}' 대소문자만 변경(별도 상태·호스트 프로필 기록).");

        var affected = new List<string>();
        if (req.Scope == BnScope.Definition)
        {
            var nest = new Dictionary<string, IReadOnlyList<string>>();
            foreach (var r in req.References)
                if (!nest.ContainsKey(r.DefinitionId)) nest[r.DefinitionId] = r.NestedDefinitionIds;
            foreach (var r in req.References)
            {
                if (r.DefinitionId == req.DefinitionId) { affected.Add(r.Id); continue; }
                var seen = new HashSet<string>();
                var stack = new Stack<string>();
                stack.Push(r.DefinitionId);
                bool reaches = false;
                while (stack.Count > 0)
                {
                    var node = stack.Pop();
                    if (node == req.DefinitionId) { reaches = true; break; }
                    if (!seen.Add(node)) continue;
                    if (nest.TryGetValue(node, out var ch)) foreach (var c in ch) stack.Push(c);
                }
                if (reaches) affected.Add(r.Id);
            }
            steps.Add($"DEFINITION 공유 rename '{req.EffectiveName}'→'{final}' · 직접+중첩 영향 {affected.Count}건.");
        }
        else
        {
            affected = req.References.Where(r => req.SelectedRefIds.Contains(r.Id)).ToList().Select(r => r.Id).ToList();
            steps.Add($"SELECTED_CLONE 선택 {affected.Count}건 → 새 정의 '{final}' 복제·재연결(공유 정의 이름 불변).");
        }

        foreach (var ext in req.ExternalNameRefs)
            external.Add($"이름 의존 외부 참조/스크립트 '{ext}' — 영향 로그(자동 수정 금지·수동 확인 필요).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-179 블럭이름변경 PROVENANCE]");
        sb.AppendLine($"definition={req.DefinitionId} old={req.EffectiveName} new={final} scope={req.Scope} name_policy={req.NamePolicy} conflict_policy={req.ConflictPolicy}");
        sb.AppendLine($"case_only_change={caseOnly} affected={affected.Count} external_impact={external.Count}");
        sb.AppendLine("display_name_vs_identifier_separated=TRUE");
        sb.AppendLine("no_implicit_definition_merge=TRUE");
        sb.AppendLine("anonymous_dynamic_not_persistent_key=TRUE");
        sb.AppendLine("reference_id_insertion_att_od_xdata_preserved=TRUE");
        sb.AppendLine("external_name_refs_log_only_no_auto_fix=TRUE");
        var receipt = $"[G-179 블럭이름변경 RECEIPT]\nfinal_name={final}\ncase_only={caseOnly}\naffected={affected.Count}\nexternal_log={external.Count}\nrollback=ON_CANCEL_OR_FAILURE\ncommit_gate=CONSENT_REVISION_THEN_HOST_TRANSACTION";
        return new BnResult(steps, errors, final, caseOnly, affected, external, sb.ToString(), receipt);
    }

    private static BnResult Refused(List<string> steps, List<string> errors, List<string> external)
    {
        steps.Add("거절: 게이트 미충족 — 이름 불변(계획 없음).");
        return new BnResult(steps, errors, "", false, Array.Empty<string>(), external, "", "result=REFUSED no_rename=TRUE");
    }
}