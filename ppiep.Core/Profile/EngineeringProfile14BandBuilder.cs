using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ppiep.Core;

public enum SheetPaperSize
{
    SingleContinuous,
    A1,
    A3
}

public sealed record Profile14BandOptions(
    double HorizontalScale = 500.0,
    double VerticalScale = 100.0,
    SheetPaperSize PaperSize = SheetPaperSize.SingleContinuous,
    bool DrawHglEgl = true,
    double MinLabelGapModelM = 12.0,
    double OriginX = 0.0,
    double OriginY = 0.0,
    double FrostDepthM = 0.0,
    IReadOnlyList<CrossingUtilityInput>? Crossings = null);

public sealed record PaginatedProfileSheet(
    int SheetIndex,
    int TotalSheets,
    double FromStationM,
    double ToStationM,
    ShowcaseDrawingPlan Plan);

public static class EngineeringProfile14BandBuilder
{
    private const string LayerGround = "PPIEP_PROFILE_GROUND";
    private const string LayerPipe = "PPIEP_PROFILE_PIPE";
    private const string LayerHgl = "PPIEP_PROFILE_HGL";
    private const string LayerEgl = "PPIEP_PROFILE_EGL";
    private const string LayerMh = "PPIEP_PROFILE_MH";
    private const string LayerUtil = "PPIEP_PROFILE_UTIL";
    private const string LayerBand = "PPIEP_PROFILE_BAND";
    private const string LayerFrame = "PPIEP_PROFILE_FRAME";
    private const string LayerBadge = "PPIEP_KDS_BADGE";

    public static readonly string[] Band14Titles =
    {
        "측점",
        "단거리(m)",
        "누가거리(m)",
        "지반고(m)",
        "관저고(m)",
        "관정고(m)",
        "토피고(m)",
        "굴착심도(m)",
        "관경/관종",
        "연장/구배(%)",
        "유속/충수율",
        "맨홀/낙차(m)",
        "포장/지층",
        "지장물/비고"
    };

    public static double EffectiveSheetSpanM(SheetPaperSize paper, double horizontalScale)
    {
        double h = horizontalScale > 0 ? horizontalScale : 500.0;
        return paper switch
        {
            SheetPaperSize.A1 => Math.Max(50.0, 0.62 * h),
            SheetPaperSize.A3 => Math.Max(30.0, 0.30 * h),
            _ => double.PositiveInfinity
        };
    }

    public static IReadOnlyList<PaginatedProfileSheet> Build14BandPlan(
        LongitudinalAutoDesignResult design,
        Profile14BandOptions? options = null)
    {
        if (design == null) throw new ArgumentNullException(nameof(design));
        if (design.Errors.Count > 0 || design.Nodes.Count < 2)
            throw new InvalidOperationException("14행 종단 작도에는 오류가 없는 2개 이상의 설계 측점이 필요합니다.");

        Profile14BandOptions opts = options ?? new Profile14BandOptions();
        double hDen = opts.HorizontalScale > 0 ? opts.HorizontalScale : 500.0;
        double vDen = opts.VerticalScale > 0 ? opts.VerticalScale : 100.0;
        double vex = Math.Max(1.0, Math.Min(hDen / vDen, 20.0));

        double startCh = design.Nodes[0].ChainageM;
        double endCh = design.Nodes[design.Nodes.Count - 1].ChainageM;
        double totalLen = Math.Max(1.0, endCh - startCh);
        double maxSpan = EffectiveSheetSpanM(opts.PaperSize, hDen);

        var ranges = new List<(double From, double To)>();
        if (double.IsInfinity(maxSpan) || totalLen <= maxSpan + 1e-6)
        {
            ranges.Add((startCh, endCh));
        }
        else
        {
            double cur = startCh;
            while (cur < endCh - 1e-6)
            {
                double next = Math.Min(endCh, cur + maxSpan);
                ranges.Add((cur, next));
                cur = next;
            }
        }

        int totalSheets = ranges.Count;
        var sheets = new List<PaginatedProfileSheet>(totalSheets);
        for (int sIdx = 0; sIdx < totalSheets; sIdx++)
        {
            var (fromM, toM) = ranges[sIdx];
            ShowcaseDrawingPlan plan = BuildSingleSheet(
                design, opts, hDen, vDen, vex, sIdx + 1, totalSheets, fromM, toM);
            sheets.Add(new PaginatedProfileSheet(sIdx + 1, totalSheets, fromM, toM, plan));
        }

        return sheets;
    }

