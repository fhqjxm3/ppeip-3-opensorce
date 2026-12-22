using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum DrpObjectKind { LINE, POLYLINE, ARC, CIRCLE, SPLINE }
public enum DrpZMode { REPLACE, PRESERVE, OFFSET }
public enum DrpGapPolicy { SKIP_DISCONTINUITY, SPLIT_SEGMENT }

public sealed record DrpTerrainVertex(string VertexId, double X, double Y, double Z);
public sealed record DrpTerrainFace(string FaceId, int A, int B, int C);
public sealed record DrpSourceVertex(string VertexId, double X, double Y, double? SourceZ);
public sealed record DrpPoint(string PointId, double X, double Y, double Z, string Kind);
public sealed record DrpPiece(string PieceId, IReadOnlyList<DrpPoint> Points, string Detail);
public sealed record DrpResidual(string Kind, string Target, string Detail);
public sealed record DrpLoss(string Target, string Kind, string Detail);
public sealed record DrpSourceMap(string SourceVertex, string OutputVertex, string Detail);

public sealed record DrpRequest(
    string ObjectId, string ExpectedTerrainRevision, string ActualTerrainRevision,
    DrpObjectKind Kind, IReadOnlyList<DrpTerrainVertex> TerrainVertices,
    IReadOnlyList<DrpTerrainFace> TerrainFaces, IReadOnlyList<DrpSourceVertex> Source,
    DrpZMode? ZMode, double Offset, DrpGapPolicy? GapPolicy, double SampleSpacing,
    bool CreateConsented, double Epsilon);

