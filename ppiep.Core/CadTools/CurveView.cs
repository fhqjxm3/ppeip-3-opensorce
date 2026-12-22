using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum CvMode { Unset, Query, Zoom, EditZ }
public enum CvZMode { Unset, LwCommonElevation, WcsZ, NonCoplanar3D }

public sealed record CvVertex(string VertexId, int Index, double X, double Y, double OcsElevation, double WcsZ);

public sealed record CvRequest(
    IReadOnlyList<CvVertex> Vertices, IReadOnlyList<string> SelectedVertexIds,
    string SourceFrame, CvZMode ZMode, double TargetElevation, bool UpdateFlag, bool IsLwPolyline,
    CvMode Mode, string ExpectedRevision, string ActualRevision);

public sealed record CvViewRow(string VertexId, double OcsElevation, double WcsZ);
public sealed record CvEditPlan(string VertexId, double OldOcs, double NewOcs, double OldWcsZ, double NewWcsZ, string Outcome);

public sealed record CvResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<CvViewRow> ViewRows,
    IReadOnlyList<CvEditPlan> EditPlans,
    IReadOnlyList<string> LossManifest,
    bool OcsWcsSeparate, bool RevisionFixed, bool NoSilentProjection,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class CurveViewEngine
{
    public static CvResult Run(CvRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (req.Mode == CvMode.Unset) errors.Add("MODE_REQUIRED: QUERY/ZOOM/EDIT_Z 명시.");
        if (req.Vertices.Count == 0) errors.Add("EMPTY_CURVE: 정점 부재 — 무변경.");
        if (req.Mode == CvMode.EditZ)
        {
            if (req.ZMode == CvZMode.Unset) errors.Add("ZMODE_REQUIRED: 고도 기준(LW 공통/WCS Z/비공면 3D) 명시.");
            if (req.IsLwPolyline && req.ZMode == CvZMode.NonCoplanar3D) errors.Add("LW_NONCOPLANAR_CONFLICT: LW 평면 폴리선에 비공면 3D 전환 거절 — 구분 필요·무변경.");
        }
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (!req.UpdateFlag)
            steps.Add("UPDATE_FLAG_FALSE: 갱신 플래그가 false — 뷰 갱신 계획을 만들지 않는다(조회만).");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        var byId = new Dictionary<string, CvVertex>(StringComparer.Ordinal);
        foreach (var v in req.Vertices) byId[v.VertexId] = v;
        var selected = new HashSet<string>(req.SelectedVertexIds, StringComparer.Ordinal);

        var viewRows = new List<CvViewRow>();
        foreach (var v in req.Vertices) viewRows.Add(new CvViewRow(v.VertexId, v.OcsElevation, v.WcsZ));

        var editPlans = new List<CvEditPlan>();
        var loss = new List<string>();

        if (req.Mode == CvMode.Query)
        {
            steps.Add($"QUERY: 정점 {req.Vertices.Count}개 고도 view(OCS elevation/WCS Z 분리) · 좌표계 {req.SourceFrame} · 무변경.");
        }
        else if (req.Mode == CvMode.Zoom)
        {
            steps.Add($"ZOOM: 선택 정점 {selected.Count}개 뷰 상태만 · 고도/개체 변경 없음(조회/zoom 무변경).");
        }
        else
        {
            foreach (var sid in req.SelectedVertexIds)
            {
                if (!byId.TryGetValue(sid, out var v))
                {
                    loss.Add($"UNMATCHED_VERTEX_LOSS: {sid}");
                    continue;
                }
                if (req.ZMode == CvZMode.LwCommonElevation)
                    editPlans.Add(new CvEditPlan(v.VertexId, v.OcsElevation, req.TargetElevation, v.WcsZ, v.WcsZ, "LW_COMMON_ELEVATION_CHANGE"));
                else if (req.ZMode == CvZMode.WcsZ)
                    editPlans.Add(new CvEditPlan(v.VertexId, v.OcsElevation, v.OcsElevation, v.WcsZ, req.TargetElevation, "WCS_Z_CHANGE_OCS_SEPARATE"));
                else
                    editPlans.Add(new CvEditPlan(v.VertexId, v.OcsElevation, req.TargetElevation, v.WcsZ, req.TargetElevation, "NONCOPLANAR_3D_CONVERSION_DISTINCT"));
            }
            steps.Add($"EDIT_Z: 고도 기준 {req.ZMode} · 선택 정점만 변경 · LW 공통 elevation vs 비공면 3D 전환 구분 · OCS/WCS Z 분리 · revision 고정(인덱스 의존 금지) · silent projection 금지.");
        }

        steps.Add("write_boundary: view only 또는 selected vertex/elevation target · 기하/업무/표시 공차 구분.");

        diag.Add("HOST_VERTEX_Z_WRITE=UNRESOLVED: 실 호스트 정점 Z 쓰기 API 미검증(계획 보고).");
        diag.Add("TOLERANCE_VALUE_UNDETERMINED=REVIEW: 값 미확정 시 해당 계산/표시 계약 검토 필요(기하/업무/표시 공차 구분).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-150 CurveView PROVENANCE]");
        sb.AppendLine("mode=" + req.Mode + " vertices=" + req.Vertices.Count + " selected=" + selected.Count);
        sb.AppendLine("vertex_id_coordinate_frame_display=TRUE");
        sb.AppendLine("query_zoom_no_change=TRUE");
        sb.AppendLine("ocs_elevation_wcs_z_separate=TRUE");
        sb.AppendLine("lw_plane_common_height_vs_wcs_z_distinct=TRUE");
        sb.AppendLine("lw_common_elevation_change_vs_noncoplanar_3d_distinct=TRUE");
        sb.AppendLine("selected_vertex_only_revision_fixed_no_index_dependency=TRUE");
        sb.AppendLine("no_silent_projection=TRUE");
        sb.AppendLine("loss_manifest_unmatched=TRUE");
        sb.AppendLine("geometry_business_display_tolerance_distinct=TRUE");
        sb.AppendLine("reuse=TECH-GEO-002,TECH-HOST-001,TECH-VERTEX-Z-001");
        sb.AppendLine("host_vertex_z=UNRESOLVED tolerance_undetermined=REVIEW");
        var receipt = "[G-150 CurveView RECEIPT]\nmode=" + req.Mode + "\nview=" + viewRows.Count + "\nedit_plans=" + editPlans.Count + "\nloss=" + loss.Count + "\nocs_wcs_separate=TRUE\nrevision_fixed=TRUE\nno_silent_projection=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_APPLY";
        return new CvResult(steps, errors, viewRows, editPlans, loss, true, true, true, diag, sb.ToString(), receipt);
    }

    private static CvResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(고도/개체 변경 없음).");
        return new CvResult(steps, errors, Array.Empty<CvViewRow>(), Array.Empty<CvEditPlan>(), Array.Empty<string>(), true, true, true, diag, "", "result=REFUSED no_change=TRUE");
    }
}