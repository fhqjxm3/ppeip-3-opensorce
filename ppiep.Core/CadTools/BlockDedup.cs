using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum BdClusterRule { Unset, AllPairs, Representative }
public enum BdSurvivorPolicy { Unset, StableId, UserSelected }

public sealed record BdInstance(
    string Id,
    string Space,
    string EffectiveDefinitionId,
    (double X, double Y, double Z) Insertion,
    (double X, double Y, double Z) Normal,
    double Rotation,
    (double X, double Y, double Z) Scale,
    string Layer,
    IReadOnlyDictionary<string, string>? AttributesByTag,
    IReadOnlyDictionary<string, string>? DynamicProperties,
    string Visibility,
    string? OdXdataDigest,
    bool Locked,
    bool IsXref,
    bool IsDependent);

public sealed record BdRequest(
    string ScopeRevision,
    string SnapshotRevision,
    IReadOnlyList<BdInstance> Instances,
    double TolerancePos,
    double ToleranceAngle,
    double ToleranceScale,
    BdClusterRule ClusterRule,
    BdSurvivorPolicy SurvivorPolicy,
    IReadOnlyList<string> UserSurvivorIds);

public sealed record BdCluster(string RepresentativeId, IReadOnlyList<string> MemberIds, string SurvivorId, IReadOnlyList<string> BoundaryPairs);

public sealed record BdResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<BdCluster> Clusters,
    IReadOnlyList<(string DeleteId, string SurvivorId)> DeletePlan,
    IReadOnlyList<string> ExclusionLedger,
    IReadOnlyList<string> ConflictTable,
    IReadOnlyList<string> BoundaryDiagnostics,
    string Provenance,
    string Receipt);

public static class BlockDedupEngine
{
    public static BdResult Run(BdRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var exclusion = new List<string>();
        var conflicts = new List<string>();
        var boundary = new List<string>();

        if (string.IsNullOrWhiteSpace(req.ScopeRevision)) errors.Add("STALE: 범위 revision 동결 필수.");
        if (req.SnapshotRevision != req.ScopeRevision) errors.Add("STALE: 배치 snapshot revision 불일치.");
        if (req.TolerancePos <= 0 || req.ToleranceAngle <= 0 || req.ToleranceScale <= 0) errors.Add("TOLERANCE_INVALID: 위치/각도/축척 공차 양수 명시.");
        if (req.ClusterRule == BdClusterRule.Unset) errors.Add("CLUSTER_RULE_REQUIRED: ALL_PAIRS/REPRESENTATIVE 군집 기준 명시(비추이성 대응).");
        if (req.SurvivorPolicy == BdSurvivorPolicy.Unset) errors.Add("SURVIVOR_POLICY_REQUIRED: STABLE_ID/USER_SELECTED 생존 정책 명시.");
        if (req.Instances == null || req.Instances.Count == 0) errors.Add("NO_INSTANCE: 비교 대상 없음.");
        if (errors.Count > 0) return Refused(steps, errors, exclusion, conflicts, boundary);

        var eligible = new List<BdInstance>();
        foreach (var ins in req.Instances!)
        {
            if (ins.Locked || ins.IsXref || ins.IsDependent)
            { exclusion.Add($"{ins.Id}: LOCKED_XREF_DEPENDENT — 잠금/xref/종속 참조 제외."); continue; }
            if (ins.DynamicProperties == null)
            { exclusion.Add($"{ins.Id}: UNRESOLVED_DYNAMIC — 동적 상태 미확인(삭제 대상 제외·별도)."); continue; }
            if (ins.OdXdataDigest == null || ins.AttributesByTag == null)
            { exclusion.Add($"{ins.Id}: MISSING_FIELD — OD/XData digest 또는 속성 필드 결측(삭제 대상 제외)."); continue; }
            eligible.Add(ins);
        }
        steps.Add($"후보 {req.Instances.Count}건 → 적격 {eligible.Count}건(제외 {exclusion.Count}건 원장).");

        double cell = Math.Max(req.TolerancePos, 1e-9);
        var grid = new Dictionary<(long, long, long), List<BdInstance>>();
        foreach (var ins in eligible)
        {
            var key = ((long)Math.Floor(ins.Insertion.X / cell), (long)Math.Floor(ins.Insertion.Y / cell), (long)Math.Floor(ins.Insertion.Z / cell));
            if (!grid.TryGetValue(key, out var list)) { list = new List<BdInstance>(); grid[key] = list; }
            list.Add(ins);
        }
        var candidatePairs = new HashSet<(string, string)>();
        foreach (var kv in grid)
        {
            var near = new List<BdInstance>();
            for (long dx = -1; dx <= 1; dx++)
                for (long dy = -1; dy <= 1; dy++)
                    for (long dz = -1; dz <= 1; dz++)
                        if (grid.TryGetValue((kv.Key.Item1 + dx, kv.Key.Item2 + dy, kv.Key.Item3 + dz), out var nl)) near.AddRange(nl);
            foreach (var a in kv.Value)
                foreach (var b in near)
                {
                    if (string.CompareOrdinal(a.Id, b.Id) >= 0) continue;
                    if (a.Space != b.Space || a.EffectiveDefinitionId != b.EffectiveDefinitionId) continue;
                    if (Dist(a.Insertion, b.Insertion) > req.TolerancePos) continue;
                    candidatePairs.Add((a.Id, b.Id));
                }
        }
        steps.Add($"공간 인덱스 후보 쌍 {candidatePairs.Count}건(동일 공간/정의·위치 공차 내).");

        var byId = eligible.ToDictionary(i => i.Id);
        var matchCache = new Dictionary<(string, string), bool>();
        foreach (var (aid, bid) in candidatePairs)
        {
            var (ok, reason) = SemanticMatch(byId[aid], byId[bid], req);
            matchCache[(aid, bid)] = ok;
            if (!ok && reason != null) conflicts.Add($"{aid}×{bid}: {reason} — 위치 중복이나 의미 상이(삭제 없이 충돌표).");
        }
        bool Matches(string a, string b)
        {
            var key = string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a);
            if (matchCache.TryGetValue(key, out var v)) return v;
            var (ok, _) = SemanticMatch(byId[key.Item1], byId[key.Item2], req);
            matchCache[key] = ok;
            return ok;
        }

