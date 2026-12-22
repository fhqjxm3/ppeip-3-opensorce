using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum CdrSegKind { LINE, ARC }
public enum CdrSplitPolicy { MAX_SEGMENTS, FIXED_COUNT }

public sealed record CdrSegment(int Index, CdrSegKind Kind, double Bulge);
public sealed record CdrVertex(string VertexId, double X, double Y, double? SourceZ);
public sealed record CdrPoint(string PointId, double X, double Y, double Z, int SegIndex, double Param);
public sealed record CdrPiece(string PieceId, IReadOnlyList<CdrPoint> Points, string Detail);
public sealed record CdrParamMap(string OutputPoint, int SegIndex, double Param, string Detail);
public sealed record CdrResidual(string Kind, string Target, string Detail);
public sealed record CdrLoss(string Target, string Kind, string Detail);

public sealed record CdrRequest(
    string ObjectId, string ExpectedTerrainRevision, string ActualTerrainRevision,
    IReadOnlyList<CdrVertex> Vertices, IReadOnlyList<CdrSegment> Segments,
    IReadOnlyList<DrpTerrainVertex> TerrainVertices, IReadOnlyList<DrpTerrainFace> TerrainFaces,
    DrpZMode? ZMode, double Offset, CdrSplitPolicy? SplitPolicy,
    double ChordTolerance, int MaxSegments, bool CreateConsented, double Epsilon);

public sealed record CdrResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<CdrPiece> Pieces,
    IReadOnlyList<CdrParamMap> ParamMap, IReadOnlyList<CdrResidual> Residuals, IReadOnlyList<CdrLoss> Losses,
    int ArcSegments, int ChordCount, double ChordHorizontalError, double TerrainZError,
    bool AccuracyClaimed, bool ErrorsSeparated, bool ProjectionShared, int Gaps,
    bool SourcePreserved, string CommitState, string Manifest, string Provenance, string Receipt);

