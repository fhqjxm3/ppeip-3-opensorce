using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public sealed record VscPlane(double OriginX, double OriginY, double OriginZ, double NormalX, double NormalY, double NormalZ);
public enum VscMode { Unset, Plan, Draw }

public sealed record VscRequest(
    TinDataset Surface, VscPlane Plane, string AxisProfile, double RangeMin, double RangeMax,
    VscMode Mode, string ExpectedRevision, string ActualRevision);

public sealed record VscSectionPoint(double U, double V, double X, double Y, double Z, string Kind);
public sealed record VscCoplanar(string Face, double SignedDist);

public sealed record VscResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<VscSectionPoint> SectionTrace, IReadOnlyList<VscSectionPoint> IsolatedPoints, IReadOnlyList<VscCoplanar> CoplanarRegions,
    string SectionBasisU, string SectionBasisV, int ValidIntervalCount, string SourceRevision,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class VerticalSectionEngine
{
    private const double Eps = 1e-9;

    public static VscResult Run(VscRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var trace = new List<VscSectionPoint>();
        var isolated = new List<VscSectionPoint>();
        var coplanar = new List<VscCoplanar>();

        if (req.Surface == null || req.Surface.Triangles.Count == 0) errors.Add("SURFACE_REQUIRED: Surface(TIN) 명시.");
        if (req.Plane == null) errors.Add("PLANE_REQUIRED: 명시 절단 평면 원점·법선 필요(축 이름만으로 법선 결정 금지).");
        else
        {
            double nl = Math.Sqrt(req.Plane.NormalX * req.Plane.NormalX + req.Plane.NormalY * req.Plane.NormalY + req.Plane.NormalZ * req.Plane.NormalZ);
            if (nl < Eps) errors.Add("PLANE_NORMAL_REQUIRED: 법선 벡터 명시 필수 — Z축 이름만으로 법선 결정 금지.");
        }
        if (string.IsNullOrWhiteSpace(req.AxisProfile)) errors.Add("AXIS_PROFILE_REQUIRED: 명시 축 프로필 필수.");
        if (req.Mode == VscMode.Unset) errors.Add("MODE_REQUIRED: PLAN/DRAW 명시 선택.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag, trace, isolated, coplanar);

        var verts = req.Surface!.Vertices;
        var tris = req.Surface.Triangles;
        var pl = req.Plane!;
        double nl2 = Math.Sqrt(pl.NormalX * pl.NormalX + pl.NormalY * pl.NormalY + pl.NormalZ * pl.NormalZ);
        double nx = pl.NormalX / nl2, ny = pl.NormalY / nl2, nz = pl.NormalZ / nl2;

        double rx = 0, ry = 0, rz = 1;
        if (Math.Abs(nz) > 0.9) { rx = 1; ry = 0; rz = 0; }
        double ux = ny * rz - nz * ry, uy = nz * rx - nx * rz, uz = nx * ry - ny * rx;
        double ul = Math.Sqrt(ux * ux + uy * uy + uz * uz); ux /= ul; uy /= ul; uz /= ul;
        double vx = ny * uz - nz * uy, vy = nz * ux - nx * uz, vz = nx * uy - ny * ux;

        double Sd(TinVertex v) => (v.X - pl.OriginX) * nx + (v.Y - pl.OriginY) * ny + (v.Z - pl.OriginZ) * nz;
        VscSectionPoint ToBasis(double x, double y, double z, string kind)
        {
            double dx = x - pl.OriginX, dy = y - pl.OriginY, dz = z - pl.OriginZ;
            return new VscSectionPoint(dx * ux + dy * uy + dz * uz, dx * vx + dy * vy + dz * vz, x, y, z, kind);
        }

        foreach (var t in tris)
        {
            var a = verts[t.A]; var b = verts[t.B]; var c = verts[t.C];
            double da = Sd(a), db = Sd(b), dc = Sd(c);
            if (Math.Abs(da) < Eps && Math.Abs(db) < Eps && Math.Abs(dc) < Eps)
            {
                coplanar.Add(new VscCoplanar($"F({t.A},{t.B},{t.C})", da));
                continue;
            }
            var tri = new[] { (a, da), (b, db), (c, dc) };
            for (int e = 0; e < 3; e++)
            {
                var (e1, d1) = tri[e];
                var (e2, d2) = tri[(e + 1) % 3];
                if (d1 * d2 < -Eps)
                {
                    double u = d1 / (d1 - d2);
                    trace.Add(ToBasis(e1.X + u * (e2.X - e1.X), e1.Y + u * (e2.Y - e1.Y), e1.Z + u * (e2.Z - e1.Z), "SEGMENT"));
                }
                else if (Math.Abs(d1) < Eps)
                    isolated.Add(ToBasis(e1.X, e1.Y, e1.Z, "ISOLATED_POINT"));
            }
        }
        trace = trace.OrderBy(p => p.U).ToList();
        int valid = trace.Count(p => p.U >= req.RangeMin && p.U <= req.RangeMax);

        steps.Add($"생성된 Surface의 Z축 단면 생성({req.Mode}) · 명시 plane 원점({pl.OriginX},{pl.OriginY},{pl.OriginZ})·법선({nx:F3},{ny:F3},{nz:F3}) · 좌표 프레임 · 축 프로필 {req.AxisProfile} · 범위 [{req.RangeMin},{req.RangeMax}].");
        steps.Add($"signed distance per vertex → 교차 segment graph {trace.Count}점 · isolated point {isolated.Count}점 · coplanar region {coplanar.Count}건(평면 중첩 별도 결과 유형) → 단면 basis 변환.");
        steps.Add($"축 이름만으로 평면 법선/절단 방향 결정 금지 · 명시 plane 필요 · Z축 이름만으로 법선 결정 금지 · 유효 구간 {valid}점.");
        steps.Add("명시 plane의 파생 단면만 · 원본 불변 · source revision·typed result·resource receipt로 변경 범위 대조.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-026 수직섹션 PROVENANCE]");
        sb.AppendLine("explicit_plane_origin_normal_required=TRUE");
        sb.AppendLine("axis_name_alone_normal_direction_prohibited=TRUE");
        sb.AppendLine("signed_distance_per_vertex=TRUE");
        sb.AppendLine("segment_graph_isolated_point_coplanar_classified=TRUE");
        sb.AppendLine("coplanar_overlap_separate_result_type=TRUE");
        sb.AppendLine("section_basis_transform=TRUE");
        sb.AppendLine("z_axis_name_alone_normal_prohibited=TRUE");
        sb.AppendLine("explicit_plane_derived_section_only_original_unchanged=TRUE");
        sb.AppendLine("reuse=TECH-TIN-001");
        var receipt = "[G-026 수직섹션 RECEIPT]\nsection_trace_count=" + trace.Count + "\nisolated_count=" + isolated.Count + "\ncoplanar_count=" + coplanar.Count + "\nvalid_interval_count=" + valid + "\noriginal_unchanged=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";
        return new VscResult(steps, errors, trace, isolated, coplanar, $"({ux:F3},{uy:F3},{uz:F3})", $"({vx:F3},{vy:F3},{vz:F3})", valid, req.Surface.Revision, diag, sb.ToString(), receipt);
    }

    private static VscResult Refused(List<string> steps, List<string> errors, List<string> diag, List<VscSectionPoint> trace, List<VscSectionPoint> isolated, List<VscCoplanar> coplanar)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(파생 단면 없음·원본 불변·축 이름 법선 결정 금지).");
        return new VscResult(steps, errors, trace, isolated, coplanar, "", "", 0, "", diag, "", "result=REFUSED no_change=TRUE");
    }
}