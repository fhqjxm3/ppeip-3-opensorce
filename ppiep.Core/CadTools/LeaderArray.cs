using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum MlMode { PLAN, APPLY }
public enum MlAnchorPolicy { START, END }

public sealed record MlLeader(string Id, string Revision, string Content, bool ArrowPresent, string ParcelBinding,
    OdrPoint StartPoint, OdrPoint EndPoint);
public sealed record MlPose(string LeaderId, OdrPoint Anchor, string AnchorKind, double RotationDeg, string Lineage);
public sealed record MlCollision(string LeaderId, string OtherId, double Distance, string Kind);
public sealed record MlDiagnostic(string LeaderId, string Kind, string Detail);

public sealed record MlRequest(
    string ExpectedRevision, IReadOnlyList<MlLeader> Leaders, MlMode Mode,
    OdrPoint PointA, OdrPoint PointB, bool AnchorsExplicit,
    double Spacing, bool SpacingExplicit, double RotationDeg, bool RotationExplicit,
    MlAnchorPolicy AnchorPolicy, bool AnchorPolicyExplicit, bool ApplyApproved, double MinSeparation);

public sealed record MlResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<MlPose> Poses,
    IReadOnlyList<MlCollision> Collisions, IReadOnlyList<MlDiagnostic> Diagnostics,
    bool ContentPreserved, bool ArrowPreserved, bool ParcelBindingPreserved, bool CommandAttributionResolved,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class LeaderArrayEngine
{
    public static MlResult Run(MlRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var poses = new List<MlPose>();
        var collisions = new List<MlCollision>();
        var diags = new List<MlDiagnostic>();
        var leaders = req.Leaders ?? new List<MlLeader>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision))
            errors.Add("STALE_REVISION: 기대 revision 미지정 — 리더별 revision 대조 불가.");
        if (!req.AnchorsExplicit) errors.Add("ANCHOR_UNSPECIFIED: A/B 기준점 미명시 — 신규 기본값 채택 금지.");
        if (!req.SpacingExplicit) errors.Add("SPACING_UNSPECIFIED: 간격 미명시 — 자동 기본값 채택 금지.");
        if (!req.RotationExplicit) errors.Add("ROTATION_UNSPECIFIED: 회전 미명시 — 자동 기본값 채택 금지.");
        if (!req.AnchorPolicyExplicit) errors.Add("ANCHOR_POLICY_UNSPECIFIED: 앵커 정책(START/END) 미명시.");
        if (req.Mode == MlMode.APPLY && !req.ApplyApproved)
            errors.Add("APPLY_CONSENT_REQUIRED: APPLY는 명시 동의 없이 실행 불가.");
        if (leaders.Count == 0) errors.Add("UNSUPPORTED: 선택 리더 없음.");

        if (errors.Count > 0) return Refused(steps, errors, diags);

        var valid = new List<MlLeader>();
        foreach (var l in leaders)
        {
            if (string.IsNullOrWhiteSpace(l.Id))
            {
                diags.Add(new MlDiagnostic("", "MISSING_LEADER_ID", "리더 ID 없음 — 대응 추적 불가로 제외"));
                continue;
            }
            if (l.Revision != req.ExpectedRevision)
            {
                diags.Add(new MlDiagnostic(l.Id, "STALE_LEADER", $"revision '{l.Revision}' ≠ '{req.ExpectedRevision}' — 제외"));
                continue;
            }
            valid.Add(l);
        }
        if (valid.Count == 0) { errors.Add("STALE_REVISION: 유효 리더 없음 — 전 리더 revision 불일치."); return Refused(steps, errors, diags); }

        var a = req.PointA; var b = req.PointB;
        double ax = b.X - a.X, ay = b.Y - a.Y, az = b.Z - a.Z;
        double len = Math.Sqrt(ax * ax + ay * ay + az * az);
        if (len <= 1e-12 && req.Spacing <= 0)
        {
            errors.Add("COLLISION_RISK: A/B 동일점이고 간격 미지정 — 배열 배치 불가(중첩).");
            return Refused(steps, errors, diags);
        }
        double ux = len > 1e-12 ? ax / len : 1, uy = len > 1e-12 ? ay / len : 0, uz = len > 1e-12 ? az / len : 0;

        steps.Add($"MLARRAY({req.Mode}) · 리더 {valid.Count}/{leaders.Count} · A({a.X:G4},{a.Y:G4}) B({b.X:G4},{b.Y:G4}) · 간격 {req.Spacing:G4} · 회전 {req.RotationDeg:F3}도 · 앵커정책 {req.AnchorPolicy}.");

        for (int i = 0; i < valid.Count; i++)
        {
            var l = valid[i];
            double d = req.Spacing > 0 ? i * req.Spacing : (valid.Count > 1 ? len * i / (valid.Count - 1) : 0);
            var anchor = new OdrPoint(a.X + ux * d, a.Y + uy * d, a.Z + uz * d);
            string kind = req.AnchorPolicy == MlAnchorPolicy.START ? "START" : "END";
            poses.Add(new MlPose(l.Id, anchor, kind, req.RotationDeg,
                "LEADER:" + l.Id + "@" + req.ExpectedRevision + "->POSE(" +
                anchor.X.ToString("F3", CultureInfo.InvariantCulture) + "," + anchor.Y.ToString("F3", CultureInfo.InvariantCulture) +
                "," + anchor.Z.ToString("F3", CultureInfo.InvariantCulture) + ")/" + kind));
        }

        double minSep = req.MinSeparation > 0 ? req.MinSeparation : (req.Spacing > 0 ? req.Spacing * 0.5 : 1e-6);
        for (int i = 0; i < poses.Count; i++)
            for (int j = i + 1; j < poses.Count; j++)
            {
                var p = poses[i].Anchor; var q = poses[j].Anchor;
                double dx = p.X - q.X, dy = p.Y - q.Y, dz = p.Z - q.Z;
                double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (dist < minSep)
                    collisions.Add(new MlCollision(poses[i].LeaderId, poses[j].LeaderId, dist, "POSE_OVERLAP"));
            }
        if (req.Spacing <= 0 && valid.Count > 1 && len <= 1e-12)
            collisions.Add(new MlCollision(valid[0].Id, valid[1].Id, 0, "COLLISION_RISK"));

        steps.Add($"배열 pose {poses.Count}건 · 충돌 {collisions.Count}건(최소 이격 {minSep:G6}) · 리더 내용·화살촉·필지 binding 보존(문자/참조 미변경).");

        if (collisions.Count > 0 && req.Mode == MlMode.APPLY)
        {
            errors.Add($"COLLISION_RISK: 충돌 {collisions.Count}건 — APPLY 거절(간격/기준점 재지정 필요).");
            return Refused(steps, errors, diags, poses, collisions);
        }

        string commitState = req.Mode == MlMode.APPLY ? "PLANNED_APPLY(pose only)" : "NOT_APPLIED(plan only)";
        steps.Add($"commit_state={commitState} · 명확 명령/귀속 미확정(다른 출력 명령 귀속 UNRESOLVED) — 명시 결과만 기록.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-284 MLARRAY PROVENANCE]");
        prov.AppendLine("leader_content_arrow_parcel_binding_preserved=TRUE");
        prov.AppendLine("pose_only_write_boundary=TRUE");
        prov.AppendLine("anchor_policy_explicit=TRUE");
        prov.AppendLine("command_attribution=UNRESOLVED(다른 출력 명령 귀속 미확정)");
        prov.AppendLine("collision_reported_per_leader_pair=TRUE");
        prov.AppendLine("candidate_contract=CAND-33-07A-LEADER-ARRAY(미확정)");
        prov.AppendLine("reuse=G03-T06|T-13|T-14|PATCH310605-G-284");

        var manifest = "[MLARRAY MANIFEST]\nmode=" + req.Mode + "\nleaders_in=" + leaders.Count +
            "\nleaders_valid=" + valid.Count + "\nposes=" + poses.Count + "\ncollisions=" + collisions.Count +
            "\nA=(" + a.X.ToString("G6", CultureInfo.InvariantCulture) + "," + a.Y.ToString("G6", CultureInfo.InvariantCulture) + "," + a.Z.ToString("G6", CultureInfo.InvariantCulture) + ")" +
            "\nB=(" + b.X.ToString("G6", CultureInfo.InvariantCulture) + "," + b.Y.ToString("G6", CultureInfo.InvariantCulture) + "," + b.Z.ToString("G6", CultureInfo.InvariantCulture) + ")" +
            "\nspacing=" + req.Spacing.ToString("G6", CultureInfo.InvariantCulture) +
            "\nrotation=" + req.RotationDeg.ToString("F3", CultureInfo.InvariantCulture) +
            "\nanchor_policy=" + req.AnchorPolicy + "\nmin_separation=" + minSep.ToString("G6", CultureInfo.InvariantCulture) +
            "\ndiagnostics=" + diags.Count;

        var receipt = "[G-284 MLARRAY RECEIPT]\nplanned_poses=" + poses.Count +
            "\nwrite_scope=SELECTED_LEADER_ARRAY_POSE_ONLY" +
            "\ncontent_changed=0\narrow_changed=0\nparcel_binding_changed=0" +
            "\ncollisions=" + collisions.Count +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=RESTORE_POSE_FROM_RECEIPT(자동 파괴적 rollback 금지)";

        return new MlResult(steps, errors, poses, collisions, diags, true, true, true, false,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static MlResult Refused(List<string> steps, List<string> errors, List<MlDiagnostic> diags,
        IReadOnlyList<MlPose>? poses = null, IReadOnlyList<MlCollision>? collisions = null) =>
        new(steps, errors, poses ?? new List<MlPose>(), collisions ?? new List<MlCollision>(), diags,
            true, true, true, false, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}