using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum LdpRole { ARROW, ELBOW, TEXT, ANCHOR }
public enum LdpEditMode { CONTENT_ONLY, POINT_MOVE }

public sealed record LdpPoint(double X, double Y, double Z);
public sealed record LdpVertex(LdpRole Role, LdpPoint Point, bool Locked, bool Shared);

public sealed record LdpRequest(
    string ExpectedRevision, string ActualRevision, string ViewId, string LeaderId,
    LdpPoint PhysicalAnchor, IReadOnlyList<LdpVertex> Vertices,
    double DisplacementU, double DisplacementV, LdpPoint ViewBaseU, LdpPoint ViewBaseV,
    LdpEditMode Mode);

public sealed record LdpChange(LdpRole Role, LdpPoint OldPoint, LdpPoint NewPoint, string Frame);

public sealed record LdpResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<LdpChange> Changes,
    LdpPoint PhysicalAnchorBefore, LdpPoint PhysicalAnchorAfter,
    bool PhysicalAnchorUnchanged, bool ScopedToSelectedLeader, bool SharedImpactDeclared,
    LdpPoint WorldDisplacement, string Manifest, string Provenance, string Receipt);

public static class LeaderPointEngine
{
    public static LdpResult Run(LdpRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var changes = new List<LdpChange>();
        var verts = req.Vertices ?? new List<LdpVertex>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_GEOMETRY: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (string.IsNullOrWhiteSpace(req.LeaderId)) errors.Add("UNSUPPORTED: 리더 식별자 없음 — 대상 특정 불가.");
        if (string.IsNullOrWhiteSpace(req.ViewId)) errors.Add("UNSUPPORTED: view ID 없음 — view 좌표계 불명.");
        if (Math.Abs(req.DisplacementU) <= 1e-12 && Math.Abs(req.DisplacementV) <= 1e-12)
            errors.Add("ZERO_DISPLACEMENT: 변위 0 — 이동 계획 없음(no-op 계획 생성 금지).");
        double nu = Norm(req.ViewBaseU), nv = Norm(req.ViewBaseV);
        if (nu <= 1e-12 || nv <= 1e-12) errors.Add("UNSUPPORTED: view basis(u/v) 미확정 — view 좌표 변환 불가(추정 금지).");
        if (verts.Count == 0) errors.Add("INCOMPLETE_INPUT: 리더 정점 없음.");
        if (verts.Any(v => v.Locked))
            errors.Add("LOCKED: 잠긴 리더 정점 포함 — 편집 불가(자동 해제 금지).");
        if (verts.Any(v => v.Shared))
            errors.Add("SHARED_VERTEX: 다른 뷰/리더와 공유된 정점 포함 — 공유 분기 영향 선언 필요(조용한 이동 금지).");

        var modeTargets = req.Mode == LdpEditMode.CONTENT_ONLY
            ? new[] { LdpRole.TEXT }
            : new[] { LdpRole.ARROW, LdpRole.ELBOW };
        if (errors.Count == 0 && !verts.Any(v => modeTargets.Contains(v.Role)))
            errors.Add($"UNSUPPORTED: 모드 {req.Mode}의 대상 정점({string.Join("/", modeTargets)}) 없음.");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(revision·view frame·변위·잠금/공유 정점 확인).");
            return new LdpResult(steps, errors, changes, req.PhysicalAnchor, req.PhysicalAnchor,
                true, true, false, new LdpPoint(0, 0, 0), "", "result=REFUSED no_change=TRUE", "");
        }

        var uHat = Scale(req.ViewBaseU, 1.0 / nu);
        var vHat = Scale(req.ViewBaseV, 1.0 / nv);
        var worldDelta = Add(Scale(uHat, req.DisplacementU), Scale(vHat, req.DisplacementV));

        foreach (var v in verts)
        {
            if (!modeTargets.Contains(v.Role)) continue;
            if (v.Role == LdpRole.ANCHOR) continue;
            var np = Add(v.Point, worldDelta);
            changes.Add(new LdpChange(v.Role, v.Point, np, "VIEW_FRAME"));
        }

        steps.Add($"종단리더선({req.Mode}) · view '{req.ViewId}' · 리더 '{req.LeaderId}' · 변위 view({req.DisplacementU:F3},{req.DisplacementV:F3}) → world({worldDelta.X:F3},{worldDelta.Y:F3},{worldDelta.Z:F3}).");
        steps.Add($"view basis u {Fmt(uHat)} · v {Fmt(vHat)} — 표시 정점 이동은 view 좌표계 기준.");
        steps.Add($"변경 정점 {changes.Count}건({string.Join(",", changes.Select(c => c.Role))}) · 물리 측점 {Fmt(req.PhysicalAnchor)} 불변.");
        steps.Add($"content-only는 표시만 이동하고 물리 anchor 보존. 공유 정점·잠금은 사전 거절. 실제 CAD 엔티티 종류/이동 범위(화살표·텍스트·중간 정점)는 미기재 → UNKNOWN.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-082 종단리더선포인트 PROVENANCE]");
        prov.AppendLine("point_movement_in_view_coordinate_frame=TRUE");
        prov.AppendLine("content_only_leaves_physical_anchor_unchanged=TRUE");
        prov.AppendLine("shared_branch_impact_rejected_not_silent=TRUE");
        prov.AppendLine("selected_leader_points_only=TRUE");
        prov.AppendLine("reuse=TECH-CAD-003");

        var manifest = "[LEADERPOINT MANIFEST]\nview=" + req.ViewId + "\nleader=" + req.LeaderId +
            "\nmode=" + req.Mode + "\ndu=" + req.DisplacementU.ToString("F3", CultureInfo.InvariantCulture) +
            "\ndv=" + req.DisplacementV.ToString("F3", CultureInfo.InvariantCulture) +
            "\nworld_delta=" + Fmt(worldDelta) + "\nchanges=" + changes.Count +
            "\nphysical_anchor=" + Fmt(req.PhysicalAnchor);

        var receipt = "[G-082 종단리더선포인트 RECEIPT]\nplanned_points=" + changes.Count +
            "\nwrite_scope=SELECTED_LEADER_POINT_ONLY\nphysical_station_unchanged=TRUE\ndisplay_only=" + (req.Mode == LdpEditMode.CONTENT_ONLY ? "TRUE" : "FALSE") +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_EDIT";

        return new LdpResult(steps, errors, changes, req.PhysicalAnchor, req.PhysicalAnchor,
            true, true, false, worldDelta, manifest, prov.ToString(), receipt);
    }

    private static LdpPoint Add(LdpPoint a, LdpPoint b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    private static LdpPoint Scale(LdpPoint a, double k) => new(a.X * k, a.Y * k, a.Z * k);
    private static double Norm(LdpPoint a) => Math.Sqrt(a.X * a.X + a.Y * a.Y + a.Z * a.Z);
    private static string Fmt(LdpPoint a) =>
        "(" + a.X.ToString("F3", CultureInfo.InvariantCulture) + "," + a.Y.ToString("F3", CultureInfo.InvariantCulture) + "," + a.Z.ToString("F3", CultureInfo.InvariantCulture) + ")";
}