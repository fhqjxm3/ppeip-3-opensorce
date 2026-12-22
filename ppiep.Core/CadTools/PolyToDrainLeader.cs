using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum P2lRole { PATH, LANDING, UNKNOWN }
public enum P2lCurvePolicy { NONE, APPROXIMATE, CANONICAL_REFERENCE }
public enum P2lRetention { KEEP, DELETE_ORIGINAL }

public sealed record P2lPolyline(
    IReadOnlyList<OdrPoint> Vertices, bool HasArcs, bool Closed, double Width, bool ZVaries,
    IReadOnlyDictionary<string, string> RawProperties);

public sealed record P2lLoss(string Kind, string Detail);

public sealed record P2lRequest(
    string ExpectedRevision, string ActualRevision, P2lPolyline Polyline, P2lRole Role,
    OdrPoint Anchor, IReadOnlyList<string> LabelSlots, string StyleName, IReadOnlyList<string> KnownStyles,
    P2lCurvePolicy CurvePolicy, bool ProjectToPlane, OdrPoint PlaneNormal,
    P2lRetention Retention, bool ConfirmDeleteOriginal, double ApproximationTolerance,
    string CanonicalGeometryRef);

public sealed record P2lLeaderPlan(string Style, OdrPoint Anchor, IReadOnlyList<string> LabelSlots, int VertexCount);
public sealed record P2lBinding(string CanonicalGeometryRef, string PathRole, string SourceHandle);

public sealed record P2lResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<P2lLoss> Loss,
    P2lLeaderPlan? Leader, P2lBinding? Binding, bool OriginalPreserved, string OriginalDeletePolicy,
    bool CurvesExplicitlyHandled, bool CanonicalPathBound,
    string Manifest, string Provenance, string Receipt);

public static class PolyToDrainLeaderEngine
{
    public static P2lResult Run(P2lRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var loss = new List<P2lLoss>();
        var pl = req.Polyline;
        if (pl == null)
        {
            errors.Add("AMBIGUOUS_ROLE: 폴리선 snapshot 없음 — path role 불명.");
            steps.Add("거절: 폴리선 snapshot 없음 — 무변경.");
            return Refused(steps, errors, loss);
        }
        var verts = pl.Vertices ?? new List<OdrPoint>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (verts.Count < 2)
            errors.Add("AMBIGUOUS_ROLE: 폴리선 snapshot 부족(정점 2개 미만) — path role 불명.");
        if (req.Role != P2lRole.PATH)
            errors.Add($"AMBIGUOUS_ROLE: path role {req.Role} — PATH로 명시된 폴리선만 배수설비 리더로 변환 가능.");
        if (string.IsNullOrWhiteSpace(req.StyleName) || (req.KnownStyles != null && req.KnownStyles.Count > 0
            && !req.KnownStyles.Contains(req.StyleName)))
            errors.Add($"UNKNOWN_STYLE: style '{req.StyleName}' 미등록.");

        if (pl != null && pl.HasArcs && req.CurvePolicy == P2lCurvePolicy.NONE)
            errors.Add("UNREPRESENTABLE_CURVE: 곡선 포함 폴리선 — 명시 근사(APPROXIMATE) 또는 canonical geometry 참조 필요(현 치환 금지).");
        if (pl != null && pl.ZVaries && !req.ProjectToPlane)
            errors.Add("PROJECTION_REQUIRED: Z가 변하는 폴리선 — 명시 투영 정책(평면 법선) 필요.");
        if (req.ProjectToPlane && Norm(req.PlaneNormal) <= 1e-12)
            errors.Add("PROJECTION_REQUIRED: 투영 요청이지만 평면 법선 미지정.");
        if (req.Retention == P2lRetention.DELETE_ORIGINAL && !req.ConfirmDeleteOriginal)
            errors.Add("DELETE_NOT_CONFIRMED: 원본 삭제는 별도 명시 정책 + 명시 확인 필요(생성과 분리) — 기본 KEEP.");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(role·곡선/투영 정책·원본 보존 정책 확인).");
            return Refused(steps, errors, loss);
        }

        var poly = pl ?? throw new InvalidOperationException("polyline snapshot missing");
        if (poly.HasArcs)
        {
            loss.Add(req.CurvePolicy == P2lCurvePolicy.APPROXIMATE
                ? new P2lLoss("ARCS_APPROXIMATED", $"곡선 {req.ApproximationTolerance:G3} 공차로 근사(현 치환 아님·근사 계수 명시)")
                : new P2lLoss("ARCS_VIA_CANONICAL_REF", "리더는 곡선을 표현하지 않고 canonical geometry '" + (string.IsNullOrWhiteSpace(req.CanonicalGeometryRef) ? "(미지정)" : req.CanonicalGeometryRef) + "'를 참조"));
        }
        if (poly.ZVaries)
            loss.Add(new P2lLoss("Z_PROJECTED", "Z 변화분은 표시 평면으로 투영(원본 canonical은 Z 유지)"));
        if (poly.Closed)
            loss.Add(new P2lLoss("CLOSED_OPENED", "폐합 폴리선은 리더(열린 path)로 표현 — 폐합 정보는 canonical에 보존"));
        if (poly.Width > 1e-12)
            loss.Add(new P2lLoss("WIDTH_NOT_REPRESENTED", $"폭 {poly.Width:G3}은 리더에 표현되지 않음(canonical 속성으로 보존)"));