    public static ShowcaseDrawingPlan MergeSheetsToSinglePlan(
        IReadOnlyList<PaginatedProfileSheet> sheets,
        double sheetGapY = 185.0)
    {
        if (sheets == null || sheets.Count == 0)
            throw new ArgumentException("병합할 종단 시트가 없습니다.", nameof(sheets));
        if (sheets.Count == 1)
            return sheets[0].Plan;

        var segs = new List<ShowcaseSegment2D>();
        var circs = new List<ShowcaseCircle2D>();
        var labels = new List<ShowcaseLabel2D>();
        var artifacts = new List<string>();
        var badges = new List<string>();

        for (int i = 0; i < sheets.Count; i++)
        {
            double dy = -i * sheetGapY;
            ShowcaseDrawingPlan p = sheets[i].Plan;
            foreach (ShowcaseSegment2D s in p.Segments)
                segs.Add(s with { Y1 = s.Y1 + dy, Y2 = s.Y2 + dy });
            foreach (ShowcaseCircle2D c in p.Circles)
                circs.Add(c with { Cy = c.Cy + dy });
            foreach (ShowcaseLabel2D lb in p.Labels)
                labels.Add(lb with { Y = lb.Y + dy });
            artifacts.AddRange(p.Artifacts);
            if (i == 0) badges.AddRange(p.KdsBadges);
        }

        badges.Add($"[도곽] 총 {sheets.Count}매 분할");
        return new ShowcaseDrawingPlan(
            sheets[0].Plan.ProjectTitle,
            $"{sheets[0].Plan.ProjectTitle} · 총 {sheets.Count}매 도곽 분할",
            segs, circs, labels, artifacts, badges);
    }

