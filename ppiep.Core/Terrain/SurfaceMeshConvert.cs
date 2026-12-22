using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum MsvSourceKind { MESH, TIN }
public enum MsvLevel { BASE, EVALUATED }
public enum MsvTarget { TIN, MESH }

public sealed record MsvVertex(string VertexId, double X, double Y, double Z);
public sealed record MsvFace(string FaceId, int A, int B, int C);
public sealed record MsvMapping(string SourceVertex, string TargetVertex, string Detail);
public sealed record MsvLoss(string Target, string Kind, string Detail);
public sealed record MsvResidual(string Kind, string Target, string Detail);

public sealed record MsvRequest(
    string ObjectId, string ExpectedRevision, string ActualRevision,
    MsvSourceKind SourceKind, MsvLevel? Level, MsvTarget? TargetType,
    IReadOnlyList<MsvVertex> Vertices, IReadOnlyList<MsvFace> Faces,
    string Units, string Crs, bool HostMeshCapable, double Tolerance,
    bool CreateConsented, double Epsilon);

public sealed record MsvResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<MsvMapping> VertexMapping,
    int FaceCount, double Area, IReadOnlyList<MsvResidual> Residuals, IReadOnlyList<MsvLoss> Losses,
    bool ConnectivityPreserved, bool NoSmoothing, bool NoHoleFill, bool EvalLevelRecorded,
    bool SourcePreserved, string CommitState, string Manifest, string Provenance, string Receipt);

public static class SurfaceMeshConvertEngine
{
    public static MsvResult Run(MsvRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var mapping = new List<MsvMapping>();
        var residuals = new List<MsvResidual>();
        var losses = new List<MsvLoss>();
        var verts = req.Vertices ?? new List<MsvVertex>();
        var faces = req.Faces ?? new List<MsvFace>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (req.Level == null) errors.Add("EVAL_LEVEL_UNSPECIFIED: BASE/EVALUATED 선택 미명시.");
        if (req.TargetType == null) errors.Add("TARGET_TYPE_UNSPECIFIED: 변환 대상 type 미명시.");
        if (string.IsNullOrWhiteSpace(req.Units) || string.IsNullOrWhiteSpace(req.Crs))
            errors.Add("CRS_UNRESOLVED: 단위/CRS 미확인.");
        if (!req.HostMeshCapable) errors.Add("HOST_CAPABILITY_UNSUPPORTED: 호스트 mesh capability 미확인 — staged commit 불가.");
        if (verts.Count < 3 || faces.Count == 0) errors.Add("UNSUPPORTED: vertex/face 없음.");
        if (errors.Count > 0) return Refused(steps, errors, losses, residuals);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        bool toTin = req.TargetType == MsvTarget.TIN;

        if (toTin)
        {
            foreach (var f in faces)
            {
                if (f.A >= verts.Count || f.B >= verts.Count || f.C >= verts.Count)
                {
                    errors.Add($"INVALID_GEOMETRY: face '{f.FaceId}' vertex index 범위 초과.");
                    continue;
                }
                var a = verts[f.A]; var b = verts[f.B]; var c = verts[f.C];
                double nx = (b.Y - a.Y) * (c.Z - a.Z) - (b.Z - a.Z) * (c.Y - a.Y);
                double ny = (b.Z - a.Z) * (c.X - a.X) - (b.X - a.X) * (c.Z - a.Z);
                double nz = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
                if (Math.Abs(nz) <= req.Tolerance)
                    errors.Add($"VERTICAL_FACE_NOT_2_5D: face '{f.FaceId}' 수직면(nz≈0) — 2.5D 변환 부적합.");
            }
            var overlap = verts.GroupBy(v => Xy(v.X, v.Y, 1e-7))
                .Where(g => g.Select(v => Math.Round(v.Z, 9)).Distinct().Count() > 1).ToList();
            if (overlap.Count > 0)
                errors.Add($"OVERLAPPING_XY: 동일 XY·상이 Z " + overlap.Count + "군 — 2.5D 변환 부적합(임의 선택 금지).");
            var edgeUse = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var f in faces)
                foreach (var e in new[] { f.A + "|" + f.B, f.B + "|" + f.C, f.C + "|" + f.A })
                {
                    var p = e.Split('|');
                    string k = string.CompareOrdinal(p[0], p[1]) <= 0 ? p[0] + "|" + p[1] : p[1] + "|" + p[0];
                    edgeUse[k] = edgeUse.TryGetValue(k, out var n) ? n + 1 : 1;
                }
            if (edgeUse.Any(kv => kv.Value > 2))
                errors.Add($"NONMANIFOLD_NOT_2_5D: 모서리 사용 3회 이상 " +
                    edgeUse.Count(kv => kv.Value > 2) + "건 — 2.5D 변환 부적합.");
            if (errors.Count > 0) return Refused(steps, errors, losses, residuals);
        }

        for (int i = 0; i < verts.Count; i++)
            mapping.Add(new MsvMapping(verts[i].VertexId,
                (toTin ? "TINV" : "MESHV") + i.ToString(CultureInfo.InvariantCulture),
                "index 보존 매핑(재삼각화 없음)"));