        var ordered = eligible.OrderBy(i => i.Id, StringComparer.Ordinal).ToList();
        var assigned = new HashSet<string>();
        var clusters = new List<BdCluster>();
        var deletePlan = new List<(string, string)>();
        foreach (var rep in ordered)
        {
            if (assigned.Contains(rep.Id)) continue;
            var members = new List<BdInstance> { rep };
            assigned.Add(rep.Id);
            foreach (var other in ordered)
            {
                if (assigned.Contains(other.Id)) continue;
                if (other.Space != rep.Space || other.EffectiveDefinitionId != rep.EffectiveDefinitionId) continue;
                bool admit = req.ClusterRule == BdClusterRule.Representative
                    ? Matches(rep.Id, other.Id)
                    : members.All(m => Matches(m.Id, other.Id));
                if (admit) { members.Add(other); assigned.Add(other.Id); }
            }
            if (members.Count < 2) continue;
            var memberIds = members.Select(m => m.Id).ToList();
            var bPairs = new List<string>();
            for (int i = 0; i < members.Count; i++)
                for (int j = i + 1; j < members.Count; j++)
                    if (!Matches(members[i].Id, members[j].Id))
                        bPairs.Add($"{members[i].Id}≉{members[j].Id}");
            string survivor;
            if (req.SurvivorPolicy == BdSurvivorPolicy.StableId)
                survivor = memberIds.OrderBy(x => x, StringComparer.Ordinal).First();
            else
            {
                var pick = req.UserSurvivorIds.FirstOrDefault(id => memberIds.Contains(id));
                if (pick == null)
                { errors.Add($"SURVIVOR_NOT_IN_CLUSTER: 군집 [{string.Join(",", memberIds)}]에 사용자 생존 ID 없음 — 삭제 보류."); continue; }
                survivor = pick;
            }
            clusters.Add(new BdCluster(rep.Id, memberIds, survivor, bPairs));
            foreach (var m in memberIds.Where(id => id != survivor)) deletePlan.Add((m, survivor));
            if (bPairs.Count > 0) boundary.Add($"군집 {rep.Id}: REPRESENTATIVE 기준 경계 쌍 {string.Join(";", bPairs)}(진단·연쇄 병합 없음).");
        }