    private static ShowcaseDrawingPlan BuildSingleSheet(
        LongitudinalAutoDesignResult design,
        Profile14BandOptions opts,
        double hDen,
        double vDen,
        double vex,
        int sheetIndex,
        int totalSheets,
        double fromM,
        double toM)
    {
        var segments = new List<ShowcaseSegment2D>();
        var circles = new List<ShowcaseCircle2D>();
        var labels = new List<ShowcaseLabel2D>();
        var badges = new List<string>();
        var artifacts = new List<string>();

        var sheetSegs = new List<DesignedPipeSegment>();
        var sheetNodes = new List<DesignedStationNode>();
        for (int i = 0; i < design.Segments.Count; i++)
        {
            double c0 = design.Nodes[i].ChainageM;
            double c1 = design.Nodes[i + 1].ChainageM;
            if (c1 >= fromM - 1e-6 && c0 <= toM + 1e-6)
                sheetSegs.Add(design.Segments[i]);
        }

        foreach (DesignedStationNode nd in design.Nodes)
        {
            if (nd.ChainageM >= fromM - 1e-6 && nd.ChainageM <= toM + 1e-6)
                sheetNodes.Add(nd);
        }

        if (sheetNodes.Count == 0)
            sheetNodes.Add(design.Nodes[0]);

        double minEl = sheetNodes.Min(n => Math.Min(n.OutgoingInvertM, n.IncomingInvertM));
        double maxEl = sheetNodes.Max(n => Math.Max(n.GroundElevM, n.EglElevM));
        foreach (DesignedPipeSegment sg in sheetSegs)
        {
            minEl = Math.Min(minEl, Math.Min(sg.UpstreamInvertM, sg.DownstreamInvertM));
        }
        if (opts.Crossings != null)
        {
            foreach (CrossingUtilityInput cr in opts.Crossings)
            {
                if (cr.ChainageM < fromM - 1e-6 || cr.ChainageM > toM + 1e-6) continue;
                minEl = Math.Min(minEl, cr.CenterElevM - cr.OuterDiameterM * 0.5);
                maxEl = Math.Max(maxEl, cr.CenterElevM + cr.OuterDiameterM * 0.5);
            }
        }

        double datum = Math.Floor(minEl) - 2.0;
        double spanM = Math.Max(10.0, toM - fromM);
        double ox = opts.OriginX;
        double oy = opts.OriginY;

        double MapX(double ch) => ox + (ch - fromM);
        double MapY(double el) => oy + (el - datum) * vex;

        double elRange = Math.Max(2.0, maxEl - datum);
        double gridStepM = elRange <= 8.0 ? 1.0 : (elRange <= 20.0 ? 2.0 : 5.0);
        double axisTopEl = Math.Ceiling(maxEl + 0.5);
        double axisRightX = ox + spanM + 12.0;
        segments.Add(new ShowcaseSegment2D(ox, oy, ox, MapY(axisTopEl), LayerBand, 7));
        for (double el = Math.Ceiling(datum / gridStepM) * gridStepM; el <= axisTopEl + 1e-6; el += gridStepM)
        {
            double gyLine = MapY(el);
            segments.Add(new ShowcaseSegment2D(ox - 1.5, gyLine, ox, gyLine, LayerBand, 7));
            segments.Add(new ShowcaseSegment2D(ox, gyLine, axisRightX, gyLine, LayerBand, 9));
            labels.Add(new ShowcaseLabel2D(
                ox - 2.4,
                gyLine,
                $"{el:0.0}",
                1.7,
                LayerBand,
                8));
        }
        labels.Add(new ShowcaseLabel2D(ox - 18.0, oy, $"DL={datum:0.0}m", 2.0, LayerBand, 7));

        for (int i = 0; i < design.Segments.Count; i++)
        {
            DesignedStationNode n0 = design.Nodes[i];
            DesignedStationNode n1 = design.Nodes[i + 1];
            double c0 = n0.ChainageM, c1 = n1.ChainageM;
            if (c1 < fromM - 1e-6 || c0 > toM + 1e-6) continue;

            double clip0 = Math.Max(c0, fromM);
            double clip1 = Math.Min(c1, toM);
            if (clip1 <= clip0 + 1e-9) continue;

            double f0 = (clip0 - c0) / (c1 - c0);
            double f1 = (clip1 - c0) / (c1 - c0);
            double x0 = MapX(clip0), x1 = MapX(clip1);

            double g0 = n0.GroundElevM + (n1.GroundElevM - n0.GroundElevM) * f0;
            double g1 = n0.GroundElevM + (n1.GroundElevM - n0.GroundElevM) * f1;
            segments.Add(new ShowcaseSegment2D(x0, MapY(g0), x1, MapY(g1), LayerGround, 2));

            if (opts.FrostDepthM > 1e-6)
            {
                double fr0 = g0 - opts.FrostDepthM;
                double fr1 = g1 - opts.FrostDepthM;
                double segLen = Math.Max(1e-3, x1 - x0);
                int dashes = Math.Max(1, (int)Math.Floor(segLen / 4.0));
                for (int dIdx = 0; dIdx < dashes; dIdx++)
                {
                    double u0 = (double)dIdx / dashes;
                    double u1 = Math.Min(1.0, (dIdx + 0.62) / dashes);
                    double dx0 = x0 + (x1 - x0) * u0;
                    double dx1 = x0 + (x1 - x0) * u1;
                    double dy0 = MapY(fr0 + (fr1 - fr0) * u0);
                    double dy1 = MapY(fr0 + (fr1 - fr0) * u1);
                    segments.Add(new ShowcaseSegment2D(dx0, dy0, dx1, dy1, LayerUtil, 4));
                }
            }

            DesignedPipeSegment sg = design.Segments[i];
            double dM = sg.DiameterMm / 1000.0;
            double inv0 = sg.UpstreamInvertM + (sg.DownstreamInvertM - sg.UpstreamInvertM) * f0;
            double inv1 = sg.UpstreamInvertM + (sg.DownstreamInvertM - sg.UpstreamInvertM) * f1;
            short pCol = (short)(i % 2 == 0 ? 4 : 3);
            segments.Add(new ShowcaseSegment2D(x0, MapY(inv0), x1, MapY(inv1), LayerPipe, pCol));
            segments.Add(new ShowcaseSegment2D(x0, MapY(inv0 + dM), x1, MapY(inv1 + dM), LayerPipe, pCol));

            if (opts.DrawHglEgl)
            {
                double h0 = n0.HglElevM + (n1.HglElevM - n0.HglElevM) * f0;
                double h1 = n0.HglElevM + (n1.HglElevM - n0.HglElevM) * f1;
                double e0 = n0.EglElevM + (n1.EglElevM - n0.EglElevM) * f0;
                double e1 = n0.EglElevM + (n1.EglElevM - n0.EglElevM) * f1;
                segments.Add(new ShowcaseSegment2D(x0, MapY(h0), x1, MapY(h1), LayerHgl, 5));
                segments.Add(new ShowcaseSegment2D(x0, MapY(e0), x1, MapY(e1), LayerEgl, 6));
            }
        }

        double bandRowH = 5.5;
        double bandTop = oy - 6.0;
        int rows = Band14Titles.Length;
        double bandBottom = bandTop - bandRowH * rows;
        double labelLeft = ox - 44.0;

        var nodeXs = sheetNodes.Select(n => MapX(n.ChainageM)).ToArray();
        var labelXs = new double[sheetNodes.Count];
        for (int i = 0; i < sheetNodes.Count; i++)
        {
            double lx = nodeXs[i];
            if (i > 0 && lx - labelXs[i - 1] < opts.MinLabelGapModelM)
                lx = labelXs[i - 1] + opts.MinLabelGapModelM;
            labelXs[i] = lx;
        }

        double maxLabelX = labelXs.Length > 0 ? labelXs[labelXs.Length - 1] + 18.0 : ox + spanM + 24.0;
        double bandRight = Math.Max(ox + spanM + 22.0, maxLabelX);

        for (int r = 0; r <= rows; r++)
        {
            double y = bandTop - r * bandRowH;
            segments.Add(new ShowcaseSegment2D(labelLeft, y, bandRight, y, LayerBand, 7));
            if (r < rows)
            {
                labels.Add(new ShowcaseLabel2D(
                    ox - 22.0,
                    y - bandRowH * 0.5,
                    Band14Titles[r],
                    2.0,
                    LayerBand,
                    7,
                    Centered: true));
            }
        }

        segments.Add(new ShowcaseSegment2D(labelLeft, bandTop, labelLeft, bandBottom, LayerBand, 7));
        segments.Add(new ShowcaseSegment2D(ox, bandTop, ox, bandBottom, LayerBand, 7));
        segments.Add(new ShowcaseSegment2D(bandRight, bandTop, bandRight, bandBottom, LayerBand, 7));

        for (int i = 0; i < sheetNodes.Count; i++)
        {
            DesignedStationNode nd = sheetNodes[i];
            double sx = nodeXs[i];
            double txStation = labelXs[i] + 5.5;
            double spanNext = i + 1 < sheetNodes.Count ? labelXs[i + 1] - labelXs[i] : 0.0;
            double txInterval = (i + 1 < sheetNodes.Count && spanNext >= 12.0)
                ? (labelXs[i] + labelXs[i + 1]) * 0.5
                : txStation;
            double yG = MapY(nd.GroundElevM);
            double yI = MapY(nd.OutgoingInvertM);
            double yIn = MapY(nd.IncomingInvertM);
            double yBot = Math.Min(yI, yIn);

            segments.Add(new ShowcaseSegment2D(sx - 1.1, yG, sx - 1.1, yBot, LayerMh, 1));
            segments.Add(new ShowcaseSegment2D(sx + 1.1, yG, sx + 1.1, yBot, LayerMh, 1));
            segments.Add(new ShowcaseSegment2D(sx - 1.1, yBot, sx + 1.1, yBot, LayerMh, 1));
            circles.Add(new ShowcaseCircle2D(sx, yG + 1.4, 1.3, LayerMh, 1));
            labels.Add(new ShowcaseLabel2D(sx, yG + 3.4, nd.StationId, 1.9, LayerMh, 7, Centered: true));

            if (nd.DropManholeRequired || nd.DropHeightM > 0.05)
            {
                segments.Add(new ShowcaseSegment2D(sx - 2.0, yIn, sx - 1.1, yIn, LayerMh, 30));
                segments.Add(new ShowcaseSegment2D(sx - 2.0, yIn, sx - 2.0, yI, LayerMh, 30));
                segments.Add(new ShowcaseSegment2D(sx - 2.0, yI, sx - 1.1, yI, LayerMh, 30));
                labels.Add(new ShowcaseLabel2D(sx + 1.6, (yIn + yI) * 0.5, $"부관 {nd.DropHeightM:0.00}m", 1.7, LayerMh, 30));
            }

            segments.Add(new ShowcaseSegment2D(sx, bandTop, sx, bandTop + 1.0, LayerBand, 8));
            if (Math.Abs(labelXs[i] - sx) > 0.5)
            {
                segments.Add(new ShowcaseSegment2D(sx, bandTop, labelXs[i], bandTop - 1.2, LayerBand, 6));
                segments.Add(new ShowcaseSegment2D(labelXs[i], bandTop - 1.2, labelXs[i], bandBottom, LayerBand, 8));
            }
            else
            {
                segments.Add(new ShowcaseSegment2D(sx, bandTop, sx, bandBottom, LayerBand, 8));
            }

            double prevCh = nd.Index > 0 ? design.Nodes[nd.Index - 1].ChainageM : nd.ChainageM;
            double stepDist = nd.Index > 0 ? nd.ChainageM - prevCh : 0.0;
            DesignedPipeSegment? outSeg = nd.Index < design.Segments.Count ? design.Segments[nd.Index] : null;
            double nextDist = outSeg != null ? outSeg.LengthM : stepDist;

            string[] vals =
            {
                nd.StationId,
                outSeg != null ? nextDist.ToString("0.##", CultureInfo.InvariantCulture) : "-",
                nd.ChainageM.ToString("0.##", CultureInfo.InvariantCulture),
                nd.GroundElevM.ToString("0.00", CultureInfo.InvariantCulture),
                nd.OutgoingInvertM.ToString("0.00", CultureInfo.InvariantCulture),
                nd.CrownElevM.ToString("0.00", CultureInfo.InvariantCulture),
                nd.CoverDepthM.ToString("0.00", CultureInfo.InvariantCulture),
                nd.ExcavationDepthM.ToString("0.00", CultureInfo.InvariantCulture),
                outSeg != null ? $"D{outSeg.DiameterMm:0}/{design.PipeMaterial}" : $"D{nd.DiameterMm:0}/{design.PipeMaterial}",
                outSeg != null ? $"{outSeg.LengthM:0.#}/{outSeg.SlopePct:0.00}%" : "-",
                outSeg != null ? $"{outSeg.VelocityMps:0.00}/{(outSeg.FillingRatio * 100):0}%" : "-",
                nd.DropManholeRequired ? $"부관 {nd.DropHeightM:0.00}" : $"{nd.DropHeightM:0.00}",
                $"{nd.PavementType}/{nd.SoilType}",
                string.IsNullOrEmpty(nd.UtilityNote) ? (nd.CoverPass ? "적정" : "토피미달") : nd.UtilityNote
            };

            for (int r = 0; r < rows; r++)
            {
                bool isIntervalRow = r == 1 || r == 8 || r == 9 || r == 10 || r == 12;
                if (isIntervalRow && outSeg == null && r != 12) continue;
                double tx = isIntervalRow ? txInterval : txStation;
                short colIdx = r == 6 && !nd.CoverPass ? (short)1 : (r == 4 ? (short)4 : (short)7);
                labels.Add(new ShowcaseLabel2D(
                    tx,
                    bandTop - bandRowH * (r + 0.5),
                    vals[r],
                    1.75,
                    LayerBand,
                    colIdx,
                    Centered: true));
            }
        }

        foreach (AuxiliaryManholeCandidate aux in design.AuxiliaryManholes)
        {
            if (aux.ChainageM < fromM - 1e-6 || aux.ChainageM > toM + 1e-6) continue;
            double ax = MapX(aux.ChainageM);
            double ag = MapY(aux.InterpolatedGroundM);
            double ai = MapY(aux.InterpolatedInvertM);
            segments.Add(new ShowcaseSegment2D(ax, ag, ax, ai, LayerUtil, 30));
            circles.Add(new ShowcaseCircle2D(ax, ag + 1.2, 0.9, LayerUtil, 30));
            labels.Add(new ShowcaseLabel2D(ax, ag + 2.8, $"보조MH({aux.ChainageM:0.#})", 1.8, LayerUtil, 30, Centered: true));
        }

        if (opts.Crossings != null)
        {
            foreach (CrossingUtilityInput cr in opts.Crossings)
            {
                if (cr.ChainageM < fromM - 1e-6 || cr.ChainageM > toM + 1e-6) continue;
                double cx = MapX(cr.ChainageM);
                double cy = MapY(cr.CenterElevM);
                double rDraw = Math.Max(0.45, Math.Min(2.2, cr.OuterDiameterM * 0.5 * Math.Min(vex, 4.0)));
                circles.Add(new ShowcaseCircle2D(cx, cy, rDraw, LayerUtil, 1));
                segments.Add(new ShowcaseSegment2D(cx, cy + rDraw, cx, cy + rDraw + 3.2, LayerUtil, 1));
                labels.Add(new ShowcaseLabel2D(
                    cx,
                    cy + rDraw + 4.3,
                    $"{cr.Name} D{cr.OuterDiameterM * 1000:0} (EL {cr.CenterElevM:0.00})",
                    1.7,
                    LayerUtil,
                    1,
                    Centered: true));
            }
        }

        foreach (AppurtenanceCandidate app in design.Appurtenances)
        {
            if (app.ChainageM < fromM - 1e-6 || app.ChainageM > toM + 1e-6) continue;
            double ax = MapX(app.ChainageM);
            double ay = MapY(app.ElevM);
            circles.Add(new ShowcaseCircle2D(ax, ay + 1.5, 0.85, LayerUtil, 5));
            labels.Add(new ShowcaseLabel2D(ax, ay + 3.0, app.Kind, 1.7, LayerUtil, 5, Centered: true));
        }

        double topY = MapY(maxEl) + 12.0;
        if (opts.PaperSize != SheetPaperSize.SingleContinuous)
        {
            double frameL = labelLeft - 6.0;
            double frameR = bandRight + 6.0;
            double frameB = bandBottom - 6.0;
            double frameT = topY + 12.0;
            segments.Add(new ShowcaseSegment2D(frameL, frameB, frameR, frameB, LayerFrame, 7));
            segments.Add(new ShowcaseSegment2D(frameR, frameB, frameR, frameT, LayerFrame, 7));
            segments.Add(new ShowcaseSegment2D(frameR, frameT, frameL, frameT, LayerFrame, 7));
            segments.Add(new ShowcaseSegment2D(frameL, frameT, frameL, frameB, LayerFrame, 7));

            if (sheetIndex > 1)
                labels.Add(new ShowcaseLabel2D(ox, topY + 5.0, $"MATCH LINE ({RecentSourceStore.FormatStation(fromM)})", 2.6, LayerFrame, 6));
            if (sheetIndex < totalSheets)
                labels.Add(new ShowcaseLabel2D(MapX(toM), topY + 5.0, $"MATCH LINE ({RecentSourceStore.FormatStation(toM)})", 2.6, LayerFrame, 6, Centered: true));
        }

        badges.Add(design.CoverFailCount == 0
            ? "[KDS] 최소토피 PASS"
            : $"[KDS] 토피미달 {design.CoverFailCount}개소");
        badges.Add($"[수리] 유속미달/초과 {design.VelocityFailCount}구간 · 부관 {design.DropManholeCount}개소 · 보조MH {design.AuxiliaryManholes.Count}개소");

        string sheetTag = totalSheets > 1 ? $" [{opts.PaperSize} {sheetIndex}/{totalSheets}]" : "";
        string alignKor = design.JointAlignment switch
        {
            PipeJointAlignment.WaterSurface => "수면접합",
            PipeJointAlignment.Invert => "관저접합",
            _ => "관정접합",
        };
        string title = $"{design.RouteId}{sheetTag} — 14행 종단면도 ({RecentSourceStore.FormatStation(fromM)}~{RecentSourceStore.FormatStation(toM)} · H=1:{hDen:0} V=1:{vDen:0} · {alignKor}) | {string.Join(" · ", badges)}";
        labels.Add(new ShowcaseLabel2D(labelLeft, topY, title, 3.0, LayerBadge, 7));
        labels.Add(new ShowcaseLabel2D(
            labelLeft,
            topY - 4.2,
            "[범례] 지반선(GL:황색) · 계획관로(INV/CROWN:청/녹) · HGL(청색) · EGL(자색) · 동결선(하늘점선) · 맨홀/부관(적/주황)",
            2.0,
            LayerBand,
            8));

        return new ShowcaseDrawingPlan(design.RouteId, title, segments, circles, labels, artifacts, badges);
    }
}
