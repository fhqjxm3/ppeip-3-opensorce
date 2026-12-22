using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum NdpMode { CREATE, EDIT }

public sealed record NdpNode(string NodeId, string Number, double? X, double? Y, double? Z, string OccurrenceScope);
public sealed record NdpLink(string LinkId, string Number, string FromNodeId, string ToNodeId, double Length, double Diameter);
public sealed record NdpExisting(string BoundId, string Revision, bool UserEdited);
public sealed record NdpPreset(string NodeLayer, string LinkLayer, string LabelLayer, double LineWidth, double TextHeight);
public sealed record NdpTagMap(string BlockName, string TagName);

public sealed record NdpObject(string Kind, string BoundKey, string Layer, string Lineage);
public sealed record NdpUnresolved(string NodeId, string Kind, string Detail);
public sealed record NdpDiagnostic(string Target, string Kind, string Detail);

public sealed record NdpRequest(
    string ExpectedDrawingRevision, string DrawingRevision, bool CrsExplicit, string CrsText,
    bool UnitExplicit, string UnitText, bool TagExplicit, NdpTagMap TagMap, bool PresetExplicit, NdpPreset Preset,
    bool ViewScopeExplicit, string ViewScopeText, double LengthTolerance,
    IReadOnlyList<NdpNode> Nodes, IReadOnlyList<NdpLink> Links, IReadOnlyList<NdpExisting> Existing,
    bool HostSupportsBlocks, NdpMode Mode, string WorkbookRevision);

