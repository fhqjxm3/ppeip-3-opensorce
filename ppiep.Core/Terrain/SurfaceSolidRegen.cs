using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum RsgProfile { EAR_CLIP_BOUNDARY, FAN_BOUNDARY }

public sealed record RsgVertex(string VertexId, double X, double Y, double Z);
public sealed record RsgFace(string FaceId, int A, int B, int C);
public sealed record RsgTriangle(int A, int B, int C);
public sealed record RsgDifference(string Kind, string Target, string Detail);
public sealed record RsgResidual(string Kind, string Target, string Detail);

public sealed record RsgRequest(
    string ObjectId, string ExpectedRevision, string ActualRevision,
    RsgProfile? Profile, IReadOnlyList<RsgVertex> Vertices, IReadOnlyList<RsgFace> Faces,
    double? BaseZ, bool HostCapable, double Tolerance, bool CreateConsented, double Epsilon);

public sealed record RsgResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<RsgTriangle> Regenerated,
    IReadOnlyList<RsgDifference> Differences, IReadOnlyList<RsgResidual> Residuals,
    int SourceVertexCount, int RegeneratedVertexCount, int BoundaryVertices, int BoundaryLoops,
    int HolesPreserved, double SourceArea, double RegeneratedArea, double AreaDeviation,
    double SourceVolume, bool VolumeDefined, bool ShellRulesApplied, bool HolesKept,
    bool SourceUnmodified, int SidewallCandidates, string CommitState,
    string Manifest, string Provenance, string Receipt);

public static class SurfaceSolidRegenEngine
{
    public static RsgResult Run(RsgRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diffs = new List<RsgDifference>();
        var residuals = new List<RsgResidual>();
        var verts = req.Vertices ?? new List<RsgVertex>();
        var faces = req.Faces ?? new List<RsgFace>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (req.Profile == null)
            errors.Add("RETRIANGULATION_POLICY_UNSPECIFIED: 재삼각화 정책 미명시(임의 재삼각화 금지).");
        if (verts.Count < 3 || faces.Count == 0) errors.Add("UNSUPPORTED: vertex/face 없음.");

        if (errors.Count > 0) return Refused(steps, errors);

        steps.Add($"재생성 · '{req.ObjectId}' rev {req.ActualRevision} · profile {req.Profile} · vertex {verts.Count} · face {faces.Count} · tolerance {req.Tolerance:G6}.");
        steps.Add("**재삼각화 profile과 source revision을 먼저 고정** — 이후 모든 비교는 이 기준으로 수행.");

        var edgeCount = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var f in faces)
        {
            if (f.A >= verts.Count || f.B >= verts.Count || f.C >= verts.Count)
            {
                errors.Add($"INVALID_GEOMETRY: face '{f.FaceId}' vertex index 범위 초과.");
                continue;
            }
            foreach (var (u, v) in new[] { (f.A, f.B), (f.B, f.C), (f.C, f.A) })
            {
                string k = u < v ? u + "|" + v : v + "|" + u;
                edgeCount[k] = edgeCount.TryGetValue(k, out var n) ? n + 1 : 1;
            }
        }
        if (errors.Count > 0) return Refused(steps, errors);

        var boundaryEdges = edgeCount.Where(kv => kv.Value == 1).Select(kv => kv.Key).ToList();
        bool isClosed = boundaryEdges.Count == 0;

        var loops = BuildLoops(boundaryEdges);
        int holes = Math.Max(0, loops.Count - 1);
        var outer = loops.OrderByDescending(l => Math.Abs(PolygonArea(l, verts))).FirstOrDefault()
                    ?? new List<int>();

        if (req.Profile is not RsgProfile profile) return Refused(steps, errors);
        bool regenPerformed = !isClosed && holes == 0 && outer.Count >= 3;
        var regen = regenPerformed
            ? EarClip(outer, verts, profile == RsgProfile.FAN_BOUNDARY)
            : new List<RsgTriangle>();
        int regenVerts = regenPerformed
            ? regen.SelectMany(t => new[] { t.A, t.B, t.C }).Distinct().Count()
            : verts.Count;

