using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum TpgIntent { QUERY, DIAGNOSE, BUILD, POSTEDIT, CLEAR, EXPORT }

public sealed record TpgNode(string NodeId, double X, double Y);
public sealed record TpgCurve(string CurveId, string StartNodeId, string EndNodeId, bool ReversedPolyline,
    bool DirectionChangeRequested, bool TypedDependentsPresent);

public sealed record TpgLink(string LinkId, string FromNodeId, string ToNodeId, string CurveId, string Lineage);
public sealed record TpgDiagnostic(string Target, string Kind, string Detail);

public sealed record TpgRequest(
    string ExpectedGeometryRevision, string GeometryRevision, TpgIntent Intent,
    bool ToleranceExplicit, double Tolerance, string ToleranceMetric,
    bool AppIdExplicit, string AppIdName, string XDataSchema,
    bool ScopeExplicit, string ScopeText, double DanglingTolerance,
    IReadOnlyList<TpgNode> Nodes, IReadOnlyList<TpgCurve> Curves,
    IReadOnlyList<string> GeometricCrossingPairs);

public sealed record TpgResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<TpgLink> Links,
    IReadOnlyList<TpgDiagnostic> Diagnostics, IReadOnlyList<string> DanglingRefs,
    bool IntersectionDistinctFromConnectivity, bool ParallelLinksPreserved, bool HydraulicDirectionUnchanged,
    bool DirectionChangeBlocked, string MarkerReceipt, string MetadataReceipt,
    string GeometryReceipt, string ModelReceipt, string CommitState, string Manifest, string Provenance);

