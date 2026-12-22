using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum CleanupDimMode { TwoD, ThreeD }

public sealed record CleanupPoint(double X, double Y, double Z);
public sealed record CleanupSegment(string Handle, int EdgeIndex, string Kind, CleanupPoint A, CleanupPoint B, string? BindingId);

public sealed record CleanupRequest(
    string HostProfile,
    string DrawingRevision,
    CleanupDimMode Mode,
    double Tolerance,
    string ToleranceUnit,
    string CleanupIntent,
    IReadOnlyList<CleanupSegment> Segments);

public sealed record CleanupFinding(string Kind, string Occurrence, string Detail);
public sealed record CleanupChange(string Action, string Occurrence, string Reason, string BindingImpact, bool GraphReconcileRequired);
public sealed record CleanupImpact(string Occurrence, string Kind, string Detail);

public sealed record CleanupResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<CleanupFinding> Findings,
    IReadOnlyList<CleanupChange> Changes,
    IReadOnlyList<CleanupImpact> Impacts,
    string Receipt);

public static class DrawingCleanupEngine
{
    private static string F(double d) => d.ToString("0.######", CultureInfo.InvariantCulture);
    private static string Occ(CleanupSegment s) => s.Handle + "#" + s.EdgeIndex.ToString(CultureInfo.InvariantCulture);

