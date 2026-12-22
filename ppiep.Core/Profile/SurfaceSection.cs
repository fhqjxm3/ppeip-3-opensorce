using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum SscMode { Unset, Plan, Draw }

public sealed record SscPathPoint(double X, double Y);

public sealed record SscRequest(
    TinDataset Surface, IReadOnlyList<SscPathPoint> Path, string MetricCrs, string VerticalDatum, string SamplingProfile,
    double HScale, double VScale, SscMode Mode, string ExpectedRevision, string ActualRevision);

public sealed record SscTracePoint(double Chainage, double Z, string SourceFace, double X, double Y);
public sealed record SscGap(double StartChainage, double EndChainage);
public sealed record SscDisplayPoint(double DisplayX, double DisplayY, double PhysicalChainage, double PhysicalZ);

public sealed record SscResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<SscTracePoint> Trace, IReadOnlyList<SscGap> Gaps, IReadOnlyList<SscDisplayPoint> DisplayGeometry,
    double XyDistanceTotal, double Length3dTotal, int FaceEdgeCrossings, string SourceRevision,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class SurfaceSectionEngine
{
    private const double Eps = 1e-9;

    public static SscResult Run(SscRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var trace = new List<SscTracePoint>();
        var gaps = new List<SscGap>();
        var display = new List<SscDisplayPoint>();

        if (req.Surface == null || req.Surface.Triangles.Count == 0) errors.Add("SURFACE_REQUIRED: Surface(TIN) 명시.");
        if (req.Path == null || req.Path.Count < 2) errors.Add("PATH_REQUIRED: 절단 경로 Polyline(2점 이상) 명시.");
        if (string.IsNullOrWhiteSpace(req.MetricCrs)) errors.Add("METRIC_CRS_REQUIRED: metric CRS 명시.");
        if (string.IsNullOrWhiteSpace(req.VerticalDatum)) errors.Add("VERTICAL_DATUM_REQUIRED: 수직 datum 명시.");
        if (string.IsNullOrWhiteSpace(req.SamplingProfile)) errors.Add("SAMPLING_PROFILE_REQUIRED: sampling profile 명시(개별 수치 임의 결정 금지).");
        if (req.Mode == SscMode.Unset) errors.Add("MODE_REQUIRED: PLAN/DRAW 명시 선택.");
        if (req.Mode == SscMode.Draw && (req.HScale <= 0 || req.VScale <= 0)) errors.Add("SCALE_REQUIRED: DRAW 수평/수직 축척 양수 명시(물리값과 분리).");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag, trace, gaps, display);

        var verts = req.Surface!.Vertices;
        var tris = req.Surface.Triangles;
        var path = req.Path!;

        var chain = new double[path.Count];
        double xyTotal = 0, len3dTotal = 0;
        for (int i = 1; i < path.Count; i++)
        {
            double dx = path[i].X - path[i - 1].X, dy = path[i].Y - path[i - 1].Y;
            double segXy = Math.Sqrt(dx * dx + dy * dy);
            chain[i] = chain[i - 1] + segXy;
            xyTotal += segXy;
            double z0 = SampleZ(path[i - 1].X, path[i - 1].Y, verts, tris) ?? 0;
            double z1 = SampleZ(path[i].X, path[i].Y, verts, tris) ?? 0;
            len3dTotal += Math.Sqrt(dx * dx + dy * dy + (z1 - z0) * (z1 - z0));
        }

        var events = new List<double>();
        for (int i = 0; i < path.Count; i++) events.Add(chain[i]);
        int crossings = 0;
        for (int i = 0; i < path.Count - 1; i++)
        {
            double segLen = chain[i + 1] - chain[i];
            if (segLen <= Eps) continue;
            foreach (var t in tris)
            {
                var a = verts[t.A]; var b = verts[t.B]; var c = verts[t.C];
                var edges = new[] { (a, b), (b, c), (c, a) };
                foreach (var (e1, e2) in edges)
                {
                    if (SegIntersect(path[i].X, path[i].Y, path[i + 1].X, path[i + 1].Y, e1.X, e1.Y, e2.X, e2.Y, out double u))
                    {
                        events.Add(chain[i] + u * segLen);
                        crossings++;
                    }
                }
            }
        }
        var sorted = events.OrderBy(x => x).ToList();
        var uniq = new List<double>();
        foreach (var ev in sorted) if (uniq.Count == 0 || ev - uniq[uniq.Count - 1] > Eps) uniq.Add(ev);

        for (int k = 0; k < uniq.Count; k++)
        {
            double ch = uniq[k];
            var (px, py) = PointAtChainage(path, chain, ch);
            int faceIdx = ContainingTriangle(px, py, verts, tris);
            if (faceIdx >= 0)
            {
                double z = PlaneZ(px, py, verts[tris[faceIdx].A], verts[tris[faceIdx].B], verts[tris[faceIdx].C]);
                trace.Add(new SscTracePoint(ch, z, $"F{faceIdx}", px, py));
            }
            if (k < uniq.Count - 1)
            {
                double mid = (uniq[k] + uniq[k + 1]) / 2;
                var (mx, my) = PointAtChainage(path, chain, mid);
                if (ContainingTriangle(mx, my, verts, tris) < 0)
                    gaps.Add(new SscGap(uniq[k], uniq[k + 1]));
            }
        }

        if (req.Mode == SscMode.Draw)
            foreach (var tp in trace)
                display.Add(new SscDisplayPoint(tp.Chainage * req.HScale, tp.Z * req.VScale, tp.Chainage, tp.Z));

        steps.Add($"Surface 선택 후 Polyline 절단 경로 단면도 생성({req.Mode}) · Surface+path snapshot(revision {SourceRevision(req)}) · metric CRS {req.MetricCrs} · 수직 datum {req.VerticalDatum} · sampling {req.SamplingProfile}.");
        steps.Add($"XY 거리 매개변수 chainage {xyTotal.ToString("F6", CultureInfo.InvariantCulture)} · 모든 face edge 통과 지점 {crossings}개 포함(정점만 보간 능선 누락 방지) · path vertex+hole 이벤트 · 유효 구간별 표고+수평거리.");
        steps.Add($"물리 trace {trace.Count}점 · gap {gaps.Count}구간(연결 금지) · 3D 길이 {len3dTotal.ToString("F6", CultureInfo.InvariantCulture)}와 XY 거리 {xyTotal.ToString("F6", CultureInfo.InvariantCulture)} 구분 · 동일 XY 재방문 거리 발생 위치 구분.");
        if (req.Mode == SscMode.Draw) steps.Add($"물리 trace 저장 후 수평 축척 {req.HScale}·수직 축척 {req.VScale} 표시(표시 축척 물리값 분리) · display {display.Count}점.");
        steps.Add("단면 trace의 파생 표현만 · 원본 지형·경로 불변 · source revision·typed result·resource receipt로 변경 범위 대조.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-024 SurfaceSection PROVENANCE]");
        sb.AppendLine("surface_path_snapshot_revision=" + SourceRevision(req));
        sb.AppendLine("xy_distance_parameterization=TRUE");
        sb.AppendLine("all_face_edge_path_vertex_hole_events=TRUE");
        sb.AppendLine("tin_edge_crossing_points_included_not_vertex_only=TRUE");
        sb.AppendLine("same_xy_revisit_distinguished_by_chainage=TRUE");
        sb.AppendLine("gap_connection_prohibited=TRUE");
        sb.AppendLine("display_scale_separate_from_physical=TRUE");
        sb.AppendLine("length3d_vs_xy_distance_distinguished=TRUE");
        sb.AppendLine("section_trace_derived_only_terrain_path_unchanged=TRUE");
        sb.AppendLine("reuse=TECH-DRAPE-001|TECH-PROFILE-001|TECH-PROFILE-003|TECH-TIN-001");
        var receipt = "[G-024 SurfaceSection RECEIPT]\ntrace_count=" + trace.Count + "\ngap_count=" + gaps.Count + "\nface_edge_crossings=" + crossings + "\nxy_distance=" + xyTotal.ToString("F6", CultureInfo.InvariantCulture) + "\nlength3d=" + len3dTotal.ToString("F6", CultureInfo.InvariantCulture) + "\nterrain_path_unchanged=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";
        return new SscResult(steps, errors, trace, gaps, display, xyTotal, len3dTotal, crossings, SourceRevision(req), diag, sb.ToString(), receipt);
    }

    private static string SourceRevision(SscRequest req) => req.Surface?.Revision ?? "";

    private static (double, double) PointAtChainage(IReadOnlyList<SscPathPoint> path, double[] chain, double ch)
    {
        for (int i = 0; i < path.Count - 1; i++)
        {
            if (ch <= chain[i + 1] + Eps)
            {
                double segLen = chain[i + 1] - chain[i];
                double u = segLen > Eps ? (ch - chain[i]) / segLen : 0;
                if (u < 0) u = 0; if (u > 1) u = 1;
                return (path[i].X + u * (path[i + 1].X - path[i].X), path[i].Y + u * (path[i + 1].Y - path[i].Y));
            }
        }
        var last = path[path.Count - 1];
        return (last.X, last.Y);
    }

    private static int ContainingTriangle(double px, double py, IReadOnlyList<TinVertex> verts, IReadOnlyList<TinTriangle> tris)
    {
        for (int i = 0; i < tris.Count; i++)
        {
            var t = tris[i];
            if (PointInTri(px, py, verts[t.A], verts[t.B], verts[t.C])) return i;
        }
        return -1;
    }

    private static bool PointInTri(double px, double py, TinVertex a, TinVertex b, TinVertex c)
    {
        double d1 = Sign(px, py, a.X, a.Y, b.X, b.Y);
        double d2 = Sign(px, py, b.X, b.Y, c.X, c.Y);
        double d3 = Sign(px, py, c.X, c.Y, a.X, a.Y);
        bool hasNeg = d1 < -Eps || d2 < -Eps || d3 < -Eps;
        bool hasPos = d1 > Eps || d2 > Eps || d3 > Eps;
        return !(hasNeg && hasPos);
    }

    private static double Sign(double px, double py, double x1, double y1, double x2, double y2)
        => (px - x2) * (y1 - y2) - (x1 - x2) * (py - y2);

    private static double PlaneZ(double px, double py, TinVertex a, TinVertex b, TinVertex c)
    {
        double denom = (b.Y - c.Y) * (a.X - c.X) + (c.X - b.X) * (a.Y - c.Y);
        if (Math.Abs(denom) < Eps) return (a.Z + b.Z + c.Z) / 3;
        double w1 = ((b.Y - c.Y) * (px - c.X) + (c.X - b.X) * (py - c.Y)) / denom;
        double w2 = ((c.Y - a.Y) * (px - c.X) + (a.X - c.X) * (py - c.Y)) / denom;
        double w3 = 1 - w1 - w2;
        return w1 * a.Z + w2 * b.Z + w3 * c.Z;
    }

    private static double? SampleZ(double px, double py, IReadOnlyList<TinVertex> verts, IReadOnlyList<TinTriangle> tris)
    {
        int idx = ContainingTriangle(px, py, verts, tris);
        return idx >= 0 ? PlaneZ(px, py, verts[tris[idx].A], verts[tris[idx].B], verts[tris[idx].C]) : (double?)null;
    }

    private static bool SegIntersect(double p1x, double p1y, double p2x, double p2y, double p3x, double p3y, double p4x, double p4y, out double u)
    {
        u = 0;
        double d1x = p2x - p1x, d1y = p2y - p1y, d2x = p4x - p3x, d2y = p4y - p3y;
        double denom = d1x * d2y - d1y * d2x;
        if (Math.Abs(denom) < Eps) return false;
        u = ((p3x - p1x) * d2y - (p3y - p1y) * d2x) / denom;
        double v = ((p3x - p1x) * d1y - (p3y - p1y) * d1x) / denom;
        return u > Eps && u < 1 - Eps && v > Eps && v < 1 - Eps;
    }

    private static SscResult Refused(List<string> steps, List<string> errors, List<string> diag, List<SscTracePoint> trace, List<SscGap> gaps, List<SscDisplayPoint> display)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(단면 trace 없음·원본 지형·경로 불변).");
        return new SscResult(steps, errors, trace, gaps, display, 0, 0, 0, "", diag, "", "result=REFUSED no_change=TRUE");
    }
}