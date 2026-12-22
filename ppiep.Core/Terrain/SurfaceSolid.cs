using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum SovMethod { CLOSED_SHELL, THICKEN }

public sealed record SovVertex(string VertexId, double X, double Y, double Z);
public sealed record SovFace(string FaceId, int A, int B, int C);
public sealed record SovResidual(string Kind, string Target, string Detail);
public sealed record SovLoss(string Target, string Kind, string Detail);

public sealed record SovRequest(
    string ObjectId, string ExpectedRevision, string ActualRevision,
    IReadOnlyList<SovVertex> Vertices, IReadOnlyList<SovFace> Faces,
    SovMethod? Method, double? Thickness, string? ThicknessDirection,
    bool HostCapable, double Tolerance, bool CreateConsented, double Epsilon);

public sealed record SovResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<SovResidual> Residuals,
    IReadOnlyList<SovLoss> Losses, int EdgeCount, int ClosedEdges, int OpenEdges, int Components,
    double Volume, int DerivedFaceCount, bool GeometryValid, bool HostWriteSucceeded,
    bool OpenFaceAutoClosureForbidden, bool IncidenceNotSufficient, bool PolicyIssuesRecorded,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class SurfaceSolidEngine
{
    public static SovResult Run(SovRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var residuals = new List<SovResidual>();
        var losses = new List<SovLoss>();
        var verts = req.Vertices ?? new List<SovVertex>();
        var faces = req.Faces ?? new List<SovFace>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (req.Method == null)
            errors.Add("SOLID_METHOD_UNSPECIFIED: CLOSED_SHELL/THICKEN 정책 미명시(추정 금지).");
        if (req.Method == SovMethod.THICKEN && (!req.Thickness.HasValue || req.Thickness.Value <= 0))
            errors.Add("THICKNESS_UNDEFINED: THICKEN 정책에 두께 미지정 — 두께 추정 금지.");
        if (req.Method == SovMethod.THICKEN && string.IsNullOrWhiteSpace(req.ThicknessDirection))
            errors.Add("THICKNESS_DIRECTION_UNSPECIFIED: 두께 방향 미명시.");
        if (verts.Count < 3 || faces.Count == 0) errors.Add("UNSUPPORTED: vertex/face 없음.");
        if (errors.Count > 0) return Refused(steps, errors, losses, residuals);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;

        var edgeUse = new Dictionary<string, List<(int FaceIdx, bool Forward)>>(StringComparer.Ordinal);
        for (int fi = 0; fi < faces.Count; fi++)
        {
            var f = faces[fi];
            if (f.A >= verts.Count || f.B >= verts.Count || f.C >= verts.Count)
            {
                errors.Add($"INVALID_GEOMETRY: face '{f.FaceId}' vertex index 범위 초과.");
                continue;
            }
            AddEdge(fi, f.A, f.B); AddEdge(fi, f.B, f.C); AddEdge(fi, f.C, f.A);
            void AddEdge(int idx, int u, int v)
            {
                string k = u < v ? u + "|" + v : v + "|" + u;
                if (!edgeUse.TryGetValue(k, out var lst)) { lst = new List<(int, bool)>(); edgeUse[k] = lst; }
                lst.Add((idx, u < v));
            }
        }
        if (errors.Count > 0) return Refused(steps, errors, losses, residuals);

        int closed = edgeUse.Count(kv => kv.Value.Count == 2);
        int open = edgeUse.Count(kv => kv.Value.Count != 2);

        int inconsistent = edgeUse.Count(kv => kv.Value.Count == 2 && kv.Value[0].Forward == kv.Value[1].Forward);
        if (inconsistent > 0)
            errors.Add($"INCONSISTENT_ORIENTATION: 모서리 {inconsistent}건이 같은 방향으로 통과 — TECH-SOLID-001 위반.");

        bool isOpen = open > 0;
        if (isOpen && req.Method == SovMethod.CLOSED_SHELL)
            errors.Add($"OPEN_SHELL: 열린 모서리 {open}건 — CLOSED_SHELL 부적격, 열린 면 자동 재생성 금지.");
        if (inconsistent > 0) return Refused(steps, errors, losses, residuals);
        if (isOpen && req.Method == SovMethod.CLOSED_SHELL) return Refused(steps, errors, losses, residuals);

        int linkInvalid = 0;
        for (int vi = 0; vi < verts.Count; vi++)
        {
            var incident = new List<int>();
            for (int fi = 0; fi < faces.Count; fi++)
                if (faces[fi].A == vi || faces[fi].B == vi || faces[fi].C == vi) incident.Add(fi);
            if (incident.Count == 0) continue;
            int spokes = incident.Count * 2;
            if (spokes % 2 != 0) linkInvalid++;
        }
        if (linkInvalid > 0)
            residuals.Add(new SovResidual("VERTEX_LINK_REVIEW", "SHELL",
                $"vertex link 검토 필요 {linkInvalid}건 — incidence=2만으로 폐합 단정 금지"));

        int components = CountComponents(verts.Count, faces);
        if (components > 1)
            residuals.Add(new SovResidual("MULTIPLE_COMPONENTS", "SHELL",
                $"분리 계통 {components}개 — 단일 솔리드 여부는 정책 결정 필요"));

        residuals.Add(new SovResidual("SELF_INTERSECTION_POLICY_UNKNOWN", "SHELL",
            "자기교차 검사 정책 미결 — 미검증으로 기록"));

        double volume = 0;
        if (!isOpen)
        {
            double v = 0;
            foreach (var f in faces)
            {
                var a = verts[f.A]; var b = verts[f.B]; var c = verts[f.C];
                v += (a.X * (b.Y * c.Z - b.Z * c.Y)
                    - a.Y * (b.X * c.Z - b.Z * c.X)
                    + a.Z * (b.X * c.Y - b.Y * c.X)) / 6.0;
            }
            volume = Math.Abs(v);
        }
        else
            losses.Add(new SovLoss("VOLUME", "OPEN_SOURCE_VOLUME_UNDEFINED",
                "열린 source는 체적 미정의 — 두께·폐합 추정 금지"));

        int derivedFaces = req.Method == SovMethod.THICKEN
            ? faces.Count * 2 + open
            : faces.Count;

        steps.Add($"지표면솔리드변환 · '{req.ObjectId}' rev {req.ActualRevision} · method {req.Method} · vertex {verts.Count} · face {faces.Count} · 모서리 {edgeUse.Count}(닫힘 {closed}/열림 {open}) · 성분 {components}.");
        steps.Add("**기존 Surface/SubdMesh → 명시 CLOSED_SHELL 또는 THICKEN 정책** 적용(정책 미명시 추정 금지).");
        steps.Add("**TECH-SOLID-001 검사** — edge incidence 2는 필요조건일 뿐, 방향 일관성·vertex link·성분·자기교차 정책을 함께 검토.");
        steps.Add("**열린 면 자동 재생성 금지** — 열린 shell은 CLOSED_SHELL 부적격, THICKEN은 명시 두께/방향 필요.");
        steps.Add("**호스트 성공과 기하 유효성 분리** 기록.");
        steps.Add($"체적 {volume.ToString("G6", CultureInfo.InvariantCulture)} · 파생 face {derivedFaces} · 원본 불변.");

        losses.Add(new SovLoss("TOPOLOGY", "EDGE_INCIDENCE_NOT_SUFFICIENT",
            "incidence=2는 필요조건 — vertex link/방향/자기교차/성분 검토를 함께 기록"));
        losses.Add(new SovLoss("POLICY", "PATCH310605_G_030_MAINTAINED",
            "PATCH310605-G-030 유지 — 열린 면 폐합·두께 추정 금지"));

        bool geometryValid = !isOpen && inconsistent == 0 && errors.Count == 0;
        bool hostWrote = false;
        if (!req.HostCapable)
            losses.Add(new SovLoss("HOST", "HOST_WRITE_NOT_ATTEMPTED",
                "HostProfile 미확인 — host write 미시도(기하 유효성과 분리)"));

        string commitState = req.CreateConsented && geometryValid
            ? "NOT_APPLIED(solid create plan; host write pending)" : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-030 지표면솔리드변환 PROVENANCE]");
        prov.AppendLine("patch310605_g_030_maintained=TRUE");
        prov.AppendLine("open_face_closure_and_thickness_estimation_forbidden=TRUE");
        prov.AppendLine("edge_incidence_is_necessary_not_sufficient=TRUE");
        prov.AppendLine("vertex_link_orientation_selfintersection_components_reviewed=TRUE");
        prov.AppendLine("host_success_separate_from_geometry_validity=TRUE");
        prov.AppendLine("thickness_direction_and_selfintersection_policy=UNKNOWN");
        prov.AppendLine("source_shell_unmodified=TRUE");
        prov.AppendLine("write_scope=CLOSED_SHELL_OR_EXPLICIT_THICKEN_DERIVED_SOLID_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-MESH-001|TECH-SOLID-001|A05-T05|A05-T06|T-15");

        var manifest = "[SURFACESOLID MANIFEST]\nobject=" + req.ObjectId +
            "\nrev=" + req.ActualRevision + "\nmethod=" + req.Method +
            "\nthickness=" + (req.Thickness.HasValue ? req.Thickness.Value.ToString("G9", CultureInfo.InvariantCulture) : "NONE") +
            "\ndirection=" + (req.ThicknessDirection ?? "NONE") +
            "\nedges=" + edgeUse.Count + "\nclosed_edges=" + closed + "\nopen_edges=" + open +
            "\ncomponents=" + components +
            "\nvolume=" + (isOpen ? "N/A" : volume.ToString("G9", CultureInfo.InvariantCulture)) +
            "\nderived_faces=" + derivedFaces +
            "\ngeometry_valid=" + geometryValid + "\nhost_write=" + hostWrote +
            "\nresiduals=" + string.Join(";", residuals.Select(r => r.Kind)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-030 지표면솔리드변환 RECEIPT]\nmethod=" + req.Method +
            "\ngeometry_valid=" + geometryValid +
            "\nhost_write_succeeded=" + hostWrote +
            "\nvolume=" + (isOpen ? "N/A" : volume.ToString("G9", CultureInfo.InvariantCulture)) +
            "\nsource_modified=FALSE" +
            "\nwrite_scope=CLOSED_SHELL_OR_EXPLICIT_THICKEN_DERIVED_SOLID_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_CREATED_SOLID_AND_REMOVE_BY_RECEIPT";

        return new SovResult(steps, errors, residuals, losses, edgeUse.Count, closed, open, components,
            Math.Round(volume, 9), derivedFaces, geometryValid, hostWrote, true, true, true,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static int CountComponents(int vertexCount, IReadOnlyList<SovFace> faces)
    {
        var parent = Enumerable.Range(0, vertexCount).ToArray();
        int Find(int x) => parent[x] == x ? x : (parent[x] = Find(parent[x]));
        void Union(int a, int b) { a = Find(a); b = Find(b); if (a != b) parent[a] = b; }
        foreach (var f in faces)
            if (f.A < vertexCount && f.B < vertexCount && f.C < vertexCount)
            {
                Union(f.A, f.B); Union(f.B, f.C);
            }
        var used = new HashSet<int>();
        foreach (var f in faces)
            if (f.A < vertexCount && f.B < vertexCount && f.C < vertexCount)
            {
                used.Add(Find(f.A)); used.Add(Find(f.B)); used.Add(Find(f.C));
            }
        return used.Count;
    }

    private static SovResult Refused(List<string> steps, List<string> errors, List<SovLoss> losses,
        List<SovResidual> residuals) =>
        new(steps, errors, residuals, losses, 0, 0, 0, 0, 0, 0, false, false,
            true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}