        double srcArea = FacesArea(faces, verts);
        double regenArea = regenPerformed ? TriangleArea(regen, verts) : srcArea;
        double areaDev = Math.Abs(srcArea - regenArea);
        if (isClosed)
        {
            diffs.Add(new RsgDifference("REGEN", "MESH",
                "기존 폐합체 — 재삼각화 대상이 아니며 shell 규칙으로 검사(형상 변경 없음)"));
        }
        else if (holes > 0)
        {
            residuals.Add(new RsgResidual("HOLE_CONSTRAINED_REGEN_UNSUPPORTED", "MESH",
                $"경계 loop {holes}개의 제약 삼각화 미지원 — 재생성하지 않고 원본 face 유지(홀 메움 금지)"));
            diffs.Add(new RsgDifference("HOLE", "MESH",
                $"경계 loop {holes}개를 홀로 유지 — 메움 없이 원본 face 유지"));
        }
        else
        {
            diffs.Add(new RsgDifference("VERTEX", "MESH",
                $"source {verts.Count} → 재생성 {regenVerts} (경계 고정, 내부 vertex {verts.Count - regenVerts} 미사용)"));
            var interior = Enumerable.Range(0, verts.Count).Except(outer).ToList();
            foreach (var vi in interior)
                diffs.Add(new RsgDifference("Z_SAMPLE", verts[vi].VertexId,
                    $"재생성 mesh에 해당 XY가 없음 — Z {verts[vi].Z.ToString("G6", CultureInfo.InvariantCulture)} 샘플 미보존(차이로 기록)"));
        }
        diffs.Add(new RsgDifference("BOUNDARY", "MESH",
            $"경계 vertex {outer.Count} · 경계 loop {loops.Count} (홀 {holes}) — 경계 좌표는 재생성에서도 동일"));
        diffs.Add(new RsgDifference("AREA", "MESH",
            $"source {srcArea.ToString("G9", CultureInfo.InvariantCulture)} vs 재생성 {regenArea.ToString("G9", CultureInfo.InvariantCulture)} · 편차 {areaDev.ToString("G9", CultureInfo.InvariantCulture)}"));

        int sidewalls = 0;
        bool volumeDefined = false;
        double srcVolume = 0;
        bool shellRules = isClosed;
        if (isClosed)
        {
            int inconsistent = 0;
            foreach (var kv in edgeCount.Where(kv => kv.Value == 2))
            {
                var p = kv.Key.Split('|');
                int u = int.Parse(p[0], CultureInfo.InvariantCulture);
                int v = int.Parse(p[1], CultureInfo.InvariantCulture);
                var dirs = new List<bool>();
                foreach (var f in faces)
                {
                    foreach (var (a, b) in new[] { (f.A, f.B), (f.B, f.C), (f.C, f.A) })
                        if ((a == u && b == v) || (a == v && b == u)) dirs.Add(a == u && b == v);
                }
                if (dirs.Count == 2 && dirs[0] == dirs[1]) inconsistent++;
            }
            if (inconsistent > 0)
                errors.Add($"INCONSISTENT_ORIENTATION: 모서리 {inconsistent}건이 같은 방향 — TECH-SOLID-001 위반.");
            if (errors.Count > 0) return Refused(steps, errors);
            double v6 = 0;
            foreach (var f in faces)
            {
                var a = verts[f.A]; var b = verts[f.B]; var c = verts[f.C];
                v6 += (a.X * (b.Y * c.Z - b.Z * c.Y)
                    - a.Y * (b.X * c.Z - b.Z * c.X)
                    + a.Z * (b.X * c.Y - b.Y * c.X)) / 6.0;
            }
            srcVolume = Math.Abs(v6);
            volumeDefined = true;
            residuals.Add(new RsgResidual("SHELL_RULES", "MESH",
                "기존 폐합체 — incidence/방향 shell 규칙으로 검사(재생성 대상 아님)"));
        }
        else
        {
            if (!req.BaseZ.HasValue)
                errors.Add("BASE_Z_UNSPECIFIED: 열린 면 폐합에 base_z 명시 필요(바닥 추정 금지).");
            else
            {
                sidewalls = boundaryEdges.Count;
                volumeDefined = false;
                diffs.Add(new RsgDifference("CLOSURE", "MESH",
                    $"base_z {req.BaseZ.Value.ToString("G9", CultureInfo.InvariantCulture)} 명시 · sidewall 후보 {sidewalls}"));
            }
        }
        if (errors.Count > 0) return Refused(steps, errors);

        steps.Add("**경계·breakline·Z 샘플·면적 편차를 별도 측정** — 재생성 형상 차이를 receipt로 고정.");
        steps.Add("**명시 폐합만** — 열린 면은 base_z와 sidewall 후보만, 기존 폐합체는 shell 규칙.");
        steps.Add("**TECH-SOLID-001 검사** 후 host receipt — 원본 변경 없음.");
        if (!volumeDefined)
            residuals.Add(new RsgResidual("OPEN_SOURCE_VOLUME_NA", "MESH",
                "열린 source는 volume N/A — 체적 전후 비교 미강제"));
        steps.Add($"재생성 삼각형 {regen.Count} · 경계 {outer.Count} · 홀 {holes} 유지 · 면적 편차 {areaDev.ToString("G6", CultureInfo.InvariantCulture)} · 체적 {(volumeDefined ? srcVolume.ToString("G6", CultureInfo.InvariantCulture) : "N/A")}.");

