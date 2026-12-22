using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ppiep.Core;


public enum CrlViewRole { PROFILE_VIEW, CROSS_SECTION_VIEW, OTHER }

public sealed record CrlBeforeRef(LdpRole Role, LdpPoint Before);

public sealed record CrlRequest(
    string ExpectedRevision, string ActualRevision, string ViewId, CrlViewRole ViewRole,
    string OwnerGroup, string ExpectedOwnerGroup, string LeaderId,
    LdpPoint PhysicalAnchor, LdpPoint DatumPoint, IReadOnlyList<LdpVertex> Vertices,
    double DisplacementU, double DisplacementV, LdpPoint ViewBaseU, LdpPoint ViewBaseV,
    LdpEditMode Mode, bool SharedDecisionApproved);

public sealed record CrlResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<LdpChange> Changes,
    IReadOnlyList<CrlBeforeRef> BeforeRefs, bool ConflictRetained, bool DatumAndAnchorUnchanged,
    bool SharedImpactDeclared, LdpPoint WorldDisplacement, string Manifest, string Provenance, string Receipt);

public static class CrossLeaderPointEngine
{
    public const string FeatureId = "G-100";
    public const string MenuFamily = "CROSS_SECTION_MENU";

    public static CrlResult Run(CrlRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var verts = req.Vertices ?? new List<LdpVertex>();
        var beforeRefs = verts.Select(v => new CrlBeforeRef(v.Role, v.Point)).ToList();

        if (req.ViewRole != CrlViewRole.CROSS_SECTION_VIEW)
            errors.Add($"WRONG_VIEW: view role {req.ViewRole} — 본 명령은 횡단(CROSS_SECTION) view 전용(종단 view는 G-082 소관).");
        if (!string.IsNullOrWhiteSpace(req.ExpectedOwnerGroup) && req.OwnerGroup != req.ExpectedOwnerGroup)
            errors.Add($"OWNER_MISMATCH: annotation owner '{req.OwnerGroup}' ≠ 요청 '{req.ExpectedOwnerGroup}' (SPEC 미기재 상태코드 — 보수적 거절 확장).");
        if (verts.Any(v => v.Locked))
            errors.Add("LOCKED_ENTITY: 잠긴 리더 정점 포함 — 편집 불가(자동 해제 금지).");
        bool anyShared = verts.Any(v => v.Shared);
        if (anyShared && !req.SharedDecisionApproved)
            errors.Add("SHARED_VERTEX: 공유 정점 포함 — 별도 결정(SharedDecisionApproved) 없이는 이동 금지.");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(view role·owner·잠금·공유 결정 확인).");
            return new CrlResult(steps, errors, new List<LdpChange>(), beforeRefs, true, true, false,
                new LdpPoint(0, 0, 0), "", "result=REFUSED no_change=TRUE vsp_role_conflict_retained=TRUE merged_with_G082=FALSE", "");
        }

        var delegateVerts = verts.Select(v => req.SharedDecisionApproved && v.Shared ? v with { Shared = false } : v).ToList();
        var delegated = LeaderPointEngine.Run(new LdpRequest(
            req.ExpectedRevision, req.ActualRevision, req.ViewId, req.LeaderId,
            req.PhysicalAnchor, delegateVerts, req.DisplacementU, req.DisplacementV,
            req.ViewBaseU, req.ViewBaseV, req.Mode));

        steps.Add($"리더선포인트({req.Mode}, {MenuFamily}) · view '{req.ViewId}' · 리더 '{req.LeaderId}' · G-082 로직 위임(identity 분리 유지).");
        steps.Add($"before refs {beforeRefs.Count}건 · datum {Fmt(req.DatumPoint)} · anchor {Fmt(req.PhysicalAnchor)} 불변(주기/측점 이동 없음).");
        if (anyShared) steps.Add("공유 정점 이동은 명시 결정(SharedDecisionApproved=TRUE)으로 승인됨 — 파급 대상 선언 유지.");
        foreach (var s in delegated.Steps) steps.Add("  [shared] " + s);

        var prov = "[G-100 리더선포인트 PROVENANCE]\n" +
            "vsp_role_conflict_retained=TRUE\n" +
            "merged_with_G082=FALSE\n" +
            "feature_identity=" + FeatureId + "\n" +
            "menu_family=" + MenuFamily + "\n" +
            "annotation_movement_does_not_change_datum_or_anchor=TRUE\n" +
            "shared_vertex_requires_separate_decision=TRUE\n" +
            "reuse=TECH-CAD-001|G-082 logic(delegated)";

        var manifest = "[LEADERPOINT(G-100) MANIFEST]\nview=" + req.ViewId + " role=" + req.ViewRole +
            "\nowner=" + req.OwnerGroup + "\nleader=" + req.LeaderId + "\nmode=" + req.Mode +
            "\nbefore_refs=" + beforeRefs.Count + "\nchanges=" + delegated.Changes.Count +
            "\nshared_declared=" + (anyShared && req.SharedDecisionApproved) +
            "\nworld_delta=" + Fmt(delegated.WorldDisplacement);

        var receipt = "[G-100 리더선포인트 RECEIPT]\nplanned_points=" + delegated.Changes.Count +
            "\nwrite_scope=SELECTED_LEADER_DELTA_ONLY\ndatum_unchanged=TRUE\nanchor_unchanged=TRUE" +
            "\nsection_original_unchanged=TRUE\nshared_declared=" + (anyShared && req.SharedDecisionApproved) +
            "\nmerged_with_G082=FALSE\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_EDIT";

        return new CrlResult(steps, delegated.Errors, delegated.Changes, beforeRefs, true, true,
            anyShared && req.SharedDecisionApproved, delegated.WorldDisplacement, manifest, prov, receipt);
    }

    private static string Fmt(LdpPoint a) =>
        "(" + a.X.ToString("F3", CultureInfo.InvariantCulture) + "," + a.Y.ToString("F3", CultureInfo.InvariantCulture) + "," + a.Z.ToString("F3", CultureInfo.InvariantCulture) + ")";
}