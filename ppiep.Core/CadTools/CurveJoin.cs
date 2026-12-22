using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum JcBranchPolicy { Separate, Reject }
public enum JcOverlapPolicy { Reject, KeepSeparate }
public enum JcAttrPolicy { RejectConflict, UseFirstDeclared }
public enum JcSourcePolicy { Keep, Replace }

public sealed record JcSegment(
    string SourceId,
    int SegmentIndex,
    string Revision,
    string Kind,
    (double X, double Y, double Z) Start,
    (double X, double Y, double Z) End,
    double Bulge,
    double StartWidth,
    double EndWidth,
    string AttrSignature,
    int OdRecordCount);

public sealed record JcRequest(
    IReadOnlyList<JcSegment> Segments,
    string ScopeRevision,
    (double X, double Y, double Z) PlaneNormal,
    double SnapTol,
    double ZTol,
    JcBranchPolicy BranchPolicy,
    JcOverlapPolicy OverlapPolicy,
    JcAttrPolicy AttrPolicy,
    JcSourcePolicy SourcePolicy);

public sealed record JcPathSegment(string SourceId, int SegmentIndex, bool Reversed, double Bulge, double StartWidth, double EndWidth, (double X, double Y, double Z) Start, (double X, double Y, double Z) End, int OdRecordCount);
public sealed record JcPath(string PathId, IReadOnlyList<JcPathSegment> Segments, double Length, bool Closed);
public sealed record JcUnresolved(string NodeId, string Reason, IReadOnlyList<string> EdgeIds);

public sealed record JcResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<JcPath> Paths,
    IReadOnlyList<JcUnresolved> Unresolved,
    string Provenance,
    string Receipt);

public static class CurveJoinEngine
{
    private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    private static bool Finite((double X, double Y, double Z) point) =>
        Finite(point.X) && Finite(point.Y) && Finite(point.Z);

    private static double Dist2((double X, double Y, double Z) a, (double X, double Y, double Z) b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }
    private static double Dist3((double X, double Y, double Z) a, (double X, double Y, double Z) b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }
    private static double SegLength((double X, double Y, double Z) a, (double X, double Y, double Z) b, double bulge)
    {
        double chord = Dist3(a, b);
        if (Math.Abs(bulge) < 1e-12) return chord;
        double theta = 4.0 * Math.Atan(Math.Abs(bulge));
        double sinHalf = Math.Sin(theta / 2.0);
        if (sinHalf < 1e-12) return chord;
        double r = chord / (2.0 * sinHalf);
        return r * theta;
    }