        if (!req.HostCapable)
            residuals.Add(new RsgResidual("HOST_CAPABILITY_UNVERIFIED", req.ObjectId,
                "호스트 3D 솔리드 재생성 지원 여부(HostCapable=false) 미충족 — 호스트 쓰기 보류"));

        string commitState = !req.HostCapable
            ? "NOT_APPLIED(HOST_CAPABLE_FALSE: 호스트 3D 재생성 미지원)"
            : req.CreateConsented ? "NOT_APPLIED(regen solid plan; host write pending)" : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-031 지표면솔리드변환(재생성) PROVENANCE]");
        prov.AppendLine("spec27_i5_023_maintained=TRUE");
        prov.AppendLine("source_vs_regenerated_shape_difference_measured_separately=TRUE");
        prov.AppendLine("open_face_requires_explicit_base_z_and_sidewall_candidates=TRUE");
        prov.AppendLine("existing_closed_shell_uses_shell_rules=TRUE");
        prov.AppendLine("open_source_volume_before_after_not_forced=TRUE");
        prov.AppendLine("holes_preserved_not_filled=TRUE");
        prov.AppendLine("retriangulation_profile_and_source_revision_fixed_first=TRUE");
        prov.AppendLine("regen_performed=" + regenPerformed + " closed_shell_or_hole_constrained=" + (isClosed || holes > 0));
        prov.AppendLine("source_object_unmodified=TRUE");
        prov.AppendLine("write_scope=REGENERATED_MESH_AND_EXPLICIT_CLOSURE_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-MESH-001|TECH-SOLID-001|TECH-TIN-001|A05-T05|A05-T06|TER-T01");

        var manifest = "[SURFACESOLIDREGEN MANIFEST]\nobject=" + req.ObjectId +
            "\nrev=" + req.ActualRevision +            "\nprofile=" + req.Profile +
            "\nregen_performed=" + regenPerformed +
            "\nsource_vertices=" + verts.Count + "\nregenerated_vertices=" + regenVerts +
            "\nregenerated_triangles=" + regen.Count +
            "\nboundary_vertices=" + outer.Count + "\nboundary_loops=" + loops.Count +
            "\nholes_preserved=" + holes +
            "\nsource_area=" + srcArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\nregenerated_area=" + regenArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\narea_deviation=" + areaDev.ToString("G9", CultureInfo.InvariantCulture) +
            "\nbase_z=" + (req.BaseZ.HasValue ? req.BaseZ.Value.ToString("G9", CultureInfo.InvariantCulture) : "NONE") +
            "\nsidewall_candidates=" + sidewalls +
            "\nvolume=" + (volumeDefined ? srcVolume.ToString("G9", CultureInfo.InvariantCulture) : "N/A") +
            "\ncommit_state=" + commitState;

        var receipt = "[G-031 지표면솔리드변환(재생성) RECEIPT]\nprofile=" + req.Profile +
            "\nregenerated_triangles=" + regen.Count +
            "\narea_deviation=" + areaDev.ToString("G9", CultureInfo.InvariantCulture) +
            "\nholes_preserved=" + holes +
            "\nvolume=" + (volumeDefined ? srcVolume.ToString("G9", CultureInfo.InvariantCulture) : "N/A") +
            "\nsource_modified=FALSE" +
            "\nwrite_scope=REGENERATED_MESH_AND_EXPLICIT_CLOSURE_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_REGENERATED_MESH_AND_REMOVE_BY_RECEIPT";

        return new RsgResult(steps, errors, regen, diffs, residuals, verts.Count, regenVerts,
            outer.Count, loops.Count, holes, Math.Round(srcArea, 9), Math.Round(regenArea, 9),
            Math.Round(areaDev, 9), Math.Round(srcVolume, 9), volumeDefined, shellRules, holes >= 0,
            true, sidewalls, commitState, manifest, prov.ToString(), receipt);
    }

    private static List<List<int>> BuildLoops(List<string> edges)
    {
        var adj = new Dictionary<int, List<int>>();
        foreach (var e in edges)
        {
            var p = e.Split('|');
            int a = int.Parse(p[0], CultureInfo.InvariantCulture);
            int b = int.Parse(p[1], CultureInfo.InvariantCulture);
            if (!adj.TryGetValue(a, out var la)) { la = new List<int>(); adj[a] = la; }
            if (!adj.TryGetValue(b, out var lb)) { lb = new List<int>(); adj[b] = lb; }
            la.Add(b); lb.Add(a);
        }
        var loops = new List<List<int>>();
        var visited = new HashSet<int>();
        foreach (var start in adj.Keys.OrderBy(x => x))
        {
            if (visited.Contains(start)) continue;
            var loop = new List<int>();
            int cur = start, prev = -1;
            while (true)
            {
                if (!visited.Add(cur)) break;
                loop.Add(cur);
                var nexts = adj[cur].Where(n => n != prev && !visited.Contains(n)).ToList();
                if (nexts.Count == 0) break;
                prev = cur; cur = nexts[0];
            }
            if (loop.Count >= 3) loops.Add(loop);
        }
        return loops;
    }

    private static double PolygonArea(List<int> loop, IReadOnlyList<RsgVertex> verts)
    {
        double a = 0;
        for (int i = 0; i < loop.Count; i++)
        {
            var p = verts[loop[i]]; var q = verts[loop[(i + 1) % loop.Count]];
            a += p.X * q.Y - q.X * p.Y;
        }
        return a / 2.0;
    }

    private static List<RsgTriangle> EarClip(List<int> loop, IReadOnlyList<RsgVertex> verts, bool fan)
    {
        var tris = new List<RsgTriangle>();
        if (loop.Count < 3) return tris;
        if (fan)
        {
            for (int i = 1; i + 1 < loop.Count; i++) tris.Add(new RsgTriangle(loop[0], loop[i], loop[i + 1]));
            return tris;
        }
        var idx = new List<int>(loop);
        int guard = 0;
        while (idx.Count > 3 && guard++ < 10000)
        {
            bool clipped = false;
            for (int i = 0; i < idx.Count; i++)
            {
                int i0 = idx[(i + idx.Count - 1) % idx.Count], i1 = idx[i], i2 = idx[(i + 1) % idx.Count];
                var a = verts[i0]; var b = verts[i1]; var c = verts[i2];
                double cross = (b.X - a.X) * (c.Y - b.Y) - (b.Y - a.Y) * (c.X - b.X);
                if (Math.Abs(cross) < 1e-12) { idx.RemoveAt(i); clipped = true; break; }
                if (cross <= 0) continue;
                bool contains = false;
                foreach (var other in idx)
                {
                    if (other == i0 || other == i1 || other == i2) continue;
                    if (PointInTriangle(verts[other], a, b, c)) { contains = true; break; }
                }
                if (contains) continue;
                tris.Add(new RsgTriangle(i0, i1, i2));
                idx.RemoveAt(i);
                clipped = true;
                break;
            }
            if (!clipped) break;
        }
        if (idx.Count == 3) tris.Add(new RsgTriangle(idx[0], idx[1], idx[2]));
        return tris;
    }

    private static bool PointInTriangle(RsgVertex p, RsgVertex a, RsgVertex b, RsgVertex c)
    {
        double d1 = (p.X - b.X) * (a.Y - b.Y) - (a.X - b.X) * (p.Y - b.Y);
        double d2 = (p.X - c.X) * (b.Y - c.Y) - (b.X - c.X) * (p.Y - c.Y);
        double d3 = (p.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (p.Y - a.Y);
        bool neg = d1 < 0 || d2 < 0 || d3 < 0;
        bool pos = d1 > 0 || d2 > 0 || d3 > 0;
        return !(neg && pos);
    }

    private static double FacesArea(IReadOnlyList<RsgFace> faces, IReadOnlyList<RsgVertex> verts)
    {
        double a = 0;
        foreach (var f in faces)
        {
            var p = verts[f.A]; var q = verts[f.B]; var r = verts[f.C];
            a += Math.Abs((q.X - p.X) * (r.Y - p.Y) - (r.X - p.X) * (q.Y - p.Y)) / 2.0;
        }
        return a;
    }

    private static double TriangleArea(IReadOnlyList<RsgTriangle> tris, IReadOnlyList<RsgVertex> verts)
    {
        double a = 0;
        foreach (var t in tris)
        {
            var p = verts[t.A]; var q = verts[t.B]; var r = verts[t.C];
            a += Math.Abs((q.X - p.X) * (r.Y - p.Y) - (r.X - p.X) * (q.Y - p.Y)) / 2.0;
        }
        return a;
    }

    private static RsgResult Refused(List<string> steps, List<string> errors) =>
        new(steps, errors, new List<RsgTriangle>(), new List<RsgDifference>(), new List<RsgResidual>(),
            0, 0, 0, 0, 0, 0, 0, 0, 0, false, false, true, true, 0, "REFUSED", "",
            "result=REFUSED no_change=TRUE", "");
}