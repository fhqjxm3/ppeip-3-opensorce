using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ppiep.Core;

public enum PlanPipeService
{
    SanitarySewer,
    StormSewer,
    CombinedSewer,
    WaterSupply
}

public sealed record PlanPipeServiceStyle(
    PlanPipeService Service,
    string KoreanName,
    string ShortPrefix,
    string LayerName,
    short ColorIndex,
    string PreviewHex);

public sealed record PlanPipeCenterline(
    string Handle,
    IReadOnlyList<(double X, double Y)> Points,
    bool IsClosed = false,
    IReadOnlyList<double>? Bulges = null);

public sealed record PlanPipeWallVertex(
    double X,
    double Y,
    double Bulge = 0.0);

public sealed record PlanPipeWallPath(
    IReadOnlyList<PlanPipeWallVertex> Vertices,
    bool IsClosed = false);

public sealed record PlanPipeFlowArrow(
    double TipX,
    double TipY,
    double LeftWingX,
    double LeftWingY,
    double RightWingX,
    double RightWingY,
    double RotationRad);

public sealed record PlanPipeTJunction(
    double X,
    double Y,
    string MainHandle,
    string BranchHandle);

public sealed record PlanPipeLabel(
    double X,
    double Y,
    double RotationRad,
    string Text,
    double Height);

public sealed record PlanPipeManhole(
    double Cx,
    double Cy,
    double Radius,
    string Label,
    double CoverRadius = 0.0,
    int ManholeGrade = 0,
    string ManholeSpec = "");

public sealed record PlanPipeExistingMain(
    string Handle,
    string SourceHandle,
    IReadOnlyList<(double X, double Y)> CenterPoints,
    IReadOnlyList<double>? CenterBulges,
    bool IsClosed,
    int DiameterMm,
    PlanPipeService Service,
    string PipeMaterial = PlanPipeMetadata.DefaultPipeMaterial,
    double EffectiveWidthDrawingUnits = 0.0);

public sealed record PlanPipeExistingMainUpdate(
    string MainSourceHandle,
    PlanPipeService Service,
    int DiameterMm,
    string PipeMaterial,
    IReadOnlyList<PlanPipeWallPath> UpdatedWallPaths,
    int GapCount);

public sealed record PlanPipeGeometry(
    string SourceHandle,
    bool IsClosed,
    IReadOnlyList<(double X, double Y)> CenterPoints,
    IReadOnlyList<(double X, double Y)> LeftWall,
    IReadOnlyList<(double X, double Y)> RightWall,
    IReadOnlyList<((double X, double Y) A, (double X, double Y) B)> EndCaps,
    IReadOnlyList<PlanPipeManhole> Manholes,
    IReadOnlyList<PlanPipeLabel> Labels,
    double TotalLengthM,
    IReadOnlyList<double>? CenterBulges = null,
    IReadOnlyList<PlanPipeWallPath>? WallPaths = null,
    IReadOnlyList<PlanPipeFlowArrow>? FlowArrows = null);

public sealed record PlanPipeDrawRequest(
    IReadOnlyList<PlanPipeCenterline> Centerlines,
    PlanPipeService Service = PlanPipeService.SanitarySewer,
    int DiameterMm = 500,
    double DrawingUnitPerMeter = 1.0,
    double WidthScale = 1.0,
    bool DrawCenterline = true,
    bool DrawEndCaps = true,
    bool DrawLabels = true,
    bool DrawManholes = false,
    double LabelHeight = 0.0,
    double MiterLimit = 3.0,
    bool DrawFlowArrows = true,
    bool CleanTJunctions = true,
    string ManholePrefix = "MH-",
    int ManholeStartNumber = 1,
    string PipeMaterial = PlanPipeMetadata.DefaultPipeMaterial,
    bool UseOuterDiameter = false,
    bool IncludeMaterialInLabel = false,
    bool ReverseFlow = false,
    bool UseStandardManholeSize = true,
    IReadOnlyList<PlanPipeExistingMain>? ExistingMains = null);

public sealed record PlanPipeDrawResult(
    PlanPipeServiceStyle Style,
    int DiameterMm,
    double EffectiveWidthDrawingUnits,
    IReadOnlyList<PlanPipeGeometry> Pipes,
    double TotalLengthM,
    int SegmentCount,
    int LabelCount,
    int ManholeCount,
    IReadOnlyList<string> Errors,
    int FlowArrowCount = 0,
    IReadOnlyList<PlanPipeTJunction>? TJunctions = null,
    string PipeMaterial = PlanPipeMetadata.DefaultPipeMaterial,
    bool UsedOuterDiameter = false,
    IReadOnlyList<PlanPipeExistingMainUpdate>? ExistingMainUpdates = null);

public static class PlanPipeDrawEngine
{
    public const string CenterlineLayerName = "PPIEP_PIPE_CENTER";
    public const string LabelLayerName = "PPIEP_PIPE_LABEL";
    public const string ManholeLayerName = "PPIEP_PIPE_MH";

    private sealed class WallSeg
    {
        public (double X, double Y) From;
        public (double X, double Y) To;
        public double Bulge;
        public int CenterSegIndex;

        public WallSeg((double X, double Y) from, (double X, double Y) to, double bulge, int centerSegIndex)
        {
            From = from;
            To = to;
            Bulge = bulge;
            CenterSegIndex = centerSegIndex;
        }
    }

    private sealed class NormalizedCenterline
    {
        public string Handle = string.Empty;
        public string SourceHandle = string.Empty;
        public bool IsClosed;
        public double HalfWidth;
        public bool IsExternalMain;
        public PlanPipeService ExternalService;
        public int ExternalDiameterMm;
        public string ExternalMaterial = PlanPipeMetadata.DefaultPipeMaterial;
        public List<(double X, double Y)> Points = new();
        public List<double> Bulges = new();
        public List<WallSeg> LeftSegs = new();
        public List<WallSeg> RightSegs = new();
        public bool SuppressStartCap;
        public bool SuppressEndCap;
    }

    public static PlanPipeServiceStyle GetStyle(PlanPipeService service) => service switch
    {
        PlanPipeService.StormSewer => new(service, "우수관", "우수", "PPIEP_PIPE_STORM", 5, "#3B82F6"),
        PlanPipeService.CombinedSewer => new(service, "합류관", "합류", "PPIEP_PIPE_COMBINED", 6, "#D946EF"),
        PlanPipeService.WaterSupply => new(service, "상수관", "상수", "PPIEP_PIPE_WATER", 4, "#06B6D4"),
        _ => new(PlanPipeService.SanitarySewer, "오수관", "오수", "PPIEP_PIPE_SANITARY", 1, "#EF4444"),
    };

    public static IReadOnlyList<PlanPipeCenterline> CreateSampleCenterlines() => new[]
    {
        new PlanPipeCenterline(
            "SAMPLE_1",
            new (double X, double Y)[] { (0.0, 0.0), (60.0, 0.0), (100.0, 40.0), (160.0, 40.0) },
            IsClosed: false)
    };

