using System;
using System.Collections.Generic;
using System.Linq;

namespace ppiep.Core;


public enum SlrDomain { SLOPE, ANALYSIS, OTHER }

public sealed record SlrLayer(LyaLayerRef Layer, SlrDomain Domain);

public sealed record SlrRequest(
    string ExpectedRevision, string ActualRevision, string SlopeGroupId,
    IReadOnlyList<string> RequestedLayerIds, IReadOnlyList<SlrLayer> Layers, IReadOnlyList<LyaMember> Members,
    LyaOperation Operation, LyaScope Scope, string NewStyle);

public sealed record SlrResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<LyaPlanEntry> Plan,
    IReadOnlyList<string> ChangedTargets, int GlobalLayerChanges, bool PerObjectFallback,
    bool DomainSeparated, bool NoAutoRemoval, bool ReusedG042, int ForeignAffectedTotal,
    string Manifest, string Provenance, string Receipt);

public static class SlopeLayerEngine
{
    public static SlrResult Run(SlrRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var slopeLayers = req.Layers ?? new List<SlrLayer>();
        var requested = req.RequestedLayerIds ?? new List<string>();

        foreach (var id in requested)
        {
            var entry = slopeLayers.FirstOrDefault(l => l.Layer.LayerId == id);
            if (entry == null) continue;
            if (entry.Domain == SlrDomain.ANALYSIS)
                errors.Add($"DOMAIN_OWNERSHIP_VIOLATION: 레이어 '{id}'는 분석 결과 도메인 소유 — 사면 명령으로 변경 금지(업무 소유권 분리).");
        }
        if (req.Operation == LyaOperation.DELETE)
            errors.Add("AUTO_REMOVAL_FORBIDDEN: 삭제/자동 제거는 본 명령 범위 밖(숨김과 별도, 자동 삭제 금지).");

        if (errors.Count > 0)
        {
            steps.Add("거절: 사면 도메인 가드 미충족 — 무변경(도메인 소유권·자동 제거 금지 확인).");
            return new SlrResult(steps, errors, new List<LyaPlanEntry>(), new List<string>(), 0, false,
                true, true, true, 0, "", "result=REFUSED no_change=TRUE", "");
        }

        var delegated = AnalysisLayerEngine.Run(new LyaRequest(
            req.ExpectedRevision, req.ActualRevision, req.SlopeGroupId, requested,
            slopeLayers.Select(l => l.Layer).ToList(), req.Members ?? new List<LyaMember>(),
            req.Operation, req.Scope, req.NewStyle));

        steps.Add($"사면레이어({req.Operation}) · 사면 그룹 '{req.SlopeGroupId}' · 요청 {requested.Count} · 범위 {req.Scope} · G-042 계약 위임 실행.");
        steps.Add("사면/분석 도메인 업무 소유권 분리 통과 · 자동 삭제 없음 · 원제품 메뉴 의미(ISS-02)는 추론하지 않음.");

        foreach (var s in delegated.Steps) steps.Add("  [G-042] " + s);

        var prov = "[G-048 사면레이어 PROVENANCE]\n" +
            "reuse=G-042(LayerChangePlan·소유권 분류·capability)\n" +
            "slope_vs_analysis_domain_separated=TRUE\n" +
            "no_automatic_removal=TRUE\n" +
            "product_menu_semantics(ISS-02)=NOT_INFERRED\n" +
            "requested_scope_only=TRUE";

        var manifest = "[SLOPELAYER MANIFEST]\ngroup=" + req.SlopeGroupId + "\noperation=" + req.Operation +
            "\nscope=" + req.Scope + "\nrequested=" + requested.Count +
            "\ndomains=" + string.Join(",", slopeLayers.Where(l => requested.Contains(l.Layer.LayerId)).Select(l => l.Layer.LayerId + ":" + l.Domain)) +
            "\ndelegated_plan=" + delegated.Plan.Count;

        var receipt = "[G-048 사면레이어 RECEIPT]\nwrite_scope=REQUESTED_SLOPE_LAYERS_ONLY" +
            "\nownership_domain_separated=TRUE\nauto_removal=FALSE" +
            "\ndelegated_contract=G-042\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_APPLY";

        return new SlrResult(steps, delegated.Errors, delegated.Plan, delegated.ChangedTargets,
            delegated.GlobalLayerChanges, delegated.PerObjectFallback, true, true, true, delegated.ForeignAffectedTotal,
            manifest, prov, receipt);
    }
}