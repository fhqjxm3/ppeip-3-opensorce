using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum ElaProfile { CELL_CONSTANT, TIN_AFFINE }

public sealed record ElaTri(string FaceId, double X0, double Y0, double Z0,
    double X1, double Y1, double Z1, double X2, double Y2, double Z2);
public sealed record ElaClassArea(string ClassId, double Lower, double Upper, double Area, string Legend);
public sealed record ElaLegend(string ClassId, string Label);
public sealed record ElaResidual(string Kind, string Target, string Detail);
public sealed record ElaLoss(string Target, string Kind, string Detail);

public sealed record ElaRequest(
    string TerrainId, string ExpectedRevision, string ActualRevision,
    ElaProfile? Profile, IReadOnlyList<SlpCell> Cells, IReadOnlyList<ElaTri> Triangles,
    double SpacingX, double SpacingY, SlpRect? Roi, IReadOnlyList<SlpRect> Exclusions,
    string Crs, IReadOnlyList<double> ClassBoundaries, bool DrawConsented, double Epsilon);

public sealed record ElaResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, ElaProfile ProfileUsed,
    double RoiArea, double ExcludedArea, double ValidArea, double OutsideArea, double NodataArea,
    double MeanZ, double MinZ, double MaxZ, double VolumeAboveDatum,
    bool MeanIsCellSampleNotContinuous, bool AreaWeighted, string DenominatorNote,
    IReadOnlyList<ElaClassArea> ClassAreas, IReadOnlyList<ElaLegend> Legend,
    IReadOnlyList<ElaResidual> Residuals, IReadOnlyList<ElaLoss> Losses,
    bool ProfilesSeparated, bool NodataVsOutsideSeparate, bool ClassBoundariesDeclared,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class ElevationAnalysisEngine
{
    public static ElaResult Run(ElaRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var residuals = new List<ElaResidual>();
        var losses = new List<ElaLoss>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: terrain revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (req.Profile == null) errors.Add("ELEVATION_PROFILE_UNSPECIFIED: CELL_CONSTANT/TIN_AFFINE 프로필 미명시.");
        if (req.Roi == null || Math.Abs(req.Roi.X1 - req.Roi.X0) <= 1e-12 || Math.Abs(req.Roi.Y1 - req.Roi.Y0) <= 1e-12)
            errors.Add("ROI_UNRESOLVED: 분석 구역선(ROI) 미확보 또는 면적 0.");
        if (string.IsNullOrWhiteSpace(req.Crs)) errors.Add("CRS_UNRESOLVED: metric CRS 미확인.");
        IReadOnlyList<double> bounds = req.ClassBoundaries ?? new List<double>();
        if (bounds.Count == 0) errors.Add("CLASS_BOUNDARIES_UNSPECIFIED: 등급 경계 미명시.");
        for (int i = 1; i < bounds.Count; i++)
            if (!(bounds[i] > bounds[i - 1])) { errors.Add("CLASS_BOUNDARIES_INVALID: 등급 경계가 오름차순이 아님."); break; }
        if (req.Profile == ElaProfile.CELL_CONSTANT && (req.Cells == null || req.Cells.Count == 0))
            errors.Add("UNSUPPORTED: CELL_CONSTANT 프로필에 격자 셀 없음.");
        if (req.Profile == ElaProfile.TIN_AFFINE && (req.Triangles == null || req.Triangles.Count == 0))
            errors.Add("UNSUPPORTED: TIN_AFFINE 프로필에 삼각형 없음.");
        if (errors.Count > 0) return Refused(errors);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        var roi = req.Roi!;
        var exclusions = req.Exclusions ?? new List<SlpRect>();
        bool cellProfile = req.Profile == ElaProfile.CELL_CONSTANT;

        steps.Add($"표고분석 · '{req.TerrainId}' rev {req.ActualRevision} · 프로필 {req.Profile} · ROI ({roi.X0:G6},{roi.Y0:G6})-({roi.X1:G6},{roi.Y1:G6}) · 제외 {exclusions.Count} · 경계 [{string.Join(",", bounds.Select(b => b.ToString("G9", CultureInfo.InvariantCulture)))}] · CRS {req.Crs}.");
        steps.Add("**qualified grid/ROI/exclusion → CELL_CONSTANT 또는 TIN_AFFINE 프로필 분리** — 표본 대표값과 연속면 적분을 섞지 않음.");
        steps.Add("**clip fragments** — TIN은 ROI/제외로 잘린 다각형만 적분하고, 잘린 다각형 평균은 **중심점 표고**(면적 가중).");

        double validArea = 0, excludedArea = 0, outsideArea = 0, nodataArea = 0;
        double weighted = 0, minZ = double.PositiveInfinity, maxZ = double.NegativeInfinity;
        var classAcc = new double[bounds.Count + 1];

        if (cellProfile)
        {
            double cellArea = req.SpacingX * req.SpacingY;
            foreach (var c in req.Cells!)
            {
                double x0 = c.X - req.SpacingX / 2.0, x1 = c.X + req.SpacingX / 2.0;
                double y0 = c.Y - req.SpacingY / 2.0, y1 = c.Y + req.SpacingY / 2.0;
                double inRoi = RectOverlap(x0, y0, x1, y1, roi);
                if (inRoi <= eps) { outsideArea += cellArea; continue; }
                double ex = UnionOverlap(x0, y0, x1, y1, exclusions);
                excludedArea += ex;
                double eff = Math.Max(0, inRoi - ex);
                if (eff <= eps) continue;
                if (!c.Valid) { nodataArea += eff; continue; }
                validArea += eff;
                weighted += eff * c.Z;
                minZ = Math.Min(minZ, c.Z);
                maxZ = Math.Max(maxZ, c.Z);
                int ci = ClassIndex(c.Z, bounds);
                classAcc[ci] += eff;
            }
        }
        else
        {
            foreach (var t in req.Triangles!)
            {
                var poly = new List<(double X, double Y)> { (t.X0, t.Y0), (t.X1, t.Y1), (t.X2, t.Y2) };
                double area0 = PolyArea(poly);
                if (area0 <= eps) continue;
                double inRoi = PolyArea(ClipRect(poly, roi));
                if (inRoi <= eps) { outsideArea += area0; continue; }

                var pieces = new List<List<(double X, double Y)>> { ClipRect(poly, roi) };
                foreach (var ex in exclusions)
                {
                    var next = new List<List<(double X, double Y)>>();
                    foreach (var piece in pieces) next.AddRange(PolyMinusRect(piece, ex));
                    pieces = next;
                }
                double kept = pieces.Sum(PolyArea);
                excludedArea += Math.Max(0, inRoi - kept);

                foreach (var piece in pieces)
                {
                    double pa = PolyArea(piece);
                    if (pa <= eps) continue;
                    var (cx, cy) = Centroid(piece);
                    double zc = AffineZ(t, cx, cy);
                    validArea += pa;
                    weighted += pa * zc;
                    foreach (var v in piece)
                    {
                        minZ = Math.Min(minZ, AffineZ(t, v.X, v.Y));
                        maxZ = Math.Max(maxZ, AffineZ(t, v.X, v.Y));
                    }
                    for (int i = 0; i <= bounds.Count; i++)
                    {
                        var q = piece;
                        if (i > 0) q = ClipLinear(q, (x, y) => AffineZ(t, x, y) - bounds[i - 1]);
                        if (i < bounds.Count) q = ClipLinear(q, (x, y) => bounds[i] - AffineZ(t, x, y));
                        if (q.Count >= 3) classAcc[i] += PolyArea(q);
                    }
                }
            }
        }

        bool nullStats = validArea <= eps;
        if (nullStats)
            residuals.Add(new ElaResidual("VALID_AREA_ZERO", "ELEVATION", "유효 면적 0 — 표고 통계 NULL(0 대체 금지)"));

        double meanZ = nullStats ? 0 : weighted / validArea;
        if (nullStats) { minZ = 0; maxZ = 0; }

        var classAreas = new List<ElaClassArea>();
        var legend = new List<ElaLegend>();
        for (int i = 0; i <= bounds.Count; i++)
        {
            double lo = i == 0 ? double.NegativeInfinity : bounds[i - 1];
            double hi = i == bounds.Count ? double.PositiveInfinity : bounds[i];
            string cid = "E" + i.ToString(CultureInfo.InvariantCulture);
            string label = i == 0 ? $"{hi.ToString("G9", CultureInfo.InvariantCulture)} 미만"
                : i == bounds.Count ? $"{lo.ToString("G9", CultureInfo.InvariantCulture)} 이상"
                : $"{lo.ToString("G9", CultureInfo.InvariantCulture)}~{hi.ToString("G9", CultureInfo.InvariantCulture)}";
            classAreas.Add(new ElaClassArea(cid, double.IsNegativeInfinity(lo) ? double.MinValue : lo,
                double.IsPositiveInfinity(hi) ? double.MaxValue : hi, Math.Round(classAcc[i], 9), label));
            legend.Add(new ElaLegend(cid, label));
        }

        residuals.Add(new ElaResidual("PROFILE_SEPARATED", "ELEVATION",
            cellProfile
                ? "CELL_CONSTANT — 셀 상수 표본 대표값(연속면 적분으로 표기하지 않음)"
                : "TIN_AFFINE — 잘린 다각형 중심점 표고로 면적 가중 적분"));
        residuals.Add(new ElaResidual("NODATA_VS_OUTSIDE", "ELEVATION",
            $"내부 결측 {nodataArea.ToString("G9", CultureInfo.InvariantCulture)} · ROI 밖 {outsideArea.ToString("G9", CultureInfo.InvariantCulture)} — 구분 보고"));
        residuals.Add(new ElaResidual("DENOMINATOR", "ELEVATION",
            $"분모 = 유효면적 {validArea.ToString("G9", CultureInfo.InvariantCulture)}(제외/결측/밖 제외)"));

        if (cellProfile)
            losses.Add(new ElaLoss("MEAN", "CELL_SAMPLE_REPRESENTATIVE",
                "격자 셀 상수 평균은 표본 대표값 — 연속면 면적평균으로 표시 금지"));
        losses.Add(new ElaLoss("TERRAIN", "SOURCE_UNCHANGED", "원본 지형 불변 — 통계/분석 그룹만"));

        steps.Add($"유효면적 {validArea.ToString("G9", CultureInfo.InvariantCulture)} · 제외 {excludedArea.ToString("G9", CultureInfo.InvariantCulture)} · 결측 {nodataArea.ToString("G9", CultureInfo.InvariantCulture)} · ROI밖 {outsideArea.ToString("G9", CultureInfo.InvariantCulture)}.");
        steps.Add($"표고 평균 {(nullStats ? "NULL" : meanZ.ToString("G9", CultureInfo.InvariantCulture))} · 최소 {(nullStats ? "NULL" : minZ.ToString("G9", CultureInfo.InvariantCulture))} · 최대 {(nullStats ? "NULL" : maxZ.ToString("G9", CultureInfo.InvariantCulture))} · 등급 {classAreas.Count}개.");
        steps.Add("**source validity vs coverage → legend** 매핑 후 표시 그룹만 생성.");

        string commitState = req.DrawConsented && !nullStats
            ? "NOT_APPLIED(elevation analysis draw plan; host draw pending)" : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-041 표고분석 PROVENANCE]");
        prov.AppendLine("grid_cell_sample_and_continuous_surface_profiles_separated=TRUE");
        prov.AppendLine("tin_affine_clipped_polygon_mean_uses_centroid_area_weighted=TRUE");
        prov.AppendLine("sampled_grid_mean_never_reported_as_continuous_area_mean=TRUE");
        prov.AppendLine("class_boundaries_and_denominator_declared=TRUE");
        prov.AppendLine("nodata_and_outside_distinct=TRUE");
        prov.AppendLine("terrain_unmodified=TRUE");
        prov.AppendLine("write_scope=ELEVATION_STATISTICS_AND_ANALYSIS_GROUP_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-DEM-001|TECH-TIN-001|A05-T01|A05-T02|TER-T05");

        var manifest = "[ELEVATION MANIFEST]\nterrain=" + req.TerrainId + "@" + req.ActualRevision +
            "\nprofile=" + req.Profile + "\ncrs=" + req.Crs +
            "\nclass_boundaries=" + string.Join(",", bounds.Select(b => b.ToString("G9", CultureInfo.InvariantCulture))) +
            "\nroi_area=" + RoiRectArea(roi).ToString("G9", CultureInfo.InvariantCulture) +
            "\nexcluded_area=" + excludedArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\nvalid_area=" + validArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\nnodata_area=" + nodataArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\noutside_area=" + outsideArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\nmean_z=" + (nullStats ? "NULL" : meanZ.ToString("G9", CultureInfo.InvariantCulture)) +
            "\nmin_z=" + (nullStats ? "NULL" : minZ.ToString("G9", CultureInfo.InvariantCulture)) +
            "\nmax_z=" + (nullStats ? "NULL" : maxZ.ToString("G9", CultureInfo.InvariantCulture)) +
            "\nmean_is_cell_sample=" + cellProfile +
            "\nclasses=" + string.Join(";", classAreas.Select(c => c.ClassId + ":" + c.Area.ToString("G9", CultureInfo.InvariantCulture))) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-041 표고분석 RECEIPT]\nprofile=" + req.Profile +
            "\nvalid_area=" + validArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\nexcluded_area=" + excludedArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\nnodata_area=" + nodataArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\noutside_area=" + outsideArea.ToString("G9", CultureInfo.InvariantCulture) +
            "\nmean_z=" + (nullStats ? "NULL" : meanZ.ToString("G9", CultureInfo.InvariantCulture)) +
            "\nterrain_modified=FALSE" +
            "\nwrite_scope=ELEVATION_STATISTICS_AND_ANALYSIS_GROUP_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_ANALYSIS_GROUP_AND_REMOVE_BY_RECEIPT";

        return new ElaResult(steps, errors, req.Profile!.Value,
            Math.Round(RoiRectArea(roi), 9), Math.Round(excludedArea, 9), Math.Round(validArea, 9),
            Math.Round(outsideArea, 9), Math.Round(nodataArea, 9),
            nullStats ? 0 : Math.Round(meanZ, 9), nullStats ? 0 : Math.Round(minZ, 9),
            nullStats ? 0 : Math.Round(maxZ, 9), nullStats ? 0 : Math.Round(weighted, 9),
            cellProfile, !cellProfile, $"유효면적 {validArea.ToString("G9", CultureInfo.InvariantCulture)}",
            classAreas, legend, residuals, losses, true, true, true,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static int ClassIndex(double z, IReadOnlyList<double> bounds)
    {
        for (int i = 0; i < bounds.Count; i++) if (z < bounds[i]) return i;
        return bounds.Count;
    }

    private static double RoiRectArea(SlpRect r) => Math.Abs((r.X1 - r.X0) * (r.Y1 - r.Y0));

    private static double RectOverlap(double x0, double y0, double x1, double y1, SlpRect r)
    {
        double ix0 = Math.Max(x0, Math.Min(r.X0, r.X1)), ix1 = Math.Min(x1, Math.Max(r.X0, r.X1));
        double iy0 = Math.Max(y0, Math.Min(r.Y0, r.Y1)), iy1 = Math.Min(y1, Math.Max(r.Y0, r.Y1));
        if (ix1 <= ix0 || iy1 <= iy0) return 0;
        return (ix1 - ix0) * (iy1 - iy0);
    }

    private static double UnionOverlap(double x0, double y0, double x1, double y1, IReadOnlyList<SlpRect> rects)
    {
        var xs = new List<double> { x0, x1 };
        var clipped = new List<(double X0, double Y0, double X1, double Y1)>();
        foreach (var r in rects)
        {
            double rx0 = Math.Max(x0, Math.Min(r.X0, r.X1)), rx1 = Math.Min(x1, Math.Max(r.X0, r.X1));
            double ry0 = Math.Max(y0, Math.Min(r.Y0, r.Y1)), ry1 = Math.Min(y1, Math.Max(r.Y0, r.Y1));
            if (rx1 <= rx0 || ry1 <= ry0) continue;
            clipped.Add((rx0, ry0, rx1, ry1)); xs.Add(rx0); xs.Add(rx1);
        }
        if (clipped.Count == 0) return 0;
        xs.Sort();
        double total = 0;
        for (int i = 0; i + 1 < xs.Count; i++)
        {
            double xa = xs[i], xb = xs[i + 1];
            if (xb - xa <= 1e-12) continue;
            double xm = (xa + xb) / 2.0;
            var ys = new List<(double A, double B)>();
            foreach (var c in clipped) if (xm > c.X0 && xm < c.X1) ys.Add((c.Y0, c.Y1));
            if (ys.Count == 0) continue;
            ys.Sort((p, q) => p.A.CompareTo(q.A));
            double merged = 0, ca = ys[0].A, cb = ys[0].B;
            for (int k = 1; k < ys.Count; k++)
            {
                if (ys[k].A <= cb) cb = Math.Max(cb, ys[k].B);
                else { merged += cb - ca; ca = ys[k].A; cb = ys[k].B; }
            }
            merged += cb - ca;
            total += (xb - xa) * merged;
        }
        return total;
    }

    private static double PolyArea(List<(double X, double Y)> p)
    {
        if (p.Count < 3) return 0;
        double a = 0;
        for (int i = 0; i < p.Count; i++)
        {
            var q = p[i]; var r = p[(i + 1) % p.Count];
            a += q.X * r.Y - r.X * q.Y;
        }
        return Math.Abs(a) / 2.0;
    }

    private static (double X, double Y) Centroid(List<(double X, double Y)> p)
    {
        double a = 0, cx = 0, cy = 0;
        for (int i = 0; i < p.Count; i++)
        {
            var q = p[i]; var r = p[(i + 1) % p.Count];
            double cross = q.X * r.Y - r.X * q.Y;
            a += cross; cx += (q.X + r.X) * cross; cy += (q.Y + r.Y) * cross;
        }
        if (Math.Abs(a) <= 1e-15)
        {
            double sx = p.Average(v => v.X), sy = p.Average(v => v.Y);
            return (sx, sy);
        }
        a /= 2.0;
        return (cx / (6.0 * a), cy / (6.0 * a));
    }

    private static List<(double X, double Y)> ClipRect(List<(double X, double Y)> poly, SlpRect r)
    {
        double x0 = Math.Min(r.X0, r.X1), x1 = Math.Max(r.X0, r.X1);
        double y0 = Math.Min(r.Y0, r.Y1), y1 = Math.Max(r.Y0, r.Y1);
        var p = ClipLinear(poly, (x, y) => x - x0);
        p = ClipLinear(p, (x, y) => x1 - x);
        p = ClipLinear(p, (x, y) => y - y0);
        p = ClipLinear(p, (x, y) => y1 - y);
        return p;
    }

    private static List<List<(double X, double Y)>> PolyMinusRect(List<(double X, double Y)> poly, SlpRect r)
    {
        double x0 = Math.Min(r.X0, r.X1), x1 = Math.Max(r.X0, r.X1);
        double y0 = Math.Min(r.Y0, r.Y1), y1 = Math.Max(r.Y0, r.Y1);
        var result = new List<List<(double X, double Y)>>();
        var left = ClipLinear(poly, (x, y) => x0 - x);
        var rightPart = ClipLinear(poly, (x, y) => x - x1);
        var mid = ClipLinear(ClipLinear(poly, (x, y) => x - x0), (x, y) => x1 - x);
        var bottom = ClipLinear(mid, (x, y) => y0 - y);
        var top = ClipLinear(mid, (x, y) => y - y1);
        foreach (var q in new[] { left, rightPart, bottom, top })
            if (q.Count >= 3 && PolyArea(q) > 1e-12) result.Add(q);
        return result;
    }

    private static List<(double X, double Y)> ClipLinear(List<(double X, double Y)> poly,
        Func<double, double, double> f)
    {
        var outp = new List<(double X, double Y)>();
        if (poly.Count == 0) return outp;
        for (int i = 0; i < poly.Count; i++)
        {
            var cur = poly[i]; var nxt = poly[(i + 1) % poly.Count];
            double fc = f(cur.X, cur.Y), fn = f(nxt.X, nxt.Y);
            bool inCur = fc >= 0, inNxt = fn >= 0;
            if (inCur) outp.Add(cur);
            if (inCur != inNxt && Math.Abs(fc - fn) > 1e-15)
            {
                double t = fc / (fc - fn);
                outp.Add((cur.X + (nxt.X - cur.X) * t, cur.Y + (nxt.Y - cur.Y) * t));
            }
        }
        var clean = new List<(double X, double Y)>();
        foreach (var p in outp)
            if (clean.Count == 0 || Math.Abs(clean[clean.Count - 1].X - p.X) > 1e-12
                || Math.Abs(clean[clean.Count - 1].Y - p.Y) > 1e-12) clean.Add(p);
        return clean;
    }

    private static double AffineZ(ElaTri t, double x, double y)
    {
        double d = (t.X1 - t.X0) * (t.Y2 - t.Y0) - (t.X2 - t.X0) * (t.Y1 - t.Y0);
        if (Math.Abs(d) <= 1e-15) return t.Z0;
        double w0 = ((t.Y1 - t.Y2) * (x - t.X2) + (t.X2 - t.X1) * (y - t.Y2)) / d;
        double w1 = ((t.Y2 - t.Y0) * (x - t.X2) + (t.X0 - t.X2) * (y - t.Y2)) / d;
        double w2 = 1 - w0 - w1;
        return w0 * t.Z0 + w1 * t.Z1 + w2 * t.Z2;
    }

    private static ElaResult Refused(List<string> errors) =>
        new(new List<string>(), errors, ElaProfile.CELL_CONSTANT, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            false, false, "", new List<ElaClassArea>(), new List<ElaLegend>(),
            new List<ElaResidual>(), new List<ElaLoss>(), true, true, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}