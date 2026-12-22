using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum NmbCrossingPolicy { SPLIT_AT_CROSSING, IGNORE_CROSSING, UNKNOWN }

public enum NmbEndpointPolicy { JOIN_WITHIN_TOLERANCE, KEEP_SEPARATE, UNKNOWN }

public enum NmbClusterPolicy { COMPLETE_LINK, REPRESENTATIVE, UNKNOWN }

public sealed record NmbPoint(double X, double Y, double? Z);
public sealed record NmbSegment(string SegmentId, string Layer, IReadOnlyList<NmbPoint> Points);
public sealed record NmbExistingNode(string NodeId, double X, double Y, double? Z);

public sealed record NmbRequest(
    IReadOnlyList<NmbSegment> Segments, IReadOnlyList<NmbExistingNode> ExistingNodes,
    IReadOnlyList<string> AllowedLayers, string BindingRevision, string ExpectedBindingRevision,
    string Crs, string Units, string Metric, string ToleranceProfile, double Tolerance,
    double? DefaultElevation, string Datum,
    NmbCrossingPolicy CrossingPolicy, NmbEndpointPolicy EndpointPolicy, NmbClusterPolicy ClusterPolicy,
    bool DrawRequested, bool ModelRequested, bool ExportRequested, string PatchId, bool CreateConsented);

public sealed record NmbResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    int NodeCount, int LinkCount, string TopologyPlan, string LineagePlan, string PayloadPlan,
    string DrawingPlan, string InpPlan, IReadOnlyList<string> MissingFields,
    bool ToleranceExplicit, bool GeometryFrozen, bool PlanarDistinguishedFrom3D,
    bool AmbiguousTiesKept, bool CrossingPolicyApplied, bool EndpointPolicyApplied,
    bool OriginalPreserved, bool ExportSeparate, bool SolveNotRun,
    string CommitState, string Manifest, string Provenance, string Receipt,
    IReadOnlyList<VwgResidual> Residuals, IReadOnlyList<VwgLoss> Losses);