        string canonicalRef = !string.IsNullOrWhiteSpace(req.CanonicalGeometryRef)
            ? req.CanonicalGeometryRef
            : "POLY:" + req.ExpectedRevision + ":" + verts.Count;

        var leader = new P2lLeaderPlan(req.StyleName, req.Anchor, req.LabelSlots ?? new List<string>(), verts.Count);
        var binding = new P2lBinding(canonicalRef, "PATH", req.ExpectedRevision);

        bool deleteOriginal = req.Retention == P2lRetention.DELETE_ORIGINAL && req.ConfirmDeleteOriginal;
        string deletePolicy = deleteOriginal ? "EXPLICIT_DELETE(확인됨·생성과 분리 실행)" : "KEEP(기본)";

        steps.Add($"폴리선배수설비변환(CREATE{(deleteOriginal ? ";DELETE" : "")}) · 정점 {verts.Count} · role PATH · style '{req.StyleName}'.");
        steps.Add($"canonical path binding '{canonicalRef}' · 리더 표현 계획(앵커 {req.Anchor.X:F3},{req.Anchor.Y:F3}) · 라벨 슬롯 {leader.LabelSlots.Count}.");
        steps.Add($"곡선 정책 {req.CurvePolicy} · 투영 {(req.ProjectToPlane ? "명시" : "불필요")} · loss {loss.Count}건.");
        steps.Add($"원본 보존 정책: {deletePolicy} — 기본 KEEP, 삭제는 별도 명시 정책 후보(자동 삭제 금지).");

        var prov = new StringBuilder();
        prov.AppendLine("[G-122 폴리선배수설비변환 PROVENANCE]");
        prov.AppendLine("snapshot_vertices_curves_closed_width_z_properties=TRUE");
        prov.AppendLine("unrepresentable_curves_explicit_approx_or_canonical_ref=TRUE");
        prov.AppendLine("default_keep_preserves_original=TRUE");
        prov.AppendLine("original_delete_requires_explicit_policy_and_confirmation=TRUE");
        prov.AppendLine("canonical_path_binding_created=TRUE");
        prov.AppendLine("reuse=TECH-HOST-001|TECH-LEADER-DUAL-LABEL-INPUT-001|TECH-LEADER-SOURCE-LABEL-001|TECH-POLY-FORMAT-001");
        prov.AppendLine("contract_body=ABSENT(02_CONTRACTS_349/G-122.md 로컬 미존재)");

        var manifest = "[POLYTODRAIN LEADER MANIFEST]\nvertices=" + verts.Count +
            "\narcs=" + (poly.HasArcs ? "TRUE" : "FALSE") + "\nclosed=" + (poly.Closed ? "TRUE" : "FALSE") +
            "\nwidth=" + poly.Width.ToString("G3", CultureInfo.InvariantCulture) + "\nz_varies=" + (poly.ZVaries ? "TRUE" : "FALSE") +
            "\nproperties=" + (poly.RawProperties?.Count ?? 0) + "\nrole=" + req.Role +
            "\ncurve_policy=" + req.CurvePolicy + "\nprojection=" + (req.ProjectToPlane ? "EXPLICIT" : "NONE") +
            "\ncanonical_ref=" + canonicalRef + "\nloss=" + loss.Count + "\nretention=" + req.Retention;

        var receipt = "[G-122 폴리선배수설비변환 RECEIPT]\nplanned_leaders=1\nplanned_bindings=1" +
            "\nwrite_scope=NEW_LEADER_AND_PATH_BINDING_ONLY\noriginal_preserved=" + (deleteOriginal ? "FALSE(명시 삭제 확인)" : "TRUE") +
            "\ndelete_separate_from_create=TRUE\ndelete_policy=" + deletePolicy +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=REMOVE_CREATED_BY_RECEIPT_ONLY\ncommit_gate=POLICY_CONSENT_THEN_CREATE";

        return new P2lResult(steps, errors, loss, leader, binding, !deleteOriginal, deletePolicy,
            true, true, manifest, prov.ToString(), receipt);
    }

    private static P2lResult Refused(List<string> steps, List<string> errors, List<P2lLoss> loss) =>
        new(steps, errors, loss, null, null, true, "KEEP(기본)", true, false,
            "", "result=REFUSED no_change=TRUE", "");

    private static double Norm(OdrPoint a) => Math.Sqrt(a.X * a.X + a.Y * a.Y + a.Z * a.Z);
}