    public static (bool IsArc, double Cx, double Cy, double Radius, double StartAngle, double SweepAngle) AnalyzeArc(
        (double X, double Y) a,
        (double X, double Y) b,
        double bulge)
    {
        if (double.IsNaN(bulge) || double.IsInfinity(bulge) || Math.Abs(bulge) < 1e-9)
            return (false, 0.0, 0.0, 0.0, 0.0, 0.0);

        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double chord = Math.Sqrt(dx * dx + dy * dy);
        if (chord < 1e-9 || double.IsNaN(chord) || double.IsInfinity(chord))
            return (false, 0.0, 0.0, 0.0, 0.0, 0.0);

        double clampedBulge = Math.Max(-100.0, Math.Min(100.0, bulge));
        double theta = 4.0 * Math.Atan(clampedBulge);
        double sinHalf = Math.Sin(theta * 0.5);
        if (Math.Abs(sinHalf) < 1e-9)
            return (false, 0.0, 0.0, 0.0, 0.0, 0.0);

        double radius = chord / (2.0 * Math.Abs(sinHalf));
        double mx = (a.X + b.X) * 0.5;
        double my = (a.Y + b.Y) * 0.5;
        double lx = -dy / chord;
        double ly = dx / chord;
        double d = (chord * 0.5) * (1.0 - clampedBulge * clampedBulge) / (2.0 * clampedBulge);
        double cx = mx + lx * d;
        double cy = my + ly * d;
        double startAngle = Math.Atan2(a.Y - cy, a.X - cx);
        return (true, cx, cy, radius, startAngle, theta);
    }

    public static double ComputeSegmentLength((double X, double Y) a, (double X, double Y) b, double bulge = 0.0)
    {
        var arc = AnalyzeArc(a, b, bulge);
        if (arc.IsArc)
            return arc.Radius * Math.Abs(arc.SweepAngle);
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    public static IReadOnlyList<(double X, double Y)> SampleArcPoints(
        (double X, double Y) a,
        (double X, double Y) b,
        double bulge,
        int minSteps = 12)
    {
        var arc = AnalyzeArc(a, b, bulge);
        if (!arc.IsArc)
            return new[] { a, b };

        int steps = Math.Max(minSteps, (int)Math.Ceiling(Math.Abs(arc.SweepAngle) / (Math.PI / 18.0)));
        if (steps < 2) steps = 2;
        if (steps > 180) steps = 180;

        var pts = new List<(double X, double Y)>(steps + 1) { a };
        for (int i = 1; i < steps; i++)
        {
            double ang = arc.StartAngle + arc.SweepAngle * (i / (double)steps);
            pts.Add((arc.Cx + arc.Radius * Math.Cos(ang), arc.Cy + arc.Radius * Math.Sin(ang)));
        }
        pts.Add(b);
        return pts;
    }

    public static IReadOnlyList<(double X, double Y)> ComputeParallelOffset(
        IReadOnlyList<(double X, double Y)> rawPoints,
        double signedOffset,
        bool isClosed,
        double miterLimit = 3.0)
    {
        var pts = DeduplicatePoints(rawPoints, isClosed);
        int n = pts.Count;
        if (n < 2) return Array.Empty<(double X, double Y)>();

        double limit = miterLimit >= 1.0 && !double.IsNaN(miterLimit) && !double.IsInfinity(miterLimit)
            ? miterLimit : 3.0;

        int segCount = isClosed ? n : n - 1;
        var normals = new (double X, double Y)[segCount];
        var segStart = new (double X, double Y)[segCount];
        var segEnd = new (double X, double Y)[segCount];

        for (int i = 0; i < segCount; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            double dx = b.X - a.X;
            double dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-9)
            {
                normals[i] = i > 0 ? normals[i - 1] : (0.0, 1.0);
            }
            else
            {
                normals[i] = (-dy / len, dx / len);
            }
            double ox = normals[i].X * signedOffset;
            double oy = normals[i].Y * signedOffset;
            segStart[i] = (a.X + ox, a.Y + oy);
            segEnd[i] = (b.X + ox, b.Y + oy);
        }

        var result = new List<(double X, double Y)>(segCount * 2);

        void EmitCorner(int prevSeg, int nextSeg, (double X, double Y) vertex)
        {
            var n1 = normals[prevSeg];
            var n2 = normals[nextSeg];
            double bx = n1.X + n2.X;
            double by = n1.Y + n2.Y;
            double bLen = Math.Sqrt(bx * bx + by * by);
            if (bLen > 1e-6)
            {
                bx /= bLen;
                by /= bLen;
                double dot = n1.X * bx + n1.Y * by;
                if (dot > 1e-4 && (1.0 / dot) <= limit)
                {
                    double scale = signedOffset / dot;
                    result.Add((vertex.X + bx * scale, vertex.Y + by * scale));
                    return;
                }
            }
            result.Add(segEnd[prevSeg]);
            result.Add(segStart[nextSeg]);
        }

        if (isClosed)
        {
            for (int i = 0; i < segCount; i++)
            {
                int prev = (i - 1 + segCount) % segCount;
                EmitCorner(prev, i, pts[i]);
            }
        }
        else
        {
            result.Add(segStart[0]);
            for (int i = 0; i < segCount - 1; i++)
                EmitCorner(i, i + 1, pts[i + 1]);
            result.Add(segEnd[segCount - 1]);
        }

        return result;
    }

    public static PlanPipeWallPath ComputeBulgedOffsetPath(
        IReadOnlyList<(double X, double Y)> rawPoints,
        IReadOnlyList<double>? rawBulges,
        double signedOffset,
        bool isClosed,
        double miterLimit = 3.0,
        double unitPerM = 1.0)
    {
        var (pts, bulges) = DeduplicatePointsWithBulges(rawPoints, rawBulges, isClosed);
        if (pts.Count < 2)
            return new PlanPipeWallPath(Array.Empty<PlanPipeWallVertex>(), false);

        double limit = miterLimit >= 1.0 && !double.IsNaN(miterLimit) && !double.IsInfinity(miterLimit)
            ? miterLimit : 3.0;
        var segs = BuildOffsetWallSegs(pts, bulges, signedOffset, isClosed, limit, unitPerM);
        var paths = AssembleWallPaths(segs, isClosed, null);
        return paths.Count > 0 ? paths[0] : new PlanPipeWallPath(Array.Empty<PlanPipeWallVertex>(), false);
    }

    public static double NormalizeUprightAngle(double rad)
    {
        if (double.IsNaN(rad) || double.IsInfinity(rad)) return 0.0;
        double a = rad;
        while (a > Math.PI) a -= 2.0 * Math.PI;
        while (a <= -Math.PI) a += 2.0 * Math.PI;
        if (a > Math.PI * 0.5) a -= Math.PI;
        else if (a <= -Math.PI * 0.5) a += Math.PI;
        return a;
    }

