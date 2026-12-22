using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum L2pBranchRole { PATH, LANDING, BRANCH, UNKNOWN }

public sealed record L2pBranch(string BranchId, L2pBranchRole Role, IReadOnlyList<OdrPoint> Points,
    bool HasArcs, double Width, bool HasZ, IReadOnlyDictionary<string, string> Metadata);

public sealed record L2pLoss(string Kind, string Detail);
public sealed record L2pCandidate(string BranchId, double Length, int VertexCount, bool Selected);

public sealed record L2pRequest(
    string ExpectedRevision, string ActualRevision, string LeaderHandle,
    IReadOnlyList<L2pBranch> Branches, string SelectedBranchId,
    string CanonicalGeometryRef, OdrPoint TargetPlaneNormal, bool PreserveOriginal);

public sealed record L2pResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    IReadOnlyList<L2pCandidate> Candidates, IReadOnlyList<L2pLoss> Loss,
    IReadOnlyList<OdrPoint>? PolylinePoints, string Mapping, bool OriginalPreserved, bool LandingExcluded,
    bool MetadataSupported, string Manifest, string Provenance, string Receipt);

public static class DrainLeaderToPolylineEngine
{
    public static L2pResult Run(L2pRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var loss = new List<L2pLoss>();
        var candidates = new List<L2pCandidate>();

        var branches = req.Branches ?? new List<L2pBranch>();
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (string.IsNullOrWhiteSpace(req.LeaderHandle)) errors.Add("PATH_UNRESOLVED: 리더 handle 없음.");

        var pathBranches = branches.Where(b => b.Role == L2pBranchRole.PATH).ToList();
        var otherBranches = branches.Where(b => b.Role == L2pBranchRole.BRANCH).ToList();

        if (pathBranches.Count == 0 && string.IsNullOrWhiteSpace(req.CanonicalGeometryRef))
            errors.Add("PATH_UNRESOLVED: 원본 path branch 없음 + canonical geometry 참조 없음 — 폴리선 계획 불가(추정 금지).");

        if (otherBranches.Count > 1 && string.IsNullOrWhiteSpace(req.SelectedBranchId))
            errors.Add($"BRANCH_AMBIGUOUS: branch 후보 {otherBranches.Count}건 — 명시 선택 필요(자동 선택 금지).");
        if (!string.IsNullOrWhiteSpace(req.SelectedBranchId)
            && !otherBranches.Any(b => b.BranchId == req.SelectedBranchId)
            && !pathBranches.Any(b => b.BranchId == req.SelectedBranchId))
            errors.Add($"BRANCH_AMBIGUOUS: 선택 branch '{req.SelectedBranchId}'가 후보에 없음.");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(path 해석·branch 선택·metadata 확인).");
            return Refused(steps, errors, candidates, loss, req);
        }

        foreach (var b in pathBranches)
            candidates.Add(new L2pCandidate(b.BranchId, Length(b.Points), b.Points?.Count ?? 0,
                string.IsNullOrWhiteSpace(req.SelectedBranchId)));
        foreach (var b in otherBranches)
            candidates.Add(new L2pCandidate(b.BranchId, Length(b.Points), b.Points?.Count ?? 0,
                b.BranchId == req.SelectedBranchId));

        var chosen = !string.IsNullOrWhiteSpace(req.SelectedBranchId)
            ? otherBranches.Concat(pathBranches).First(b => b.BranchId == req.SelectedBranchId)
            : pathBranches.First();

        bool landingExcluded = branches.Any(b => b.Role == L2pBranchRole.LANDING);