        foreach (var (aid, bid) in candidatePairs)
        {
            if (!matchCache.TryGetValue((aid, bid), out var ok) || !ok) continue;
            var ca = clusters.FirstOrDefault(c => c.MemberIds.Contains(aid));
            var cb = clusters.FirstOrDefault(c => c.MemberIds.Contains(bid));
            if (ca != null && cb != null && ca.RepresentativeId != cb.RepresentativeId)
                boundary.Add($"{aid}≈{bid}: 군집 {ca.RepresentativeId}/{cb.RepresentativeId} 경계 — 비추이성(연쇄 병합/삭제 금지).");
        }
        steps.Add($"군집 {clusters.Count}건 · 삭제 계획 {deletePlan.Count}건 · 충돌표 {conflicts.Count}건 · 경계 진단 {boundary.Count}건.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-177 중복블럭삭제 PROVENANCE]");
        sb.AppendLine($"cluster_rule={req.ClusterRule} survivor_policy={req.SurvivorPolicy} tol_pos={req.TolerancePos:G6} tol_angle={req.ToleranceAngle:G6} tol_scale={req.ToleranceScale:G6}");
        sb.AppendLine("full_semantic_comparison_not_name_or_xy_only=TRUE");
        sb.AppendLine("rotation_mod_2pi_and_mirror_scale_sign=TRUE");
        sb.AppendLine("no_transitive_chain_merge_or_delete=TRUE");
        sb.AppendLine("missing_dynamic_locked_excluded=TRUE");
        sb.AppendLine("attribute_od_mismatch_conflict_table_no_delete=TRUE");
        sb.AppendLine("preview_plan_only_write_requires_consent=TRUE");
        var receipt = $"[G-177 중복블럭삭제 RECEIPT]\nclusters={clusters.Count}\ndelete_plan={deletePlan.Count}(미리보기·미삭제)\nexclusions={exclusion.Count}\nconflicts={conflicts.Count}\ncommit_gate=CONSENT_REVISION_THEN_TRANSACTION_UNDO_ID_TRACK";
        return new BdResult(steps, errors, clusters, deletePlan, exclusion, conflicts, boundary, sb.ToString(), receipt);
    }

    private static (bool ok, string? reason) SemanticMatch(BdInstance a, BdInstance b, BdRequest req)
    {
        if (Dist(a.Insertion, b.Insertion) > req.TolerancePos) return (false, null);
        if (AngleBetween(a.Normal, b.Normal) > req.ToleranceAngle) return (false, "NORMAL 불일치");
        double dr = Math.Abs(a.Rotation - b.Rotation) % (2 * Math.PI);
        dr = Math.Min(dr, 2 * Math.PI - dr);
        if (dr > req.ToleranceAngle) return (false, "ROTATION 불일치(mod 2π)");
        if (Math.Sign(a.Scale.X) != Math.Sign(b.Scale.X) || Math.Sign(a.Scale.Y) != Math.Sign(b.Scale.Y) || Math.Sign(a.Scale.Z) != Math.Sign(b.Scale.Z))
            return (false, "SCALE_SIGN 미러 부호 불일치");
        if (Math.Abs(Math.Abs(a.Scale.X) - Math.Abs(b.Scale.X)) > req.ToleranceScale
            || Math.Abs(Math.Abs(a.Scale.Y) - Math.Abs(b.Scale.Y)) > req.ToleranceScale
            || Math.Abs(Math.Abs(a.Scale.Z) - Math.Abs(b.Scale.Z)) > req.ToleranceScale)
            return (false, "SCALE 크기 불일치");
        if (a.Layer != b.Layer) return (false, "LAYER 불일치");
        if (a.Visibility != b.Visibility) return (false, "VISIBILITY 불일치");
        if (a.AttributesByTag!.Count != b.AttributesByTag!.Count || a.AttributesByTag.Any(kv => !b.AttributesByTag.TryGetValue(kv.Key, out var v) || v != kv.Value))
            return (false, "ATTRIBUTES 태그별 불일치");
        if (a.DynamicProperties!.Count != b.DynamicProperties!.Count || a.DynamicProperties.Any(kv => !b.DynamicProperties.TryGetValue(kv.Key, out var v) || v != kv.Value))
            return (false, "DYNAMIC 속성 불일치");
        if (a.OdXdataDigest != b.OdXdataDigest) return (false, "OD_XDATA digest 불일치");
        return (true, null);
    }

    private static double Dist((double X, double Y, double Z) a, (double X, double Y, double Z) b)
        => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z));

    private static double AngleBetween((double X, double Y, double Z) a, (double X, double Y, double Z) b)
    {
        double la = Math.Sqrt(a.X * a.X + a.Y * a.Y + a.Z * a.Z);
        double lb = Math.Sqrt(b.X * b.X + b.Y * b.Y + b.Z * b.Z);
        if (la <= 1e-12 || lb <= 1e-12) return Math.PI;
        double dot = (a.X * b.X + a.Y * b.Y + a.Z * b.Z) / (la * lb);
        return Math.Acos(Math.Max(-1, Math.Min(1, dot)));
    }

    private static BdResult Refused(List<string> steps, List<string> errors, List<string> exclusion, List<string> conflicts, List<string> boundary)
    {
        steps.Add("거절: 게이트 미충족 — 삭제 없음(미리보기 계획 무효).");
        return new BdResult(steps, errors, Array.Empty<BdCluster>(), Array.Empty<(string, string)>(), exclusion, conflicts, boundary, "",
            "result=REFUSED no_delete=TRUE");
    }
}