public static class CurveDrapeEngine
{
    public static CdrResult Run(CdrRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var pieces = new List<CdrPiece>();
        var map = new List<CdrParamMap>();
        var residuals = new List<CdrResidual>();
        var losses = new List<CdrLoss>();
        var vs = req.Vertices ?? new List<CdrVertex>();
        var segs = req.Segments ?? new List<CdrSegment>();
        var tv = req.TerrainVertices ?? new List<DrpTerrainVertex>();
        var tf = req.TerrainFaces ?? new List<DrpTerrainFace>();

        if (string.IsNullOrWhiteSpace(req.ExpectedTerrainRevision) || req.ActualTerrainRevision != req.ExpectedTerrainRevision)
            errors.Add($"STALE: terrain revision '{req.ActualTerrainRevision}' ≠ '{req.ExpectedTerrainRevision}'.");
        if (req.ZMode == null) errors.Add("Z_REPLACEMENT_MODE_UNSPECIFIED: replace/preserve/offset 미명시.");
        if (req.SplitPolicy == null) errors.Add("SPLIT_POLICY_UNSPECIFIED: 분할 정책 미명시.");
        if (!(req.ChordTolerance > 0)) errors.Add("CHORD_TOLERANCE_UNSPECIFIED: 원호 근사 오차 예산 미명시.");
        if (req.MaxSegments < 1) errors.Add("SEGMENT_LIMIT_INVALID: 최대 세그먼트 한도가 1 미만.");
        if (tv.Count < 3 || tf.Count == 0) errors.Add("TERRAIN_UNRESOLVED: 지형 vertex/face 미확보.");
        if (vs.Count < 2 || segs.Count == 0) errors.Add("UNSUPPORTED: 대상 curve 부족.");
        if (errors.Count > 0) return Refused(errors);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        int arcCount = segs.Count(s => s.Kind == CdrSegKind.ARC);
        steps.Add($"Curve지표면고정 · '{req.ObjectId}' rev {req.ActualTerrainRevision} · vertex {vs.Count} · segment {segs.Count}(호 {arcCount}) · chord 허용오차 {req.ChordTolerance:G6} · 최대 세그먼트 {req.MaxSegments} · mode {req.ZMode}.");
        steps.Add("**curve parameter와 error budget을 먼저 고정** — 호는 chord 분할 수로, 직선은 길이로 분할.");
        steps.Add("**TECH-DRAPE-001 투영(G-032 projection 공유)** — 원호 수평 근사오차와 지형 Z오차를 따로 측정.");

        int chords = 0, gaps = 0;
        bool limitReached = false;
        double chordErr = 0, zErr = 0;
        var current = new List<CdrPoint>();
        string prevLastId = "";

        foreach (var seg in segs.OrderBy(s => s.Index))
        {
            if (seg.Index < 0 || seg.Index + 1 >= vs.Count)
            {
                errors.Add($"INVALID_GEOMETRY: segment {seg.Index} 인덱스 범위 초과.");
                continue;
            }
            var a = vs[seg.Index]; var b = vs[seg.Index + 1];
            double chord = Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
            if (chord <= eps) continue;

            var samples = new List<(double X, double Y, double Param)>();
            if (seg.Kind == CdrSegKind.LINE)
            {
                int n = Math.Max(1, Math.Min(req.MaxSegments,
                    (int)Math.Ceiling(chord / Math.Max(req.ChordTolerance, 1e-6))));
                for (int k = 0; k <= n; k++)
                {
                    double t = (double)k / n;
                    samples.Add((a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, t));
                }
                chords += n;
            }
            else
            {
                double theta = 4.0 * Math.Atan(seg.Bulge);
                if (Math.Abs(theta) <= 1e-12)
                {
                    errors.Add($"INVALID_GEOMETRY: segment {seg.Index} 호의 bulge가 0.");
                    continue;
                }
                double ux0 = (b.X - a.X) / chord, uy0 = (b.Y - a.Y) / chord;
                double mx0 = (a.X + b.X) / 2.0, my0 = (a.Y + b.Y) / 2.0;
                double sag = Math.Abs(seg.Bulge) * chord / 2.0;
                double lex = -uy0, ley = ux0;
                double sgn = Math.Sign(seg.Bulge);
                double apexX = mx0 + lex * sag * sgn, apexY = my0 + ley * sag * sgn;

                double ax = a.X, ay = a.Y, bx = b.X, by = b.Y;
                double d = 2.0 * (ax * (by - apexY) + bx * (apexY - ay) + apexX * (ay - by));
                if (Math.Abs(d) <= 1e-15)
                {
                    errors.Add($"INVALID_GEOMETRY: segment {seg.Index} 호 외심 계산 불가.");
                    continue;
                }
                double a2 = ax * ax + ay * ay, b2 = bx * bx + by * by, c2 = apexX * apexX + apexY * apexY;
                double cx = (a2 * (by - apexY) + b2 * (apexY - ay) + c2 * (ay - by)) / d;
                double cy = (a2 * (apexX - bx) + b2 * (ax - apexX) + c2 * (bx - ax)) / d;
                double radius = Math.Sqrt((ax - cx) * (ax - cx) + (ay - cy) * (ay - cy));
                if (radius <= 1e-12)
                {
                    errors.Add($"INVALID_GEOMETRY: segment {seg.Index} 호 반지름 0.");
                    continue;
                }

                double a0 = Math.Atan2(ay - cy, ax - cx);
                double apexAng = Math.Atan2(apexY - cy, apexX - cx);
                double bAng = Math.Atan2(by - cy, bx - cx);
                double sweep = Norm(apexAng - a0) + Norm(bAng - apexAng);

                int needed;
                if (radius <= req.ChordTolerance) needed = 1;
                else
                {
                    double ratio = 1.0 - req.ChordTolerance / radius;
                    double stepAngle = 2.0 * Math.Acos(Math.Min(1.0, Math.Max(-1.0, ratio)));
                    needed = stepAngle <= 1e-12 ? req.MaxSegments
                        : (int)Math.Ceiling(Math.Abs(sweep) / stepAngle);
                }
                needed = Math.Max(1, needed);
                bool clamped = needed > req.MaxSegments;
                if (clamped) limitReached = true;
                int n = Math.Min(needed, req.MaxSegments);
                chords += n;
                for (int k = 0; k <= n; k++)
                {
                    double ang = a0 + sweep * k / n;
                    samples.Add((cx + radius * Math.Cos(ang), cy + radius * Math.Sin(ang), (double)k / n));
                }
                double chordHorizontal = radius * (1.0 - Math.Cos(Math.Abs(sweep) / (2.0 * n)));
                chordErr = Math.Max(chordErr, chordHorizontal);
                if (clamped)
                    losses.Add(new CdrLoss($"SEG{seg.Index}", "SEGMENT_LIMIT_REACHED",
                        $"필요 chord {needed} > 한도 {req.MaxSegments} — 정확도 충족 주장 금지(chord 오차 {chordHorizontal:G6} vs 예산 {req.ChordTolerance:G6})"));
            }

            for (int k = 0; k < samples.Count; k++)
            {
                var (x, y, par) = samples[k];
                string pid = "C" + seg.Index.ToString(CultureInfo.InvariantCulture) + "_" +
                            ((int)Math.Round(par * 1e6)).ToString(CultureInfo.InvariantCulture);
                if (current.Count > 0 && Math.Abs(current[current.Count - 1].X - x) <= eps
                    && Math.Abs(current[current.Count - 1].Y - y) <= eps) continue;

                if (!ObjectDrapeEngine.ProjectZ(x, y, tv, tf, eps, out double tz))
                {
                    gaps++;
                    if (current.Count > 0)
                    {
                        pieces.Add(new CdrPiece("Q" + pieces.Count.ToString(CultureInfo.InvariantCulture),
                            current, $"gap 이전 조각 · {current.Count}점"));
                        current = new List<CdrPoint>();
                    }
                    losses.Add(new CdrLoss(pid, "GAP_NOT_DRAPED", "지형 밖 측점 — gap 분리"));
                    continue;
                }

                double z;
                if (req.ZMode == DrpZMode.REPLACE) z = tz;
                else if (req.ZMode == DrpZMode.OFFSET) z = tz + req.Offset;
                else
                {
                    double? own = par <= eps ? a.SourceZ : par >= 1 - eps ? b.SourceZ : null;
                    if (own.HasValue) z = own.Value;
                    else if (a.SourceZ.HasValue && b.SourceZ.HasValue && par > eps && par < 1 - eps)
                        z = a.SourceZ.Value + (b.SourceZ.Value - a.SourceZ.Value) * par;
                    else z = tz;
                }

                var pt = new CdrPoint(pid, x, y, z, seg.Index, par);
                current.Add(pt);
                map.Add(new CdrParamMap(pid, seg.Index, par,
                    $"segment {seg.Index} param {par.ToString("G6", CultureInfo.InvariantCulture)}"));

                if (current.Count >= 2)
                {
                    var p0 = current[current.Count - 2]; var p1 = pt;
                    double mx = (p0.X + p1.X) / 2.0, my = (p0.Y + p1.Y) / 2.0;
                    if (ObjectDrapeEngine.ProjectZ(mx, my, tv, tf, eps, out double mz))
                        zErr = Math.Max(zErr, Math.Abs(mz - (p0.Z + p1.Z) / 2.0));
                }
            }
            _ = prevLastId;
        }

        foreach (var er in errors) {  }
        if (errors.Count > 0) return Refused(errors);

        if (current.Count > 0)
            pieces.Add(new CdrPiece("Q" + pieces.Count.ToString(CultureInfo.InvariantCulture),
                current, $"조각 · {current.Count}점"));

        bool accuracy = !limitReached && chordErr <= req.ChordTolerance + 1e-12;
        if (limitReached)
            residuals.Add(new CdrResidual("ACCURACY_NOT_CLAIMED", "CURVE",
                "최대 세그먼트 한도 도달 — chord 오차가 예산 이내여도 정확도 충족을 주장하지 않음"));
        if (arcCount > 0)
            residuals.Add(new CdrResidual("ERRORS_SEPARATED", "CURVE",
                $"원호 수평 근사오차 {chordErr.ToString("G6", CultureInfo.InvariantCulture)} · 지형 Z오차 {zErr.ToString("G6", CultureInfo.InvariantCulture)} — 별도 측정"));
        if (gaps > 0)
            residuals.Add(new CdrResidual("GAP_SEPARATED", "CURVE", $"지형 밖 측점 {gaps}건 — 조각 {pieces.Count}개"));

        int ptCount = pieces.Sum(pc => pc.Points.Count);
        steps.Add($"3D segments {pieces.Count}조각 · 점 {ptCount} · chord {chords} · 원호 수평오차 {chordErr.ToString("G6", CultureInfo.InvariantCulture)} · 지형 Z오차 {zErr.ToString("G6", CultureInfo.InvariantCulture)} · 정확도 주장 {(accuracy ? "TRUE" : "FALSE")}.");
        steps.Add("**원본 보존** — 파생 3D curve 구간과 source parameter mapping만 생성.");

        string commitState = req.CreateConsented && ptCount > 0
            ? "NOT_APPLIED(curve drape plan; host write pending)" : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-033 Curve지표면고정 PROVENANCE]");
        prov.AppendLine("projection_shared_with_g_032=TRUE");
        prov.AppendLine("curve_support_policy_independent=TRUE");
        prov.AppendLine("arc_chord_horizontal_error_separate_from_terrain_z_error=TRUE");
        prov.AppendLine("segment_limit_reached_blocks_accuracy_claim=TRUE");
        prov.AppendLine("source_object_preserved=TRUE");
        prov.AppendLine("write_scope=DERIVED_3D_CURVE_SEGMENTS_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-DRAPE-001|TECH-MESH-001|TECH-TIN-001|A05-T07|G03-T01|G03-T02|TER-T03");