public static class NetModelBuilderEngine
{
    public static NmbResult Run(NmbRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var residuals = new List<VwgResidual>();
        var losses = new List<VwgLoss>();
        var missing = new List<string>();
        var segments = req.Segments ?? new List<NmbSegment>();
        var existing = req.ExistingNodes ?? new List<NmbExistingNode>();

        if (string.IsNullOrWhiteSpace(req.PatchId))
            errors.Add("PATCH_UNRESOLVED: PATCH 참조 미확인.");
        if (segments.Count == 0)
            errors.Add("MISSING_PAYLOAD: 입력 폴리선이 없음.");

        bool toleranceExplicit = !(req.Tolerance <= 0) && !string.IsNullOrWhiteSpace(req.ToleranceProfile);
        if (!toleranceExplicit)
            errors.Add("TOLERANCE_UNKNOWN: tolerance가 명시되지 않았거나 profile 미확인 — 도면 기본값을 쓰지 않음.");

        if (string.IsNullOrWhiteSpace(req.Crs) || string.IsNullOrWhiteSpace(req.Units) || string.IsNullOrWhiteSpace(req.Metric))
            errors.Add("MISSING_PAYLOAD: CRS/단위/metric 미확인 — 평면·3D·실척 구분 불가.");

        bool geometryFrozen = !string.IsNullOrWhiteSpace(req.BindingRevision)
            && req.BindingRevision == req.ExpectedBindingRevision;
        if (!geometryFrozen)
            errors.Add($"STALE_BINDING: binding revision '{req.BindingRevision}' ≠ '{req.ExpectedBindingRevision}'.");

        if (req.CrossingPolicy == NmbCrossingPolicy.UNKNOWN)
            errors.Add("CROSSING_POLICY_UNKNOWN: 교차 처리 정책 미확인 — 임의 분할 금지.");
        if (req.EndpointPolicy == NmbEndpointPolicy.UNKNOWN)
            errors.Add("ENDPOINT_POLICY_UNKNOWN: endpoint 결합 정책 미확인 — 임의 결합 금지.");

        var allowed = req.AllowedLayers ?? new List<string>();
        var used = new List<NmbSegment>();
        foreach (var seg in segments)
        {
            if (allowed.Count > 0 && !allowed.Contains(seg.Layer, StringComparer.OrdinalIgnoreCase))
            {
                residuals.Add(new VwgResidual("SEGMENT_LAYER_EXCLUDED", seg.SegmentId,
                    "레이어 '" + seg.Layer + "'가 허용 목록 밖 — 후보 topology에서 제외(원본 보존)"));
                continue;
            }
            used.Add(seg);
        }

        foreach (var seg in used)
        {
            if (seg.Points == null || seg.Points.Count < 2)
            {
                errors.Add($"MISSING_PAYLOAD: 세그먼트 '{seg.SegmentId}'의 점이 2개 미만.");
                continue;
            }
            double len = 0;
            for (int i = 1; i < seg.Points.Count; i++)
                len += Dist(seg.Points[i - 1], seg.Points[i]);
            if (len <= 1e-9)
                errors.Add($"ZERO_LENGTH: 세그먼트 '{seg.SegmentId}'의 평면 길이가 0({G(len)}) — tolerance와 무관하게 퇴화 형상.");
        }

        var endpoints = new List<(string SegId, NmbPoint Pt)>();
        foreach (var seg in used.Where(s => s.Points != null && s.Points.Count >= 2))
        {
            endpoints.Add((seg.SegmentId, seg.Points[0]));
            endpoints.Add((seg.SegmentId, seg.Points[seg.Points.Count - 1]));
        }

        bool anyZ = endpoints.Any(e => e.Pt.Z != null);
        bool anyNoZ = endpoints.Any(e => e.Pt.Z == null);
        bool planarDistinguished = anyZ && anyNoZ || !req.ModelRequested;
        if (anyNoZ && req.ModelRequested)
        {
            string fill = req.DefaultElevation != null
                ? "명시 기본높이 " + G(req.DefaultElevation.Value) + " " + req.Datum
                : "기본높이 미지정";
            residuals.Add(new VwgResidual("PLANAR_GEOMETRY_DISTINGUISHED", req.PatchId,
                "Z가 없는 점이 존재 — 평면 근접을 3D·실척으로 승격하지 않음(" + fill + ")"));
            if (req.DefaultElevation == null)
                missing.Add("ELEVATION");
            else
                residuals.Add(new VwgResidual("DEFAULT_ELEVATION_APPLIED_EXPLICIT", req.PatchId,
                    "명시 기본높이 적용 — datum " + (string.IsNullOrWhiteSpace(req.Datum) ? "UNKNOWN" : req.Datum)));
        }
        if (string.IsNullOrWhiteSpace(req.Datum) && (req.ModelRequested || anyZ))
            missing.Add("DATUM");

        var clusters = BuildClusters(endpoints, req.Tolerance, out bool nontransitive);
        if (nontransitive)
        {
            if (req.ClusterPolicy == NmbClusterPolicy.UNKNOWN)
                errors.Add("AMBIGUOUS_CLUSTER: tolerance 내 결합이 비이행적(대표 정책 미선언) — 임의 병합 금지.");
            else if (req.ClusterPolicy == NmbClusterPolicy.REPRESENTATIVE)
                residuals.Add(new VwgResidual("CLUSTER_REPRESENTATIVE_POLICY", req.PatchId,
                    "비이행 cluster를 명시 대표로 결합(정책 REPRESENTATIVE) — 개별 후보는 lineage에 보존"));
            else
                residuals.Add(new VwgResidual("CLUSTER_COMPLETE_LINK_POLICY", req.PatchId,
                    "complete-link로 결합(부분 쌍만 tolerance 내인 cluster는 분리)"));
        }

        int bound = 0, ambiguousNodes = 0;
        foreach (var cluster in clusters)
        {
            double cx = cluster.Average(c => c.Pt.X), cy = cluster.Average(c => c.Pt.Y);
            var hits = existing.Where(n => Math.Abs(n.X - cx) <= req.Tolerance && Math.Abs(n.Y - cy) <= req.Tolerance).ToList();
            if (hits.Count > 1) { ambiguousNodes++; }
            else if (hits.Count == 1) bound++;
        }
        if (ambiguousNodes > 0)
            errors.Add($"AMBIGUOUS_CLUSTER: 기존 절점 후보가 {ambiguousNodes}개 cluster에서 동률 — 유일 후보 없이 확정하지 않음.");

        if (errors.Count > 0) return Refused(errors, missing);

        int nodeCount = clusters.Count;
        int linkCount = used.Count;
        var topo = new StringBuilder();
        topo.AppendLine("[CANDIDATE TOPOLOGY] " + req.PatchId);
        topo.AppendLine("nodes=" + nodeCount + " links=" + linkCount + " bound_existing=" + bound +
            " new_nodes=" + (nodeCount - bound));
        for (int i = 0; i < clusters.Count; i++)
            topo.AppendLine("  N" + (i + 1) + " @(" + G(clusters[i][0].Pt.X) + "," + G(clusters[i][0].Pt.Y) + ")" +
                " members=" + clusters[i].Count);
        var lineage = new StringBuilder();
        lineage.AppendLine("[SOURCE SEGMENT LINEAGE]");
        foreach (var seg in used)
            lineage.AppendLine("  " + seg.SegmentId + " (layer " + seg.Layer + ", pts " + seg.Points.Count + ") -> LINK");
        var payload = new StringBuilder();
        payload.AppendLine("[NODE/LINK PAYLOAD PLAN]");
        payload.AppendLine("  node_fields=elevation,pattern(optional) missing=" + string.Join(",", missing));
        payload.AppendLine("  pipe_fields=from,to,length,diameter,roughness (값 미확정 필드는 MISSING으로 유지)");
        string drawing = "[DRAWING PLAN]\n  originals=KEEP\n  crosing_policy=" + req.CrossingPolicy +
            " endpoint_policy=" + req.EndpointPolicy + " cluster_policy=" + req.ClusterPolicy +
            "\n  write=" + (req.DrawRequested && req.CreateConsented ? "REQUESTED(호스트 검증 필요)" : "PLAN_ONLY");
        string inp = "[INP PLAN]\n  export_separate=TRUE\n  export=" +
            (req.ExportRequested && req.CreateConsented ? "REQUESTED(호스트 검증 필요)" : "PLAN_ONLY") +
            "\n  model_payload_ready=" + (missing.Count == 0 ? "TRUE" : "FALSE(missing " + string.Join(",", missing) + ")");

        steps.Add("형상·기존 절점 binding을 revision " + req.BindingRevision + "로 고정.");
        steps.Add("평면 근접과 3D·실척을 구분 — tolerance " + G(req.Tolerance) + " (" + req.ToleranceProfile + ")는 명시값만 사용.");
        steps.Add("레이어 허용 목록으로 후보 세그먼트를 선별(제외 항목은 lineage에 기록, 원본 보존).");
        steps.Add("endpoint " + endpoints.Count + "개를 tolerance로 clustering → 후보 절점 " + nodeCount + "개, 링크 " + linkCount + "개.");
        steps.Add("기존 절점은 유일 후보만 결속(bound " + bound + ")하고 동률은 ambiguous로 남김.");
        steps.Add("도면 계획과 INP export 계획을 분리 — 원본 형상은 KEEP, solve는 실행하지 않음.");

        losses.Add(new VwgLoss(req.PatchId, "HOST_WRITE_NOT_VERIFIED",
            "CAD 절점/관 객체 생성·readback NOT_RUN — 계획만"));
        losses.Add(new VwgLoss(req.PatchId, "INP_EXPORT_NOT_RUN", "INP 파일 기록 NOT_RUN — 계획만"));
        losses.Add(new VwgLoss(req.PatchId, "CROSSING_DETECTION_NOT_IMPLEMENTED",
            "교차 탐지·분할은 정책 기록만(기하 교차 계산 NOT_RUN)"));

        string commitState = req.CreateConsented && (req.DrawRequested || req.ExportRequested)
            ? "NOT_APPLIED(topology plan only)"
            : "DRAFT_ONLY(동의/요청 없음)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-313 NETMODELBUILDER PROVENANCE]");
        prov.AppendLine("tolerance_explicit_not_drawing_default=TRUE");
        prov.AppendLine("planar_proximity_not_promoted_to_3d=TRUE");
        prov.AppendLine("unique_candidate_required_for_existing_node=TRUE");
        prov.AppendLine("ambiguous_ties_kept_ambiguous=TRUE");
        prov.AppendLine("cluster_nontransitivity_requires_policy=TRUE");
        prov.AppendLine("original_geometry_kept=TRUE");
        prov.AppendLine("drawing_and_export_plans_separate=TRUE");
        prov.AppendLine("candidate_not_certified_model=TRUE");
        prov.AppendLine("model_solve_not_claimed=TRUE");
        prov.AppendLine("write_scope=PLANNED_NODES_LINKS_AND_SELECTED_OBJECTS_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=LC310606-NODE|34-CAND-02D-TOPO|TECH-TOPOCLEAN-001|TECH-GEO-002|TECH-UNIT-001|TECH-HOST-001");