    public static PlanPipeDrawResult Build(PlanPipeDrawRequest req)
    {
        var style = GetStyle(req.Service);
        var errors = new List<string>();

        int dn = req.DiameterMm;
        if (dn < 50 || dn > 5000)
            errors.Add($"관경은 50~5000mm 범위로 지정하세요. (입력: D{dn})");

        double unitPerM = req.DrawingUnitPerMeter > 0 && !double.IsNaN(req.DrawingUnitPerMeter) && !double.IsInfinity(req.DrawingUnitPerMeter)
            ? req.DrawingUnitPerMeter : 1.0;
        double widthScale = req.WidthScale > 0 && !double.IsNaN(req.WidthScale) && !double.IsInfinity(req.WidthScale)
            ? req.WidthScale : 1.0;
        KsPipeMaterial ksMat = PlanPipeMetadata.ResolvePipeMaterial(req.PipeMaterial);
        string resolvedMaterial = string.IsNullOrWhiteSpace(req.PipeMaterial)
            ? PlanPipeMetadata.GetMaterialDisplayName(ksMat)
            : req.PipeMaterial.Trim();
        string shortMatCode = PlanPipeMetadata.GetShortMaterialCode(ksMat);
        double baseDiameterM = req.UseOuterDiameter
            ? PlanPipeMetadata.ResolveOuterDiameterM(ksMat, dn >= 50 && dn <= 5000 ? dn : 500)
            : (dn / 1000.0);
        double effectiveWidth = baseDiameterM * unitPerM * widthScale;
        double halfWidth = effectiveWidth * 0.5;
        double limit = req.MiterLimit >= 1.0 && !double.IsNaN(req.MiterLimit) && !double.IsInfinity(req.MiterLimit)
            ? req.MiterLimit : 3.0;

        if (req.Centerlines == null || req.Centerlines.Count == 0)
            errors.Add("변환할 평면 선(Line/Polyline/Arc)이 선택되지 않았습니다.");

        if (errors.Count > 0)
        {
            return new PlanPipeDrawResult(
                style, dn, effectiveWidth, Array.Empty<PlanPipeGeometry>(),
                0.0, 0, 0, 0, errors, 0, Array.Empty<PlanPipeTJunction>(),
                PipeMaterial: resolvedMaterial,
                UsedOuterDiameter: req.UseOuterDiameter,
                ExistingMainUpdates: Array.Empty<PlanPipeExistingMainUpdate>());
        }

        var normalized = new List<NormalizedCenterline>(req.Centerlines!.Count + (req.ExistingMains?.Count ?? 0));
        var activeHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cl in req.Centerlines!)
        {
            var (pts, bulges) = DeduplicatePointsWithBulges(cl.Points, cl.Bulges, cl.IsClosed);
            if (pts.Count < 2) continue;
            if (req.ReverseFlow)
                (pts, bulges) = ReversePointsAndBulges(pts, bulges, cl.IsClosed);

            var leftSegs = BuildOffsetWallSegs(pts, bulges, +halfWidth, cl.IsClosed, limit, unitPerM);
            var rightSegs = BuildOffsetWallSegs(pts, bulges, -halfWidth, cl.IsClosed, limit, unitPerM);
            if (leftSegs.Count == 0 || rightSegs.Count == 0) continue;

            string h = cl.Handle ?? string.Empty;
            if (!string.IsNullOrEmpty(h)) activeHandles.Add(h);
            normalized.Add(new NormalizedCenterline
            {
                Handle = h,
                SourceHandle = h,
                IsClosed = cl.IsClosed,
                HalfWidth = halfWidth,
                IsExternalMain = false,
                Points = pts,
                Bulges = bulges,
                LeftSegs = leftSegs,
                RightSegs = rightSegs
            });
        }

        if (req.CleanTJunctions && req.ExistingMains != null && req.ExistingMains.Count > 0)
        {
            foreach (var ext in req.ExistingMains)
            {
                if (ext == null || ext.CenterPoints == null || ext.CenterPoints.Count < 2) continue;
                string srcKey = !string.IsNullOrWhiteSpace(ext.SourceHandle)
                    ? ext.SourceHandle!
                    : (ext.Handle ?? string.Empty);
                if (!string.IsNullOrEmpty(srcKey) && activeHandles.Contains(srcKey)) continue;
                string extHandle = ext.Handle ?? string.Empty;
                if (!string.IsNullOrEmpty(extHandle) && activeHandles.Contains(extHandle)) continue;

                var (ePts, eBulges) = DeduplicatePointsWithBulges(ext.CenterPoints, ext.CenterBulges, ext.IsClosed);
                if (ePts.Count < 2) continue;

                double extWidth = ext.EffectiveWidthDrawingUnits > 1e-6
                    ? ext.EffectiveWidthDrawingUnits
                    : (Math.Max(50, Math.Min(5000, ext.DiameterMm)) / 1000.0) * unitPerM * widthScale;
                double extHalf = extWidth * 0.5;
                var eLeft = BuildOffsetWallSegs(ePts, eBulges, +extHalf, ext.IsClosed, limit, unitPerM);
                var eRight = BuildOffsetWallSegs(ePts, eBulges, -extHalf, ext.IsClosed, limit, unitPerM);
                if (eLeft.Count == 0 || eRight.Count == 0) continue;

                normalized.Add(new NormalizedCenterline
                {
                    Handle = ext.Handle ?? string.Empty,
                    SourceHandle = srcKey ?? string.Empty,
                    IsClosed = ext.IsClosed,
                    HalfWidth = extHalf,
                    IsExternalMain = true,
                    ExternalService = ext.Service,
                    ExternalDiameterMm = ext.DiameterMm,
                    ExternalMaterial = string.IsNullOrWhiteSpace(ext.PipeMaterial) ? PlanPipeMetadata.DefaultPipeMaterial : ext.PipeMaterial,
                    Points = ePts,
                    Bulges = eBulges,
                    LeftSegs = eLeft,
                    RightSegs = eRight
                });
            }
        }

        var tJunctions = new List<PlanPipeTJunction>();
        var wallGaps = new Dictionary<(int PipeIdx, bool IsLeft, int SegIdx), List<(double U0, double U1)>>();

        if (req.CleanTJunctions && normalized.Count >= 2)
        {
            DetectAndTrimTJunctions(normalized, unitPerM, wallGaps, tJunctions);
        }

        var pipes = new List<PlanPipeGeometry>(req.Centerlines!.Count);
        var existingMainUpdates = new List<PlanPipeExistingMainUpdate>();
        double grandTotalM = 0.0;
        int grandSegments = 0;
        int grandLabels = 0;
        int grandManholes = 0;
        int grandFlowArrows = 0;

        string mhPrefix = string.IsNullOrWhiteSpace(req.ManholePrefix) ? "MH-" : req.ManholePrefix.Trim();
        int mhStartNo = req.ManholeStartNumber >= 0 ? req.ManholeStartNumber : 1;
        int mhCounter = 0;
        double mhDedupTol = Math.Max(effectiveWidth * 0.6, 0.3 * unitPerM);
        double mhDedupTolSq = mhDedupTol * mhDedupTol;
        var seenManholes = new List<(double X, double Y)>();
        var mhSpec = PlanPipeMetadata.ResolveManholeSpec(dn);

        double labelHeight = req.LabelHeight > 0 && !double.IsNaN(req.LabelHeight) && !double.IsInfinity(req.LabelHeight)
            ? req.LabelHeight
            : Math.Max(0.65 * unitPerM, Math.Min(3.0 * unitPerM, effectiveWidth * 1.4));