    public static JcResult Run(JcRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var unresolved = new List<JcUnresolved>();

        if (req.Segments == null || req.Segments.Count == 0) errors.Add("SELECTION_REQUIRED: 곡선 세그먼트 1건 이상.");
        if (string.IsNullOrWhiteSpace(req.ScopeRevision)) errors.Add("STALE: 범위 revision 동결 필수.");
        if (!Finite(req.SnapTol) || req.SnapTol <= 0 || !Finite(req.ZTol) || req.ZTol < 0) errors.Add("TOLERANCE_INVALID: XY 공차 양수·Z 공차 0 이상 명시.");
        var n = req.PlaneNormal;
        double nn = Math.Sqrt(n.X * n.X + n.Y * n.Y + n.Z * n.Z);
        if (nn < 1e-12 || double.IsNaN(nn) || double.IsInfinity(nn)) errors.Add("PLANE_INVALID: 평면 법선 유한 비영 필수.");

        if (req.Segments != null)
        {
            foreach (var s in req.Segments)
            {
                if (!Finite(s.Start) || !Finite(s.End) || !Finite(s.Bulge)
                    || !Finite(s.StartWidth) || !Finite(s.EndWidth) || s.StartWidth < 0 || s.EndWidth < 0)
                    errors.Add($"GEOMETRY_INVALID: 세그먼트 {s.SourceId}#{s.SegmentIndex} 좌표·곡률·폭을 확인하세요.");
                if (s.Revision != req.ScopeRevision) errors.Add($"STALE: 세그먼트 {s.SourceId}#{s.SegmentIndex} revision 불일치.");
                if (s.Kind != "LINE" && s.Kind != "ARC") errors.Add($"UNSUPPORTED_ENTITY: '{s.Kind}' 미지원(호/스플라인 혼합 pending — LINE/ARC 분해만).");
            }
            if (req.Segments.Count > 0 && nn >= 1e-12)
            {
                var p0 = req.Segments[0].Start;
                var un = (X: n.X / nn, Y: n.Y / nn, Z: n.Z / nn);
                foreach (var s in req.Segments)
                {
                    foreach (var p in new[] { s.Start, s.End })
                    {
                        double d = Math.Abs((p.X - p0.X) * un.X + (p.Y - p0.Y) * un.Y + (p.Z - p0.Z) * un.Z);
                        if (d > req.ZTol + 1e-9) errors.Add($"Z_MISMATCH: 세그먼트 {s.SourceId}#{s.SegmentIndex} 평면 이탈 {d:G6}(비평면 후보 분리/거절).");
                    }
                }
            }
            var attrs = req.Segments.Select(s => s.AttrSignature).Distinct().ToList();
            if (attrs.Count > 1 && req.AttrPolicy == JcAttrPolicy.RejectConflict)
                errors.Add($"ATTRIBUTE_CONFLICT: 속성 서명 {attrs.Count}종 충돌 — RejectConflict 거절(명시 집계만 허용).");
        }
        if (errors.Count > 0) return Refused(steps, errors, unresolved);

        var segs = req.Segments!;
        var ends = new List<(int Seg, int End, (double X, double Y, double Z) P)>();
        for (int i = 0; i < segs.Count; i++) { ends.Add((i, 0, segs[i].Start)); ends.Add((i, 1, segs[i].End)); }
        int[] parent = Enumerable.Range(0, ends.Count).ToArray();
        int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
        void Union(int a, int b) { int ra = Find(a), rb = Find(b); if (ra != rb) parent[Math.Max(ra, rb)] = Math.Min(ra, rb); }
        for (int i = 0; i < ends.Count; i++)
            for (int j = i + 1; j < ends.Count; j++)
                if (Dist2(ends[i].P, ends[j].P) <= req.SnapTol && Math.Abs(ends[i].P.Z - ends[j].P.Z) <= req.ZTol)
                    Union(i, j);
        var clusters = new Dictionary<int, List<int>>();
        for (int i = 0; i < ends.Count; i++)
        {
            int r = Find(i);
            if (!clusters.ContainsKey(r)) clusters[r] = new List<int>();
            clusters[r].Add(i);
        }
        var rep = new Dictionary<int, (double X, double Y, double Z)>();
        foreach (var kv in clusters)
        {
            var pts = kv.Value.Select(i => ends[i].P).ToList();
            var mean = (X: pts.Average(p => p.X), Y: pts.Average(p => p.Y), Z: pts.Average(p => p.Z));
            foreach (var i in kv.Value)
            {
                if (Dist2(ends[i].P, mean) > req.SnapTol + 1e-9 || Math.Abs(ends[i].P.Z - mean.Z) > req.ZTol + 1e-9)
                { errors.Add($"SNAP_CHAIN: 전이 군집 끝점 이동 허용초과(세그먼트 {segs[ends[i].Seg].SourceId}#{ends[i].End}) — 유계 이동 위반 거절."); }
            }
            rep[kv.Key] = mean;
        }
        if (errors.Count > 0) return Refused(steps, errors, unresolved);

        var nodeOf = new Dictionary<int, int>();
        for (int i = 0; i < ends.Count; i++) nodeOf[i] = Find(i);
        var edges = new List<(int Id, int A, int B, int Seg, int StartNode, int EndNode)>();
        for (int i = 0; i < segs.Count; i++)
        {
            int a = nodeOf[2 * i], b = nodeOf[2 * i + 1];
            if (a == b) { unresolved.Add(new JcUnresolved($"node{a}", "DEGENERATE_LOOP", new[] { segs[i].SourceId })); continue; }
            edges.Add((i, Math.Min(a, b), Math.Max(a, b), i, a, b));
        }
        var overlapEdges = new HashSet<int>();
        for (int i = 0; i < edges.Count; i++)
            for (int j = i + 1; j < edges.Count; j++)
                if (edges[i].A == edges[j].A && edges[i].B == edges[j].B
                    && Math.Abs((edges[i].StartNode == edges[i].A ? 1 : -1) * segs[edges[i].Seg].Bulge
                        - (edges[j].StartNode == edges[j].A ? 1 : -1) * segs[edges[j].Seg].Bulge) < 1e-9)
                {
                    if (req.OverlapPolicy == JcOverlapPolicy.Reject)
                        errors.Add($"OVERLAP: 간선 {segs[edges[i].Seg].SourceId}/{segs[edges[j].Seg].SourceId} 중복·겹침 — Reject 거절.");
                    else { overlapEdges.Add(edges[i].Id); overlapEdges.Add(edges[j].Id); unresolved.Add(new JcUnresolved($"node{edges[i].A}", "OVERLAP_SEPARATE", new[] { segs[edges[i].Seg].SourceId, segs[edges[j].Seg].SourceId })); }
                }
        if (errors.Count > 0) return Refused(steps, errors, unresolved);

        var adj = new Dictionary<int, List<(int Edge, int Other)>>();
        foreach (var e in edges)
        {
            if (overlapEdges.Contains(e.Id)) continue;
            if (!adj.ContainsKey(e.A)) adj[e.A] = new List<(int, int)>();
            if (!adj.ContainsKey(e.B)) adj[e.B] = new List<(int, int)>();
            adj[e.A].Add((e.Id, e.B));
            adj[e.B].Add((e.Id, e.A));
        }
        foreach (var kv in adj) kv.Value.Sort((x, y) => x.Edge.CompareTo(y.Edge));

        var edgesById = edges.ToDictionary(e => e.Id);
        foreach (var node in adj.Keys.Where(node => adj[node].Count >= 3).OrderBy(node => node))
        {
            var sources = adj[node].Select(arc => segs[edgesById[arc.Edge].Seg].SourceId).Distinct().ToArray();
            unresolved.Add(new JcUnresolved($"node{node}", "BRANCH_AMBIGUOUS", sources));
            if (req.BranchPolicy == JcBranchPolicy.Reject)
                errors.Add($"BRANCH_AMBIGUOUS: node{node} 차수 {adj[node].Count} — 분기에서 경로를 확정할 수 없습니다.");
        }
        if (errors.Count > 0) return Refused(steps, errors, unresolved);

        var used = new HashSet<int>();
        var paths = new List<JcPath>();
        foreach (var start in adj.Keys.OrderBy(node => adj[node].Count == 2 ? 2 : adj[node].Count == 1 ? 0 : 1)
                     .ThenBy(node => node))
        {
            foreach (var first in adj[start])
            {
                if (used.Contains(first.Edge)) continue;
                var pathSegments = new List<JcPathSegment>();
                var next = first;
                int node = start;
                while (used.Add(next.Edge))
                {
                    var edge = edgesById[next.Edge];
                    var segment = segs[edge.Seg];
                    bool reversed = node == edge.EndNode;
                    pathSegments.Add(new JcPathSegment(segment.SourceId, segment.SegmentIndex, reversed,
                        reversed ? -segment.Bulge : segment.Bulge,
                        reversed ? segment.EndWidth : segment.StartWidth,
                        reversed ? segment.StartWidth : segment.EndWidth,
                        rep[node], rep[next.Other], segment.OdRecordCount));
                    node = next.Other;
                    if (node == start || adj[node].Count != 2) break;
                    next = adj[node][0].Edge == next.Edge ? adj[node][1] : adj[node][0];
                }

                paths.Add(new JcPath($"path{paths.Count + 1}", pathSegments,
                    pathSegments.Sum(segment => SegLength(segment.Start, segment.End, segment.Bulge)), node == start));
            }
        }

        double origLen = used.OrderBy(id => id).Select(id => segs[edgesById[id].Seg])
            .Sum(segment => SegLength(segment.Start, segment.End, segment.Bulge));
        double joinedLen = paths.Sum(p => p.Length);
        int joints = clusters.Count(kv => kv.Value.Count > 1);
        double allowance = req.SnapTol * 2 * Math.Max(1, joints);
        if (Math.Abs(joinedLen - origLen) > allowance + 1e-6)
            errors.Add($"LENGTH_DRIFT: 조인 길이 {joinedLen:G9} vs 원본 {origLen:G9}(스냅 허용 {allowance:G9} 초과).");
        foreach (var p in paths)
        {
            var ring = p.Segments.Select(s => (s.Start.X, s.Start.Y)).ToList();
            ring.Add((p.Segments[p.Segments.Count - 1].End.X, p.Segments[p.Segments.Count - 1].End.Y));
            if (ring.Count >= 4 && CalcEngine.SelfIntersects(ring, p.Closed))
                errors.Add($"SELF_INTERSECTION: 경로 {p.PathId} 자기교차 — 거절.");
        }
        if (errors.Count > 0) return Refused(steps, errors, unresolved);
        if (paths.Count == 0) errors.Add("NO_PATH: 순회 가능 경로 없음(전부 미해결/겹침).");
        if (errors.Count > 0) return Refused(steps, errors, unresolved);

        steps.Add($"세그먼트 {segs.Count} → 경로 {paths.Count} · 미해결 {unresolved.Count} · 군집 {clusters.Count}(스냅 {joints}) · 소스 {req.SourcePolicy}.");
        steps.Add("연결 간선 발명 없음·XY/Z 분리 공차·유계 이동·차수2 결정적 순회·분기 미해결 기록·반전 부호/폭 스왑·계보/OD 태그·길이 스냅 허용 검증.");

        return new JcResult(steps, errors, paths, unresolved,
            BuildProvenance(req, paths, unresolved, origLen, joinedLen, allowance),
            BuildReceipt(req, paths, unresolved));
    }

