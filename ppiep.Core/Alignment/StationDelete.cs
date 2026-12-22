using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum SdlMode { DELETE }
public enum SdlRefKind { PROFILE, CROSS_SECTION, OTHER_DERIVED }
public enum SdlRefPolicy { STALE, EXPLICIT_RELEASE, UNSPECIFIED }

public sealed record SdlTarget(string InstanceId, bool IsLocked, bool IsXref,
    bool IsSharedDefinition, bool IsLineDefinition);
public sealed record SdlRef(string RefId, SdlRefKind Kind, string InstanceId, SdlRefPolicy Policy);
public sealed record SdlRefOutcome(string RefId, string Kind, string State, string Detail);
public sealed record SdlExclusion(string InstanceId, string Kind, string Detail);

public sealed record SdlRequest(
    string ExpectedRevision, string RouteRevision, string RouteId,
    IReadOnlyList<SdlTarget> Targets, IReadOnlyList<SdlRef> Refs,
    bool CascadeRequested, bool AddStationPathRequested,
    SdlMode Mode, bool DeleteConsented);

public sealed record SdlResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<string> DeletedIds,
    IReadOnlyList<SdlExclusion> Excluded, IReadOnlyList<SdlRefOutcome> RefOutcomes,
    bool CascadeDeletePerformed, bool SharedDefinitionPreserved, bool OriginalLinePreserved,
    bool AddStationPathSeparated, bool PatchIdPreserved,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class StationDeleteEngine
{
    public static SdlResult Run(SdlRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var deleted = new List<string>();
        var excluded = new List<SdlExclusion>();
        var refOutcomes = new List<SdlRefOutcome>();
        var targets = req.Targets ?? new List<SdlTarget>();
        var refs = req.Refs ?? new List<SdlRef>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.RouteRevision != req.ExpectedRevision)
            errors.Add($"STALE_REVISION: 노선 revision '{req.RouteRevision}' ≠ '{req.ExpectedRevision}' — 삭제 대상 확정 불가.");
        if (string.IsNullOrWhiteSpace(req.RouteId)) errors.Add("UNSUPPORTED: 소유 노선 ID 미지정.");
        if (targets.Count == 0) errors.Add("UNSUPPORTED: 선택 측점 인스턴스 없음.");
        if (req.CascadeRequested) errors.Add("CASCADE_NOT_ALLOWED: 연쇄 삭제는 기본 금지 — 대상별로 분리 요청해야 함.");
        if (req.AddStationPathRequested)
            errors.Add("PATH_SEPARATION_REQUIRED: CF 추가측점 경로는 측점삭제와 분리(PATCH310603-G-057 유지)");
        if (!req.DeleteConsented) errors.Add("DELETE_CONSENT_REQUIRED: 측점 삭제는 명시 동의 필요.");

        if (errors.Count > 0) return Refused(errors, steps, excluded);

        foreach (var t in targets)
        {
            if (t == null) continue;
            string id = t.InstanceId ?? "";
            if (t.IsLocked) { excluded.Add(new SdlExclusion(id, "LOCKED", "잠금 인스턴스 — 삭제 제외")); continue; }
            if (t.IsXref) { excluded.Add(new SdlExclusion(id, "XREF_EXCLUDED", "외부참조 인스턴스 — 삭제 제외")); continue; }
            if (t.IsSharedDefinition)
            {
                excluded.Add(new SdlExclusion(id, "SHARED_DEFINITION_PRESERVED",
                    "공유 정의 — 삭제 요청 분리(정의 보존)"));
                continue;
            }
            if (t.IsLineDefinition)
            {
                excluded.Add(new SdlExclusion(id, "ORIGINAL_LINE_PRESERVED",
                    "원본 선형 정의 — 삭제 요청 분리(선형 보존)"));
                continue;
            }
            deleted.Add(id);
        }

        foreach (var r in refs)
        {
            if (r == null) continue;
            string refId = r.RefId ?? "";
            string inst = r.InstanceId ?? "";
            if (!deleted.Contains(inst))
            {
                refOutcomes.Add(new SdlRefOutcome(refId, r.Kind.ToString(), "UNAFFECTED",
                    "삭제 대상 인스턴스 참조 아님"));
                continue;
            }
            if (r.Policy == SdlRefPolicy.EXPLICIT_RELEASE)
                refOutcomes.Add(new SdlRefOutcome(refId, r.Kind.ToString(), "EXPLICIT_RELEASE",
                    "명시 해제 후보 — 사용자 확인 필요(자동 삭제 금지)"));
            else
                refOutcomes.Add(new SdlRefOutcome(refId, r.Kind.ToString(), "STALE",
                    "파생 참조 stale 표시(연쇄 삭제 금지)"));
        }

        steps.Add($"측점삭제({req.Mode}) · 노선 '{req.RouteId}' rev {req.RouteRevision} · 대상 {targets.Count} · 참조 {refs.Count}.");
        steps.Add("삭제 인스턴스 키와 소유 노선 revision을 검토한 뒤 **선택 인스턴스만** 삭제 계획에 넣는다.");
        steps.Add("참조 그래프에서 **파생 객체만 추적**해 stale/명시 해제 후보를 작성 — **연쇄 삭제 없음**.");
        steps.Add("공유 정의·원본 선형은 보존하고 삭제 요청은 분리 · CF 추가측점 경로는 별개(PATCH310603-G-057 유지).");
        steps.Add($"삭제 {deleted.Count}건 · 제외 {excluded.Count}건 · 참조 상태 {refOutcomes.Count}건.");

        string commitState = deleted.Count > 0 ? "NOT_APPLIED(delete plan only)" : "NOTHING_TO_DELETE";

        var prov = new StringBuilder();
        prov.AppendLine("[G-057 측점삭제 PROVENANCE]");
        prov.AppendLine("patch_id=PATCH310603-G-057");
        prov.AppendLine("delete_and_cf_add_station_paths_separate=TRUE");
        prov.AppendLine("derived_profile_cross_refs_stale_or_explicitly_released=TRUE");
        prov.AppendLine("definition_and_original_alignment_preserved=TRUE");
        prov.AppendLine("cascade_delete_default_forbidden=TRUE");
        prov.AppendLine("write_scope=SELECTED_STATION_INSTANCES_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-CAD-001|TECH-PROFILE-003");

        var manifest = "[STATIONDELETE MANIFEST]\nmode=" + req.Mode +
            "\nroute=" + req.RouteId + "\nroute_rev=" + req.RouteRevision +
            "\ntargets=" + targets.Count +
            "\ndeleted=" + string.Join(",", deleted) +
            "\nexcluded=" + string.Join(";", excluded.Select(x => x.InstanceId + ":" + x.Kind)) +
            "\nrefs=" + string.Join(";", refOutcomes.Select(r => r.RefId + ":" + r.State)) +
            "\ncascade_requested=" + req.CascadeRequested +
            "\ncf_path_requested=" + req.AddStationPathRequested +
            "\ncommit_state=" + commitState;

        var receipt = "[G-057 측점삭제 RECEIPT]\ndeleted_planned=" + deleted.Count +
            "\nexcluded=" + excluded.Count +
            "\ncascade_delete_performed=FALSE" +
            "\nshared_definition_modified=FALSE\noriginal_line_modified=FALSE" +
            "\nderived_objects_deleted=0" +
            "\nwrite_scope=SELECTED_STATION_INSTANCES_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_RESTORE_BY_RECEIPT_IDS; automatic_destructive_rollback_forbidden";

        return new SdlResult(steps, errors, deleted, excluded, refOutcomes,
            false, true, true, true, true, commitState, manifest, prov.ToString(), receipt);
    }

    private static SdlResult Refused(List<string> errors, List<string> steps, List<SdlExclusion> excluded) =>
        new(steps, errors, new List<string>(), excluded, new List<SdlRefOutcome>(),
            false, true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}