        for (int pIdx = 0; pIdx < normalized.Count; pIdx++)
        {
            var nc = normalized[pIdx];
            var leftGaps = ExtractPipeSideGaps(wallGaps, pIdx, isLeft: true);
            var rightGaps = ExtractPipeSideGaps(wallGaps, pIdx, isLeft: false);

            if (nc.IsExternalMain)
            {
                int gapCount = (leftGaps?.Values.Sum(v => v.Count) ?? 0) + (rightGaps?.Values.Sum(v => v.Count) ?? 0);
                if (gapCount > 0)
                {
                    var extLeftPaths = AssembleWallPaths(nc.LeftSegs, nc.IsClosed, leftGaps);
                    var extRightPaths = AssembleWallPaths(nc.RightSegs, nc.IsClosed, rightGaps);
                    var updatedWalls = new List<PlanPipeWallPath>(extLeftPaths.Count + extRightPaths.Count);
                    updatedWalls.AddRange(extLeftPaths);
                    updatedWalls.AddRange(extRightPaths);
                    existingMainUpdates.Add(new PlanPipeExistingMainUpdate(
                        nc.SourceHandle,
                        nc.ExternalService,
                        nc.ExternalDiameterMm,
                        nc.ExternalMaterial,
                        updatedWalls,
                        gapCount));
                }
                continue;
            }

            var pts = nc.Points;
            var bulges = nc.Bulges;

            var leftPaths = AssembleWallPaths(nc.LeftSegs, nc.IsClosed, leftGaps);
            var rightPaths = AssembleWallPaths(nc.RightSegs, nc.IsClosed, rightGaps);

            var allWallPaths = new List<PlanPipeWallPath>(leftPaths.Count + rightPaths.Count);
            allWallPaths.AddRange(leftPaths);
            allWallPaths.AddRange(rightPaths);

            var legacyLeft = FlattenWallPaths(leftPaths);
            var legacyRight = FlattenWallPaths(rightPaths);
            if (legacyLeft.Count < 2 || legacyRight.Count < 2) continue;

            var caps = new List<((double X, double Y) A, (double X, double Y) B)>();
            if (!nc.IsClosed && req.DrawEndCaps && leftPaths.Count > 0 && rightPaths.Count > 0)
            {
                var lFirst = leftPaths[0].Vertices;
                var rFirst = rightPaths[0].Vertices;
                var lLast = leftPaths[leftPaths.Count - 1].Vertices;
                var rLast = rightPaths[rightPaths.Count - 1].Vertices;

                if (!nc.SuppressStartCap && lFirst.Count > 0 && rFirst.Count > 0)
                    caps.Add(((lFirst[0].X, lFirst[0].Y), (rFirst[0].X, rFirst[0].Y)));
                if (!nc.SuppressEndCap && lLast.Count > 0 && rLast.Count > 0)
                    caps.Add(((lLast[lLast.Count - 1].X, lLast[lLast.Count - 1].Y), (rLast[rLast.Count - 1].X, rLast[rLast.Count - 1].Y)));
            }

            var manholes = new List<PlanPipeManhole>();
            if (req.DrawManholes)
            {
                double mhRadius = req.UseStandardManholeSize
                    ? Math.Max((mhSpec.OuterDiameterM * 0.5) * unitPerM * widthScale, effectiveWidth * 0.65)
                    : Math.Max(effectiveWidth * 0.9, 0.55 * unitPerM);
                double coverRadius = req.UseStandardManholeSize
                    ? Math.Min(mhRadius * 0.72, (mhSpec.InnerDiameterM * 0.5) * unitPerM * widthScale)
                    : 0.0;
                foreach (var p in pts)
                {
                    bool duplicate = false;
                    for (int k = 0; k < seenManholes.Count; k++)
                    {
                        double ddx = p.X - seenManholes[k].X;
                        double ddy = p.Y - seenManholes[k].Y;
                        if (ddx * ddx + ddy * ddy <= mhDedupTolSq)
                        {
                            duplicate = true;
                            break;
                        }
                    }
                    if (duplicate) continue;

                    seenManholes.Add(p);
                    string label = string.Format(CultureInfo.InvariantCulture, "{0}{1}", mhPrefix, mhStartNo + mhCounter);
                    mhCounter++;
                    manholes.Add(new PlanPipeManhole(p.X, p.Y, mhRadius, label, coverRadius, mhSpec.Grade, mhSpec.KoreanName));
                }
            }

            var labels = new List<PlanPipeLabel>();
            var flowArrows = new List<PlanPipeFlowArrow>();
            int segCount = nc.IsClosed ? pts.Count : pts.Count - 1;
            double pipeLenUnits = 0.0;

            double minLabelSegLen = Math.Max(effectiveWidth * 1.2, 0.5 * unitPerM);
            double minArrowSegLen = Math.Max(effectiveWidth * 2.0, 1.5 * unitPerM);
            double arrowLen = Math.Max(0.65 * unitPerM, Math.Min(2.5 * unitPerM, effectiveWidth * 1.35));

            for (int i = 0; i < segCount; i++)
            {
                var a = pts[i];
                var b = pts[(i + 1) % pts.Count];
                double bulge = bulges[i];
                var arc = AnalyzeArc(a, b, bulge);

                double segLen;
                double midX, midY, fwdAngle;
                if (arc.IsArc)
                {
                    segLen = arc.Radius * Math.Abs(arc.SweepAngle);
                    double aMid = arc.StartAngle + arc.SweepAngle * 0.5;
                    midX = arc.Cx + arc.Radius * Math.Cos(aMid);
                    midY = arc.Cy + arc.Radius * Math.Sin(aMid);
                    fwdAngle = aMid + (arc.SweepAngle >= 0 ? Math.PI * 0.5 : -Math.PI * 0.5);
                }
                else
                {
                    double dx = b.X - a.X;
                    double dy = b.Y - a.Y;
                    segLen = Math.Sqrt(dx * dx + dy * dy);
                    midX = (a.X + b.X) * 0.5;
                    midY = (a.Y + b.Y) * 0.5;
                    fwdAngle = Math.Atan2(dy, dx);
                }

                if (segLen < 1e-6) continue;
                pipeLenUnits += segLen;
                grandSegments++;

                if (req.DrawFlowArrows && segLen >= minArrowSegLen)
                {
                    double tipX = midX + Math.Cos(fwdAngle) * arrowLen * 0.45;
                    double tipY = midY + Math.Sin(fwdAngle) * arrowLen * 0.45;
                    double wingAngle = 5.0 * Math.PI / 6.0;
                    double lwX = tipX + Math.Cos(fwdAngle + wingAngle) * arrowLen;
                    double lwY = tipY + Math.Sin(fwdAngle + wingAngle) * arrowLen;
                    double rwX = tipX + Math.Cos(fwdAngle - wingAngle) * arrowLen;
                    double rwY = tipY + Math.Sin(fwdAngle - wingAngle) * arrowLen;
                    flowArrows.Add(new PlanPipeFlowArrow(tipX, tipY, lwX, lwY, rwX, rwY, fwdAngle));
                }

                if (req.DrawLabels && segLen >= minLabelSegLen)
                {
                    double segLenM = segLen / unitPerM;
                    double theta = NormalizeUprightAngle(fwdAngle);
                    double nx = -Math.Sin(theta);
                    double ny = Math.Cos(theta);
                    double offsetDist = halfWidth + labelHeight * 0.85;
                    string text = req.IncludeMaterialInLabel
                        ? string.Format(CultureInfo.InvariantCulture, "{0} {1} D{2} L={3:0.0}m", style.ShortPrefix, shortMatCode, dn, segLenM)
                        : string.Format(CultureInfo.InvariantCulture, "{0} D{1} L={2:0.0}m", style.ShortPrefix, dn, segLenM);
                    labels.Add(new PlanPipeLabel(midX + nx * offsetDist, midY + ny * offsetDist, theta, text, labelHeight));
                }
            }

            double pipeLenM = pipeLenUnits / unitPerM;
            grandTotalM += pipeLenM;
            grandLabels += labels.Count;
            grandManholes += manholes.Count;
            grandFlowArrows += flowArrows.Count;

            pipes.Add(new PlanPipeGeometry(
                nc.Handle,
                nc.IsClosed,
                pts,
                legacyLeft,
                legacyRight,
                caps,
                manholes,
                labels,
                Math.Round(pipeLenM, 3),
                CenterBulges: bulges,
                WallPaths: allWallPaths,
                FlowArrows: flowArrows));
        }