    public static CleanupResult Run(CleanupRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var findings = new List<CleanupFinding>();
        var changes = new List<CleanupChange>();
        var impacts = new List<CleanupImpact>();

        if (string.IsNullOrWhiteSpace(req.HostProfile)) errors.Add("UNSUPPORTED_HOST: host profile(product/version/adapter) 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.DrawingRevision)) errors.Add("STALE_REVISION: pre-change drawing revision 명시 필수.");
        if (req.Tolerance <= 0) errors.Add("TOLERANCE_REQUIRED: 공차 양수 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.ToleranceUnit)) errors.Add("UNIT_REQUIRED: 공차 단위 명시 필수(TECH-UNIT-001).");
        if (string.IsNullOrWhiteSpace(req.CleanupIntent)) errors.Add("INTENT_REQUIRED: 정리 의도 명시 필수.");
        if (req.Segments.Count == 0) errors.Add("SELECTION_MISMATCH: 선택 세그먼트 없음.");
        if (errors.Count > 0) return Empty(steps, errors, "거절: 게이트 미충족.");
        steps.Add($"host={req.HostProfile} · revision={req.DrawingRevision} · mode={req.Mode} · 공차 {F(req.Tolerance)} {req.ToleranceUnit} · 의도 '{req.CleanupIntent}'");

        var segs = req.Segments.Select(s => req.Mode == CleanupDimMode.TwoD
            ? s with { A = new CleanupPoint(s.A.X, s.A.Y, 0), B = new CleanupPoint(s.B.X, s.B.Y, 0) }
            : s).ToList();
        double tol = req.Tolerance;
        steps.Add($"세그먼트 {segs.Count}개 occurrence 동결(2D 투영 교차/3D 연결 독립 분류).");

        var zero = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in segs)
        {
            if (Len(s.A, s.B) < tol)
            {
                zero.Add(Occ(s));
                findings.Add(new CleanupFinding("ZeroLength", Occ(s), $"길이 {F(Len(s.A, s.B))} < 공차 {F(tol)}."));
                AddDeleteCandidate(s, "0길이", changes, impacts);
            }
        }

        for (int i = 0; i < segs.Count; i++)
        {
            for (int j = i + 1; j < segs.Count; j++)
            {
                var a = segs[i]; var b = segs[j];
                if (zero.Contains(Occ(a)) || zero.Contains(Occ(b))) continue;
                bool dup = (Dist(a.A, b.A) <= tol && Dist(a.B, b.B) <= tol) || (Dist(a.A, b.B) <= tol && Dist(a.B, b.A) <= tol);
                if (dup)
                {
                    findings.Add(new CleanupFinding("Duplicate", Occ(a), $"동일 기하(공차 내) 쌍 {Occ(b)} — 표현 중복."));
                    findings.Add(new CleanupFinding("Duplicate", Occ(b), $"동일 기하(공차 내) 쌍 {Occ(a)} — 표현 중복."));
                    bool bothBoundDiff = a.BindingId != null && b.BindingId != null && a.BindingId != b.BindingId;
                    if (bothBoundDiff)
                    {
                        impacts.Add(new CleanupImpact(Occ(b), "PARALLEL_LINK_CONFLICT",
                            $"상이 hydraulic link({a.BindingId}/{b.BindingId}) — 병렬관 유효, 자동 삭제 금지."));
                        changes.Add(new CleanupChange("PLAN_ONLY", Occ(b), "병렬관 충돌 — graph reconcile 별도", "PARALLEL_LINK_CONFLICT", true));
                    }
                    else AddDeleteCandidate(b, $"중복 표현(원본 {Occ(a)} 보존)", changes, impacts);
                    continue;
                }
                if (TryCross(a, b, tol, req.Mode, out double cx, out double cy, out double cz, out double skew))
                {
                    string detail = req.Mode == CleanupDimMode.ThreeD
                        ? $"3D 연결 후보(스큐 거리 {F(skew)})" : "2D 투영 교차";
                    findings.Add(new CleanupFinding("Crossing", Occ(a), $"교차점 ({F(cx)},{F(cy)},{F(cz)}) 쌍 {Occ(b)} — {detail}."));
                    findings.Add(new CleanupFinding("Crossing", Occ(b), $"교차점 ({F(cx)},{F(cy)},{F(cz)}) 쌍 {Occ(a)} — {detail}."));
                    bool amb = a.BindingId != null && b.BindingId != null && a.BindingId != b.BindingId;
                    if (amb) impacts.Add(new CleanupImpact(Occ(a), "AMBIGUOUS_TOPOLOGY", $"교차 분할 시 상이 binding({a.BindingId}/{b.BindingId}) — 토폴로지 병합 금지."));
                    changes.Add(new CleanupChange("SPLIT", Occ(a), "교차 분할 후보 — graph reconcile 별도", a.BindingId != null ? "UNRESOLVED_BINDING_REMAP" : "NONE", true));
                    changes.Add(new CleanupChange("SPLIT", Occ(b), "교차 분할 후보 — graph reconcile 별도", b.BindingId != null ? "UNRESOLVED_BINDING_REMAP" : "NONE", true));
                    if (a.BindingId != null) impacts.Add(new CleanupImpact(Occ(a), "BOUND_ENTITY_IMPACT", "분할 전 remap 필요(UNRESOLVED)."));
                    if (b.BindingId != null) impacts.Add(new CleanupImpact(Occ(b), "BOUND_ENTITY_IMPACT", "분할 전 remap 필요(UNRESOLVED)."));
                    continue;
                }
                EndpointGap(a, b, tol, findings, changes, impacts);
                EndpointGap(b, a, tol, findings, changes, impacts);
            }
        }

        var ends = new List<(CleanupSegment seg, CleanupPoint p, bool isA)>();
        foreach (var s in segs)
        {
            if (zero.Contains(Occ(s))) continue;
            ends.Add((s, s.A, true)); ends.Add((s, s.B, false));
        }
        var used = new bool[ends.Count];
        for (int i = 0; i < ends.Count; i++)
        {
            if (used[i]) continue;
            var cluster = new List<int> { i };
            used[i] = true;
            for (int j = i + 1; j < ends.Count; j++)
            {
                if (used[j]) continue;
                if (ends[j].seg.Handle == ends[i].seg.Handle && ends[j].seg.EdgeIndex == ends[i].seg.EdgeIndex) continue;
                if (Dist(ends[i].p, ends[j].p) <= tol) { cluster.Add(j); used[j] = true; }
            }
            if (cluster.Count != 2) continue;
            var e1 = ends[cluster[0]]; var e2 = ends[cluster[1]];
            var o1 = Other(e1.seg, e1.isA); var o2 = Other(e2.seg, e2.isA);
            double dev1 = PointLineDist(e1.p, o1, o2);
            double dev2 = PointLineDist(e2.p, o1, o2);
            if (dev1 <= tol && dev2 <= tol)
            {
                findings.Add(new CleanupFinding("PseudoNode", Occ(e1.seg), $"2차 접점 공선(편차 {F(dev1)}/{F(dev2)}) 쌍 {Occ(e2.seg)} — 가성비노드."));
                bool amb = e1.seg.BindingId != null && e2.seg.BindingId != null && e1.seg.BindingId != e2.seg.BindingId;
                if (amb) impacts.Add(new CleanupImpact(Occ(e1.seg), "AMBIGUOUS_TOPOLOGY", "가성노드 병합 시 상이 binding — graph reconcile 별도."));
                changes.Add(new CleanupChange("MERGE", Occ(e1.seg), "가성노드 병합 후보 — graph reconcile 별도(기하 정리≠토폴로지 병합)",
                    e1.seg.BindingId != null ? "UNRESOLVED_BINDING_REMAP" : "NONE", true));
            }
        }

        steps.Add($"분류: 중복 {findings.Count(f => f.Kind == "Duplicate")} · 0길이 {findings.Count(f => f.Kind == "ZeroLength")} · 언더슈트 {findings.Count(f => f.Kind == "Undershoot")} · 오버슈트 {findings.Count(f => f.Kind == "Overshoot")} · 가성비노드 {findings.Count(f => f.Kind == "PseudoNode")} · 교차 {findings.Count(f => f.Kind == "Crossing")}");
        steps.Add($"계획 {changes.Count}건(실행 후보 DELETE {changes.Count(c => c.Action == "DELETE")}·나머지 PLAN_ONLY/graph reconcile 별도) · 영향 {impacts.Count}건");
        return new CleanupResult(steps, errors, findings, changes, impacts, BuildReceipt(req, findings, changes, impacts));
    }

    public static string ClearMarkers(int markerCount, string revision)
        => $"[G-320 MARKER CLEAR] markers_cleared={markerCount} revision={revision} geometry_mutated=FALSE display_only=TRUE";

    private static void AddDeleteCandidate(CleanupSegment s, string reason, List<CleanupChange> changes, List<CleanupImpact> impacts)
    {
        if (s.BindingId != null)
        {
            impacts.Add(new CleanupImpact(Occ(s), "BOUND_ENTITY_IMPACT", $"삭제 후보이나 binding({s.BindingId}) 존재 — remap 전 실행 금지."));
            changes.Add(new CleanupChange("PLAN_ONLY", Occ(s), reason + " — 바인딩 보호", "UNRESOLVED_BINDING_REMAP", true));
        }
        else changes.Add(new CleanupChange("DELETE", Occ(s), reason, "NONE", false));
    }

    private static void EndpointGap(CleanupSegment a, CleanupSegment b, double tol,
        List<CleanupFinding> findings, List<CleanupChange> changes, List<CleanupImpact> impacts)
    {
        foreach (var (p, isA) in new[] { (a.A, true), (a.B, false) })
        {
            if (TryLineCross(a.A, a.B, b.A, b.B, out double s, out double u) && s > 0 && s < 1 && u >= 0 && u <= 1)
            {
                var x = Lerp(a.A, a.B, s);
                double d = Dist(p, x);
                if (d > 0 && d <= tol)
                {
                    findings.Add(new CleanupFinding("Overshoot", Occ(a), $"끝점이 교차 너머 {F(d)} (쌍 {Occ(b)}) — 트림 후보."));
                    changes.Add(new CleanupChange("TRIM", Occ(a), "오버슈트 트림 후보 — graph reconcile 별도",
                        a.BindingId != null ? "UNRESOLVED_BINDING_REMAP" : "NONE", true));
                    return;
                }
            }
            foreach (var q in new[] { b.A, b.B })
            {
                double d = Dist(p, q);
                if (d > 0 && d <= tol)
                {
                    findings.Add(new CleanupFinding("Undershoot", Occ(a), $"끝점 갭 {F(d)} ≤ 공차(쌍 {Occ(b)}) — 연장 후보."));
                    changes.Add(new CleanupChange("EXTEND", Occ(a), "언더슈트 연장 후보 — graph reconcile 별도",
                        a.BindingId != null ? "UNRESOLVED_BINDING_REMAP" : "NONE", true));
                    return;
                }
            }
            double t = ProjectParam(p, b.A, b.B);
            if (t > 0 && t < 1)
            {
                var proj = Lerp(b.A, b.B, t);
                double d = Dist(p, proj);
                if (d > 0 && d <= tol)
                {
                    findings.Add(new CleanupFinding("Undershoot", Occ(a), $"끝점→변 내부 투영 갭 {F(d)} (쌍 {Occ(b)}) — 연장 후보."));
                    changes.Add(new CleanupChange("EXTEND", Occ(a), "언더슈트 연장 후보 — graph reconcile 별도",
                        a.BindingId != null ? "UNRESOLVED_BINDING_REMAP" : "NONE", true));
                    return;
                }
            }
        }
    }

    private static bool TryCross(CleanupSegment a, CleanupSegment b, double tol, CleanupDimMode mode,
        out double cx, out double cy, out double cz, out double skew)
    {
        cx = cy = cz = skew = 0;
        if (!TryLineCross(a.A, a.B, b.A, b.B, out double s, out double t)) return false;
        if (s <= 1e-9 || s >= 1 - 1e-9 || t <= 1e-9 || t >= 1 - 1e-9) return false;
        var pa = Lerp(a.A, a.B, s); var pb = Lerp(b.A, b.B, t);
        skew = Dist(pa, pb);
        if (mode == CleanupDimMode.ThreeD && skew > tol) return false;
        if (mode == CleanupDimMode.TwoD && skew > tol) return false;
        cx = (pa.X + pb.X) / 2; cy = (pa.Y + pb.Y) / 2; cz = (pa.Z + pb.Z) / 2;
        return true;
    }

    private static bool TryLineCross(CleanupPoint a1, CleanupPoint a2, CleanupPoint b1, CleanupPoint b2, out double s, out double t)
    {
        s = t = 0;
        double rx = a2.X - a1.X, ry = a2.Y - a1.Y;
        double qx = b2.X - b1.X, qy = b2.Y - b1.Y;
        double den = rx * qy - ry * qx;
        if (Math.Abs(den) < 1e-12) return false;
        double dx = b1.X - a1.X, dy = b1.Y - a1.Y;
        s = (dx * qy - dy * qx) / den;
        t = (dx * ry - dy * rx) / den;
        return true;
    }

    private static CleanupPoint Other(CleanupSegment s, bool isA) => isA ? s.B : s.A;
    private static CleanupPoint Lerp(CleanupPoint a, CleanupPoint b, double t)
        => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t);
    private static double Len(CleanupPoint a, CleanupPoint b) => Dist(a, b);
    private static double Dist(CleanupPoint a, CleanupPoint b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }
    private static double ProjectParam(CleanupPoint p, CleanupPoint a, CleanupPoint b)
    {
        double vx = b.X - a.X, vy = b.Y - a.Y, vz = b.Z - a.Z;
        double len2 = vx * vx + vy * vy + vz * vz;
        if (len2 < 1e-24) return -1;
        return ((p.X - a.X) * vx + (p.Y - a.Y) * vy + (p.Z - a.Z) * vz) / len2;
    }
    private static double PointLineDist(CleanupPoint p, CleanupPoint a, CleanupPoint b)
    {
        double t = ProjectParam(p, a, b);
        if (t < 0) t = 0; if (t > 1) t = 1;
        return Dist(p, Lerp(a, b, t));
    }