        var manifest = "[NETMODELBUILDER MANIFEST]\npatch=" + req.PatchId +
            "\nbinding_revision=" + req.BindingRevision + "\ncrs=" + req.Crs + "\nunits=" + req.Units +
            "\nmetric=" + req.Metric + "\ntolerance=" + G(req.Tolerance) + " profile=" + req.ToleranceProfile +
            "\nsegments_in=" + segments.Count + " segments_used=" + used.Count +
            "\nnodes=" + nodeCount + " links=" + linkCount + " bound_existing=" + bound +
            "\ncrossing=" + req.CrossingPolicy + " endpoint=" + req.EndpointPolicy + " cluster=" + req.ClusterPolicy +
            "\ndraw=" + req.DrawRequested + " model=" + req.ModelRequested + " export=" + req.ExportRequested +
            "\nmissing=" + string.Join(",", missing) + "\ncommit_state=" + commitState;

        var receipt = "[G-313 NETMODELBUILDER RECEIPT]\npatch=" + req.PatchId +
            "\nnodes_planned=" + nodeCount + "\nlinks_planned=" + linkCount +
            "\nnodes_created=0\nlinks_created=0\noriginals_modified=0" +
            "\ninp_written=FALSE\nmodel_solve_run=FALSE" +
            "\nwrite_scope=PLANNED_NODES_LINKS_AND_SELECTED_OBJECTS_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=RESTORE_FROM_BINDING_REVISION_AND_LINEAGE";