public static class TopologyGraphEngine
{
    public static TpgResult Run(TpgRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var links = new List<TpgLink>();
        var diags = new List<TpgDiagnostic>();
        var dangling = new List<string>();
        var curves = req.Curves ?? new List<TpgCurve>();
        var nodes = req.Nodes ?? new List<TpgNode>();

        if (string.IsNullOrWhiteSpace(req.ExpectedGeometryRevision) || req.GeometryRevision != req.ExpectedGeometryRevision)
            errors.Add($"STALE_BINDING: geometry revision '{req.GeometryRevision}' ≠ '{req.ExpectedGeometryRevision}' — 재대조.");
        if (!req.ToleranceExplicit || req.Tolerance <= 0)
            errors.Add("AMBIGUOUS_TOPOLOGY: tolerance/metric 미명시 — 스냅 판정 추정 금지.");
        if (!req.AppIdExplicit || string.IsNullOrWhiteSpace(req.AppIdName) || string.IsNullOrWhiteSpace(req.XDataSchema))
            errors.Add("APPID_SCOPE_UNKNOWN: XData APPID/스키마 범위 미명시 — typed metadata 쓰기 불가.");
        if (!req.ScopeExplicit || string.IsNullOrWhiteSpace(req.ScopeText))
            errors.Add("DESTRUCTIVE_SCOPE_UNKNOWN: 작업 범위 미명시 — 대상 객체 범위 추정 금지.");
        if (req.DanglingTolerance < 0)
            errors.Add("DANGLING_TOLERANCE_INVALID: 허용 오차는 0 이상이어야 한다(음수 금지).");
        if (curves.Count == 0) errors.Add("UNSUPPORTED: 선택 geometry 없음.");

        if (errors.Count > 0) return Refused(steps, errors, diags);

        var nodeIds = new HashSet<string>(nodes.Select(n => n.NodeId));

        foreach (var c in curves)
        {
            if (!string.IsNullOrWhiteSpace(c.StartNodeId) && !nodeIds.Contains(c.StartNodeId))
                dangling.Add(c.CurveId + ":START:" + c.StartNodeId);
            if (!string.IsNullOrWhiteSpace(c.EndNodeId) && !nodeIds.Contains(c.EndNodeId))
                dangling.Add(c.CurveId + ":END:" + c.EndNodeId);
        }
        foreach (var d in dangling)
            diags.Add(new TpgDiagnostic(d, "DANGLING_REF", "끝점이 노드에 바인딩되지 않음 — 수리 연결 아님(진단만, 원본 보존)"));
        diags.Add(new TpgDiagnostic("DANGLING_TOLERANCE", "GEOMETRY_UNAVAILABLE",
            "허용 오차 " + req.DanglingTolerance.ToString("G6", CultureInfo.InvariantCulture)
            + req.ToleranceMetric + " 가 명시되었으나 곡선 좌표가 없어 거리 기반 dangling 판정은 하지 않았다"
            + "(노드 바인딩 존재 여부로만 진단)."));

        foreach (var c in curves)
        {
            if (string.IsNullOrWhiteSpace(c.StartNodeId) || string.IsNullOrWhiteSpace(c.EndNodeId)) continue;
            if (!nodeIds.Contains(c.StartNodeId) || !nodeIds.Contains(c.EndNodeId)) continue;
            links.Add(new TpgLink("LINK:" + c.CurveId, c.StartNodeId, c.EndNodeId, c.CurveId,
                "CURVE:" + c.CurveId + "@" + req.GeometryRevision + "->(" + c.StartNodeId + "," + c.EndNodeId + ")"));
        }

        foreach (var pair in req.GeometricCrossingPairs ?? new List<string>())
            diags.Add(new TpgDiagnostic(pair, "GEOMETRIC_INTERSECTION_ONLY",
                "공간 교차하지만 공유 노드 없음 — **수리 연결 아님**(연결로 승격 금지)"));

        var parallels = links.GroupBy(l => l.FromNodeId + "→" + l.ToNodeId)
            .Where(g => g.Count() > 1).ToList();
        foreach (var g in parallels)
            diags.Add(new TpgDiagnostic(g.Key, "PARALLEL_LINKS_PRESERVED",
                $"동일 노드쌍 링크 {g.Count()}건 — 병렬 링크로 보존(중복 제거 금지)"));

        bool directionUnchanged = true, directionBlocked = false;
        foreach (var c in curves)
        {
            if (!c.ReversedPolyline) continue;
            diags.Add(new TpgDiagnostic(c.CurveId, "POLYLINE_REVERSED_NO_HYDRAULIC_EFFECT",
                "폴리선 방향 반전은 **수리 방향/제어를 자동 반전하지 않음**"));
            if (c.DirectionChangeRequested)
            {
                if (c.TypedDependentsPresent)
                    diags.Add(new TpgDiagnostic(c.CurveId, "DIRECTION_CHANGE_APPLIED_TO_DEPENDENTS",
                        "명시 방향 변경 — typed dependents 갱신 대상으로 계획"));
                else
                {
                    directionBlocked = true;
                    diags.Add(new TpgDiagnostic(c.CurveId, "DIRECTION_CHANGE_BLOCKED",
                        "명시 방향 변경 요청이나 typed dependents 미확인 — 차단 유지"));
                }
            }
        }

        string commitState = req.Intent switch
        {
            TpgIntent.QUERY => "NOT_APPLIED(query only)",
            TpgIntent.DIAGNOSE => "NOT_APPLIED(diagnose only)",
            TpgIntent.EXPORT => "NOT_APPLIED(export plan only)",
            _ => "NOT_APPLIED(edit plan only)"
        };

        steps.Add($"관망토포로지({req.Intent}) · geometry rev {req.GeometryRevision} · tolerance {req.Tolerance:G4}{req.ToleranceMetric} · curve {curves.Count} · node {nodes.Count} · 링크 후보 {links.Count}.");
        steps.Add($"수리 연결은 노드 바인딩만 인정(기하 교차 {req.GeometricCrossingPairs?.Count ?? 0}건은 진단만) · 평행 링크 {parallels.Count}쌍 보존 · dangling {dangling.Count}건.");
        steps.Add("CAD 폴리선 reverse는 수리 방향에 영향 없음(hydraulic_direction_unchanged=TRUE) · 명시 방향 변경은 typed dependents 있을 때만 계획, 없으면 차단.");
        steps.Add("receipt 분리: marker/metadata/geometry/model 개별 기록(외부 출력·export는 별도).");

        var prov = new StringBuilder();
        prov.AppendLine("[G-321 관망토포로지 PROVENANCE]");
        prov.AppendLine("geometric_intersection_distinct_from_hydraulic_connectivity=TRUE");
        prov.AppendLine("parallel_links_preserved=TRUE");
        prov.AppendLine("polyline_reverse_does_not_reverse_hydraulic_direction=TRUE");
        prov.AppendLine("stable_graph_ids_with_source_mapping=TRUE");
        prov.AppendLine("receipts_separated_marker_metadata_geometry_model=TRUE");
        prov.AppendLine("unknowns=SIX_COMMANDS|XDATA_SCHEMA|ID_LIFECYCLE|EXPORT_GRAMMAR (미확정 유지)");
        prov.AppendLine("reuse=G-313 candidate|TECH-TOPOCLEAN-001|TECH-XDATATYPED-001|TECH-NETWORK-MERGE-001|TECH-GEO-003|TECH-HOST-001");

        var markerReceipt = "[G-321 MARKER RECEIPT]\nwrite_scope=MARKER_ONLY(topo 표식)\nmarkers_planned=" +
            (req.Intent == TpgIntent.BUILD ? links.Count : 0) + "\ncommit_state=" + commitState;
        var metadataReceipt = "[G-321 METADATA RECEIPT]\nappid=" + req.AppIdName + "\nschema=" + req.XDataSchema +
            "\nmetadata_written=FALSE(plan only)\ntyped_scope=SELECTED_ONLY";
        var geometryReceipt = "[G-321 GEOMETRY RECEIPT]\ngeometry_modified=FALSE(plan only)\nsource_preserved=TRUE" +
            "\ncurves=" + curves.Count + "\nlinks=" + links.Count;
        var modelReceipt = "[G-321 MODEL RECEIPT]\nhydraulic_model_modified=FALSE\nparallel_links_dropped=0" +
            "\ndirection_changes_blocked=" + (directionBlocked ? 1 : 0) + "\nexport_written=FALSE";

        var manifest = "[TOPOLOGYGRAPH MANIFEST]\nintent=" + req.Intent + "\ngeometry_rev=" + req.GeometryRevision +
            "\ntolerance=" + req.Tolerance.ToString("G6", CultureInfo.InvariantCulture) + req.ToleranceMetric +
            "\nappid=" + req.AppIdName + "/" + req.XDataSchema + "\nscope=" + req.ScopeText +
            "\ncurves=" + curves.Count + "\nnodes=" + nodes.Count + "\nlinks=" + links.Count +
            "\ndangling=" + dangling.Count + "\ndiagnostics=" + diags.Count +
            "\nparallel_pairs=" + parallels.Count + "\ncrossing_pairs=" + (req.GeometricCrossingPairs?.Count ?? 0);

        return new TpgResult(steps, errors, links, diags, dangling, true, true, directionUnchanged, directionBlocked,
            markerReceipt, metadataReceipt, geometryReceipt, modelReceipt, commitState, manifest, prov.ToString());
    }

    private static TpgResult Refused(List<string> steps, List<string> errors, List<TpgDiagnostic> diags) =>
        new(steps, errors, new List<TpgLink>(), diags, new List<string>(), true, true, true, false,
            "result=REFUSED", "", "", "", "REFUSED", "", "result=REFUSED no_change=TRUE");
}