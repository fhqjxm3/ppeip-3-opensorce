using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum LyaOperation { HIDE, SHOW, CHANGE_STYLE, DELETE }
public enum LyaScope { GROUP_ONLY, SHARED_LAYER_ALLOWED }

public sealed record LyaLayerRef(string LayerId, string Name, IReadOnlyList<string> OwnerGroupIds, int ForeignObjectCount);
public sealed record LyaMember(string Handle, string GroupId, string LayerId);
public sealed record LyaPlanEntry(string LayerId, string Mode, int TargetCount, int ForeignAffected, string Note);

public sealed record LyaRequest(
    string ExpectedRevision, string ActualRevision, string MarkerGroupId,
    IReadOnlyList<string> RequestedLayerIds, IReadOnlyList<LyaLayerRef> Layers, IReadOnlyList<LyaMember> Members,
    LyaOperation Operation, LyaScope Scope, string NewStyle);

public sealed record LyaResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<LyaPlanEntry> Plan,
    IReadOnlyList<string> ChangedTargets, int GlobalLayerChanges, bool PerObjectFallback,
    bool OwnershipSeparated, bool HideDeleteSeparate, bool SilentGlobalChange, int ForeignAffectedTotal,
    string Manifest, string Provenance, string Receipt);

public static class AnalysisLayerEngine
{
    public static LyaResult Run(LyaRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var plan = new List<LyaPlanEntry>();
        var targets = new List<string>();
        var layers = req.Layers ?? new List<LyaLayerRef>();
        var members = req.Members ?? new List<LyaMember>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_DRAWING: drawing revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (string.IsNullOrWhiteSpace(req.MarkerGroupId)) errors.Add("GROUP_NOT_FOUND: 분석 결과 그룹 ID 미지정.");
        else if (!members.Any(m => m.GroupId == req.MarkerGroupId))
            errors.Add($"GROUP_NOT_FOUND: '{req.MarkerGroupId}' 그룹 구성원 0건 — 대상 identity 불명.");
        var requested = req.RequestedLayerIds ?? new List<string>();
        if (requested.Count == 0) errors.Add("INCOMPLETE_INPUT: 요청 레이어 없음.");
        if (req.Operation == LyaOperation.DELETE)
            errors.Add("DELETE_SEPARATE: 삭제는 숨김과 별도 작업 — 본 명령 범위 밖(별도 게이트 필요).");
        if (req.Operation == LyaOperation.CHANGE_STYLE && string.IsNullOrWhiteSpace(req.NewStyle))
            errors.Add("UNSUPPORTED: CHANGE_STYLE에 스타일 지정 없음(기본값 자동 채택 금지).");

        foreach (var id in requested)
        {
            var lr = layers.FirstOrDefault(l => l.LayerId == id);
            if (lr == null) { errors.Add($"LAYER_NOT_FOUND: 레이어 '{id}' 미존재 — exact ID 해석 실패."); continue; }
            var owners = lr.OwnerGroupIds ?? new List<string>();
            if (!owners.Contains(req.MarkerGroupId))
                errors.Add($"NOT_OWNED: 레이어 '{id}' 소유 그룹({string.Join(",", owners)})에 '{req.MarkerGroupId}' 없음 — 소유권 분리 위반.");
        }

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(revision·그룹·레이어 identity·소유권·삭제 분리 확인).");
            return new LyaResult(steps, errors, plan, targets, 0, false, true, true, false, 0,
                "", "result=REFUSED no_change=TRUE", "");
        }

