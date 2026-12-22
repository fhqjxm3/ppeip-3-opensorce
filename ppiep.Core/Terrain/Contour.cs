using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum CtnPlateau { SKIP, REPORT_ONLY }
public enum CtnLevelKind { MAJOR, MINOR }

public sealed record CtnVertex(string VertexId, double X, double Y, double Z);
public sealed record CtnFace(string FaceId, int A, int B, int C);
public sealed record CtnPoint(string PointId, double X, double Y, double Z, string TopoKey);
public sealed record CtnPolyline(string LineId, double Level, CtnLevelKind Kind, int LevelIndex,
    IReadOnlyList<CtnPoint> Raw, IReadOnlyList<CtnPoint> Display, IReadOnlyList<string> SourceFaces);
public sealed record CtnPlateauReport(string Kind, string FaceId, double Level, string Detail);
public sealed record CtnResidual(string Kind, string Target, string Detail);
public sealed record CtnLoss(string Target, string Kind, string Detail);

public sealed record CtnRequest(
    string TerrainId, string ExpectedRevision, string ActualRevision,
    IReadOnlyList<CtnVertex> Vertices, IReadOnlyList<CtnFace> Faces,
    double BaseElevation, double Interval, int MajorRatio, CtnPlateau? PlateauPolicy,
    double Tolerance, bool DrawConsented, double Epsilon);

public sealed record CtnResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<CtnPolyline> Contours,
    IReadOnlyList<CtnPlateauReport> PlateauReports, IReadOnlyList<CtnResidual> Residuals,
    IReadOnlyList<CtnLoss> Losses, int LevelsConsidered, int MajorCount, int MinorCount,
    int VertexTouchIgnored, int PlateausSeparated, int SegmentsStitched, int Components,
    bool SharedEdgeTopology, bool NoForcedVertexSegments, bool NoHoleCrossing,
    bool DisplaySmoothingSeparate, bool TerrainUnchanged, string CommitState,
    string Manifest, string Provenance, string Receipt);

