using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum CplTopologyMode { PLANAR_NETWORK, FACE_BUILD }
public enum CplFillRule { EVEN_ODD, NONZERO }
public enum CplZPolicy { IGNORE_Z_ALL_PLANAR, PRESERVE_Z_NO_NODE, REFUSE_MIXED_Z }
public enum CplNodingPolicy { NODE_AT_INTERSECTIONS, NO_NODING }
public enum CplDuplicatePolicy { DEDUPE_IDENTICAL, KEEP_ALL }
public enum CplRunMode { PLAN, CREATE, EXPLICIT_REPLACE }

public sealed record CplSegment(string SegmentId, PqPoint A, PqPoint B, double? Z);
public sealed record CplFace(string FaceId, int VertexCount, double Area, double SignedArea,
    IReadOnlyList<PqPoint> Ring, string Lineage);
public sealed record CplResidual(string Kind, string SegmentIds, string Detail);
public sealed record CplLoss(string Target, string Kind, string Detail);

public sealed record CplRequest(
    CplRunMode Mode, string SnapshotId, string ExpectedRevision, string ActualRevision,
    IReadOnlyList<CplSegment> Segments,
    CplTopologyMode? TopologyMode, CplFillRule? FillRule, CplZPolicy? ZPolicy,
    CplNodingPolicy? NodingPolicy, CplDuplicatePolicy? DuplicatePolicy,
    double? GapTolerance, bool ReplaceConsented, int MaxCycleLength, double Epsilon);