        double area = 0;
        foreach (var f in faces)
        {
            if (f.A >= verts.Count || f.B >= verts.Count || f.C >= verts.Count) continue;
            var a = verts[f.A]; var b = verts[f.B]; var c = verts[f.C];
            area += Math.Abs((b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y)) / 2.0;
        }

        if (req.Level == MsvLevel.EVALUATED)
            losses.Add(new MsvLoss("LEVEL", "EVAL_LEVEL_CHANGED_LOSS",
                "EVALUATED 표현 사용 — BASE 대비 평가 단계 손실 기록"));
        losses.Add(new MsvLoss("TOPOLOGY", "NO_SMOOTHING",
            "임의 평활화 금지 — 원본 연결 유지"));
        losses.Add(new MsvLoss("TOPOLOGY", "NO_HOLE_FILL",
            "임의 홀 메움 금지 — 결손 face 보존"));

        if (!toTin)
            residuals.Add(new MsvResidual("TIN_TO_MESH_DIRECTION", "TARGET",
                "TIN→MESH 방향: 2.5D 적합성 검사는 TIN 입력에서 이미 보장된 것으로 간주"));

        steps.Add($"지표면메쉬변환 · '{req.ObjectId}' rev {req.ActualRevision} · source {req.SourceKind}({req.Level}) → {req.TargetType} · vertex {verts.Count} · face {faces.Count} · 단위 {req.Units} · CRS {req.Crs} · tolerance {req.Tolerance:G6}.");
        steps.Add("**Surface↔SubdMesh 대상과 BASE/EVALUATED를 명시**하고 TECH-MESH-001 규약으로 변환 계획.");
        steps.Add("**topology comparison** — 수직면·겹친 XY·비다양체는 2.5D 부적합으로 거부.");
        steps.Add("**연결 보존 우선 매핑** — vertex index 1:1, face 연결/순서 유지, 임의 평활화·홀 메움 없음.");
        steps.Add("**host capability 확인 후 staged commit** — 원본 보존, 신규 변환 객체만 생성.");
        steps.Add($"매핑 {mapping.Count} · face {faces.Count} · 면적 {area.ToString("G6", CultureInfo.InvariantCulture)} · 원본 불변.");

        string commitState = req.CreateConsented && mapping.Count > 0
            ? "NOT_APPLIED(convert plan; host write pending)" : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-029 지표면메쉬변환 PROVENANCE]");
        prov.AppendLine("connectivity_preserved_first=TRUE");
        prov.AppendLine("vertical_face_overlapping_xy_nonmanifold_rejected_for_2_5d=TRUE");
        prov.AppendLine("subd_representation_and_eval_level_declared=TRUE");
        prov.AppendLine("no_arbitrary_smoothing_or_hole_fill=TRUE");
        prov.AppendLine("eval_level_change_recorded_as_loss=TRUE");
        prov.AppendLine("source_object_preserved=TRUE");
        prov.AppendLine("host_capability_checked_before_staging=TRUE");
        prov.AppendLine("write_scope=NEW_CONVERTED_OBJECT_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-MESH-001|TECH-TIN-001|A05-T05|G03-T02|G03-T03|TER-T01");

        var manifest = "[MESHCONVERT MANIFEST]\nobject=" + req.ObjectId +
            "\nrev=" + req.ActualRevision + "\nsource=" + req.SourceKind + "\nlevel=" + req.Level +
            "\ntarget=" + req.TargetType + "\nunits=" + req.Units + "\ncrs=" + req.Crs +
            "\ntolerance=" + req.Tolerance.ToString("G9", CultureInfo.InvariantCulture) +
            "\nvertices=" + verts.Count + "\nfaces=" + faces.Count +
            "\narea=" + area.ToString("G9", CultureInfo.InvariantCulture) +
            "\nmapping=" + string.Join(";", mapping.Select(m2 => m2.SourceVertex + "->" + m2.TargetVertex)) +
            "\nresiduals=" + string.Join(";", residuals.Select(r => r.Kind)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-029 지표면메쉬변환 RECEIPT]\nmapped_vertices=" + mapping.Count +
            "\nfaces=" + faces.Count + "\narea=" + area.ToString("G9", CultureInfo.InvariantCulture) +
            "\nsource_modified=FALSE" +
            "\nwrite_scope=NEW_CONVERTED_OBJECT_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_CONVERTED_OBJECT_AND_REMOVE_BY_RECEIPT";

        return new MsvResult(steps, errors, mapping, faces.Count, Math.Round(area, 9), residuals, losses,
            true, true, true, true, true, commitState, manifest, prov.ToString(), receipt);
    }

    private static MsvResult Refused(List<string> steps, List<string> errors, List<MsvLoss> losses,
        List<MsvResidual> residuals) =>
        new(steps, errors, new List<MsvMapping>(), 0, 0, residuals, losses,
            true, true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");

    private static string Xy(double x, double y, double tol)
        => Math.Round(x / tol, 0).ToString("F0", CultureInfo.InvariantCulture) + "|" +
           Math.Round(y / tol, 0).ToString("F0", CultureInfo.InvariantCulture);
}