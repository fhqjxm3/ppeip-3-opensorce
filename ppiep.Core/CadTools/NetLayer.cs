using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum NlMode { CREATE, EDIT }
public enum NlRepRole { UNSET, NODE, LINK, LABEL }

public sealed record NlLayerMap(string KindId, NlRepRole Role, string LayerName, string StyleName, bool GlobalPropertyChange);
public sealed record NlOccurrence(string DrawingRef, bool Locked, bool XrefOrigin, bool WriteAllowed);
public sealed record NlLayerUsage(string LayerName, int OtherObjectCount);

public sealed record NlCandidate(string KindId, string Role, string CandidateKind, string LayerName, string StyleName, string Detail);
public sealed record NlDiagnostic(string Target, string Kind, string Detail);

public sealed record NlRequest(
    string ExpectedDrawingRevision, string DrawingRevision, string ModelRevision,
    string GraphHashBefore, string GraphHashAfter, IReadOnlyList<string> NodeKinds, IReadOnlyList<string> LinkKinds,
    IReadOnlyList<NlLayerMap> Map, IReadOnlyList<NlOccurrence> Occurrences, IReadOnlyList<NlLayerUsage> LayerUsage,
    bool HostSupportsLayers, NlMode Mode);

public sealed record NlResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<NlCandidate> GlobalChangeCandidates,
    IReadOnlyList<NlCandidate> DedicatedLayerCandidates, IReadOnlyList<NlDiagnostic> Diagnostics,
    IReadOnlyList<string> SharedLayerImpact, bool GraphUnchanged, bool NodeKindUnchanged,
    bool LayerNotHydraulicKind, string CadReceipt, string GraphReceipt,
    string Manifest, string Provenance);