        int global = 0, foreignTotal = 0;
        bool perObject = false;
        foreach (var id in requested)
        {
            var lr = layers.First(l => l.LayerId == id);
            int groupMembers = members.Count(m => m.LayerId == id && m.GroupId == req.MarkerGroupId);
            int foreign = lr.ForeignObjectCount;
            string opName = req.Operation == LyaOperation.HIDE ? "HIDE"
                : req.Operation == LyaOperation.SHOW ? "SHOW"
                : "STYLE(" + req.NewStyle + ")";

            if (foreign <= 0)
            {
                plan.Add(new LyaPlanEntry(id, "GLOBAL_LAYER_" + opName.Split('(')[0], groupMembers, 0,
                    "그룹 전용 레이어 — 전역 레이어 변경 허용"));
                global++;
                targets.Add(id);
            }
            else if (req.Scope == LyaScope.GROUP_ONLY)
            {
                perObject = true;
                plan.Add(new LyaPlanEntry(id, "PER_OBJECT_" + opName.Split('(')[0], groupMembers, 0,
                    $"공용 객체 {foreign}건 존재 — 전역 레이어 변경 금지, 그룹 객체만 개별 처리(전역 조용한 변경 없음)"));
                foreach (var m in members.Where(m => m.LayerId == id && m.GroupId == req.MarkerGroupId))
                    targets.Add(m.Handle);
            }
            else
            {
                plan.Add(new LyaPlanEntry(id, "GLOBAL_LAYER_" + opName.Split('(')[0], groupMembers, foreign,
                    $"공용 레이어 전역 변경 — 외부 객체 {foreign}건 영향 명시 승인(SHARED_LAYER_ALLOWED)"));
                global++;
                foreignTotal += foreign;
                targets.Add(id);
            }
        }

        steps.Add($"분석레이어({req.Operation}) · 그룹 '{req.MarkerGroupId}' · 요청 레이어 {requested.Count} · 범위 {req.Scope}.");
        steps.Add($"전역 레이어 변경 {global}건 · per-object 대체 {plan.Count(p => p.Mode.StartsWith("PER_OBJECT"))}건 · 외부 객체 영향 {foreignTotal}건.");
        steps.Add("소유권 분리: 그룹 소유 레이어만 대상(비소유 레이어 거절) · 숨김과 삭제 별도(삭제는 본 명령 밖).");
        steps.Add("공용 레이어는 조용한 전역 변경 금지 — group-only면 per-object 대체안, 아니면 명시 승인 기록. 호스트 트랜잭션/receipt 세부는 UNKNOWN.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-042 분석레이어명령 PROVENANCE]");
        prov.AppendLine("ownership_separated_group_vs_user=TRUE");
        prov.AppendLine("hide_and_delete_separate=TRUE");
        prov.AppendLine("requested_layers_only=TRUE");
        prov.AppendLine("shared_layer_no_silent_global_change=TRUE");
        prov.AppendLine("per_object_alternative_when_group_only=TRUE");
        prov.AppendLine("reuse=TECH-CAD-001|32-02 LayerRef(원본 타입 부재 → 최소 레코드)");

        var manifest = "[ANALYSISLAYER MANIFEST]\ngroup=" + req.MarkerGroupId + "\noperation=" + req.Operation +
            "\nscope=" + req.Scope + "\nrequested=" + requested.Count + "\nglobal_changes=" + global +
            "\nper_object_entries=" + plan.Count(p => p.Mode.StartsWith("PER_OBJECT")) + "\nforeign_affected=" + foreignTotal;

        bool silent = plan.Any(p => p.Mode.StartsWith("GLOBAL_") && p.ForeignAffected > 0 && req.Scope != LyaScope.SHARED_LAYER_ALLOWED);
        if (silent) errors.Add("INVARIANT_VIOLATION: group-only 범위에서 공용 레이어 전역 변경 계획 — 조용한 변경 금지 위반.");

        var receipt = "[G-042 분석레이어 RECEIPT]\nwrite_scope=REQUESTED_LAYERS_ONLY" +
            "\nownership_separated=TRUE\nhide_and_delete_separate=TRUE\nsilent_global_layer_change=" + (silent ? "TRUE" : "FALSE") +
            "\nforeign_affected=" + foreignTotal +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_APPLY";

        return new LyaResult(steps, errors, plan, targets, global, perObject, true, true, silent, foreignTotal,
            manifest, prov.ToString(), receipt);
    }
}