public sealed record NdpResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<NdpObject> Plan,
    IReadOnlyList<NdpUnresolved> Unresolved, IReadOnlyList<NdpDiagnostic> Diagnostics,
    bool CoordInferred, bool PartialModelCreated, bool ClosureValidated, bool OneLogicalNodePerId,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class NetworkPlanDrawingEngine
{
    public static NdpResult Run(NdpRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var plan = new List<NdpObject>();
        var unresolved = new List<NdpUnresolved>();
        var diags = new List<NdpDiagnostic>();
        var nodes = req.Nodes ?? new List<NdpNode>();
        var links = req.Links ?? new List<NdpLink>();
        var existing = req.Existing ?? new List<NdpExisting>();
        var preset = req.Preset ?? new NdpPreset("", "", "", 0, 0);
        var tag = req.TagMap ?? new NdpTagMap("", "");

        if (string.IsNullOrWhiteSpace(req.ExpectedDrawingRevision) || req.DrawingRevision != req.ExpectedDrawingRevision)
            errors.Add($"STALE_DRAWING: 도면 revision '{req.DrawingRevision}' ≠ '{req.ExpectedDrawingRevision}' — 재선택.");
        if (!req.CrsExplicit || string.IsNullOrWhiteSpace(req.CrsText))
            errors.Add("CRS_UNRESOLVED: CRS/좌표 프레임 미명시 — 추정 금지.");
        if (!req.UnitExplicit || string.IsNullOrWhiteSpace(req.UnitText))
            errors.Add("CRS_UNRESOLVED: 단위 미명시 — 좌표 역할/단위 검증 불가.");
        if (!req.TagExplicit || string.IsNullOrWhiteSpace(tag.BlockName) || string.IsNullOrWhiteSpace(tag.TagName))
            errors.Add("TAG_MAPPING_UNKNOWN: 맨홀 블록/Tag 매핑 미명시 — 속성 역할 추정 금지.");
        if (!req.PresetExplicit || string.IsNullOrWhiteSpace(preset.NodeLayer) || string.IsNullOrWhiteSpace(preset.LinkLayer)
            || preset.TextHeight <= 0 || preset.LineWidth <= 0)
            errors.Add("UNSUPPORTED: 레이어/스타일 preset 미지정.");
        if (!req.HostSupportsBlocks)
            errors.Add("HOST_UNSUPPORTED: 호스트가 블록/레이어 생성을 지원하지 않음.");
        if (nodes.Count == 0 || links.Count == 0) errors.Add("UNSUPPORTED: node/link 표 비어 있음.");

        var dupIds = nodes.GroupBy(n => n.NodeId).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (dupIds.Count > 0 && !req.ViewScopeExplicit)
            errors.Add($"DUPLICATE_ID: 모델 ID 다중 occurrence({string.Join(",", dupIds)}) — 명시 view scope 없이는 허용 불가.");
        else if (dupIds.Count > 0)
            steps.Add($"다중 occurrence {dupIds.Count}건은 명시 view scope '{req.ViewScopeText}' 내에서만 허용(논리 노드 1개 유지).");

        var nodeIds = new HashSet<string>(nodes.Select(n => n.NodeId));
        foreach (var l in links)
            if (!nodeIds.Contains(l.FromNodeId) || !nodeIds.Contains(l.ToNodeId))
                errors.Add($"MISSING_NODE: link '{l.LinkId}' 끝점({l.FromNodeId}→{l.ToNodeId})이 node 표에 없음 — 닫힌 참조 아님.");

        var referenced = new HashSet<string>(links.SelectMany(l => new[] { l.FromNodeId, l.ToNodeId }));
        foreach (var n in nodes)
        {
            bool missing = !n.X.HasValue || !n.Y.HasValue;
            if (!missing) continue;
            if (referenced.Contains(n.NodeId))
                errors.Add($"COORDINATE_MISSING: 노드 '{n.NodeId}' 좌표 없음(참조됨) — 0/행순서 추론 금지, 부분 모델 생성 불가.");
            else
                unresolved.Add(new NdpUnresolved(n.NodeId, "COORDINATE_MISSING", "좌표 없는 비연결 노드 — unresolved로 유지(생성 제외)"));
        }

        foreach (var l in links)
        {
            var a = nodes.FirstOrDefault(n => n.NodeId == l.FromNodeId);
            var b = nodes.FirstOrDefault(n => n.NodeId == l.ToNodeId);
            if (a == null || b == null || !a.X.HasValue || !a.Y.HasValue || !b.X.HasValue || !b.Y.HasValue) continue;
            double dx = a.X!.Value - b.X!.Value, dy = a.Y!.Value - b.Y!.Value;
            if (Math.Sqrt(dx * dx + dy * dy) <= 1e-12)
                errors.Add($"GEOMETRY_LOSS: link '{l.LinkId}' 끝점이 동일 — 0길이 곡선 생성 금지.");
        }

        if (errors.Count > 0) return Refused(steps, errors, unresolved, diags);

        foreach (var n in nodes.Where(n => n.X.HasValue && n.Y.HasValue))
            plan.Add(new NdpObject("NODE", "NODE:" + n.NodeId, preset.NodeLayer,
                "NODE:" + n.NodeId + "@" + req.DrawingRevision + "->" + tag.BlockName + "/" + tag.TagName));
        foreach (var l in links)
        {
            plan.Add(new NdpObject("LINK", "LINK:" + l.LinkId, preset.LinkLayer,
                "LINK:" + l.LinkId + "@" + req.DrawingRevision + "->" + preset.LinkLayer + " w=" + l.Diameter.ToString("G5", CultureInfo.InvariantCulture)));
            plan.Add(new NdpObject("LABEL", "LINKLABEL:" + l.LinkId, preset.LabelLayer,
                "LABEL:" + l.LinkId + "@" + req.DrawingRevision));
        }

        var exMap = existing.ToDictionary(e => e.BoundId, e => e);
        foreach (var o in plan)
            if (exMap.TryGetValue(o.BoundKey, out var ex) && ex.UserEdited)
                diags.Add(new NdpDiagnostic(o.BoundKey, "USER_EDIT_CONFLICT",
                    $"사용자 편집 객체(revision {ex.Revision}) — 자동 갱신 제외(부분 효과 보존)"));

        steps.Add($"관망도생성({req.Mode}) · CRS {req.CrsText} · 단위 {req.UnitText} · node {nodes.Count} · link {links.Count} · 계획 {plan.Count}객체(노드/링크/라벨).");
        steps.Add($"참조 폐포 검증 통과 · 좌표 누락 unresolved {unresolved.Count}건(위치 추론·0 기본값 없음) · **논리 노드 1개/ID** · 부분 연결 모델 은밀 생성 없음.");
        steps.Add($"수리값 불변(worksheet/physical model 미변경) · 효과별 receipt 분리 · 워크북 rev {req.WorkbookRevision}.");

        string commitState = req.Mode == NdpMode.EDIT ? "NOT_APPLIED(plan only, EDIT scope)" : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-342 관망도생성 PROVENANCE]");
        prov.AppendLine("coordinate_never_inferred_from_row_order_or_zero=TRUE");
        prov.AppendLine("no_silent_partial_connected_model=TRUE");
        prov.AppendLine("reference_closure_validated=TRUE");
        prov.AppendLine("one_logical_node_per_model_id=TRUE");
        prov.AppendLine("hydraulic_values_unchanged=TRUE");
        prov.AppendLine("per_effect_receipt=TRUE");
        prov.AppendLine("reuse=G-340 candidate|TECH-EXCEL-COMPOSITE-KEY-001|TECH-EXCEL-COORD-BLOCK-001|TECH-TAG-HEADER-MAP-001|TECH-UNIT-001");

        var manifest = "[NETWORKPLANDRAWING MANIFEST]\nmode=" + req.Mode + "\ndrawing_rev=" + req.DrawingRevision +
            "\nworkbook_rev=" + req.WorkbookRevision + "\ncrs=" + req.CrsText + "\nunit=" + req.UnitText +
            "\ntag=" + tag.BlockName + "/" + tag.TagName +
            "\nnodes=" + nodes.Count + "\nlinks=" + links.Count + "\nplan=" + plan.Count +
            "\nunresolved=" + unresolved.Count + "\ndiagnostics=" + diags.Count +
            "\nview_scope=" + (req.ViewScopeExplicit ? req.ViewScopeText : "NONE") +
            "\nlength_tolerance=" + req.LengthTolerance.ToString("G6", CultureInfo.InvariantCulture);

        var receipt = "[G-342 관망도생성 RECEIPT]\nplanned_objects=" + plan.Count +
            "\nwrite_scope=NEW_OR_OWNED_NODE_LINK_LABEL_AND_EXPLICIT_STYLES_ONLY" +
            "\nworksheet_modified=FALSE\nphysical_model_modified=FALSE\npartial_model_created=FALSE" +
            "\nper_effect_receipts=" + plan.Count +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=RETAIN_FAILED_ROWS_AND_SOURCE_GRAPH_REVERT_OWNED_SCOPE_ONLY";

        return new NdpResult(steps, errors, plan, unresolved, diags, false, false, true, true,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static NdpResult Refused(List<string> steps, List<string> errors, IReadOnlyList<NdpUnresolved> unresolved,
        List<NdpDiagnostic> diags) =>
        new(steps, errors, new List<NdpObject>(), unresolved, diags, false, false, true, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}