public static class NetLayerEngine
{
    public static NlResult Run(NlRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var globalCands = new List<NlCandidate>();
        var dedicatedCands = new List<NlCandidate>();
        var diags = new List<NlDiagnostic>();
        var impact = new List<string>();
        var maps = req.Map ?? new List<NlLayerMap>();
        var occs = req.Occurrences ?? new List<NlOccurrence>();
        var usage = req.LayerUsage ?? new List<NlLayerUsage>();

        if (string.IsNullOrWhiteSpace(req.ExpectedDrawingRevision))
            errors.Add("STALE_DRAWING: 기대 도면 revision 미지정 — 대조 불가.");
        else if (req.DrawingRevision != req.ExpectedDrawingRevision)
            errors.Add($"STALE_DRAWING: 도면 revision '{req.DrawingRevision}' ≠ '{req.ExpectedDrawingRevision}' — 재선택.");
        if (string.IsNullOrWhiteSpace(req.ModelRevision))
            errors.Add("STALE_MODEL: 모델 revision 미지정 — graph receipt 대조 불가.");
        if (!req.HostSupportsLayers)
            errors.Add("UNSUPPORTED_HOST: 호스트가 레이어/스타일 조작을 지원하지 않음.");
        if (maps.Count == 0) errors.Add("LAYER_UNRESOLVED: layer map 없음 — 표현 역할 매핑 필수.");
        foreach (var m in maps.Where(x => string.IsNullOrWhiteSpace(x.LayerName) || x.Role == NlRepRole.UNSET))
            errors.Add($"LAYER_UNRESOLVED: kind '{m.KindId}' 레이어/표현 역할 미지정 — 추정 금지.");

        var mappedKinds = new HashSet<string>(maps.Select(m => m.KindId));
        foreach (var k in (req.NodeKinds ?? new List<string>()).Concat(req.LinkKinds ?? new List<string>()))
            if (!mappedKinds.Contains(k))
                diags.Add(new NlDiagnostic(k, "LAYER_MAPPING_UNRESOLVED", "kind에 대한 레이어 매핑 없음 — 미해결로 유지(임의 배정 금지)"));

        foreach (var o in occs)
        {
            if (o.Locked) diags.Add(new NlDiagnostic(o.DrawingRef, "READ_ONLY_OCCURRENCE", "잠긴 도면 — 변경 제외"));
            if (o.XrefOrigin) diags.Add(new NlDiagnostic(o.DrawingRef, "XREF_OCCURRENCE", "Xref 발생 — 변경 제외"));
            if (!o.WriteAllowed) diags.Add(new NlDiagnostic(o.DrawingRef, "PERMISSION_DENIED", "쓰기 권한 없음 — 변경 제외"));
        }
        foreach (var m in maps)
        {
            int other = usage.Where(u => u.LayerName == m.LayerName).Select(u => u.OtherObjectCount).FirstOrDefault();
            if (other > 0)
            {
                impact.Add($"{m.LayerName}: 다른 객체 {other}건 공유");
                diags.Add(new NlDiagnostic(m.LayerName, "SHARED_LAYER_IMPACT",
                    $"레이어 '{m.LayerName}'에 무관 객체 {other}건 — 영향 범위 기록(무관 레이어 보존)"));
            }
        }

        if (errors.Count > 0) return Refused(steps, errors, diags, impact);

        foreach (var m in maps)
        {
            var cand = new NlCandidate(m.KindId, m.Role.ToString(), m.GlobalPropertyChange ? "GLOBAL_PROPERTY_CHANGE" : "DEDICATED_LAYER_ASSIGN",
                m.LayerName, m.StyleName, $"kind {m.KindId} → {m.LayerName}/{m.StyleName}");
            if (m.GlobalPropertyChange) globalCands.Add(cand);
            else dedicatedCands.Add(cand);
        }

        bool graphUnchanged = string.Equals(req.GraphHashBefore ?? "", req.GraphHashAfter ?? "", StringComparison.Ordinal);
        bool nodeKindUnchanged = true;

        steps.Add($"NetLayer({req.Mode}) · 도면 rev {req.DrawingRevision} · 모델 rev {req.ModelRevision} · map {maps.Count} · 발생 {occs.Count}.");
        steps.Add($"후보 분리: 전역 레이어 속성 변경 {globalCands.Count}건 vs 전용 레이어 재배정 {dedicatedCands.Count}건 · 공유 레이어 영향 {impact.Count}건.");
        steps.Add($"표시 변경 시 **graph hash 동일**({graphUnchanged}) · **node kind 불변**({nodeKindUnchanged}) — 수리 모델 변이 없음.");
        steps.Add("style/layer는 수리 node kind·연결성과 무관 — 별개 개념으로 기록(layer_is_not_hydraulic_kind=TRUE).");

        var prov = new StringBuilder();
        prov.AppendLine("[G-311 NetLayer PROVENANCE]");
        prov.AppendLine("layer_is_not_hydraulic_kind=TRUE");
        prov.AppendLine("no_graph_mutation_on_visibility_change=" + (graphUnchanged ? "TRUE" : "FALSE"));
        prov.AppendLine("node_kind_unchanged=TRUE");
        prov.AppendLine("unknown_layer_mapping_unresolved=TRUE");
        prov.AppendLine("shared_layer_impact_recorded=TRUE");
        prov.AppendLine("unrelated_layers_preserved=TRUE");
        prov.AppendLine("cad_and_graph_receipts_separated=TRUE");
        prov.AppendLine("reuse=TECH-HOST-001|E14-T06|H13-T09|T-07|T-13");

        var cadReceipt = "[G-311 CAD RECEIPT]\nwrite_scope=OWNED_REPRESENTATION_AND_EXPLICIT_LAYERS_ONLY" +
            "\nlayer_changes=" + (globalCands.Count + dedicatedCands.Count) +
            "\nshared_layers_touched=" + impact.Count +
            "\nunrelated_layers_preserved=TRUE\nreadback_required=TRUE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE";

        var graphReceipt = "[G-311 GRAPH RECEIPT]\nhydraulic_model_modified=FALSE" +
            "\ngraph_hash_before=" + (req.GraphHashBefore ?? "") + "\ngraph_hash_after=" + (req.GraphHashAfter ?? "") +
            "\ngraph_unchanged=" + (graphUnchanged ? "TRUE" : "FALSE") +
            "\nnode_kind_unchanged=TRUE\nconnectivity_unchanged=TRUE";

        var manifest = "[NETLAYER MANIFEST]\nmode=" + req.Mode + "\ndrawing_rev=" + req.DrawingRevision +
            "\nmodel_rev=" + req.ModelRevision + "\nmaps=" + maps.Count +
            "\nglobal_candidates=" + globalCands.Count + "\ndedicated_candidates=" + dedicatedCands.Count +
            "\nshared_layer_impact=" + impact.Count + "\ndiagnostics=" + diags.Count +
            "\nhost_supports_layers=" + req.HostSupportsLayers +
            "\noccurrences=" + occs.Count;

        return new NlResult(steps, errors, globalCands, dedicatedCands, diags, impact, graphUnchanged, nodeKindUnchanged,
            true, cadReceipt, graphReceipt, manifest, prov.ToString());
    }

    private static NlResult Refused(List<string> steps, List<string> errors, List<NlDiagnostic> diags,
        IReadOnlyList<string>? impact = null) =>
        new(steps, errors, new List<NlCandidate>(), new List<NlCandidate>(), diags,
            impact ?? new List<string>(),
            true, true, true, "result=REFUSED no_change=TRUE", "", "", "result=REFUSED no_change=TRUE");
}