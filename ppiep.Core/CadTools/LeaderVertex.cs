using System;
using System.Collections.Generic;
using System.Text;

namespace ppiep.Core;


public enum LvRole { Unset, Arrow, Landing, Intermediate }
public enum LvPlane { Unset, WCS, UCS }
public enum LvSharedPolicy { Unset, BranchOnly, AllowShared }

public sealed record LvVertex(string VertexId, string BranchId, LvRole Role, double X, double Y, int HostIndex);

public sealed record LvRequest(
    string LeaderId, string Revision,
    IReadOnlyList<LvVertex> Vertices,
    IReadOnlyList<string> SharedLandingVertexIds,
    string TargetVertexId, string TargetBranchId,
    double NewX, double NewY, double NewZ,
    LvRole Role, LvPlane Plane, LvSharedPolicy SharedPolicy,
    double UcsOriginX, double UcsOriginY, double UcsAngleDeg);

public sealed record LvDelta(string VertexId, string BranchId, double OldX, double OldY, double NewX, double NewY);

public sealed record LvResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    LvDelta? Delta,
    IReadOnlyList<string> AffectedBranches,
    int HostIndexReinterpreted,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class LeaderVertexEngine
{
    public static LvResult Run(LvRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: revision 동결 필수.");
        if (req.Role == LvRole.Unset) errors.Add("ROLE_REQUIRED: ARROW/LANDING/INTERMEDIATE 명시.");
        if (req.Plane == LvPlane.Unset) errors.Add("PLANE_REQUIRED: WCS/UCS 명시.");
        if (string.IsNullOrEmpty(req.TargetVertexId) || string.IsNullOrEmpty(req.TargetBranchId))
            errors.Add("INDEX_ALONE_FORBIDDEN: vertexId+branchId 명시 필수(index만 선택 금지).");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        LvVertex? target = null;
        foreach (var v in req.Vertices)
            if (v.VertexId == req.TargetVertexId && v.BranchId == req.TargetBranchId) { target = v; break; }
        if (target == null)
        {
            errors.Add("TARGET_NOT_FOUND: 지정 branch/vertex 부재 — 무변경.");
            return Refused(steps, errors, diag);
        }
        int reinterpreted = target.HostIndex;
        steps.Add($"호스트 index {reinterpreted} → revision '{req.Revision}' 재해석(vertex {target.VertexId}/branch {target.BranchId}).");

        if (Math.Abs(req.NewZ) > 1e-9)
        {
            errors.Add("OUT_OF_PLANE: 평면 외 좌표(NewZ≠0) — 투영 암시 금지·무편집.");
            return Refused(steps, errors, diag);
        }
        double nx = req.NewX, ny = req.NewY;
        if (req.Plane == LvPlane.UCS)
        {
            double dx = nx - req.UcsOriginX, dy = ny - req.UcsOriginY;
            double a = -req.UcsAngleDeg * Math.PI / 180.0;
            nx = dx * Math.Cos(a) - dy * Math.Sin(a);
            ny = dx * Math.Sin(a) + dy * Math.Cos(a);
        }

        var affected = new List<string>();
        bool isSharedLanding = req.SharedLandingVertexIds.Contains(target.VertexId) && target.Role == LvRole.Landing;
        if (isSharedLanding)
        {
            foreach (var v in req.Vertices)
                if (v.VertexId == target.VertexId && !affected.Contains(v.BranchId)) affected.Add(v.BranchId);
            if (req.SharedPolicy == LvSharedPolicy.Unset)
            {
                errors.Add("SHARED_POLICY_REQUIRED: 공유 landing BRANCH_ONLY/ALLOW_SHARED 명시.");
                return Refused(steps, errors, diag);
            }
            if (req.SharedPolicy == LvSharedPolicy.BranchOnly)
            {
                errors.Add("SHARED_CONFLICT: 공유 landing BRANCH_ONLY — 타 분기 변경 불가·무편집.");
                return Refused(steps, errors, diag);
            }
            steps.Add($"공유 landing 영향 분기 집합 [{string.Join(",", affected)}] (ALLOW_SHARED·별도 산출).");
        }

        var delta = new LvDelta(target.VertexId, target.BranchId, target.X, target.Y, nx, ny);
        steps.Add($"정점 delta {target.VertexId}({target.Role}) ({target.X:0.###},{target.Y:0.###})→({nx:0.###},{ny:0.###}) · branch {target.BranchId} 한정(타 분기 불변).");
        diag.Add("INDEX_UNDO_STABILITY_REFLOW_CONCURRENT_UPDATE=UNRESOLVED: index/Undo 안정성·reflow·동시 갱신 미확정(한계).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-227 리더포인트수정 PROVENANCE]");
        sb.AppendLine($"leader={req.LeaderId} role={req.Role} plane={req.Plane} shared_policy={req.SharedPolicy}");
        sb.AppendLine($"host_index_reinterpreted={reinterpreted} affected_branches={affected.Count}");
        sb.AppendLine("host_index_revision_scoped=TRUE");
        sb.AppendLine("target_by_id_not_index_alone=TRUE");
        sb.AppendLine("shared_landing_impact_explicit=TRUE");
        sb.AppendLine("branch_only_isolation=TRUE");
        sb.AppendLine("out_of_plane_no_implicit_projection=TRUE");
        sb.AppendLine("failure_no_edit=TRUE");
        sb.AppendLine("index_undo_reflow=UNRESOLVED");
        var receipt = $"[G-227 리더포인트수정 RECEIPT]\nvertex={target.VertexId}\nbranch={target.BranchId}\naffected_branches={affected.Count}\nundo=SINGLE\ncommit_gate=POLICY_CONSENT_THEN_EDIT";
        return new LvResult(steps, errors, delta, affected, reinterpreted, diag, sb.ToString(), receipt);
    }

    private static LvResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(정점 무편집).");
        return new LvResult(steps, errors, null, Array.Empty<string>(), -1, diag, "", "result=REFUSED no_change=TRUE");
    }
}