    private static CleanupResult Empty(List<string> steps, List<string> errors, string why)
    {
        steps.Add(why);
        return new CleanupResult(steps, errors, Array.Empty<CleanupFinding>(), Array.Empty<CleanupChange>(),
            Array.Empty<CleanupImpact>(), "result=REFUSED");
    }

    private static string BuildReceipt(CleanupRequest req, List<CleanupFinding> findings, List<CleanupChange> changes, List<CleanupImpact> impacts)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-320 도면정리 RECEIPT]");
        sb.AppendLine($"host_profile={req.HostProfile}");
        sb.AppendLine($"pre_change_revision={req.DrawingRevision}");
        sb.AppendLine($"mode={req.Mode}");
        sb.AppendLine($"tolerance={F(req.Tolerance)} {req.ToleranceUnit}");
        sb.AppendLine($"intent={req.CleanupIntent}");
        sb.AppendLine($"segments={req.Segments.Count}");
        sb.AppendLine($"duplicate={findings.Count(f => f.Kind == "Duplicate")}");
        sb.AppendLine($"zero_length={findings.Count(f => f.Kind == "ZeroLength")}");
        sb.AppendLine($"undershoot={findings.Count(f => f.Kind == "Undershoot")}");
        sb.AppendLine($"overshoot={findings.Count(f => f.Kind == "Overshoot")}");
        sb.AppendLine($"pseudo_node={findings.Count(f => f.Kind == "PseudoNode")}");
        sb.AppendLine($"crossing={findings.Count(f => f.Kind == "Crossing")}");
        sb.AppendLine($"delete_candidates={changes.Count(c => c.Action == "DELETE")}");
        sb.AppendLine($"plan_only={changes.Count(c => c.Action != "DELETE")}");
        sb.AppendLine($"binding_impacts={impacts.Count}");
        sb.AppendLine("geometry_cleanup_never_topology_merge=TRUE");
        sb.AppendLine("parallel_pipes=AUTO_DELETE_FORBIDDEN");
        sb.AppendLine("bound_delete_split=REMAP_OR_UNRESOLVED_FIRST");
        sb.AppendLine("marker_clear=DISPLAY_ONLY (기하 불변)");
        sb.AppendLine("undo_scope=HOST_TRANSACTION_OBSERVED_ONLY (범위 외 약속 없음)");
        sb.AppendLine("auto_retry=NONE (실패 시 조정 후 재시도)");
        sb.AppendLine("graph_reconcile=SEPARATE_PLAN");
        return sb.ToString();
    }
}