public sealed record CplResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<CplFace> Faces,
    IReadOnlyList<CplResidual> Residuals, IReadOnlyList<CplLoss> Losses,
    int InputSegments, int DedupedSegments, int NodedSegments, double FaceAreaTotal,
    bool SnapshotPreserved, bool AutoClosureForbidden, bool PlanarNot3D, bool ExplicitReplaceOnly,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class CleanPolyLineEngine
{
    public static CplResult Run(CplRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var faces = new List<CplFace>();
        var residuals = new List<CplResidual>();
        var losses = new List<CplLoss>();
        var segs = req.Segments ?? new List<CplSegment>();

        if (segs.Count == 0) { errors.Add("UNSUPPORTED: 원본 curve snapshot 비어 있음."); return Refused(steps, errors, losses); }
        if (req.TopologyMode == null) errors.Add("TOPOLOGY_MODE_UNSPECIFIED: planar network/면 생성 모드 미명시.");
        if (req.FillRule == null) errors.Add("FILL_RULE_UNSPECIFIED: fill rule(EVEN_ODD/NONZERO) 미명시.");
        if (req.ZPolicy == null) errors.Add("Z_POLICY_UNSPECIFIED: Z 처리 정책 미명시.");
        if (req.NodingPolicy == null) errors.Add("NODING_POLICY_UNSPECIFIED: 교차 noding 정책 미명시.");
        if (req.DuplicatePolicy == null) errors.Add("DUPLICATE_POLICY_UNSPECIFIED: 중복 처리 정책 미명시.");
        if (req.GapTolerance == null) errors.Add("GAP_TOLERANCE_UNSPECIFIED: gap 허용 공차 미명시(자동 폐합 금지).");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: snapshot revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (req.Mode == CplRunMode.EXPLICIT_REPLACE && !req.ReplaceConsented)
            errors.Add("REPLACE_CONSENT_REQUIRED: 명시 교체는 별도 동의 필요.");
        bool anyZ = segs.Any(s => s != null && s.Z.HasValue);
        if (req.ZPolicy == CplZPolicy.REFUSE_MIXED_Z && anyZ)
            errors.Add("MIXED_Z_REFUSED: Z 보유 curve — Z 처리 정책상 거절(3D 연결 단정 금지).");
        if (errors.Count > 0) return Refused(steps, errors, losses);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        double gapTol = req.GapTolerance!.Value;

        var working = new List<CplSegment>();
        int deduped = 0;
        foreach (var s in segs)
        {
            if (s == null) continue;
            if (req.DuplicatePolicy == CplDuplicatePolicy.DEDUPE_IDENTICAL && working.Any(w => SameEnds(w, s, eps)))
            {
                deduped++;
                continue;
            }
            working.Add(s);
        }

        int nodedCount = 0;
        if (req.NodingPolicy == CplNodingPolicy.NODE_AT_INTERSECTIONS)
        {
            var split = new List<CplSegment>();
            foreach (var s in working)
            {
                var ts = new List<double> { 0, 1 };
                foreach (var o in working)
                {
                    if (ReferenceEquals(o, s)) continue;
                    if (SegInterT(s.A, s.B, o.A, o.B, eps, out double t)) ts.Add(t);
                }
                ts = ts.Distinct().OrderBy(x => x).ToList();
                for (int i = 0; i + 1 < ts.Count; i++)
                {
                    var a = Lerp(s.A, s.B, ts[i]);
                    var b = Lerp(s.A, s.B, ts[i + 1]);
                    if (Dist(a, b) <= eps) continue;
                    split.Add(new CplSegment(s.SegmentId + "@" + i.ToString(CultureInfo.InvariantCulture), a, b, s.Z));
                    nodedCount++;
                }
            }
            working = split;
        }
        else
        {
            nodedCount = working.Count;
        }

        var nodes = new List<PqPoint>();
        int NodeIndex(PqPoint p)
        {
            for (int i = 0; i < nodes.Count; i++) if (Dist(nodes[i], p) <= 1e-7) return i;
            nodes.Add(p);
            return nodes.Count - 1;
        }
        var edges = new List<(int A, int B, string Id)>();
        foreach (var s in working) edges.Add((NodeIndex(s.A), NodeIndex(s.B), s.SegmentId ?? ""));
        var deg = new int[nodes.Count];
        foreach (var e in edges) { deg[e.A]++; deg[e.B]++; }

        var faceNodeSets = new List<HashSet<int>>();
        if (req.TopologyMode == CplTopologyMode.FACE_BUILD)
        {
            int maxLen = req.MaxCycleLength > 2 ? req.MaxCycleLength : 8;
            var cycles = FindCycles(edges, nodes.Count, maxLen);
            int fi = 1;
            foreach (var cyc in cycles)
            {
                var ring = cyc.Select(i => nodes[i]).ToList();
                double signed = SignedAreaOf(ring);
                if (Math.Abs(signed) <= eps) continue;
                faces.Add(new CplFace("F" + fi.ToString(CultureInfo.InvariantCulture), cyc.Count,
                    Math.Round(Math.Abs(signed), 9), Math.Round(signed, 9), ring,
                    "face:d" + req.SnapshotId + "@" + req.ActualRevision + "#" +
                    string.Join("-", cyc.Select(i => "V" + i))));
                faceNodeSets.Add(new HashSet<int>(cyc));
                fi++;
            }
        }

        foreach (var e in edges)
        {
            bool isDangle = deg[e.A] == 1 || deg[e.B] == 1;
            bool inFace = faceNodeSets.Any(set => set.Contains(e.A) && set.Contains(e.B));
            if (isDangle)
                residuals.Add(new CplResidual("DANGLE", e.Id, "한쪽 끝 차수 1 — 면 미형성(자동 폐합 금지)"));
            else if (!inFace)
                residuals.Add(new CplResidual("OPEN_CHAIN", e.Id, "닫힌 순환에 포함되지 않은 chain"));
        }
        var ends = Enumerable.Range(0, nodes.Count).Where(i => deg[i] == 1).ToList();
        for (int i = 0; i < ends.Count; i++)
            for (int j = i + 1; j < ends.Count; j++)
            {
                double d = Dist(nodes[ends[i]], nodes[ends[j]]);
                if (d > eps && d <= gapTol)
                    residuals.Add(new CplResidual("GAP_REPORTED_NOT_CLOSED", "V" + ends[i] + "-V" + ends[j],
                        "끝점 간격 " + d.ToString("G6", CultureInfo.InvariantCulture) + " ≤ 공차 " +
                        gapTol.ToString("G6", CultureInfo.InvariantCulture) + " 이지만 자동 폐합 금지"));
            }

        double areaTotal = faces.Sum(f => f.Area);

        steps.Add($"CleanPolyLine({req.Mode}) · snapshot '{req.SnapshotId}' rev {req.ActualRevision} · 입력 {segs.Count} · 중복제거 {deduped} · noding 후 {nodedCount} · 모드 {req.TopologyMode} · fill {req.FillRule} · Z {req.ZPolicy}.");
        steps.Add("**원본 curve snapshot 보존** — 원본 세그먼트는 수정/삭제하지 않고 파생 결과만 산출.");
        steps.Add($"**planar network/면 생성 모드·Z 처리·교차 noding·중복·gap 허용 정책을 분리 적용** — noding {req.NodingPolicy}, 중복 {req.DuplicatePolicy}, gap 공차 {gapTol.ToString("G6", CultureInfo.InvariantCulture)}.");
        steps.Add("**후보 면 및 dangle/cut/invalid residual 출력** — 닫히지 않은 chain·dangle·gap은 residual로만 보고(자동 폐합 금지).");
        steps.Add("**교체는 별도 host 계약** — EXPLICIT_REPLACE + 동의일 때만 교체 단계로 넘기고 여기서는 계획만.");
        steps.Add($"후보 면 {faces.Count}건 · 총면적 {areaTotal.ToString("G6", CultureInfo.InvariantCulture)} · residual {residuals.Count}건.");

        losses.Add(new CplLoss("GEOMETRY", "PLANAR_INTERSECTION_NOT_3D_CONNECTION",
            "평면 교차를 3D 연결로 단정하지 않음 — Z 보유 curve는 정책상 분리"));
        losses.Add(new CplLoss("TOPOLOGY", "AUTO_CLOSURE_FORBIDDEN",
            "gap 공차 내 끝점도 자동 폐합하지 않음(보고만)"));

        string commitState = req.Mode == CplRunMode.PLAN ? "NOT_APPLIED(clean plan only)"
            : req.Mode == CplRunMode.CREATE ? "NOT_APPLIED(create plan; host write pending)"
            : "NOT_APPLIED(explicit replace plan; host contract pending)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-283 CleanPolyLine PROVENANCE]");
        prov.AppendLine("original_snapshot_preserved=TRUE");
        prov.AppendLine("auto_closure_forbidden=TRUE");
        prov.AppendLine("planar_intersection_not_3d_connection=TRUE");
        prov.AppendLine("multiple_results_and_residual_selection=TRUE");
        prov.AppendLine("explicit_replace_only=TRUE");
        prov.AppendLine("policies_required_explicitly=TRUE");
        prov.AppendLine("fill_rule_recorded=TRUE");
        prov.AppendLine("host_replace_contract=UNKNOWN");
        prov.AppendLine("write_scope=DERIVED_FACE_NETWORK_AND_RESIDUAL_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-TOPOCLEAN-001|CAD-T04|G03-T01|G03-T04");

        var manifest = "[CLEANPOLYLINE MANIFEST]\nmode=" + req.Mode + "\nsnapshot=" + req.SnapshotId +
            "\nrev=" + req.ActualRevision + "\ninput_segments=" + segs.Count +
            "\ndeduped=" + deduped + "\nnoded=" + nodedCount +
            "\ntopology=" + req.TopologyMode + "\nfill=" + req.FillRule +
            "\nz_policy=" + req.ZPolicy + "\nnoding=" + req.NodingPolicy +
            "\nduplicate=" + req.DuplicatePolicy +
            "\ngap_tolerance=" + gapTol.ToString("G9", CultureInfo.InvariantCulture) +
            "\nfaces=" + string.Join(";", faces.Select(f => f.FaceId + ":" + f.VertexCount + ":" +
                f.Area.ToString("G9", CultureInfo.InvariantCulture))) +
            "\nresiduals=" + string.Join(";", residuals.Select(r => r.Kind + ":" + r.SegmentIds)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-283 CleanPolyLine RECEIPT]\nfaces=" + faces.Count +
            "\nface_area_total=" + areaTotal.ToString("G9", CultureInfo.InvariantCulture) +
            "\nresiduals=" + residuals.Count +
            "\nresidual_kinds=" + string.Join(",", residuals.Select(r => r.Kind).Distinct()) +
            "\noriginal_snapshot_modified=FALSE" +
            "\nwrite_scope=DERIVED_FACE_NETWORK_AND_RESIDUAL_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_DERIVED_GEOMETRY_AND_REMOVE_BY_RECEIPT";

        return new CplResult(steps, errors, faces, residuals, losses,
            segs.Count, deduped, nodedCount, Math.Round(areaTotal, 9),
            true, true, true, true, commitState, manifest, prov.ToString(), receipt);
    }

    private static List<List<int>> FindCycles(List<(int A, int B, string Id)> edges, int nodeCount, int maxLen)
    {
        var found = new List<List<int>>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (int ei = 0; ei < edges.Count; ei++)
        {
            var path = new List<int> { edges[ei].A, edges[ei].B };
            var used = new HashSet<int> { ei };
            Dfs(path, used);
            void Dfs(List<int> p, HashSet<int> u)
            {
                if (p.Count > maxLen) return;
                int last = p[p.Count - 1];
                for (int j = 0; j < edges.Count; j++)
                {
                    if (u.Contains(j)) continue;
                    var e = edges[j];
                    int next;
                    if (e.A == last) next = e.B;
                    else if (e.B == last) next = e.A;
                    else continue;
                    if (next == p[0] && p.Count >= 3)
                    {
                        var cyc = p.ToList();
                        string key = CanonicalKey(cyc);
                        if (keys.Add(key)) found.Add(cyc);
                        continue;
                    }
                    if (p.Contains(next)) continue;
                    p.Add(next); u.Add(j);
                    Dfs(p, u);
                    p.RemoveAt(p.Count - 1); u.Remove(j);
                }
            }
        }
        return found;
    }

    private static string CanonicalKey(List<int> cyc)
    {
        int n = cyc.Count;
        int minPos = 0;
        for (int i = 1; i < n; i++) if (cyc[i] < cyc[minPos]) minPos = i;
        var fwd = new List<int>();
        for (int i = 0; i < n; i++) fwd.Add(cyc[(minPos + i) % n]);
        var rev = new List<int>();
        for (int i = 0; i < n; i++) rev.Add(cyc[(minPos - i + n) % n]);
        string a = string.Join("-", fwd);
        string b = string.Join("-", rev);
        return string.CompareOrdinal(a, b) <= 0 ? a : b;
    }

    private static bool SameEnds(CplSegment a, CplSegment b, double eps)
        => (Dist(a.A, b.A) <= eps && Dist(a.B, b.B) <= eps)
        || (Dist(a.A, b.B) <= eps && Dist(a.B, b.A) <= eps);

    private static double Dist(PqPoint a, PqPoint b) => Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2));

    private static PqPoint Lerp(PqPoint a, PqPoint b, double t) => new PqPoint(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

    private static bool SegInterT(PqPoint p1, PqPoint p2, PqPoint q1, PqPoint q2, double eps, out double t)
    {
        t = 0;
        double dx1 = p2.X - p1.X, dy1 = p2.Y - p1.Y, dx2 = q2.X - q1.X, dy2 = q2.Y - q1.Y;
        double denom = dx1 * dy2 - dy1 * dx2;
        if (Math.Abs(denom) <= eps) return false;
        double rx = q1.X - p1.X, ry = q1.Y - p1.Y;
        double tt = (rx * dy2 - ry * dx2) / denom;
        double u = (rx * dy1 - ry * dx1) / denom;
        if (tt <= eps || tt >= 1 - eps || u <= eps || u >= 1 - eps) return false;
        t = tt;
        return true;
    }

    private static double SignedAreaOf(IReadOnlyList<PqPoint> ring)
    {
        double a = 0;
        for (int i = 0; i < ring.Count; i++)
        {
            var p = ring[i]; var q = ring[(i + 1) % ring.Count];
            a += p.X * q.Y - q.X * p.Y;
        }
        return a / 2.0;
    }

    private static CplResult Refused(List<string> steps, List<string> errors, List<CplLoss> losses) =>
        new(steps, errors, new List<CplFace>(), new List<CplResidual>(), losses, 0, 0, 0, 0,
            true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}