        var manifest = "[CURVEDRAPE MANIFEST]\nobject=" + req.ObjectId +
            "\nterrain_rev=" + req.ActualTerrainRevision + "\nsegments=" + segs.Count +
            "\narc_segments=" + arcCount + "\nchords=" + chords +
            "\nchord_tolerance=" + req.ChordTolerance.ToString("G9", CultureInfo.InvariantCulture) +
            "\nmax_segments=" + req.MaxSegments +
            "\nchord_horizontal_error=" + chordErr.ToString("G9", CultureInfo.InvariantCulture) +
            "\nterrain_z_error=" + zErr.ToString("G9", CultureInfo.InvariantCulture) +
            "\naccuracy_claimed=" + accuracy +
            "\nz_mode=" + req.ZMode + "\nsplit_policy=" + req.SplitPolicy +
            "\npieces=" + pieces.Count + "\npoints=" + ptCount + "\ngaps=" + gaps +
            "\ncommit_state=" + commitState;

        var receipt = "[G-033 Curve지표면고정 RECEIPT]\npieces=" + pieces.Count + "\npoints=" + ptCount +
            "\nchords=" + chords +
            "\nchord_horizontal_error=" + chordErr.ToString("G9", CultureInfo.InvariantCulture) +
            "\nterrain_z_error=" + zErr.ToString("G9", CultureInfo.InvariantCulture) +
            "\naccuracy_claimed=" + accuracy +
            "\nsource_modified=FALSE" +
            "\nwrite_scope=DERIVED_3D_CURVE_SEGMENTS_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_DERIVED_CURVE_AND_REMOVE_BY_RECEIPT";

        return new CdrResult(steps, errors, pieces, map, residuals, losses, arcCount, chords,
            Math.Round(chordErr, 12), Math.Round(zErr, 12), accuracy, true, true, gaps, true,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static double Norm(double a)
    {
        while (a <= -Math.PI) a += 2 * Math.PI;
        while (a > Math.PI) a -= 2 * Math.PI;
        return a;
    }

    private static CdrResult Refused(List<string> errors) =>
        new(new List<string>(), errors, new List<CdrPiece>(), new List<CdrParamMap>(),
            new List<CdrResidual>(), new List<CdrLoss>(), 0, 0, 0, 0, false, true, true, 0, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}