public static class ContourEngine
{
    public static CtnResult Run(CtnRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var contours = new List<CtnPolyline>();
        var plateaus = new List<CtnPlateauReport>();
        var residuals = new List<CtnResidual>();
        var losses = new List<CtnLoss>();
        var verts = req.Vertices ?? new List<CtnVertex>();
        var faces = req.Faces ?? new List<CtnFace>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: terrain revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (!(req.Interval > 0)) errors.Add("INTERVAL_INVALID: 등고 간격이 0 이하.");
        if (req.MajorRatio < 1) errors.Add("MAJOR_RATIO_INVALID: 주곡선 비율이 1 미만.");
        if (req.PlateauPolicy == null) errors.Add("PLATEAU_POLICY_UNSPECIFIED: 평탄면/일치 변 정책 미명시.");
        if (!(req.Tolerance > 0)) errors.Add("TOLERANCE_UNSPECIFIED: 공차 미명시.");
        if (verts.Count < 3 || faces.Count == 0) errors.Add("TERRAIN_UNRESOLVED: 지표면 vertex/face 미확보.");
        if (errors.Count > 0) return Refused(errors);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        double zMin = verts.Min(v => v.Z), zMax = verts.Max(v => v.Z);

        var levels = new List<(int Index, double Level)>();
        for (int k = 0; ; k++)
        {
            double lv = req.BaseElevation + k * req.Interval;
            if (lv > zMax + eps) break;
            if (k > 100000) break;
            if (lv < zMin - eps) continue;
            levels.Add((k, Math.Round(lv, 9)));
        }
        if (levels.Count == 0)
            errors.Add("LEVEL_RANGE_EMPTY: 지정 기준/간격으로 생성 가능한 등고 레벨이 없음.");
        if (errors.Count > 0) return Refused(errors);

        steps.Add($"등고선생성 · 지표면 '{req.TerrainId}' rev {req.ActualRevision} · z 범위 {zMin:G6}~{zMax:G6} · 기준 {req.BaseElevation:G6} · 간격 {req.Interval:G6} · 주곡선 배수 {req.MajorRatio} · plateau {req.PlateauPolicy} · 레벨 {levels.Count}.");
        steps.Add("**TECH-CONTOUR-001** — interval/base/major ratio/plateau profile을 먼저 고정하고 raw graph를 생성.");
        steps.Add("**공유 변 교차점은 동일 위상키**(모서리 id + 레벨)로 연결 — 인접 삼각형 조각이 자동으로 이어짐.");
        steps.Add("**정점 접촉은 선분으로 강제하지 않음** · **평탄면/일치 변은 정책 후보로 분리**.");

        int vertexTouchIgnored = 0, plateausSeparated = 0, stitched = 0;
        var majorCount = 0; var minorCount = 0;

        foreach (var (idx, level) in levels)
        {
            var kind = idx % req.MajorRatio == 0 ? CtnLevelKind.MAJOR : CtnLevelKind.MINOR;
            var segs = new List<(CtnPoint A, CtnPoint B, string FaceId)>();

            foreach (var f in faces)
            {
                if (f.A >= verts.Count || f.B >= verts.Count || f.C >= verts.Count)
                {
                    errors.Add($"INVALID_GEOMETRY: face '{f.FaceId}' vertex index 범위 초과.");
                    continue;
                }
                var a = verts[f.A]; var b = verts[f.B]; var c = verts[f.C];
                double da = a.Z - level, db = b.Z - level, dc = c.Z - level;
                bool aOn = Math.Abs(da) <= req.Tolerance, bOn = Math.Abs(db) <= req.Tolerance, cOn = Math.Abs(dc) <= req.Tolerance;
                int onCount = (aOn ? 1 : 0) + (bOn ? 1 : 0) + (cOn ? 1 : 0);

                if (onCount == 3)
                {
                    plateausSeparated++;
                    if (req.PlateauPolicy == CtnPlateau.REPORT_ONLY)
                        plateaus.Add(new CtnPlateauReport("FLAT_FACE", f.FaceId, level,
                            "삼각형 전체가 등고면과 일치 — 등고선 조각 아님(정책 REPORT_ONLY)"));
                    continue;
                }
                if (onCount == 2)
                {
                    plateausSeparated++;
                    if (req.PlateauPolicy == CtnPlateau.REPORT_ONLY)
                        plateaus.Add(new CtnPlateauReport("COINCIDENT_EDGE", f.FaceId, level,
                            "변 2정점이 레벨과 일치 — 선분으로 승격하지 않고 정책 후보로 기록"));
                    continue;
                }
                if (onCount == 1)
                {
                    vertexTouchIgnored++;
                    continue;
                }

                var hits = new List<(CtnPoint P, string Key)>();
                void Edge(int i0, int i1, double d0, double d1)
                {
                    if (!(d0 * d1 < 0)) return;
                    var p0 = verts[i0]; var p1 = verts[i1];
                    double t = d0 / (d0 - d1);
                    double x = p0.X + (p1.X - p0.X) * t;
                    double y = p0.Y + (p1.Y - p0.Y) * t;
                    string key = $"E{Math.Min(i0, i1)}|{Math.Max(i0, i1)}|L{level.ToString("R", CultureInfo.InvariantCulture)}";
                    hits.Add((new CtnPoint("", x, y, level, key), key));
                }
                Edge(f.A, f.B, da, db); Edge(f.B, f.C, db, dc); Edge(f.C, f.A, dc, da);
                if (hits.Count == 2)
                {
                    stitched++;
                    segs.Add((hits[0].P, hits[1].P, f.FaceId));
                }
                else if (hits.Count == 1) vertexTouchIgnored++;
            }

            if (segs.Count == 0) continue;

            var lines = Stitch(segs);
            int comp = lines.Count;
            _ = comp;
            foreach (var line in lines)
            {
                var rawPts = line.Points
                    .Select((p, i) => new CtnPoint("L" + contours.Count.ToString(CultureInfo.InvariantCulture) + "_" + i.ToString(CultureInfo.InvariantCulture),
                        p.X, p.Y, p.Z, p.TopoKey))
                    .ToList();
                var dispPts = new List<CtnPoint>(rawPts.Count);
                for (int i = 0; i < rawPts.Count; i++)
                {
                    if (i == 0 || i == rawPts.Count - 1) { dispPts.Add(rawPts[i]); continue; }
                    double ax2 = rawPts[i - 1].X, ay2 = rawPts[i - 1].Y;
                    double bx2 = rawPts[i + 1].X, by2 = rawPts[i + 1].Y;
                    double dx2 = bx2 - ax2, dy2 = by2 - ay2;
                    double dd = dx2 * dx2 + dy2 * dy2;
                    double sx, sy;
                    if (dd <= 1e-18) { sx = rawPts[i].X; sy = rawPts[i].Y; }
                    else
                    {
                        double tt = ((rawPts[i].X - ax2) * dx2 + (rawPts[i].Y - ay2) * dy2) / dd;
                        double px2 = ax2 + tt * dx2, py2 = ay2 + tt * dy2;
                        sx = px2 + (rawPts[i].X - px2) * 0.5;
                        sy = py2 + (rawPts[i].Y - py2) * 0.5;
                    }
                    dispPts.Add(rawPts[i] with { X = sx, Y = sy });
                }
                contours.Add(new CtnPolyline("C" + contours.Count.ToString(CultureInfo.InvariantCulture),
                    level, kind, idx, rawPts, dispPts, line.Faces.Distinct().ToList()));
                if (kind == CtnLevelKind.MAJOR) majorCount++; else minorCount++;
            }
        }

        if (errors.Count > 0) return Refused(errors);

        residuals.Add(new CtnResidual("SHARED_EDGE_TOPOLOGY", "CONTOUR",
            "공유 변 교차점은 (모서리 id, 레벨) 위상키로 연결 — 인접 조각이 동일 점을 공유"));
        residuals.Add(new CtnResidual("DISPLAY_SMOOTHING_ONLY", "CONTOUR",
            "표시 형상은 중간점 평활화이며 raw 형상은 그대로 보존"));
        residuals.Add(new CtnResidual("NO_HOLE_CROSSING", "CONTOUR",
            "조각 연결은 공유 변 위상키로만 이루어져 구멍을 가로지르는 연결이 생기지 않음"));
        if (plateausSeparated > 0)
            residuals.Add(new CtnResidual("PLATEAU_SEPARATED", "CONTOUR",
                $"평탄면/일치 변 {plateausSeparated}건을 등고선에서 분리({req.PlateauPolicy})"));
        if (vertexTouchIgnored > 0)
            residuals.Add(new CtnResidual("VERTEX_TOUCH_IGNORED", "CONTOUR",
                $"정점 접촉 {vertexTouchIgnored}건은 선분으로 승격하지 않음"));

        losses.Add(new CtnLoss("TERRAIN", "TERRAIN_UNCHANGED", "지형 불변 — 등고선 파생 형상만 생성"));
        losses.Add(new CtnLoss("STYLE", "STYLE_PROJECTION_SEPARATE",
            "raw graph와 major/minor 표시 형상을 분리해 기록"));

        int totalPts = contours.Sum(c2 => c2.Raw.Count);
        steps.Add($"raw 등고선 {contours.Count}(주 {majorCount}/간 {minorCount}) · 점 {totalPts} · 조각 {stitched} · plateau 분리 {plateausSeparated} · 정점접촉 무시 {vertexTouchIgnored}.");
        steps.Add("**major/minor style projection** — 레벨 index 기준으로 주곡선/간곡선을 구분하고 ChangeSet/receipt로 남김.");

        string commitState = req.DrawConsented && contours.Count > 0
            ? "NOT_APPLIED(contour draw plan; host draw pending)" : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-039 등고선생성 PROVENANCE]");
        prov.AppendLine("shared_edge_crossing_same_topo_key=TRUE");
        prov.AppendLine("vertex_touch_not_forced_into_segment=TRUE");
        prov.AppendLine("plateau_and_coincident_edges_separated_by_policy=TRUE");
        prov.AppendLine("no_hole_crossing_bridging=TRUE");
        prov.AppendLine("display_smoothing_presentation_only=TRUE");
        prov.AppendLine("raw_and_display_separated=TRUE");
        prov.AppendLine("terrain_unchanged=TRUE");
        prov.AppendLine("write_scope=CONTOUR_DERIVED_GEOMETRY_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-CONTOUR-001|TECH-TIN-001|A05-T03|G03-T02|G03-T04|TER-T01");