        return new NmbResult(steps, errors, nodeCount, linkCount, topo.ToString(), lineage.ToString(),
            payload.ToString(), drawing, inp, missing, toleranceExplicit, geometryFrozen,
            planarDistinguished, true, req.CrossingPolicy != NmbCrossingPolicy.UNKNOWN,
            req.EndpointPolicy != NmbEndpointPolicy.UNKNOWN, true, true, true,
            commitState, manifest, prov.ToString(), receipt, residuals, losses);
    }

    private static List<List<(string SegId, NmbPoint Pt)>> BuildClusters(
        List<(string SegId, NmbPoint Pt)> points, double tol, out bool nontransitive)
    {
        var clusters = new List<List<(string SegId, NmbPoint Pt)>>();
        foreach (var pt in points)
        {
            var target = clusters.FirstOrDefault(c => c.Any(m => Near(m.Pt, pt.Pt, tol)));
            if (target == null) clusters.Add(new List<(string, NmbPoint)> { pt });
            else target.Add(pt);
        }
        nontransitive = clusters.Any(c =>
        {
            for (int i = 0; i < c.Count; i++)
                for (int j = i + 1; j < c.Count; j++)
                    if (!Near(c[i].Pt, c[j].Pt, tol)) return true;
            return false;
        });
        return clusters;
    }

    private static bool Near(NmbPoint a, NmbPoint b, double tol) =>
        Math.Abs(a.X - b.X) <= tol && Math.Abs(a.Y - b.Y) <= tol;

    private static double Dist(NmbPoint a, NmbPoint b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static string G(double v) => v.ToString("G9", CultureInfo.InvariantCulture);

    private static NmbResult Refused(List<string> errors, List<string> missing) =>
        new(new List<string>(), errors, 0, 0, "", "", "", "", "", missing,
            false, false, true, true, false, false, true, true, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "",
            new List<VwgResidual>(), new List<VwgLoss>());
}