    public static IReadOnlyList<string> GetReplaceSourceIds(IReadOnlyList<JcSegment> source, JcResult plan)
    {
        if (plan.Errors.Count != 0) return Array.Empty<string>();

        var joined = new HashSet<(string SourceId, int SegmentIndex)>(plan.Paths
            .Where(path => path.Segments.Count > 1)
            .SelectMany(path => path.Segments)
            .Select(segment => (segment.SourceId, segment.SegmentIndex)));
        var unresolved = new HashSet<string>(plan.Unresolved.SelectMany(item => item.EdgeIds), StringComparer.Ordinal);
        return source.GroupBy(segment => segment.SourceId, StringComparer.Ordinal)
            .Where(group => !unresolved.Contains(group.Key)
                && group.All(segment => joined.Contains((segment.SourceId, segment.SegmentIndex))))
            .Select(group => group.Key)
            .ToArray();
    }

    private static JcResult Refused(List<string> steps, List<string> errors, List<JcUnresolved> unresolved)
    {
        steps.Add("거절: 게이트 미충족 — 생성 없음·원본 불변(무변경).");
        return new JcResult(steps, errors, Array.Empty<JcPath>(), unresolved, "", "result=REFUSED sources_immutable=TRUE no_output=TRUE");
    }

    private static string BuildProvenance(JcRequest req, IReadOnlyList<JcPath> paths, IReadOnlyList<JcUnresolved> unresolved, double origLen, double joinedLen, double allowance)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-145 멀티커버조인 PROVENANCE]");
        sb.AppendLine($"snap_tol={req.SnapTol} z_tol={req.ZTol} branch={req.BranchPolicy} overlap={req.OverlapPolicy} attr={req.AttrPolicy} source={req.SourcePolicy}");
        foreach (var p in paths)
        {
            sb.AppendLine($"path {p.PathId}: segments={p.Segments.Count} length={p.Length:G9} closed={p.Closed}");
            foreach (var s in p.Segments)
                sb.AppendLine($"  lineage {s.SourceId}#{s.SegmentIndex} reversed={s.Reversed} bulge={s.Bulge:G9} widths=({s.StartWidth},{s.EndWidth}) od={s.OdRecordCount}");
        }
        foreach (var u in unresolved) sb.AppendLine($"unresolved {u.NodeId}: {u.Reason} edges=[{string.Join(",", u.EdgeIds)}]");
        sb.AppendLine($"length_original={origLen:G9} length_joined={joinedLen:G9} snap_allowance={allowance:G9}");
        sb.AppendLine("no_invented_connecting_edges=TRUE");
        sb.AppendLine("xy_equal_not_3d_equal=TRUE");
        sb.AppendLine("od_records_provenance_tagged=TRUE");
        sb.AppendLine("source_deletion_only_after_full_validation=TRUE");
        sb.AppendLine("replace_atomic_rollback=TX_ABORT");
        return sb.ToString();
    }

    private static string BuildReceipt(JcRequest req, IReadOnlyList<JcPath> paths, IReadOnlyList<JcUnresolved> unresolved)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-145 멀티커버조인 RECEIPT]");
        sb.AppendLine($"source_policy={req.SourcePolicy}");
        sb.AppendLine($"paths={paths.Count}");
        sb.AppendLine($"unresolved={unresolved.Count}");
        sb.AppendLine($"segments_joined={paths.Sum(p => p.Segments.Count)}");
        sb.AppendLine("sources_auto_delete=FORBIDDEN");
        sb.AppendLine("commit_gate=VALIDATE_FULL_THEN_OPTIONAL_REPLACE");
        return sb.ToString();
    }
}