        var manifest = "[CONTOUR MANIFEST]\nterrain=" + req.TerrainId + "@" + req.ActualRevision +
            "\nbase=" + req.BaseElevation.ToString("G9", CultureInfo.InvariantCulture) +
            "\ninterval=" + req.Interval.ToString("G9", CultureInfo.InvariantCulture) +
            "\nmajor_ratio=" + req.MajorRatio + "\nplateau_policy=" + req.PlateauPolicy +
            "\nlevels=" + levels.Count +
            "\nlevels_list=" + string.Join(",", levels.Select(l => l.Level.ToString("G9", CultureInfo.InvariantCulture))) +
            "\ncontours=" + contours.Count + "\nmajor=" + majorCount + "\nminor=" + minorCount +
            "\nsegments=" + stitched + "\nplateaus_separated=" + plateausSeparated +
            "\nvertex_touch_ignored=" + vertexTouchIgnored +
            "\nraw_points=" + totalPts +
            "\ncommit_state=" + commitState;

        var receipt = "[G-039 등고선생성 RECEIPT]\ncontours=" + contours.Count +
            "\nmajor=" + majorCount + "\nminor=" + minorCount +
            "\nsegments=" + stitched +
            "\nterrain_modified=FALSE" +
            "\nwrite_scope=CONTOUR_DERIVED_GEOMETRY_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_CONTOURS_AND_REMOVE_BY_RECEIPT";