        if (pipes.Count == 0)
            errors.Add("길이가 0보다 큰 유효 선분이 없습니다. 2점 이상의 Line, Polyline 또는 Arc를 선택하세요.");

        return new PlanPipeDrawResult(
            style,
            dn,
            effectiveWidth,
            pipes,
            Math.Round(grandTotalM, 3),
            grandSegments,
            grandLabels,
            grandManholes,
            errors,
            FlowArrowCount: grandFlowArrows,
            TJunctions: tJunctions,
            PipeMaterial: resolvedMaterial,
            UsedOuterDiameter: req.UseOuterDiameter,
            ExistingMainUpdates: existingMainUpdates);
    }

    private static List<WallSeg> BuildOffsetWallSegs(
        List<(double X, double Y)> pts,
        List<double> bulges,
        double signedOffset,
        bool isClosed,
        double miterLimit,
        double unitPerM)
    {
        int n = pts.Count;
        int segCount = isClosed ? n : n - 1;
        if (segCount <= 0) return new List<WallSeg>();

        var sStart = new (double X, double Y)[segCount];
        var sEnd = new (double X, double Y)[segCount];
        var sBulge = new double[segCount];
        var isArcSeg = new bool[segCount];
        var normals = new (double X, double Y)[segCount];

        for (int i = 0; i < segCount; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) % n];
            double bulge = i < bulges.Count ? bulges[i] : 0.0;
            var arc = AnalyzeArc(a, b, bulge);

            if (arc.IsArc)
            {
                double minR = Math.Max(0.05 * unitPerM, arc.Radius * 0.1);
                double rOff = Math.Max(minR, arc.Radius - Math.Sign(bulge) * signedOffset);
                double a0 = arc.StartAngle;
                double a1 = a0 + arc.SweepAngle;
                sStart[i] = (arc.Cx + rOff * Math.Cos(a0), arc.Cy + rOff * Math.Sin(a0));
                sEnd[i] = (arc.Cx + rOff * Math.Cos(a1), arc.Cy + rOff * Math.Sin(a1));
                sBulge[i] = bulge;
                isArcSeg[i] = true;
                normals[i] = (0.0, 1.0);
            }
            else
            {
                double dx = b.X - a.X;
                double dy = b.Y - a.Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 1e-9)
                    normals[i] = i > 0 ? normals[i - 1] : (0.0, 1.0);
                else
                    normals[i] = (-dy / len, dx / len);

                double ox = normals[i].X * signedOffset;
                double oy = normals[i].Y * signedOffset;
                sStart[i] = (a.X + ox, a.Y + oy);
                sEnd[i] = (b.X + ox, b.Y + oy);
                sBulge[i] = 0.0;
                isArcSeg[i] = false;
            }
        }

        var needsBevel = new bool[segCount];

        void ResolveCorner(int prevSeg, int nextSeg, (double X, double Y) vertex)
        {
            if (!isArcSeg[prevSeg] && !isArcSeg[nextSeg])
            {
                var n1 = normals[prevSeg];
                var n2 = normals[nextSeg];
                double bx = n1.X + n2.X;
                double by = n1.Y + n2.Y;
                double bLen = Math.Sqrt(bx * bx + by * by);
                if (bLen > 1e-6)
                {
                    bx /= bLen;
                    by /= bLen;
                    double dot = n1.X * bx + n1.Y * by;
                    if (dot > 1e-4 && (1.0 / dot) <= miterLimit)
                    {
                        double scale = signedOffset / dot;
                        var miter = (vertex.X + bx * scale, vertex.Y + by * scale);
                        sEnd[prevSeg] = miter;
                        sStart[nextSeg] = miter;
                        return;
                    }
                }
                needsBevel[nextSeg] = true;
            }
            else
            {
                if (Dist(sEnd[prevSeg], sStart[nextSeg]) <= 1e-4)
                {
                    sStart[nextSeg] = sEnd[prevSeg];
                }
                else
                {
                    needsBevel[nextSeg] = true;
                }
            }
        }

        if (isClosed)
        {
            for (int i = 0; i < segCount; i++)
            {
                int prev = (i - 1 + segCount) % segCount;
                ResolveCorner(prev, i, pts[i]);
            }
        }
        else
        {
            for (int i = 0; i < segCount - 1; i++)
                ResolveCorner(i, i + 1, pts[i + 1]);
        }

        var segs = new List<WallSeg>(segCount * 2);
        for (int i = 0; i < segCount; i++)
        {
            if (needsBevel[i])
            {
                int prev = (i - 1 + segCount) % segCount;
                if (Dist(sEnd[prev], sStart[i]) > 1e-9)
                    segs.Add(new WallSeg(sEnd[prev], sStart[i], 0.0, -1));
            }
            segs.Add(new WallSeg(sStart[i], sEnd[i], sBulge[i], i));
        }
        return segs;
    }

    private static void DetectAndTrimTJunctions(
        List<NormalizedCenterline> pipes,
        double unitPerM,
        Dictionary<(int PipeIdx, bool IsLeft, int SegIdx), List<(double U0, double U1)>> wallGaps,
        List<PlanPipeTJunction> tJunctions)
    {
        for (int bIdx = 0; bIdx < pipes.Count; bIdx++)
        {
            var branch = pipes[bIdx];
            if (branch.IsExternalMain || branch.IsClosed || branch.Points.Count < 2) continue;

            for (int endIdx = 0; endIdx < 2; endIdx++)
            {
                bool isStart = endIdx == 0;
                int bSegIdx = isStart ? 0 : branch.Points.Count - 2;
                var bA = branch.Points[bSegIdx];
                var bB = branch.Points[bSegIdx + 1];
                double bBulge = branch.Bulges[bSegIdx];
                var bArc = AnalyzeArc(bA, bB, bBulge);

                var ePt = isStart ? bA : bB;
                (double X, double Y) uDir;
                double bSegLen;
                if (bArc.IsArc)
                {
                    bSegLen = bArc.Radius * Math.Abs(bArc.SweepAngle);
                    if (bSegLen < 1e-6) continue;
                    double endAng = isStart ? bArc.StartAngle : (bArc.StartAngle + bArc.SweepAngle);
                    double sgn = Math.Sign(bArc.SweepAngle);
                    double tx = -sgn * Math.Sin(endAng);
                    double ty = sgn * Math.Cos(endAng);
                    uDir = isStart ? (tx, ty) : (-tx, -ty);
                }
                else
                {
                    var nextPt = isStart ? bB : bA;
                    double bdx = nextPt.X - ePt.X;
                    double bdy = nextPt.Y - ePt.Y;
                    bSegLen = Math.Sqrt(bdx * bdx + bdy * bdy);
                    if (bSegLen < 1e-6) continue;
                    uDir = (bdx / bSegLen, bdy / bSegLen);
                }

                int bestMIdx = -1;
                int bestMSeg = -1;
                double bestDist = double.PositiveInfinity;
                double bestHitX = 0.0, bestHitY = 0.0;
                bool bestHitLeftWall = true;

                for (int mIdx = 0; mIdx < pipes.Count; mIdx++)
                {
                    if (mIdx == bIdx) continue;
                    var main = pipes[mIdx];
                    double tol = Math.Max(main.HalfWidth + branch.HalfWidth * 0.65, 0.30 * unitPerM);
                    int mSegCount = main.IsClosed ? main.Points.Count : main.Points.Count - 1;
                    for (int mSeg = 0; mSeg < mSegCount; mSeg++)
                    {
                        var mA = main.Points[mSeg];
                        var mC = main.Points[(mSeg + 1) % main.Points.Count];
                        double mBulge = main.Bulges[mSeg];
                        var mArc = AnalyzeArc(mA, mC, mBulge);

                        double px, py, dist, mDirX, mDirY;
                        if (mArc.IsArc)
                        {
                            double tArc = ComputeArcParam(mArc, ePt);
                            if (tArc < 0.03 || tArc > 0.97) continue;
                            double angHit = mArc.StartAngle + mArc.SweepAngle * tArc;
                            px = mArc.Cx + mArc.Radius * Math.Cos(angHit);
                            py = mArc.Cy + mArc.Radius * Math.Sin(angHit);
                            dist = Math.Sqrt((ePt.X - px) * (ePt.X - px) + (ePt.Y - py) * (ePt.Y - py));
                            if (dist > tol || dist >= bestDist) continue;
                            double sgn = Math.Sign(mArc.SweepAngle);
                            mDirX = -sgn * Math.Sin(angHit);
                            mDirY = sgn * Math.Cos(angHit);
                        }
                        else
                        {
                            double mdx = mC.X - mA.X;
                            double mdy = mC.Y - mA.Y;
                            double mLen = Math.Sqrt(mdx * mdx + mdy * mdy);
                            if (mLen < 1e-6) continue;

                            double tProj = ((ePt.X - mA.X) * mdx + (ePt.Y - mA.Y) * mdy) / (mLen * mLen);
                            if (tProj < 0.03 || tProj > 0.97) continue;

                            px = mA.X + tProj * mdx;
                            py = mA.Y + tProj * mdy;
                            dist = Math.Sqrt((ePt.X - px) * (ePt.X - px) + (ePt.Y - py) * (ePt.Y - py));
                            if (dist > tol || dist >= bestDist) continue;
                            mDirX = mdx / mLen;
                            mDirY = mdy / mLen;
                        }

                        double sinAngle = Math.Abs(mDirX * uDir.Y - mDirY * uDir.X);
                        if (sinAngle < 0.25) continue;

                        double mLeftX = -mDirY;
                        double mLeftY = mDirX;
                        double dotSide = uDir.X * mLeftX + uDir.Y * mLeftY;
                        int sideSign = Math.Sign(dotSide);
                        if (sideSign == 0) continue;

                        bestDist = dist;
                        bestMIdx = mIdx;
                        bestMSeg = mSeg;
                        bestHitX = px;
                        bestHitY = py;
                        bestHitLeftWall = sideSign > 0;
                    }
                }

                if (bestMIdx < 0) continue;

                var hitMain = pipes[bestMIdx];
                var mainWallList = bestHitLeftWall ? hitMain.LeftSegs : hitMain.RightSegs;
                WallSeg? mainWallSeg = mainWallList.FirstOrDefault(s => s.CenterSegIndex == bestMSeg);
                if (mainWallSeg == null) continue;

                WallSeg? bLeft = branch.LeftSegs.FirstOrDefault(s => s.CenterSegIndex == bSegIdx);
                WallSeg? bRight = branch.RightSegs.FirstOrDefault(s => s.CenterSegIndex == bSegIdx);
                if (bLeft == null || bRight == null) continue;

                var mWallArc = AnalyzeArc(mainWallSeg.From, mainWallSeg.To, mainWallSeg.Bulge);
                double wallLen = mWallArc.IsArc
                    ? mWallArc.Radius * Math.Abs(mWallArc.SweepAngle)
                    : Dist(mainWallSeg.From, mainWallSeg.To);
                if (wallLen < 1e-6) continue;

                double maxReach = Math.Max(hitMain.HalfWidth, branch.HalfWidth) * 2.5;
                var refCenter = (bestHitX, bestHitY);

                bool TryTrimBranchWall(WallSeg bWall, out (double X, double Y) hitPt)
                {
                    hitPt = isStart ? bWall.From : bWall.To;
                    var bWallArc = AnalyzeArc(bWall.From, bWall.To, bWall.Bulge);

                    if (!bWallArc.IsArc && !mWallArc.IsArc)
                    {
                        double wDx = mainWallSeg.To.X - mainWallSeg.From.X;
                        double wDy = mainWallSeg.To.Y - mainWallSeg.From.Y;
                        double det = uDir.Y * wDx - uDir.X * wDy;
                        if (Math.Abs(det) < 1e-9) return false;
                        var p0 = isStart ? bWall.From : bWall.To;
                        double rx = mainWallSeg.From.X - p0.X;
                        double ry = mainWallSeg.From.Y - p0.Y;
                        double tRay = (ry * wDx - rx * wDy) / det;
                        double clampedT = Math.Max(-maxReach, Math.Min(bSegLen * 0.85, tRay));
                        hitPt = (p0.X + clampedT * uDir.X, p0.Y + clampedT * uDir.Y);
                        if (isStart) bWall.From = hitPt;
                        else bWall.To = hitPt;
                        return true;
                    }

                    if (!bWallArc.IsArc && mWallArc.IsArc)
                    {
                        var p0 = isStart ? bWall.From : bWall.To;
                        if (!TryIntersectLineCircle(p0, uDir, mWallArc.Cx, mWallArc.Cy, mWallArc.Radius, -maxReach, bSegLen * 0.85, refCenter, out hitPt))
                            return false;
                        if (isStart) bWall.From = hitPt;
                        else bWall.To = hitPt;
                        return true;
                    }

                    (double X, double Y) foundPt;
                    if (!mWallArc.IsArc)
                    {
                        double wDx = mainWallSeg.To.X - mainWallSeg.From.X;
                        double wDy = mainWallSeg.To.Y - mainWallSeg.From.Y;
                        double wL = Math.Sqrt(wDx * wDx + wDy * wDy);
                        if (wL < 1e-9) return false;
                        var wDir = (wDx / wL, wDy / wL);
                        if (!TryIntersectLineCircle(mainWallSeg.From, wDir, bWallArc.Cx, bWallArc.Cy, bWallArc.Radius, -maxReach, wL + maxReach, isStart ? bWall.From : bWall.To, out foundPt))
                            return false;
                    }
                    else
                    {
                        if (!TryIntersectCircleCircle(
                                (bWallArc.Cx, bWallArc.Cy), bWallArc.Radius,
                                (mWallArc.Cx, mWallArc.Cy), mWallArc.Radius,
                                isStart ? bWall.From : bWall.To,
                                out foundPt))
                            return false;
                    }

                    double uHit = ComputeArcParam(bWallArc, foundPt);
                    if (isStart)
                    {
                        if (uHit < -0.35 || uHit > 0.85) return false;
                        double remSweep = bWallArc.SweepAngle * (1.0 - uHit);
                        if (Math.Abs(remSweep) < 1e-6) return false;
                        bWall.From = foundPt;
                        bWall.Bulge = Math.Tan(remSweep * 0.25);
                    }
                    else
                    {
                        if (uHit < 0.15 || uHit > 1.35) return false;
                        double remSweep = bWallArc.SweepAngle * uHit;
                        if (Math.Abs(remSweep) < 1e-6) return false;
                        bWall.To = foundPt;
                        bWall.Bulge = Math.Tan(remSweep * 0.25);
                    }
                    hitPt = foundPt;
                    return true;
                }

                if (!TryTrimBranchWall(bLeft, out var hitL)) continue;
                if (!TryTrimBranchWall(bRight, out var hitR)) continue;

                double uL, uR;
                if (mWallArc.IsArc)
                {
                    uL = ComputeArcParam(mWallArc, hitL);
                    uR = ComputeArcParam(mWallArc, hitR);
                }
                else
                {
                    double wDx = mainWallSeg.To.X - mainWallSeg.From.X;
                    double wDy = mainWallSeg.To.Y - mainWallSeg.From.Y;
                    double wLenSq = wDx * wDx + wDy * wDy;
                    uL = ((hitL.X - mainWallSeg.From.X) * wDx + (hitL.Y - mainWallSeg.From.Y) * wDy) / wLenSq;
                    uR = ((hitR.X - mainWallSeg.From.X) * wDx + (hitR.Y - mainWallSeg.From.Y) * wDy) / wLenSq;
                }

                double uMin = Math.Min(uL, uR);
                double uMax = Math.Max(uL, uR);
                double uMid = (uMin + uMax) * 0.5;
                double maxHalfU = (branch.HalfWidth * 3.0) / wallLen;
                double minHalfU = (branch.HalfWidth * 0.85) / wallLen;
                double curHalfU = Math.Max(minHalfU, Math.Min(maxHalfU, (uMax - uMin) * 0.5));
                if (Math.Abs(uMax - uMin) * 0.5 > maxHalfU || (uMax - uMin) * 0.5 < minHalfU)
                {
                    uMin = uMid - curHalfU;
                    uMax = uMid + curHalfU;
                }
                uMin = Math.Max(0.005, Math.Min(0.995, uMin));
                uMax = Math.Max(0.005, Math.Min(0.995, uMax));
                if (uMax > uMin + 1e-6)
                {
                    var key = (bestMIdx, bestHitLeftWall, bestMSeg);
                    if (!wallGaps.TryGetValue(key, out var list))
                    {
                        list = new List<(double U0, double U1)>();
                        wallGaps[key] = list;
                    }
                    list.Add((uMin, uMax));
                }

                if (isStart) branch.SuppressStartCap = true;
                else branch.SuppressEndCap = true;

                tJunctions.Add(new PlanPipeTJunction(bestHitX, bestHitY, hitMain.Handle, branch.Handle));
            }
        }
    }

    private static double ComputeArcParam(
        (bool IsArc, double Cx, double Cy, double Radius, double StartAngle, double SweepAngle) arc,
        (double X, double Y) pt)
    {
        if (!arc.IsArc || Math.Abs(arc.SweepAngle) < 1e-9) return 0.0;
        double mid = arc.StartAngle + arc.SweepAngle * 0.5;
        double relMid = Math.Atan2(pt.Y - arc.Cy, pt.X - arc.Cx) - mid;
        while (relMid > Math.PI) relMid -= 2.0 * Math.PI;
        while (relMid <= -Math.PI) relMid += 2.0 * Math.PI;
        double delta = relMid + arc.SweepAngle * 0.5;
        return delta / arc.SweepAngle;
    }

    private static bool TryIntersectLineCircle(
        (double X, double Y) p0,
        (double X, double Y) dir,
        double cx,
        double cy,
        double r,
        double minT,
        double maxT,
        (double X, double Y) refPt,
        out (double X, double Y) hit)
    {
        hit = p0;
        double fx = p0.X - cx;
        double fy = p0.Y - cy;
        double a = dir.X * dir.X + dir.Y * dir.Y;
        if (a < 1e-12) return false;
        double b = 2.0 * (fx * dir.X + fy * dir.Y);
        double c = fx * fx + fy * fy - r * r;
        double disc = b * b - 4.0 * a * c;
        if (disc < -1e-6) return false;
        double sqrtD = Math.Sqrt(Math.Max(0.0, disc));
        double t1 = (-b - sqrtD) / (2.0 * a);
        double t2 = (-b + sqrtD) / (2.0 * a);

        bool found = false;
        double bestDistSq = double.PositiveInfinity;
        foreach (double t in new[] { t1, t2 })
        {
            if (t < minT || t > maxT) continue;
            double x = p0.X + t * dir.X;
            double y = p0.Y + t * dir.Y;
            double dSq = (x - refPt.X) * (x - refPt.X) + (y - refPt.Y) * (y - refPt.Y);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                hit = (x, y);
                found = true;
            }
        }
        return found;
    }

    private static bool TryIntersectCircleCircle(
        (double X, double Y) c1,
        double r1,
        (double X, double Y) c2,
        double r2,
        (double X, double Y) refPt,
        out (double X, double Y) hit)
    {
        hit = refPt;
        double dx = c2.X - c1.X;
        double dy = c2.Y - c1.Y;
        double d = Math.Sqrt(dx * dx + dy * dy);
        if (d < 1e-9 || d > r1 + r2 + 1e-6 || d < Math.Abs(r1 - r2) - 1e-6)
            return false;

        double a = (r1 * r1 - r2 * r2 + d * d) / (2.0 * d);
        double hSq = r1 * r1 - a * a;
        if (hSq < -1e-6) return false;
        double h = Math.Sqrt(Math.Max(0.0, hSq));

        double xm = c1.X + a * dx / d;
        double ym = c1.Y + a * dy / d;
        double rx = -dy * (h / d);
        double ry = dx * (h / d);

        var p1 = (xm + rx, ym + ry);
        var p2 = (xm - rx, ym - ry);
        double d1 = Dist(p1, refPt);
        double d2 = Dist(p2, refPt);
        hit = d1 <= d2 ? p1 : p2;
        return true;
    }

    private static (List<(double X, double Y)> Points, List<double> Bulges) ReversePointsAndBulges(
        List<(double X, double Y)> pts,
        List<double> bulges,
        bool isClosed)
    {
        int n = pts.Count;
        var revPts = new List<(double X, double Y)>(n);
        var revBulges = new List<double>(n);
        for (int k = 0; k < n; k++)
            revPts.Add(pts[n - 1 - k]);

        if (isClosed)
        {
            for (int k = 0; k < n; k++)
            {
                int origSeg = (n - 2 - k + n) % n;
                double b = origSeg < bulges.Count ? bulges[origSeg] : 0.0;
                revBulges.Add(-b);
            }
        }
        else
        {
            for (int k = 0; k < n; k++)
            {
                if (k < n - 1)
                {
                    int origSeg = n - 2 - k;
                    double b = origSeg < bulges.Count ? bulges[origSeg] : 0.0;
                    revBulges.Add(-b);
                }
                else
                {
                    revBulges.Add(0.0);
                }
            }
        }
        return (revPts, revBulges);
    }

    private static Dictionary<int, List<(double U0, double U1)>>? ExtractPipeSideGaps(
        Dictionary<(int PipeIdx, bool IsLeft, int SegIdx), List<(double U0, double U1)>> wallGaps,
        int pipeIdx,
        bool isLeft)
    {
        Dictionary<int, List<(double U0, double U1)>>? map = null;
        foreach (var kv in wallGaps)
        {
            if (kv.Key.PipeIdx == pipeIdx && kv.Key.IsLeft == isLeft)
            {
                map ??= new Dictionary<int, List<(double U0, double U1)>>();
                map[kv.Key.SegIdx] = kv.Value;
            }
        }
        return map;
    }

    private static List<PlanPipeWallPath> AssembleWallPaths(
        List<WallSeg> segs,
        bool isClosed,
        Dictionary<int, List<(double U0, double U1)>>? gapsBySeg)
    {
        var runs = new List<List<WallSeg>>();
        var current = new List<WallSeg>();
        bool hadAnySplit = false;

        void FlushCurrent()
        {
            if (current.Count > 0)
            {
                runs.Add(current);
                current = new List<WallSeg>();
            }
        }

        foreach (var seg in segs)
        {
            if (gapsBySeg != null
                && seg.CenterSegIndex >= 0
                && gapsBySeg.TryGetValue(seg.CenterSegIndex, out var rawGaps)
                && rawGaps.Count > 0)
            {
                var merged = MergeIntervals(rawGaps);
                hadAnySplit = true;
                var arc = AnalyzeArc(seg.From, seg.To, seg.Bulge);
                double cursor = 0.0;

                void AddSubSeg(double u0, double u1)
                {
                    if (u1 <= u0 + 1e-6) return;
                    if (arc.IsArc)
                    {
                        double a0 = arc.StartAngle + arc.SweepAngle * u0;
                        double a1 = arc.StartAngle + arc.SweepAngle * u1;
                        var p0 = (arc.Cx + arc.Radius * Math.Cos(a0), arc.Cy + arc.Radius * Math.Sin(a0));
                        var p1 = (arc.Cx + arc.Radius * Math.Cos(a1), arc.Cy + arc.Radius * Math.Sin(a1));
                        double subBulge = Math.Tan(arc.SweepAngle * (u1 - u0) * 0.25);
                        current.Add(new WallSeg(p0, p1, subBulge, seg.CenterSegIndex));
                    }
                    else
                    {
                        current.Add(new WallSeg(Lerp(seg.From, seg.To, u0), Lerp(seg.From, seg.To, u1), 0.0, seg.CenterSegIndex));
                    }
                }

                foreach (var (g0, g1) in merged)
                {
                    AddSubSeg(cursor, g0);
                    FlushCurrent();
                    cursor = Math.Max(cursor, g1);
                }
                AddSubSeg(cursor, 1.0);
            }
            else
            {
                current.Add(seg);
            }
        }
        FlushCurrent();

        if (isClosed && hadAnySplit && runs.Count >= 2)
        {
            var firstRun = runs[0];
            var lastRun = runs[runs.Count - 1];
            if (Dist(lastRun[lastRun.Count - 1].To, firstRun[0].From) <= 1e-4)
            {
                lastRun.AddRange(firstRun);
                runs[0] = lastRun;
                runs.RemoveAt(runs.Count - 1);
            }
        }

        var result = new List<PlanPipeWallPath>(runs.Count);
        foreach (var run in runs)
        {
            if (run.Count == 0) continue;
            bool pathClosed = isClosed && !hadAnySplit && runs.Count == 1;
            var verts = new List<PlanPipeWallVertex>(run.Count + 1);

            for (int i = 0; i < run.Count; i++)
            {
                verts.Add(new PlanPipeWallVertex(run[i].From.X, run[i].From.Y, run[i].Bulge));
            }
            if (!pathClosed)
            {
                var lastEnd = run[run.Count - 1].To;
                verts.Add(new PlanPipeWallVertex(lastEnd.X, lastEnd.Y, 0.0));
            }
            result.Add(new PlanPipeWallPath(verts, pathClosed));
        }

        return result;
    }

    private static List<(double U0, double U1)> MergeIntervals(List<(double U0, double U1)> raw)
    {
        var sorted = raw.OrderBy(g => g.U0).ToList();
        var merged = new List<(double U0, double U1)>(sorted.Count);
        foreach (var g in sorted)
        {
            if (merged.Count == 0 || g.U0 > merged[merged.Count - 1].U1 + 1e-6)
                merged.Add(g);
            else
                merged[merged.Count - 1] = (merged[merged.Count - 1].U0, Math.Max(merged[merged.Count - 1].U1, g.U1));
        }
        return merged;
    }

    private static List<(double X, double Y)> FlattenWallPaths(List<PlanPipeWallPath> paths)
    {
        var pts = new List<(double X, double Y)>();
        foreach (var path in paths)
        {
            var verts = path.Vertices;
            if (verts.Count < 2) continue;
            int segCount = path.IsClosed ? verts.Count : verts.Count - 1;
            for (int i = 0; i < segCount; i++)
            {
                var a = verts[i];
                var b = verts[(i + 1) % verts.Count];
                if (Math.Abs(a.Bulge) >= 1e-9)
                {
                    var sampled = SampleArcPoints((a.X, a.Y), (b.X, b.Y), a.Bulge);
                    int startK = (pts.Count > 0 && Dist(pts[pts.Count - 1], sampled[0]) < 1e-6) ? 1 : 0;
                    int endK = path.IsClosed && i == segCount - 1 ? sampled.Count - 1 : sampled.Count;
                    for (int k = startK; k < endK; k++)
                        pts.Add(sampled[k]);
                }
                else
                {
                    if (pts.Count == 0 || Dist(pts[pts.Count - 1], (a.X, a.Y)) >= 1e-6)
                        pts.Add((a.X, a.Y));
                    if (!path.IsClosed || i < segCount - 1)
                    {
                        if (Dist(pts[pts.Count - 1], (b.X, b.Y)) >= 1e-6)
                            pts.Add((b.X, b.Y));
                    }
                }
            }
        }
        return pts;
    }

    private static (List<(double X, double Y)> Points, List<double> Bulges) DeduplicatePointsWithBulges(
        IReadOnlyList<(double X, double Y)>? rawPoints,
        IReadOnlyList<double>? rawBulges,
        bool isClosed)
    {
        var pts = new List<(double X, double Y)>();
        var bulges = new List<double>();
        if (rawPoints == null) return (pts, bulges);

        for (int i = 0; i < rawPoints.Count; i++)
        {
            var p = rawPoints[i];
            if (double.IsNaN(p.X) || double.IsInfinity(p.X) || double.IsNaN(p.Y) || double.IsInfinity(p.Y))
                continue;

            double b = (rawBulges != null && i < rawBulges.Count) ? rawBulges[i] : 0.0;
            if (double.IsNaN(b) || double.IsInfinity(b)) b = 0.0;
            b = Math.Max(-100.0, Math.Min(100.0, b));

            if (pts.Count > 0)
            {
                var prev = pts[pts.Count - 1];
                double dx = p.X - prev.X;
                double dy = p.Y - prev.Y;
                if (dx * dx + dy * dy < 1e-12)
                {
                    bulges[bulges.Count - 1] = b;
                    continue;
                }
            }
            pts.Add(p);
            bulges.Add(b);
        }

        if (isClosed && pts.Count >= 2)
        {
            var first = pts[0];
            var last = pts[pts.Count - 1];
            double dx = first.X - last.X;
            double dy = first.Y - last.Y;
            if (dx * dx + dy * dy < 1e-12)
            {
                pts.RemoveAt(pts.Count - 1);
                bulges.RemoveAt(bulges.Count - 1);
            }
        }

        if (!isClosed && bulges.Count > 0)
            bulges[bulges.Count - 1] = 0.0;

        return (pts, bulges);
    }

    private static List<(double X, double Y)> DeduplicatePoints(IReadOnlyList<(double X, double Y)>? rawPoints, bool isClosed)
        => DeduplicatePointsWithBulges(rawPoints, null, isClosed).Points;

    private static double Dist((double X, double Y) a, (double X, double Y) b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static (double X, double Y) Lerp((double X, double Y) a, (double X, double Y) b, double t)
        => (a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
}
