using System;
using System.Collections.Generic;
using System.Linq;

namespace ppiep.Core;


public enum OdpLeaderRole { PROFILE_LEADER, OBSTACLE_LEADER, OTHER }

public sealed record OdpCapability(string HostName, bool SupportsLeaderPointEdit);

public sealed record OdpRequest(
    string ExpectedRevision, string ActualRevision, string ViewId, string ObstacleId,
    string BoundObstacleId, OdpLeaderRole Role, OdpCapability Host,
    LdpPoint PhysicalAnchor, IReadOnlyList<LdpVertex> Vertices,
    double DisplacementU, double DisplacementV, LdpPoint ViewBaseU, LdpPoint ViewBaseV, LdpEditMode Mode);

public sealed record OdpResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<LdpChange> Changes,
    bool RoleMatched, bool HostSupported, bool ObstacleGeometryUnchanged,
    LdpPoint WorldDisplacement, string Manifest, string Provenance, string Receipt);

public static class ObstacleLeaderEngine
{
    public static OdpResult Run(OdpRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        bool roleMatched = req.Role == OdpLeaderRole.OBSTACLE_LEADER
            && !string.IsNullOrWhiteSpace(req.BoundObstacleId)
            && req.BoundObstacleId == req.ObstacleId;
        if (!roleMatched)
            errors.Add($"ROLE_MISMATCH: 리더 role {req.Role} · 바인딩된 지장물 '{req.BoundObstacleId}' ≠ 요청 '{req.ObstacleId}' — 대상 일치 실패.");

        var host = req.Host ?? new OdpCapability("(미지정)", false);
        bool hostSupported = host.SupportsLeaderPointEdit;
        if (!hostSupported)
            errors.Add($"UNSUPPORTED_HOST: host '{host.HostName}'가 리더 포인트 편집을 지원하지 않음 — 변경 계획 실패(원본 유지).");

        if (errors.Count > 0)
        {
            steps.Add("거절: 지장물 리더 가드 미충족 — 무변경(role/occurrence 일치·host capability 확인).");
            return new OdpResult(steps, errors, new List<LdpChange>(), roleMatched, hostSupported, true,
                new LdpPoint(0, 0, 0), "", "result=REFUSED no_change=TRUE obstacle_geometry_unchanged=TRUE", "");
        }

        var delegated = LeaderPointEngine.Run(new LdpRequest(
            req.ExpectedRevision, req.ActualRevision, req.ViewId, "OBSTACLE_LEADER:" + req.ObstacleId,
            req.PhysicalAnchor, req.Vertices ?? new List<LdpVertex>(),
            req.DisplacementU, req.DisplacementV, req.ViewBaseU, req.ViewBaseV, req.Mode));

        steps.Add($"지장물리더({req.Mode}) · 지장물 '{req.ObstacleId}' · view '{req.ViewId}' · host '{host.HostName}' · G-082 계약 위임 실행.");
        steps.Add("role/occurrence 일치 확인 · host capability 확인 · 지장물 geometry 업데이트 없음(리더 표시점만).");
        foreach (var s in delegated.Steps) steps.Add("  [G-082] " + s);

        var prov = "[G-083 지장물리더선포인트 PROVENANCE]\n" +
            "delegated_contract=TECH-CAD-003(G-082 LeaderPointEngine)\n" +
            "role_and_occurrence_matched=TRUE\n" +
            "unsupported_host_leaves_unchanged=TRUE\n" +
            "no_obstacle_geometry_update=TRUE\n" +
            "selected_obstacle_leader_points_only=TRUE\n" +
            "host_contract=TECH-HOST-001";

        var manifest = "[OBSTACLELEADER MANIFEST]\nobstacle=" + req.ObstacleId + "\nbound=" + req.BoundObstacleId +
            "\nrole=" + req.Role + "\nview=" + req.ViewId + "\nhost=" + host.HostName +
            "\nchanges=" + delegated.Changes.Count + "\nworld_delta=" +
            "(" + delegated.WorldDisplacement.X.ToString("F3") + "," + delegated.WorldDisplacement.Y.ToString("F3") + "," + delegated.WorldDisplacement.Z.ToString("F3") + ")";

        var receipt = "[G-083 지장물리더선포인트 RECEIPT]\nplanned_points=" + delegated.Changes.Count +
            "\nwrite_scope=SELECTED_OBSTACLE_LEADER_POINT_ONLY\nobstacle_geometry_unchanged=TRUE" +
            "\ndelegated_contract=TECH-CAD-003\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_EDIT";

        return new OdpResult(steps, delegated.Errors, delegated.Changes, true, true, true,
            delegated.WorldDisplacement, manifest, prov, receipt);
    }
}