        return new CtnResult(steps, errors, contours, plateaus, residuals, losses, levels.Count,
            majorCount, minorCount, vertexTouchIgnored, plateausSeparated, stitched, contours.Count,
            true, true, true, true, true, commitState, manifest, prov.ToString(), receipt);
    }

    private static List<(List<CtnPoint> Points, List<string> Faces)> Stitch(
        List<(CtnPoint A, CtnPoint B, string FaceId)> segs)
    {
        var remaining = new List<(CtnPoint A, CtnPoint B, string FaceId)>(segs);
        var result = new List<(List<CtnPoint>, List<string>)>();

        while (remaining.Count > 0)
        {
            var first = remaining[0];
            remaining.RemoveAt(0);
            var pts = new List<CtnPoint> { first.A, first.B };
            var fs = new List<string> { first.FaceId };

            bool grew = true;
            while (grew)
            {
                grew = false;
                for (int i = 0; i < remaining.Count; i++)
                {
                    var s = remaining[i];
                    string head = pts[0].TopoKey, tail = pts[pts.Count - 1].TopoKey;
                    if (s.A.TopoKey == tail) { pts.Add(s.B); fs.Add(s.FaceId); remaining.RemoveAt(i); grew = true; break; }
                    if (s.B.TopoKey == tail) { pts.Add(s.A); fs.Add(s.FaceId); remaining.RemoveAt(i); grew = true; break; }
                    if (s.B.TopoKey == head) { pts.Insert(0, s.A); fs.Add(s.FaceId); remaining.RemoveAt(i); grew = true; break; }
                    if (s.A.TopoKey == head) { pts.Insert(0, s.B); fs.Add(s.FaceId); remaining.RemoveAt(i); grew = true; break; }
                }
            }
            result.Add((pts, fs));
        }
        return result;
    }

    private static CtnResult Refused(List<string> errors) =>
        new(new List<string>(), errors, new List<CtnPolyline>(), new List<CtnPlateauReport>(),
            new List<CtnResidual>(), new List<CtnLoss>(), 0, 0, 0, 0, 0, 0, 0,
            true, true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}