public sealed record DrpResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<DrpPiece> Pieces,
    IReadOnlyList<DrpSourceMap> SourceMap, IReadOnlyList<DrpResidual> Residuals,
    IReadOnlyList<DrpLoss> Losses, int MissingZ, int ExplicitZeroZ, int PresentZ,
    int CrossingPoints, int Gaps, bool SourcePreserved, bool ZeroDistinctFromMissing,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class ObjectDrapeEngine
{
    public static DrpResult Run(DrpRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var pieces = new List<DrpPiece>();
        var map = new List<DrpSourceMap>();
        var residuals = new List<DrpResidual>();
        var losses = new List<DrpLoss>();
        var src = req.Source ?? new List<DrpSourceVertex>();
        var tv = req.TerrainVertices ?? new List<DrpTerrainVertex>();
        var tf = req.TerrainFaces ?? new List<DrpTerrainFace>();

        if (string.IsNullOrWhiteSpace(req.ExpectedTerrainRevision) || req.ActualTerrainRevision != req.ExpectedTerrainRevision)
            errors.Add($"STALE: terrain revision '{req.ActualTerrainRevision}' ≠ '{req.ExpectedTerrainRevision}'.");
        if (req.Kind != DrpObjectKind.LINE && req.Kind != DrpObjectKind.POLYLINE)
            errors.Add($"UNSUPPORTED_OBJECT_KIND: '{req.Kind}' — 지원 객체 종류 미확정, LINE/POLYLINE만 후보.");
        if (req.ZMode == null) errors.Add("Z_REPLACEMENT_MODE_UNSPECIFIED: replace/preserve/offset 미명시.");
        if (req.GapPolicy == null) errors.Add("GAP_POLICY_UNSPECIFIED: gap 처리 정책 미명시.");
        if (!(req.SampleSpacing > 0)) errors.Add("SAMPLE_POLICY_INVALID: 측점 간격이 0 이하.");
        if (tv.Count < 3 || tf.Count == 0) errors.Add("TERRAIN_UNRESOLVED: 지형 vertex/face 미확보.");
        if (src.Count < 2) errors.Add("UNSUPPORTED: 대상 선의 vertex 부족.");
        if (errors.Count > 0) return Refused(steps, errors);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;

        int missing = src.Count(v => !v.SourceZ.HasValue);
        int zeros = src.Count(v => v.SourceZ.HasValue && Math.Abs(v.SourceZ.Value) <= eps);
        int present = src.Count - missing - zeros;
        steps.Add($"객체지표면고정 · '{req.ObjectId}'({req.Kind}) rev {req.ActualTerrainRevision} · vertex {src.Count} · Z 누락 {missing}/명시0 {zeros}/명시값 {present} · mode {req.ZMode} · gap {req.GapPolicy}.");
        steps.Add("**Z missing/present 분류와 replace/preserve/offset 모드 적용** — 누락과 Z=0을 구분(0을 누락으로 보지 않음).");
        steps.Add("**TECH-DRAPE-001 수직 투영** — 각 측점을 지형에 투영하고, 지형 교차 위치에 측점을 추가.");

        var current = new List<DrpPoint>();
        int gaps = 0, crossings = 0;
        var points = new List<DrpPoint>();

        for (int i = 0; i + 1 < src.Count; i++)
        {
            var a = src[i]; var b = src[i + 1];
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len <= eps) continue;

            var ts = new SortedSet<double>();
            int steps_n = Math.Max(1, (int)Math.Ceiling(len / req.SampleSpacing));
            for (int k = 0; k <= steps_n; k++) ts.Add((double)k / steps_n);
            foreach (var t in TerrainCrossings(a.X, a.Y, b.X, b.Y, tv, tf, eps))
            {
                if (t > eps && t < 1 - eps) { ts.Add(t); crossings++; }
            }

            string prevPointId = current.Count > 0 ? current[current.Count - 1].PointId : "";
            foreach (var t in ts)
            {
                double x = a.X + dx * t, y = a.Y + dy * t;
                string pid = "O" + i.ToString(CultureInfo.InvariantCulture) + "_" +
                             ((int)Math.Round(t * 1e6)).ToString(CultureInfo.InvariantCulture);
                if (current.Count > 0 && Math.Abs(current[current.Count - 1].X - x) <= eps
                    && Math.Abs(current[current.Count - 1].Y - y) <= eps) continue;

                if (TryTerrainZ(x, y, tv, tf, eps, out double tz))
                {
                    double z;
                    if (req.ZMode == DrpZMode.REPLACE) z = tz;
                    else if (req.ZMode == DrpZMode.OFFSET) z = tz + req.Offset;
                    else
                    {
                        double? own = t <= eps ? a.SourceZ : t >= 1 - eps ? b.SourceZ : null;
                        if (own.HasValue) z = own.Value;
                        else if (t > eps && t < 1 - eps && a.SourceZ.HasValue && b.SourceZ.HasValue)
                            z = a.SourceZ.Value + (b.SourceZ.Value - a.SourceZ.Value) * t;
                        else
                        {
                            z = tz;
                            if (t > eps && t < 1 - eps)
                                losses.Add(new DrpLoss(pid, "Z_INTERP_UNRESOLVED",
                                    "PRESERVE 구간의 한쪽 끝 Z 누락 — 값을 지어내지 않고 지형 Z 사용"));
                        }
                    }
                    bool isEndpoint = t <= eps || t >= 1 - eps;
                    bool preservesSourceElevation = req.ZMode == DrpZMode.PRESERVE &&
                        (t <= eps ? a.SourceZ.HasValue : t >= 1 - eps && b.SourceZ.HasValue);
                    string pointKind = preservesSourceElevation ? "MEASURED" : isEndpoint ? "SEG_END" : "STATION";
                    current.Add(new DrpPoint(pid, x, y, z, pointKind));
                }
                else
                {
                    gaps++;
                    if (current.Count > 0)
                    {
                        pieces.Add(new DrpPiece("P" + pieces.Count.ToString(CultureInfo.InvariantCulture),
                            current, $"gap 이전 조각 · {current.Count}점"));
                        current = new List<DrpPoint>();
                    }
                    losses.Add(new DrpLoss(pid, "GAP_NOT_DRAPED",
                        $"({x.ToString("G6", CultureInfo.InvariantCulture)},{y.ToString("G6", CultureInfo.InvariantCulture)}) 지형 밖 — {req.GapPolicy}"));
                }
            }
            _ = prevPointId;
        }
        if (current.Count > 0)
            pieces.Add(new DrpPiece("P" + pieces.Count.ToString(CultureInfo.InvariantCulture),
                current, $"조각 · {current.Count}점"));

        foreach (var p in pieces.SelectMany(pc => pc.Points)) points.Add(p);

        for (int i = 0; i < src.Count; i++)
        {
            var near = points.FirstOrDefault(p =>
                Math.Abs(p.X - src[i].X) <= eps && Math.Abs(p.Y - src[i].Y) <= eps);
            map.Add(new DrpSourceMap(src[i].VertexId, near?.PointId ?? "GAP",
                near == null ? "지형 밖/미생성" : "동일 XY 대응"));
        }

        var kinds = points.Select(p => p.Kind).Distinct().ToList();
        if (crossings > 0)
            residuals.Add(new DrpResidual("TERRAIN_CROSSING_INSERTED", "SOURCE",
                $"지형 교차점 {crossings}개 위치에 측점을 추가"));
        if (gaps > 0)
            residuals.Add(new DrpResidual("GAP_SEPARATED", "SOURCE",
                $"지형 밖 측점 {gaps}건 — 조각 {pieces.Count}개로 분리({req.GapPolicy})"));

        steps.Add($"결과 3D polyline {pieces.Count}조각 · 점 {points.Count} · 삽입 교차점 {crossings} · gap {gaps}.");
        steps.Add("**원본 객체 보존** — 파생 3D polyline과 gap만 생성(source map으로 대조).");

        string commitState = req.CreateConsented && points.Count > 0
            ? "NOT_APPLIED(drape plan; host write pending)" : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-032 객체지표면고정 PROVENANCE]");
        prov.AppendLine("supported_object_kind_unresolved_line_polyline_only=TRUE");
        prov.AppendLine("source_object_preserved=TRUE");
        prov.AppendLine("explicit_zero_z_distinct_from_missing_z=TRUE");
        prov.AppendLine("terrain_crossing_points_inserted=TRUE");
        prov.AppendLine("gaps_separated_from_draped_segments=TRUE");
        prov.AppendLine("vertical_projection_only_no_horizontal_shift=TRUE");
        prov.AppendLine("write_scope=DERIVED_3D_POLYLINE_AND_GAP_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-DRAPE-001|TECH-MESH-001|TECH-TIN-001|A05-T07|G03-T01|TER-T03");

        var manifest = "[OBJECTDRAPE MANIFEST]\nobject=" + req.ObjectId +
            "\nkind=" + req.Kind + "\nterrain_rev=" + req.ActualTerrainRevision +
            "\nz_mode=" + req.ZMode + "\nagap_policy=" + req.GapPolicy +
            "\nsample_spacing=" + req.SampleSpacing.ToString("G9", CultureInfo.InvariantCulture) +
            "\nmissing_z=" + missing + "\nexplicit_zero_z=" + zeros + "\npresent_z=" + present +
            "\npieces=" + pieces.Count + "\npoints=" + points.Count +
            "\ncrossings_inserted=" + crossings + "\ngaps=" + gaps +
            "\nmap=" + string.Join(";", map.Select(m2 => m2.SourceVertex + "->" + m2.OutputVertex)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-032 객체지표면고정 RECEIPT]\npieces=" + pieces.Count + "\npoints=" + points.Count +
            "\ncrossings_inserted=" + crossings + "\ngaps=" + gaps +
            "\nsource_modified=FALSE" +
            "\nwrite_scope=DERIVED_3D_POLYLINE_AND_GAP_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_DERIVED_POLYLINE_AND_REMOVE_BY_RECEIPT";

        return new DrpResult(steps, errors, pieces, map, residuals, losses, missing, zeros, present,
            crossings, gaps, true, true, commitState, manifest, prov.ToString(), receipt);
    }

        public static bool ProjectZ(double x, double y, IReadOnlyList<DrpTerrainVertex> tv,
        IReadOnlyList<DrpTerrainFace> tf, double eps, out double z) =>
        TryTerrainZ(x, y, tv, tf, eps, out z);

    private static bool TryTerrainZ(double x, double y, IReadOnlyList<DrpTerrainVertex> tv,
        IReadOnlyList<DrpTerrainFace> tf, double eps, out double z)
    {
        z = 0;
        foreach (var f in tf)
        {
            if (f.A >= tv.Count || f.B >= tv.Count || f.C >= tv.Count) continue;
            var a = tv[f.A]; var b = tv[f.B]; var c = tv[f.C];
            double d = (b.Y - c.Y) * (a.X - c.X) + (c.X - b.X) * (a.Y - c.Y);
            if (Math.Abs(d) <= 1e-15) continue;
            double w1 = ((b.Y - c.Y) * (x - c.X) + (c.X - b.X) * (y - c.Y)) / d;
            double w2 = ((c.Y - a.Y) * (x - c.X) + (a.X - c.X) * (y - c.Y)) / d;
            double w3 = 1 - w1 - w2;
            if (w1 >= -1e-9 && w2 >= -1e-9 && w3 >= -1e-9)
            {
                z = w1 * a.Z + w2 * b.Z + w3 * c.Z;
                return true;
            }
        }
        return false;
    }

    private static List<double> TerrainCrossings(double x0, double y0, double x1, double y1,
        IReadOnlyList<DrpTerrainVertex> tv, IReadOnlyList<DrpTerrainFace> tf, double eps)
    {
        var result = new List<double>();
        var seen = new HashSet<long>();
        foreach (var f in tf)
        {
            if (f.A >= tv.Count || f.B >= tv.Count || f.C >= tv.Count) continue;
            var edges = new[] { (f.A, f.B), (f.B, f.C), (f.C, f.A) };
            foreach (var (u, v) in edges)
            {
                long key = (long)Math.Min(u, v) * 100000 + Math.Max(u, v);
                if (!seen.Add(key)) continue;
                var p = tv[u]; var q = tv[v];
                double ex = q.X - p.X, ey = q.Y - p.Y;
                double denom = (x1 - x0) * ey - (y1 - y0) * ex;
                if (Math.Abs(denom) <= 1e-15) continue;
                double t = ((p.X - x0) * ey - (p.Y - y0) * ex) / denom;
                double s = ((p.X - x0) * (y1 - y0) - (p.Y - y0) * (x1 - x0)) / denom;
                if (t > eps && t < 1 - eps && s >= -1e-9 && s <= 1 + 1e-9) result.Add(t);
            }
        }
        result.Sort();
        return result;
    }

    private static DrpResult Refused(List<string> steps, List<string> errors) =>
        new(steps, errors, new List<DrpPiece>(), new List<DrpSourceMap>(), new List<DrpResidual>(),
            new List<DrpLoss>(), 0, 0, 0, 0, 0, true, true, "REFUSED", "",
            "result=REFUSED no_change=TRUE", "");
}