        var supportedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "LAYER", "OD", "NOTE" };
        foreach (var kv in chosen.Metadata ?? new Dictionary<string, string>())
        {
            if (!supportedKeys.Contains(kv.Key))
                loss.Add(new L2pLoss("METADATA_DROPPED", $"XData/속성 '{kv.Key}'는 폴리선에 보존 불가 — loss로 기록"));
        }
        if (chosen.HasArcs) loss.Add(new L2pLoss("ARCS_VIA_CANONICAL_REF", "호는 폴리선에서 명시 근사/캐노니컬 참조 필요 — 원본 리더의 canonical 유지"));
        if (chosen.Width > 1e-12) loss.Add(new L2pLoss("WIDTH_PRESERVED_AS_PROPERTY", $"폭 {chosen.Width:G3}은 폴리선 width로 보존 시도(표현 한계는 loss)"));
        if (chosen.HasZ && Norm(req.TargetPlaneNormal) > 1e-12)
            loss.Add(new L2pLoss("Z_PROJECTED_TO_TARGET_PLANE", "대상 평면으로 Z 투영(원본 canonical은 Z 유지)"));

        if ((chosen.Metadata?.Count ?? 0) > 0 && (chosen.Metadata ?? new Dictionary<string, string>()).All(kv => !supportedKeys.Contains(kv.Key)))
            errors.Add("METADATA_UNSUPPORTED: 선택 branch의 metadata 전부가 폴리선에 보존 불가 — 손실 은폐 금지.");

        if (errors.Count > 0)
        {
            steps.Add("거절: metadata 보존 불가 — 무변경(원본 리더 KEEP).");
            return Refused(steps, errors, candidates, loss, req);
        }

        var pts = chosen.Points ?? new List<OdrPoint>();
        string mapping = "LEADER:" + req.LeaderHandle + "->POLY:" + chosen.BranchId +
            "@" + req.ExpectedRevision + (string.IsNullOrWhiteSpace(req.CanonicalGeometryRef) ? "" : "#" + req.CanonicalGeometryRef);
        bool keep = req.PreserveOriginal;

        steps.Add($"배수설비폴리선변환(CREATE) · 리더 '{req.LeaderHandle}' · 선택 branch '{chosen.BranchId}' · 정점 {pts.Count} · 길이 {Length(pts):F3}.");
        steps.Add($"후보 {candidates.Count}건(선택 {candidates.Count(c => c.Selected)}) · landing {(landingExcluded ? "제외됨" : "없음")} · 다중 branch 임의 선택 없음.");
        steps.Add($"loss {loss.Count}건(arc/width/Z/metadata) · mapping '{mapping}' · 원본 리더 {(keep ? "보존(KEEP)" : "미보존(명시 요청)")}.");
        steps.Add("물리 연결/수량/BIM 확정 없음 · 역변환 원본 손실·공유 landing·host branch 지원 UNKNOWN.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-123 배수설비폴리선변환 PROVENANCE]");
        prov.AppendLine("original_path_or_explicit_branch_only=TRUE");
        prov.AppendLine("landing_excluded=TRUE");
        prov.AppendLine("multiple_branches_are_separate_candidates=TRUE");
        prov.AppendLine("metadata_loss_recorded_not_hidden=TRUE");
        prov.AppendLine("original_leader_kept_by_default=TRUE");
        prov.AppendLine("reuse=TECH-HOST-001|TECH-LEADER-VERTEX-EDIT-001|TECH-ODGEOTRANSFER-001|TECH-POLY-FORMAT-001");
        prov.AppendLine("contract_body=ABSENT(02_CONTRACTS_349/G-123.md 로컬 미존재)");

        var manifest = "[DRAINTOPLY MANIFEST]\nleader=" + req.LeaderHandle + "\nbranch=" + chosen.BranchId +
            "\npoints=" + pts.Count + "\nlength=" + Length(pts).ToString("F3", CultureInfo.InvariantCulture) +
            "\ncandidates=" + candidates.Count + "\nlanding_excluded=" + landingExcluded +
            "\nmetadata_keys=" + ((chosen.Metadata?.Count) ?? 0) + "\nloss=" + loss.Count +
            "\ncanonical_ref=" + (req.CanonicalGeometryRef ?? "");

        var receipt = "[G-123 배수설비폴리선변환 RECEIPT]\nplanned_polylines=1\nplanned_mappings=1" +
            "\nwrite_scope=NEW_POLYLINE_AND_MAPPING_ONLY\noriginal_leader_preserved=" + (keep ? "TRUE" : "FALSE") +
            "\nlanding_included=FALSE\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=REMOVE_CREATED_BY_RECEIPT_ONLY\ncommit_gate=POLICY_CONSENT_THEN_CREATE";

        return new L2pResult(steps, errors, candidates, loss, pts, mapping, keep, landingExcluded,
            true, manifest, prov.ToString(), receipt);
    }

    private static L2pResult Refused(List<string> steps, List<string> errors, List<L2pCandidate> candidates,
        List<L2pLoss> loss, L2pRequest req) =>
        new(steps, errors, candidates, loss, null, "", true, true, true, "", "result=REFUSED no_change=TRUE", "");

    private static double Length(IReadOnlyList<OdrPoint>? pts)
    {
        if (pts == null || pts.Count < 2) return 0;
        double t = 0;
        for (int i = 1; i < pts.Count; i++)
            t += Math.Sqrt(Math.Pow(pts[i].X - pts[i - 1].X, 2) + Math.Pow(pts[i].Y - pts[i - 1].Y, 2) + Math.Pow(pts[i].Z - pts[i - 1].Z, 2));
        return t;
    }

    private static double Norm(OdrPoint a) => Math.Sqrt(a.X * a.X + a.Y * a.Y + a.Z * a.Z);
}