using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ppiep.Core;

public static class EngineeringPreviewLimits
{
    public const int MaxShapes = 600;
    public const int MaxPaperSheetShapes = 2_400;
    public const int MaxLabels = 60;
    public const int MaxSeriesPoints = 200;
    public const int MaxMultiPlotFrames = 120;
    public const int MaxScanEntities = 200_000;
    public const int MaxRawSegments = 20_000;
    public const int MaxRawTexts = 30_000;
}

public enum PreviewCompareMode
{
    Before,
    After,
    Compare
}

public sealed record PreviewLine(
    double X1,
    double Y1,
    double X2,
    double Y2,
    string ColorHex,
    double Thickness = 1.5,
    bool Dashed = false,
    bool PreserveColor = false);

public sealed record PreviewRect(
    double X,
    double Y,
    double Width,
    double Height,
    string StrokeHex,
    string? FillHex = null,
    double Thickness = 1.5,
    bool Dashed = false,
    bool PreserveColor = false,
    byte FillAlpha = 140,
    bool DropShadow = false);

public sealed record PreviewCircle(
    double Cx,
    double Cy,
    double Radius,
    string StrokeHex,
    string? FillHex = null,
    double Thickness = 1.5,
    bool PreserveColor = false);

public sealed record PreviewPolygon(
    IReadOnlyList<(double X, double Y)> Points,
    string StrokeHex,
    string? FillHex = null,
    double Thickness = 1.5);

public sealed record PreviewLabel(
    double X,
    double Y,
    string Text,
    string ColorHex,
    double FontSize = 11.0,
    bool Bold = false,
    bool Centered = false);

public sealed record PreviewKpiBadge(
    string Label,
    string Value,
    bool IsWarning = false,
    bool IsError = false,
    string? DetailTooltip = null);

public sealed record PreviewLayerSet(
    IReadOnlyList<PreviewLine> Lines,
    IReadOnlyList<PreviewRect> Rects,
    IReadOnlyList<PreviewCircle> Circles,
    IReadOnlyList<PreviewPolygon> Polygons,
    IReadOnlyList<PreviewLabel> Labels)
{
    public int ShapeCount => Lines.Count + Rects.Count + Circles.Count + Polygons.Count;
}

public sealed record EngineeringPreviewScene(
    string Title,
    string Subtitle,
    double MinX,
    double MinY,
    double MaxX,
    double MaxY,
    PreviewLayerSet Before,
    PreviewLayerSet After,
    IReadOnlyList<PreviewKpiBadge> Badges,
    bool Truncated,
    int SourceCount,
    int RenderedCount,
    bool PaperSheetMode = false);

internal sealed class MutableLayerSet
{
    public readonly List<PreviewLine> Lines = new();
    public readonly List<PreviewRect> Rects = new();
    public readonly List<PreviewCircle> Circles = new();
    public readonly List<PreviewPolygon> Polygons = new();
    public readonly List<PreviewLabel> Labels = new();

    public PreviewLayerSet FreezeAndCap(out bool capped, int maxShapes = EngineeringPreviewLimits.MaxShapes)
    {
        capped = false;
        int shapeBudget = Math.Max(1, maxShapes);

        var rects = new List<PreviewRect>();
        foreach (var r in Rects)
        {
            if (shapeBudget <= 0) { capped = true; break; }
            rects.Add(r);
            shapeBudget--;
        }

        var polys = new List<PreviewPolygon>();
        foreach (var p in Polygons)
        {
            if (shapeBudget <= 0) { capped = true; break; }
            polys.Add(p);
            shapeBudget--;
        }

        var lines = new List<PreviewLine>();
        foreach (var l in Lines)
        {
            if (shapeBudget <= 0) { capped = true; break; }
            lines.Add(l);
            shapeBudget--;
        }

        var circles = new List<PreviewCircle>();
        foreach (var c in Circles)
        {
            if (shapeBudget <= 0) { capped = true; break; }
            circles.Add(c);
            shapeBudget--;
        }

        var labels = new List<PreviewLabel>();
        foreach (var lb in Labels)
        {
            if (labels.Count >= EngineeringPreviewLimits.MaxLabels) { capped = true; break; }
            labels.Add(lb);
        }

        return new PreviewLayerSet(lines, rects, circles, polys, labels);
    }
}

public static class EngineeringPreviewBuilder
{
    private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

        public static (double HScale, double VScale) RecommendProfileScales(double totalLengthM, double elevSpanM)
    {
        double len = IsFinite(totalLengthM) && totalLengthM > 0 ? totalLengthM : 200.0;
        double span = IsFinite(elevSpanM) && elevSpanM > 0 ? elevSpanM : 5.0;

        double hScale;
        double vScale;
        if (len <= 120.0) { hScale = 200.0; vScale = 50.0; }
        else if (len <= 450.0) { hScale = 500.0; vScale = 100.0; }
        else if (len <= 1200.0) { hScale = 1000.0; vScale = 200.0; }
        else { hScale = 2000.0; vScale = 200.0; }

        if (span / (vScale / 1000.0) > 220.0)
        {
            vScale = vScale switch
            {
                <= 50.0 => 100.0,
                <= 100.0 => 200.0,
                _ => 500.0
            };
        }
        return (hScale, vScale);
    }

        public static string FormatExcelRangeAddress(int minRow, int minCol, int maxRow, int maxCol)
    {
        int r1 = Math.Max(1, Math.Min(minRow, maxRow));
        int r2 = Math.Max(1, Math.Max(minRow, maxRow));
        int c1 = Math.Max(1, Math.Min(minCol, maxCol));
        int c2 = Math.Max(1, Math.Max(minCol, maxCol));
        return $"{ToExcelCol(c1)}{r1}:{ToExcelCol(c2)}{r2}";
    }

    private static string ToExcelCol(int col)
    {
        var chars = new Stack<char>();
        int n = Math.Max(1, col);
        while (n > 0)
        {
            int rem = (n - 1) % 26;
            chars.Push((char)('A' + rem));
            n = (n - 1) / 26;
        }
        return new string(chars.ToArray());
    }

    private static string F(double v, string fmt = "0.##") =>
        IsFinite(v) ? v.ToString(fmt, CultureInfo.InvariantCulture) : "0";

    private static List<T> SampleUniform<T>(IReadOnlyList<T> items, int maxCount, out bool truncated)
    {
        if (items == null || items.Count == 0)
        {
            truncated = false;
            return new List<T>();
        }
        if (items.Count <= maxCount)
        {
            truncated = false;
            return items.ToList();
        }
        truncated = true;
        var sampled = new List<T>(maxCount);
        if (maxCount == 1)
        {
            sampled.Add(items[0]);
            return sampled;
        }
        for (int i = 0; i < maxCount; i++)
        {
            int idx = (int)Math.Round(i * (items.Count - 1.0) / (maxCount - 1.0));
            idx = Math.Max(0, Math.Min(items.Count - 1, idx));
            sampled.Add(items[idx]);
        }
        return sampled;
    }

    private static (double MinX, double MinY, double MaxX, double MaxY) ComputeBounds(
        PreviewLayerSet a, PreviewLayerSet b)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;

        void Expand(double x, double y)
        {
            if (!IsFinite(x) || !IsFinite(y)) return;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }

        void ScanLayer(PreviewLayerSet s)
        {
            foreach (var l in s.Lines) { Expand(l.X1, l.Y1); Expand(l.X2, l.Y2); }
            foreach (var r in s.Rects) { Expand(r.X, r.Y); Expand(r.X + r.Width, r.Y + r.Height); }
            foreach (var c in s.Circles) { Expand(c.Cx - c.Radius, c.Cy - c.Radius); Expand(c.Cx + c.Radius, c.Cy + c.Radius); }
            foreach (var p in s.Polygons) foreach (var pt in p.Points) Expand(pt.X, pt.Y);
            foreach (var lb in s.Labels) Expand(lb.X, lb.Y);
        }

        ScanLayer(a);
        ScanLayer(b);

        if (!IsFinite(minX) || !IsFinite(maxX))
            return (0, 0, 100, 60);

        double baseW = Math.Max(1.0, maxX - minX);
        double baseH = Math.Max(1.0, maxY - minY);
        double worldPerPx = Math.Max(baseW / 440.0, baseH / 280.0);

        void ExpandLabel(PreviewLabel lb)
        {
            double pxW = Math.Max(lb.FontSize, PlanPipeMetadata.EstimateCadTextWidth(lb.Text, lb.FontSize));
            double pxH = lb.FontSize;
            double wExt = pxW * worldPerPx;
            double hExt = pxH * worldPerPx;
            Expand(lb.Centered ? lb.X - wExt * 0.5 : lb.X, lb.Y - hExt * 0.5);
            Expand(lb.Centered ? lb.X + wExt * 0.5 : lb.X + wExt, lb.Y + hExt * 0.6);
        }

        foreach (PreviewLabel lb in a.Labels) ExpandLabel(lb);
        foreach (PreviewLabel lb in b.Labels) ExpandLabel(lb);

        double w = Math.Max(1.0, maxX - minX);
        double h = Math.Max(1.0, maxY - minY);
        return (minX - w * 0.08, minY - h * 0.14, maxX + w * 0.08, maxY + h * 0.14);
    }

    public static EngineeringPreviewScene ForSingleProfile(
        LongitudinalAutoDesignResult autoRes,
        FrostRegionPreset frost,
        KsPipeSpec pipeSpec)
        => ForSingleProfile(autoRes, frost, pipeSpec, crossings: null, includeEngineeringOverlay: false);

    public static EngineeringPreviewScene ForSingleProfile(
        LongitudinalAutoDesignResult autoRes,
        FrostRegionPreset frost,
        KsPipeSpec pipeSpec,
        IReadOnlyList<CrossingUtilityInput>? crossings,
        bool includeEngineeringOverlay)
    {
        var before = new MutableLayerSet();
        var after = new MutableLayerSet();
        var badges = new List<PreviewKpiBadge>();

        if (autoRes == null || autoRes.Errors.Count > 0 || autoRes.Nodes.Count == 0)
        {
            badges.Add(new PreviewKpiBadge("설계 상태", autoRes?.Errors.FirstOrDefault() ?? "입력 데이터 대기", IsWarning: true));
            before.Labels.Add(new PreviewLabel(50, 35, "지반고·측점 표본이 입력되면 적용 전 지반선이 표시됩니다.", "#64748B", 12, true));
            after.Labels.Add(new PreviewLabel(50, 35, "KDS 57/61 관저고·HGL/EGL 설계 결과가 표시됩니다.", "#2563EB", 12, true));
            var bl = before.FreezeAndCap(out _);
            var al = after.FreezeAndCap(out _);
            return new EngineeringPreviewScene("단일종단 미리보기", "데이터 대기", 0, 0, 100, 60, bl, al, badges, false, 0, 0);
        }

        int srcCount = autoRes.Nodes.Count;
        int shapeLimitedPoints = (EngineeringPreviewLimits.MaxShapes + 6) / 8;
        int sampleLimit = Math.Min(EngineeringPreviewLimits.MaxSeriesPoints, shapeLimitedPoints);
        var nodes = SampleUniform(autoRes.Nodes, sampleLimit, out bool sampledTrunc);
        double minSta = nodes[0].ChainageM;
        double spanSta = Math.Max(10.0, nodes[nodes.Count - 1].ChainageM - minSta);

        double minZ = double.PositiveInfinity, maxZ = double.NegativeInfinity;
        foreach (var n in nodes)
        {
            minZ = Math.Min(minZ, Math.Min(n.OutgoingInvertM, n.IncomingInvertM) - 0.5);
            maxZ = Math.Max(maxZ, Math.Max(n.GroundElevM, Math.Max(n.HglElevM, n.EglElevM)) + 0.5);
        }
        double zSpan = Math.Max(2.0, maxZ - minZ);
        double xScale = 100.0 / spanSta;
        double yScale = 52.0 / zSpan;
        double MapX(double sta) => (sta - minSta) * xScale;
        double MapY(double z) => (z - minZ) * yScale;
        double soilBot = MapY(minZ);

        int labelStep = Math.Max(1, nodes.Count / 10);

        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            double x = MapX(n.ChainageM);
            double yg = MapY(n.GroundElevM);
            double yf = MapY(n.GroundElevM - frost.DesignFrostDepthM);
            double yi = MapY(n.OutgoingInvertM);
            double yc = MapY(n.CrownElevM);
            double yh = MapY(n.HglElevM);
            double ye = MapY(n.EglElevM);

            if (i + 1 < nodes.Count)
            {
                var nxt = nodes[i + 1];
                double nx = MapX(nxt.ChainageM);
                before.Lines.Add(new PreviewLine(x, yg, nx, MapY(nxt.GroundElevM), "#8B5E3C", 2.0));
                double nextYg = MapY(nxt.GroundElevM);
                double nextIn = MapY(nxt.IncomingInvertM);
                int nextIndex = nxt.Index;
                double incomingDiameterMm = nextIndex > 0 && nextIndex < srcCount &&
                    ReferenceEquals(autoRes.Nodes[nextIndex], nxt)
                    ? autoRes.Nodes[nextIndex - 1].DiameterMm : n.DiameterMm;
                double nextInCrown = MapY(nxt.IncomingInvertM + incomingDiameterMm / 1000.0);
                after.Polygons.Add(new PreviewPolygon(
                    new[] { (x, yg), (nx, nextYg), (nx, soilBot), (x, soilBot) },
                    "#C8A88A", "#C2B28F", 0.6));
                after.Lines.Add(new PreviewLine(x, yg, nx, nextYg, "#C8A88A", 1.9));
                after.Lines.Add(new PreviewLine(x, yf, nx, MapY(nxt.GroundElevM - frost.DesignFrostDepthM), "#22B8CF", 1.2, Dashed: true));
                after.Polygons.Add(new PreviewPolygon(
                    new[] { (x, yc), (nx, nextInCrown), (nx, nextIn), (x, yi) },
                    "#8EA4E8", "#E6EAF0", 1.6));
                after.Lines.Add(new PreviewLine(x, yh, nx, MapY(nxt.HglElevM), "#10B981", 1.5));
                after.Lines.Add(new PreviewLine(x, ye, nx, MapY(nxt.EglElevM), "#A78BFA", 1.2, Dashed: true));
            }

            before.Circles.Add(new PreviewCircle(x, yg, 1.1, "#8B5E3C", "#FEF3C7", 1.2));
            after.Rects.Add(new PreviewRect(x - 1.1, yi, 2.2, Math.Max(2.0, yg - yi), "#CBD5E1", "#94A3B8", 1.1));

            bool warn = !n.CoverPass || n.IsFlooded || n.DropManholeRequired;
            string nodeColor = n.IsFlooded || !n.CoverPass ? "#DC2626" : n.DropManholeRequired ? "#D97706" : "#1D4ED8";
            after.Circles.Add(new PreviewCircle(x, yi, warn ? 1.5 : 1.0, nodeColor, warn ? "#FEE2E2" : "#DBEAFE", 1.3));

            if (i % labelStep == 0 || i == nodes.Count - 1)
            {
                before.Labels.Add(new PreviewLabel(x, yg + 2.2, $"{n.StationId} GL {F(n.GroundElevM)}", "#57534E", 9.5));
                string tag = !n.CoverPass ? "토피!" : n.IsFlooded ? "월류!" : n.DropManholeRequired ? "부관" : $"D{(int)n.DiameterMm}";
                after.Labels.Add(new PreviewLabel(x, yg + 2.4, $"{n.StationId} {tag}", nodeColor, 9.5, warn));
            }
        }

        if (includeEngineeringOverlay)
        {
            double elStep = zSpan <= 6.0 ? 1.0 : (zSpan <= 14.0 ? 2.0 : 5.0);
            double startEl = Math.Ceiling(minZ / elStep) * elStep;
            for (double el = startEl; el <= maxZ - 0.1; el += elStep)
            {
                double gy = MapY(el);
                after.Lines.Add(new PreviewLine(0, gy, 100, gy, "#475569", 0.55, Dashed: true));
                after.Labels.Add(new PreviewLabel(-0.6, gy, $"EL {el:0.0}", "#64748B", 8.5));
            }

            foreach (var n in nodes)
            {
                if (n.DropManholeRequired || n.DropHeightM > 0.05)
                {
                    double x = MapX(n.ChainageM);
                    double yIn = MapY(n.IncomingInvertM);
                    double yOut = MapY(n.OutgoingInvertM);
                    after.Lines.Add(new PreviewLine(x - 1.5, yIn, x - 1.5, yOut, "#D97706", 1.8));
                    after.Labels.Add(new PreviewLabel(x + 1.4, (yIn + yOut) * 0.5, $"부관 Δ{F(n.DropHeightM)}", "#B45309", 8.5, true));
                }
            }

            foreach (var aux in autoRes.AuxiliaryManholes.Take(12))
            {
                if (aux.ChainageM < minSta || aux.ChainageM > minSta + spanSta) continue;
                double ax = MapX(aux.ChainageM);
                double ag = MapY(aux.InterpolatedGroundM);
                double ai = MapY(aux.InterpolatedInvertM);
                after.Lines.Add(new PreviewLine(ax, ag, ax, ai, "#F59E0B", 1.2, Dashed: true));
                after.Circles.Add(new PreviewCircle(ax, ag, 0.95, "#D97706", "#FEF3C7", 1.2));
                after.Labels.Add(new PreviewLabel(ax, ag + 1.8, $"보조MH", "#B45309", 8.5));
            }

            foreach (var app in autoRes.Appurtenances.Take(10))
            {
                if (app.ChainageM < minSta || app.ChainageM > minSta + spanSta) continue;
                double ax = MapX(app.ChainageM);
                double ay = MapY(app.ElevM);
                after.Circles.Add(new PreviewCircle(ax, ay + 1.1, 0.9, "#0284C7", "#E0F2FE", 1.2));
                after.Labels.Add(new PreviewLabel(ax, ay + 2.3, app.Kind.Split('(')[0], "#0369A1", 8.5));
            }

            if (crossings != null)
            {
                foreach (var cr in crossings.Take(12))
                {
                    if (cr.ChainageM < minSta || cr.ChainageM > minSta + spanSta) continue;
                    double cx = MapX(cr.ChainageM);
                    double cy = MapY(cr.CenterElevM);
                    double rPx = Math.Max(0.85, Math.Min(2.4, cr.OuterDiameterM * 0.5 * Math.Min(yScale, 5.0)));
                    after.Circles.Add(new PreviewCircle(cx, cy, rPx, "#DC2626", "#FEE2E2", 1.4));
                    after.Labels.Add(new PreviewLabel(cx, cy + rPx + 1.2, $"{cr.Name} D{cr.OuterDiameterM * 1000:0}", "#B91C1C", 8.5, true));
                }
            }

            double topY = MapY(maxZ);
            after.Labels.Add(new PreviewLabel(2.0, topY + 4.4, "범례: GL(갈) · 관로(청) · 동결선(하늘점선) · HGL(녹) · EGL(보라점선)", "#475569", 8.5));
        }

        badges.Add(new PreviewKpiBadge("총 연장", $"{F(autoRes.TotalLengthM, "0.#")} m"));
        badges.Add(new PreviewKpiBadge("권역/관종", $"{frost.KoreanName} · {pipeSpec.KoreanName}"));
        badges.Add(new PreviewKpiBadge("토피 판정",
            autoRes.CoverFailCount == 0 ? "PASS" : $"미달 {autoRes.CoverFailCount}개소",
            IsError: autoRes.CoverFailCount > 0,
            DetailTooltip: autoRes.CoverFailCount > 0
                ? BuildDiagnosticTooltip(
                    "종단 관로 토피고",
                    $"동결심도({F(frost.DesignFrostDepthM)}m) 또는 최소 토피 기준을 만족하지 못하는 측점이 {autoRes.CoverFailCount}개소 있습니다.",
                    "관저고(INV)를 낮추거나 권역/관종·기초 보호 공법을 조정하세요.")
                : null));
        badges.Add(new PreviewKpiBadge("유속 판정",
            autoRes.VelocityFailCount == 0 ? "PASS" : $"이탈 {autoRes.VelocityFailCount}구간",
            IsWarning: autoRes.VelocityFailCount > 0,
            DetailTooltip: autoRes.VelocityFailCount > 0
                ? BuildDiagnosticTooltip(
                    "관로 수리 유속",
                    $"KDS 허용 유속 범위를 벗어난 구간이 {autoRes.VelocityFailCount}구간 있습니다.",
                    "관경(D) 또는 관로 구배를 조정해 허용 유속 범위에 맞추세요.")
                : null));
        badges.Add(new PreviewKpiBadge("부관/보조MH", $"{autoRes.DropManholeCount} / {autoRes.AuxiliaryManholes.Count}"));
        if (autoRes.FloodedNodeCount > 0)
            badges.Add(new PreviewKpiBadge("월류 경고", $"{autoRes.FloodedNodeCount}개소", IsError: true,
                DetailTooltip: BuildDiagnosticTooltip(
                    "맨홀 수리선(HGL)",
                    $"동수경사선(HGL)이 지반고(GL)를 초과해 월류가 예상되는 맨홀이 {autoRes.FloodedNodeCount}개소 있습니다.",
                    "하류 관경을 키우거나 구배를 완만하게 조정해 수리 여유고를 확보하세요.")));

        var bLayer = before.FreezeAndCap(out bool capB);
        var aLayer = after.FreezeAndCap(out bool capA);
        var (bMinX, bMinY, bMaxX, bMaxY) = ComputeBounds(bLayer, aLayer);
        return new EngineeringPreviewScene(
            "단일종단 Before → After 미리보기",
            "적용 전 지반선(GL) 대비 적용 후 관저고·동결선·HGL/EGL 및 KDS 위험구간 표시",
            bMinX, bMinY, bMaxX, bMaxY,
            bLayer, aLayer, badges,
            sampledTrunc || capB || capA, srcCount, nodes.Count);
    }

    public static EngineeringPreviewScene ForCrossSection(
        EngineeringCrossSectionResult engRes,
        int stationIndex,
        FrostRegionPreset frost,
        KsPipeSpec pipeSpec)
    {
        var before = new MutableLayerSet();
        var after = new MutableLayerSet();
        var badges = new List<PreviewKpiBadge>();

        if (engRes == null || engRes.Errors.Count > 0 || engRes.Stations.Count == 0)
        {
            badges.Add(new PreviewKpiBadge("상태", engRes?.Errors.FirstOrDefault() ?? "횡단 데이터 대기", IsWarning: true));
            before.Labels.Add(new PreviewLabel(50, 30, "원지반선 및 기존 포장면이 표시됩니다.", "#64748B", 12, true));
            after.Labels.Add(new PreviewLabel(50, 30, "굴착 터파기·가시설·관기초·매설관·포장복구가 표시됩니다.", "#2563EB", 12, true));
            var bl = before.FreezeAndCap(out _);
            var al = after.FreezeAndCap(out _);
            return new EngineeringPreviewScene("관로횡단 미리보기", "측점 대기", 0, 0, 100, 60, bl, al, badges, false, 0, 0);
        }

        int idx = Math.Max(0, Math.Min(engRes.Stations.Count - 1, stationIndex));
        StationQuantityResult st = engRes.Stations[idx];
        PipeGeometryMetrics pipe = st.Pipe;
        ShoringProfile sh = st.Shoring;

        double gl = pipe.GroundElevM;
        double botY = gl - sh.ExcavationDepthM;
        double halfTop = Math.Max(0.4, sh.TopWidthM * 0.5);
        double halfBot = Math.Max(0.4, sh.BottomWidthM * 0.5);
        double groundSpan = Math.Max(halfTop + 1.4, 2.7);
        double paveT = Math.Max(0.0, st.PavementThicknessAppliedM);

        if (paveT > 1e-6)
            before.Rects.Add(new PreviewRect(-groundSpan, gl - paveT, groundSpan * 2.0, paveT, "#475569", "#E2E8F0", 1.2));
        before.Lines.Add(new PreviewLine(-groundSpan, gl, groundSpan, gl, "#78350F", 2.0));
        before.Lines.Add(new PreviewLine(0, botY - 0.3, 0, gl + 0.4, "#94A3B8", 1.0, Dashed: true));
        before.Circles.Add(new PreviewCircle(0, pipe.OuterInvertElevM + pipe.OdM * 0.5, pipe.OdM * 0.5, "#94A3B8", null, 1.2));
        before.Labels.Add(new PreviewLabel(-groundSpan + 0.2, gl + 0.25, $"원지반 GL {F(gl)}m (매설 예정선 점선)", "#57534E", 10.0));

        double layerY = gl - paveT;
        foreach (LayerAreaBreakdown lyr in st.Layers.Take(5))
        {
            double nextY = layerY - lyr.ThicknessM;
            var (strokeCol, fillCol) = SoilLayerColors(lyr.Kind);
            after.Rects.Add(new PreviewRect(
                -groundSpan, nextY, groundSpan * 2.0, Math.Max(0.05, lyr.ThicknessM),
                strokeCol, fillCol, 0.7, Dashed: true, FillAlpha: 72));
            after.Labels.Add(new PreviewLabel(
                groundSpan - 0.95, (layerY + nextY) * 0.5,
                $"{lyr.KoreanName}", strokeCol, 8.5));
            layerY = nextY;
        }

        after.Lines.Add(new PreviewLine(-groundSpan, gl, -halfTop, gl, "#78350F", 2.0));
        after.Lines.Add(new PreviewLine(halfTop, gl, groundSpan, gl, "#78350F", 2.0));

        double pwHalf = Math.Max(halfTop, st.PavementRestoreWidthM * 0.5);
        if (paveT > 1e-6)
        {
            double surfT = Math.Min(paveT, Math.Max(0.0, engRes.Pavement.SurfaceThicknessM));
            double baseT = Math.Min(Math.Max(0.0, paveT - surfT), Math.Max(0.0, engRes.Pavement.BaseThicknessM));
            double subT = Math.Max(0.0, paveT - surfT - baseT);
            double curTop = gl;
            if (surfT > 1e-6)
            {
                after.Rects.Add(new PreviewRect(-pwHalf, curTop - surfT, pwHalf * 2.0, surfT, "#1E293B", "#475569", 1.1, FillAlpha: 185));
                curTop -= surfT;
            }
            if (baseT > 1e-6)
            {
                after.Rects.Add(new PreviewRect(-pwHalf, curTop - baseT, pwHalf * 2.0, baseT, "#475569", "#94A3B8", 1.0, FillAlpha: 165));
                curTop -= baseT;
            }
            if (subT > 1e-6)
            {
                after.Rects.Add(new PreviewRect(-pwHalf, curTop - subT, pwHalf * 2.0, subT, "#64748B", "#CBD5E1", 1.0, FillAlpha: 150));
            }
        }

        if (paveT > 1e-6 && pwHalf > halfTop + 0.05)
        {
            double pavementDimY = gl + 0.82;
            after.Lines.Add(new PreviewLine(-pwHalf, pavementDimY, pwHalf, pavementDimY, "#334155", 1.0));
            after.Lines.Add(new PreviewLine(-pwHalf, pavementDimY - 0.07, -pwHalf, pavementDimY + 0.07, "#334155", 1.0));
            after.Lines.Add(new PreviewLine(pwHalf, pavementDimY - 0.07, pwHalf, pavementDimY + 0.07, "#334155", 1.0));
            after.Labels.Add(new PreviewLabel(-pwHalf, pavementDimY + 0.12,
                $"포장복구 폭 {F(st.PavementRestoreWidthM)}m (양측 절단여유 반영)", "#334155", 8.5, true));
        }

        after.Polygons.Add(new PreviewPolygon(
            new[] { (-halfTop, gl), (-halfBot, botY), (halfBot, botY), (halfTop, gl) },
            "#B45309", "#FEF3C7", 1.6));

        if (sh.ResolvedMethod != ExcavationMethod.OpenCutSlope)
        {
            const double wallW = 0.12;
            double wallBot = botY - 0.45;
            double wallTop = gl + 0.22;
            after.Rects.Add(new PreviewRect(-halfBot - wallW, wallBot, wallW, wallTop - wallBot, "#B91C1C", "#FCA5A5", 1.2, FillAlpha: 180));
            after.Rects.Add(new PreviewRect(halfBot, wallBot, wallW, wallTop - wallBot, "#B91C1C", "#FCA5A5", 1.2, FillAlpha: 180));
            for (int si = 0; si < sh.StrutDepthsM.Count && si < 8; si++)
            {
                double sd = sh.StrutDepthsM[si];
                double sy = gl - sd;
                after.Lines.Add(new PreviewLine(-halfBot, sy, halfBot, sy, "#DC2626", 1.7));
                if (si < 3)
                    after.Labels.Add(new PreviewLabel(-halfBot + 0.08, sy + 0.08, $"{si + 1}단 -{F(sd)}m", "#991B1B", 8.0));
            }
        }

        double rOuter = Math.Max(0.08, pipe.OdM * 0.5);
        double rInner = Math.Max(0.05, rOuter - pipe.WallThicknessM);
        double cy = pipe.OuterInvertElevM + rOuter;
        double bedH = Math.Max(0.08, pipe.OuterInvertElevM - botY);
        if (engRes.Bedding.Kind == BeddingKind.Concrete180 || engRes.Bedding.Kind == BeddingKind.Concrete360)
        {
            double cradleHalf = Math.Min(halfBot, rOuter + engRes.Bedding.SideClearanceM);
            double cradleTop = engRes.Bedding.Kind == BeddingKind.Concrete360 ? cy + rOuter + 0.12 : cy;
            after.Rects.Add(new PreviewRect(-cradleHalf, botY, cradleHalf * 2.0, cradleTop - botY, "#475569", "#CBD5E1", 1.3, FillAlpha: 190));
        }
        else if (engRes.Bedding.Kind != BeddingKind.None)
        {
            double sandTop = engRes.Bedding.Kind == BeddingKind.SandCompacted ? botY + bedH + rOuter * 0.5 : pipe.OuterInvertElevM;
            after.Rects.Add(new PreviewRect(-halfBot, botY, halfBot * 2.0, Math.Max(0.08, sandTop - botY), "#0284C7", "#BAE6FD", 1.2, FillAlpha: 175));
        }

        after.Circles.Add(new PreviewCircle(0, cy, rOuter, "#1D4ED8", "#DBEAFE", 2.0));
        after.Circles.Add(new PreviewCircle(0, cy, rInner, "#1E40AF", "#FFFFFF", 1.0));
        after.Lines.Add(new PreviewLine(-rOuter - 0.1, cy, rOuter + 0.1, cy, "#1E40AF", 0.7, Dashed: true));
        after.Lines.Add(new PreviewLine(0, botY - 0.15, 0, gl + 0.2, "#1E40AF", 0.7, Dashed: true));

        double yFrost = gl - frost.DesignFrostDepthM;
        after.Lines.Add(new PreviewLine(-groundSpan, yFrost, groundSpan, yFrost, "#0891B2", 1.2, Dashed: true));
        if (st.GroundwaterElevM.HasValue)
        {
            double gwl = st.GroundwaterElevM.Value;
            after.Lines.Add(new PreviewLine(-groundSpan, gwl, groundSpan, gwl, "#0284C7", 1.3, Dashed: true));
            after.Labels.Add(new PreviewLabel(-groundSpan + 0.12, gwl + 0.10, $"WL {F(gwl)}m", "#0369A1", 9.0, true));
        }

        double dimBotY = botY - 0.38;
        after.Lines.Add(new PreviewLine(-halfBot, dimBotY, halfBot, dimBotY, "#1E293B", 1.2));
        after.Lines.Add(new PreviewLine(-halfBot, dimBotY - 0.08, -halfBot, dimBotY + 0.08, "#1E293B", 1.2));
        after.Lines.Add(new PreviewLine(halfBot, dimBotY - 0.08, halfBot, dimBotY + 0.08, "#1E293B", 1.2));
        after.Labels.Add(new PreviewLabel(-0.45, dimBotY - 0.20, $"저폭 B={F(sh.BottomWidthM)}m", "#0F172A", 9.0, true));

        double dimTopY = gl + 0.28;
        after.Lines.Add(new PreviewLine(-halfTop, dimTopY, halfTop, dimTopY, "#334155", 1.1));
        after.Lines.Add(new PreviewLine(-halfTop, dimTopY - 0.07, -halfTop, dimTopY + 0.07, "#334155", 1.1));
        after.Lines.Add(new PreviewLine(halfTop, dimTopY - 0.07, halfTop, dimTopY + 0.07, "#334155", 1.1));
        after.Labels.Add(new PreviewLabel(-0.65, dimTopY + 0.14,
            $"{st.StationId} · 상폭 T={F(sh.TopWidthM)}m · 굴착 {F(st.TotalGrossAreaM2)}㎡/m", "#0F172A", 9.5, true));

        double dimLeftX = -Math.Max(halfTop, pwHalf) - 0.35;
        after.Lines.Add(new PreviewLine(dimLeftX, botY, dimLeftX, gl, "#1E293B", 1.2));
        after.Lines.Add(new PreviewLine(dimLeftX - 0.08, botY, dimLeftX + 0.08, botY, "#1E293B", 1.2));
        after.Lines.Add(new PreviewLine(dimLeftX - 0.08, gl, dimLeftX + 0.08, gl, "#1E293B", 1.2));
        after.Labels.Add(new PreviewLabel(dimLeftX - 0.72, (gl + botY) * 0.5, $"H={F(sh.ExcavationDepthM)}m", "#0F172A", 9.0, true));

        double calloutX = Math.Max(halfTop, pwHalf) + 0.25;
        double upperCalloutY = cy + rOuter * 0.55;
        double lowerCalloutY = cy - rOuter * 0.55;
        double pipeWallX = rOuter * Math.Sqrt(1.0 - 0.55 * 0.55);
        string pipeStatusColor = pipe.CoverPass ? "#047857" : "#B91C1C";
        after.Lines.Add(new PreviewLine(pipeWallX, upperCalloutY, calloutX - 0.10, upperCalloutY, "#1D4ED8", 0.65));
        after.Lines.Add(new PreviewLine(pipeWallX, lowerCalloutY, calloutX - 0.10, lowerCalloutY, pipeStatusColor, 0.65));

        after.Labels.Add(new PreviewLabel(-groundSpan + 0.12, yFrost + 0.08, $"동결선 -{F(frost.DesignFrostDepthM)}m", "#0891B2", 9.0));
        string odLabel = Math.Abs(pipe.OdM - pipeSpec.OuterDiameterM) > 1e-4 ? "지정 외경" : "외경";
        after.Labels.Add(new PreviewLabel(calloutX, upperCalloutY + 0.04,
            $"{pipeSpec.KoreanName} D{pipeSpec.NominalDiameterMm} ({odLabel} {F(pipe.OdM, "0.###")}m)", "#1D4ED8", 8.8, true));
        after.Labels.Add(new PreviewLabel(calloutX, lowerCalloutY - 0.04,
            $"INV {F(pipe.OuterInvertElevM)}m · 토피 {F(pipe.CoverDepthM)}m ({(pipe.CoverPass ? "PASS" : "미달")})",
            pipeStatusColor, 8.8, true));

        badges.Add(new PreviewKpiBadge("측점", $"{st.StationId} ({idx + 1}/{engRes.Stations.Count})"));
        badges.Add(new PreviewKpiBadge("공법", ExcavationMethodKoreanName(sh.ResolvedMethod)));
        badges.Add(new PreviewKpiBadge("토피고", $"{F(pipe.CoverDepthM)}m", IsError: !pipe.CoverPass,
            DetailTooltip: !pipe.CoverPass
                ? BuildDiagnosticTooltip(
                    $"측점 {st.StationId} 관로 토피고",
                    $"현재 토피고({F(pipe.CoverDepthM)}m)가 동결심도({F(frost.DesignFrostDepthM)}m) 기준보다 얕습니다.",
                    "관저고를 낮추거나 동결 보호·관종 변경을 검토하세요.")
                : null));
        badges.Add(new PreviewKpiBadge("총 굴착", $"{F(engRes.Summary.TotalExcavationM3, "0.##")} m³"));
        badges.Add(new PreviewKpiBadge("잔토(L)", $"{F(engRes.Summary.SpoilLooseM3, "0.##")} m³"));
        badges.Add(new PreviewKpiBadge("포장복구", $"{F(engRes.Summary.PavementRestoreAreaM2, "0.##")} m²"));

        var bLayer = before.FreezeAndCap(out bool capB);
        var aLayer = after.FreezeAndCap(out bool capA);
        var (minX, minY, maxX, maxY) = ComputeBounds(bLayer, aLayer);
        return new EngineeringPreviewScene(
            $"관로횡단 Before → After ({st.StationId})",
            "원지반 대비 굴착·가시설·관기초·KS 관경·동결심도 단면 미리보기",
            minX, minY, maxX, maxY,
            bLayer, aLayer, badges,
            capB || capA, engRes.Stations.Count, 1);
    }

    private static (string Stroke, string Fill) SoilLayerColors(SoilLayerKind kind) => kind switch
    {
        SoilLayerKind.CohesiveSoil => ("#A16207", "#FDE68A"),
        SoilLayerKind.WeatheredRock => ("#64748B", "#CBD5E1"),
        SoilLayerKind.SoftRock => ("#475569", "#94A3B8"),
        SoilLayerKind.HardRock => ("#334155", "#64748B"),
        _ => ("#B45309", "#F5E6CA"),
    };

    private static string ExcavationMethodKoreanName(ExcavationMethod method) => method switch
    {
        ExcavationMethod.OpenCutSlope => "사면굴착",
        ExcavationMethod.TimberLagging => "토류판가시설",
        ExcavationMethod.HPileLagging => "H-Pile토류판",
        ExcavationMethod.SheetPile => "시트파일",
        ExcavationMethod.Auto => "자동",
        _ => "확인",
    };

    public static EngineeringPreviewScene ForLongitudinalObstacle(
        LsoRequest req,
        LsoResult res,
        ObstacleClearanceSummary clrSummary,
        FlexiblePipeStructureResult flexRes,
        BuoyancyResult buoyRes,
        WaterHammerThrustResult thrustRes,
        FrostCoverCheckResult frostCheck,
        KsPipeSpec pipeSpec)
    {
        var before = new MutableLayerSet();
        var after = new MutableLayerSet();
        var badges = new List<PreviewKpiBadge>();

        int segSrc = req.Segments?.Count ?? 0;
        var segs = SampleUniform(req.Segments ?? Array.Empty<LsoSegment>(), EngineeringPreviewLimits.MaxSeriesPoints, out bool truncS);
        foreach (var s in segs)
        {
            before.Lines.Add(new PreviewLine(s.A.X, s.A.Y, s.B.X, s.B.Y, "#64748B", 2.0));
            after.Lines.Add(new PreviewLine(s.A.X, s.A.Y, s.B.X, s.B.Y, "#2563EB", 2.2));
        }

        var obs = SampleUniform(req.Obstacles ?? Array.Empty<LsoObstacle>(), 120, out bool truncO);
        foreach (var ob in obs)
        {
            var pts = ob.Polyline;
            if (pts == null || pts.Count < 2) continue;
            for (int i = 0; i < pts.Count - 1; i++)
                before.Lines.Add(new PreviewLine(pts[i].X, pts[i].Y, pts[i + 1].X, pts[i + 1].Y, "#94A3B8", 1.2, Dashed: true));
        }

        var verdictByKey = clrSummary.Verdicts.GroupBy(v => v.EntityKey).ToDictionary(g => g.Key, g => g.First());
        double totalLen = Math.Max(1.0, res.TotalLength);
        if (segs.Count > 0)
        {
            double x0 = segs[0].A.X, y0 = segs[0].A.Y;
            double x1 = segs[segs.Count - 1].B.X, y1 = segs[segs.Count - 1].B.Y;
            double markerR = Math.Max(1.0, hypotSafe(x1 - x0, y1 - y0) * 0.02);

            foreach (var c in res.Candidates.Take(50))
            {
                double t = Math.Max(0.0, Math.Min(1.0, 0.5 * (c.StationStart + c.StationEnd) / totalLen));
                double mx = x0 + (x1 - x0) * t;
                double my = y0 + (y1 - y0) * t;
                bool hasVerdict = verdictByKey.TryGetValue(c.EntityKey, out var vd);
                bool fail = hasVerdict && vd!.Status.IndexOf("FAIL", StringComparison.OrdinalIgnoreCase) >= 0;
                bool warn = hasVerdict && !fail && vd!.Status.IndexOf("PASS", StringComparison.OrdinalIgnoreCase) < 0;
                string col = fail ? "#DC2626" : warn ? "#D97706" : "#059669";
                string fill = fail ? "#FEE2E2" : warn ? "#FEF3C7" : "#D1FAE5";
                after.Circles.Add(new PreviewCircle(mx, my, markerR, col, fill, 1.8));
                after.Labels.Add(new PreviewLabel(mx, my + markerR * 1.4,
                    $"{c.EntityKey} @{F(c.StationStart)}m ({(hasVerdict ? vd!.Status : c.Classification)})", col, 9.5, fail));
            }
        }

        badges.Add(new PreviewKpiBadge("지장물 후보", $"{res.Candidates.Count}건"));
        badges.Add(new PreviewKpiBadge("KDS 3D 이격", clrSummary.Passed ? "PASS" : $"주의 {clrSummary.Violations.Count}건", IsError: !clrSummary.Passed,
            DetailTooltip: !clrSummary.Passed
                ? BuildDiagnosticTooltip(
                    "종단 교차 지장물 이격거리",
                    $"KDS 기준 최소 이격거리에 미달하는 교차 구간이 {clrSummary.Violations.Count}건 감지되었습니다.",
                    "관로 심도(관저고)를 조정하거나 지장물 보호공을 적용하세요.")
                : null));
        badges.Add(new PreviewKpiBadge("동결심도", frostCheck.Passed ? "PASS" : "미달", IsError: !frostCheck.Passed,
            DetailTooltip: !frostCheck.Passed
                ? BuildDiagnosticTooltip(
                    "관로 매설 동결심도",
                    "설계 토피고가 선택 권역의 설계 동결심도보다 작습니다.",
                    "매설 심도를 늘리거나 보온/보호공을 추가하세요.")
                : null));
        badges.Add(new PreviewKpiBadge("Marston 변형률", $"{F(flexRes.DeflectionPct, "0.##")}%", IsError: !flexRes.Passed,
            DetailTooltip: !flexRes.Passed
                ? BuildDiagnosticTooltip(
                    "관체 외압 변형률(Marston)",
                    $"계산된 관 변형률({F(flexRes.DeflectionPct, "0.##")}%)이 허용 기준을 초과합니다.",
                    "강성이 높은 관종으로 변경하거나 기초 다짐도를 높이세요.")
                : null));
        badges.Add(new PreviewKpiBadge("부력 FS", $"{F(buoyRes.SafetyFactor, "0.##")}", IsError: !buoyRes.Passed,
            DetailTooltip: !buoyRes.Passed
                ? BuildDiagnosticTooltip(
                    "지하수위 부력 안전율",
                    $"부력 안전율({F(buoyRes.SafetyFactor, "0.##")})이 기준치보다 낮아 관 부상 위험이 있습니다.",
                    "토피고를 높이거나 부상방지 콘크리트·앵커를 검토하세요.")
                : null));
        badges.Add(new PreviewKpiBadge("수격 ΔH", $"{F(thrustRes.JoukowskySurgeHeadM, "0.#")}m"));

        var bLayer = before.FreezeAndCap(out bool capB);
        var aLayer = after.FreezeAndCap(out bool capA);
        var (minX, minY, maxX, maxY) = ComputeBounds(bLayer, aLayer);
        return new EngineeringPreviewScene(
            "종단지장물 교차 및 구조검증 Before → After",
            $"{pipeSpec.KoreanName} D{pipeSpec.NominalDiameterMm} · 적용 전 후보망 대비 적용 후 교차 이격/위험도 표시",
            minX, minY, maxX, maxY,
            bLayer, aLayer, badges,
            truncS || truncO || capB || capA, segSrc, segs.Count);
    }

    public static EngineeringPreviewScene ForCrossSectionObstacle(
        XsoRequest req,
        XsoResult res,
        ObstacleClearanceSummary clrSummary,
        FlexiblePipeStructureResult flexRes,
        BuoyancyResult buoyRes,
        double diamM,
        double coverM,
        double gwlM)
    {
        var before = new MutableLayerSet();
        var after = new MutableLayerSet();
        var badges = new List<PreviewKpiBadge>();

        double halfL = Math.Max(2.0, req.Frame?.HalfLength ?? 5.0);
        double gl = coverM + diamM + 0.5;
        double pipeCy = gl - coverM - diamM * 0.5;
        double gwlY = gl - gwlM;

        before.Lines.Add(new PreviewLine(-halfL, gl, halfL, gl, "#78350F", 2.0));
        before.Lines.Add(new PreviewLine(0, gl - coverM - diamM - 1.0, 0, gl + 0.4, "#94A3B8", 1.2, Dashed: true));
        before.Labels.Add(new PreviewLabel(-halfL + 0.2, gl + 0.25, $"측점 프레임 ±{F(halfL)}m (적용 전)", "#57534E", 10.0));

        after.Lines.Add(new PreviewLine(-halfL, gl, halfL, gl, "#78350F", 2.0));
        after.Lines.Add(new PreviewLine(-halfL, gwlY, halfL, gwlY, "#0284C7", 1.2, Dashed: true));
        after.Circles.Add(new PreviewCircle(0, pipeCy, diamM * 0.5, "#1D4ED8", "#DBEAFE", 2.0));
        after.Labels.Add(new PreviewLabel(diamM * 0.6, pipeCy, $"신설관 D{(int)Math.Round(diamM * 1000)}", "#1D4ED8", 10.0, true));

        var verdictByKey = clrSummary.Verdicts.GroupBy(v => v.EntityKey).ToDictionary(g => g.Key, g => g.First());
        foreach (var c in res.Candidates.Take(40))
        {
            double off = Math.Max(-halfL, Math.Min(halfL, 0.5 * (c.IntervalStart + c.IntervalEnd)));
            bool hasV = verdictByKey.TryGetValue(c.EntityKey, out var vd);
            bool fail = hasV && vd!.Status.IndexOf("FAIL", StringComparison.OrdinalIgnoreCase) >= 0;
            string col = fail ? "#DC2626" : "#059669";
            after.Circles.Add(new PreviewCircle(off, pipeCy + 0.35, 0.22, col, fail ? "#FEE2E2" : "#D1FAE5", 1.6));
            after.Labels.Add(new PreviewLabel(off, pipeCy + 0.7, $"{c.EntityKey} ({F(off)}m)", col, 9.5, fail));
        }

        badges.Add(new PreviewKpiBadge("측점", req.StationOccurrence));
        badges.Add(new PreviewKpiBadge("교차 지장물", $"{res.Candidates.Count}건"));
        badges.Add(new PreviewKpiBadge("KDS 3D 이격", clrSummary.Passed ? "PASS" : "주의", IsError: !clrSummary.Passed,
            DetailTooltip: !clrSummary.Passed
                ? BuildDiagnosticTooltip(
                    $"측점 {req.StationOccurrence} 횡단 이격거리",
                    "교차 지장물과의 이격거리가 KDS 최소 기준에 미달합니다.",
                    "관로 위치·심도를 조정하거나 이격 보호공을 적용하세요.")
                : null));
        badges.Add(new PreviewKpiBadge("Marston 변형률", $"{F(flexRes.DeflectionPct, "0.##")}%", IsError: !flexRes.Passed,
            DetailTooltip: !flexRes.Passed
                ? BuildDiagnosticTooltip(
                    "관체 외압 변형률(Marston)",
                    $"계산된 관 변형률({F(flexRes.DeflectionPct, "0.##")}%)이 허용 기준을 초과합니다.",
                    "강성이 높은 관종 또는 기초 보강을 선택하세요.")
                : null));
        badges.Add(new PreviewKpiBadge("부력 FS", $"{F(buoyRes.SafetyFactor, "0.##")}", IsError: !buoyRes.Passed,
            DetailTooltip: !buoyRes.Passed
                ? BuildDiagnosticTooltip(
                    "지하수위 부력 안전율",
                    $"부력 안전율({F(buoyRes.SafetyFactor, "0.##")})이 기준보다 낮아 부상 위험이 있습니다.",
                    "토피고를 늘리거나 부상방지 공법을 적용하세요.")
                : null));

        var bLayer = before.FreezeAndCap(out bool capB);
        var aLayer = after.FreezeAndCap(out bool capA);
        var (minX, minY, maxX, maxY) = ComputeBounds(bLayer, aLayer);
        return new EngineeringPreviewScene(
            "횡단지장물 이격 Before → After",
            "SectionFrame 기준 신설관·지하수위·교차 지장물 부호오프셋 미리보기",
            minX, minY, maxX, maxY,
            bLayer, aLayer, badges,
            capB || capA, res.Candidates.Count, Math.Min(res.Candidates.Count, 40));
    }

        public static string BuildDiagnosticTooltip(string location, string cause, string solution) =>
        $"• 위치: {location}\n• 원인: {cause}\n• 해결: {solution}";

        public static PreviewKpiBadge CreateAssumedElevationBadge() => new(
        "표고 기준",
        "2D 임시 가정치",
        IsWarning: true,
        DetailTooltip: BuildDiagnosticTooltip(
            "도면 2D 선 선택 (Z=0)",
            "선택한 평면 선에 3D 높이(Z)가 없어 임시 지반고(100m, -0.5% 구배)·매설심도 2.0m로 계산되었습니다.",
            "실측 지반고·관저고가 필요하면 좌측 [엑셀 불러오기]로 설계 표를 불러오세요."));

        public static string ExplainMultiPlotErrors(IReadOnlyList<string>? errors)
    {
        if (errors == null || errors.Count == 0) return string.Empty;
        var blocks = new List<string>(errors.Count);
        for (int i = 0; i < errors.Count; i++)
        {
            string raw = errors[i] ?? string.Empty;
            string prefix = errors.Count > 1 ? $"[{i + 1}/{errors.Count}]\n" : string.Empty;
            if (raw.IndexOf("NO_FRAMES_DETECTED", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                blocks.Add(prefix + BuildDiagnosticTooltip(
                    "도면 모델공간 도곽 인식",
                    "현재 도면에서 닫힌 폴리선·블록·4선분 사각형 형태의 도곽을 찾지 못했습니다.",
                    "도면에 도곽을 배치한 뒤 [도곽 스캔]을 다시 누르거나, [고급 설정 → 도곽 레이어] 이름을 확인하세요."));
            }
            else if (raw.IndexOf("DEVICE_UNSUPPORTED", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                blocks.Add(prefix + BuildDiagnosticTooltip(
                    "출력 장치(플롯터) 설정",
                    $"선택한 출력 장치가 ZWCAD 플롯터 목록에 없습니다. ({raw})",
                    "[고급 설정 → 플롯터]에서 'DWG To PDF.pc3' 등 설치된 PDF 출력 장치를 선택하세요."));
            }
            else if (raw.IndexOf("NO_MEDIA_AVAILABLE", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                blocks.Add(prefix + BuildDiagnosticTooltip(
                    "출력 용지 규격(A4/A3)",
                    "선택한 플롯터에서 사용 가능한 용지 규격 목록을 불러오지 못했습니다.",
                    "[고급 설정 → 플롯터]를 표준 PDF 장치('DWG To PDF.pc3')로 변경한 뒤 다시 스캔하세요."));
            }
            else if (raw.IndexOf("SCALE_OVERFLOW", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                blocks.Add(prefix + BuildDiagnosticTooltip(
                    "시트 축척 계산",
                    $"도곽 크기가 선택한 용지 크기를 초과합니다. ({raw})",
                    "용지를 A3로 변경하거나 [고급 설정 → 축척 모드]를 '자동 1:N 표준축척' 또는 '용지 맞춤'으로 바꾸세요."));
            }
            else if (raw.IndexOf("STALE_DRAWING", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                blocks.Add(prefix + BuildDiagnosticTooltip(
                    "도면 상태 동기화",
                    "도면 정보가 비어 있거나 스캔 이후 도면이 변경되었습니다.",
                    "[도곽 스캔] 버튼을 다시 눌러 최신 도면 상태로 갱신하세요."));
            }
            else
            {
                blocks.Add(prefix + BuildDiagnosticTooltip(
                    "스마트 멀티출력 검토 항목",
                    raw,
                    "도면 도곽 및 [고급 설정]의 플롯터·레이어 항목을 확인한 뒤 [도곽 스캔]을 다시 실행하세요."));
            }
        }
        return string.Join("\n\n", blocks);
    }

        public static string NormalizeColorForWhitePaper(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return "#111827";
        string s = hex!.Trim();
        if (s.StartsWith("#", StringComparison.Ordinal)) s = s.Substring(1);
        if (s.Length == 8) s = s.Substring(2);
        if (s.Length != 6 ||
            !byte.TryParse(s.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) ||
            !byte.TryParse(s.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) ||
            !byte.TryParse(s.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            return "#111827";
        }

        if (r >= 225 && g >= 225 && b >= 225) return "#111827";
        if (r >= 210 && g >= 200 && b <= 105) return "#B45309";
        if (r <= 105 && g >= 210 && b >= 210) return "#0E7490";
        if (r <= 105 && g >= 215 && b <= 105) return "#15803D";
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    private static bool TryClipSegmentToRect(
        double x1, double y1, double x2, double y2,
        double minX, double minY, double maxX, double maxY,
        out double cx1, out double cy1, out double cx2, out double cy2)
    {
        cx1 = cy1 = cx2 = cy2 = 0;
        double dx = x2 - x1;
        double dy = y2 - y1;
        double t0 = 0.0, t1 = 1.0;

        bool ClipEdge(double p, double q)
        {
            if (Math.Abs(p) < 1e-12) return q >= 0.0;
            double r = q / p;
            if (p < 0.0)
            {
                if (r > t1) return false;
                if (r > t0) t0 = r;
            }
            else
            {
                if (r < t0) return false;
                if (r < t1) t1 = r;
            }
            return true;
        }

        if (!ClipEdge(-dx, x1 - minX)) return false;
        if (!ClipEdge(dx, maxX - x1)) return false;
        if (!ClipEdge(-dy, y1 - minY)) return false;
        if (!ClipEdge(dy, maxY - y1)) return false;
        if (t1 < t0) return false;

        cx1 = x1 + t0 * dx;
        cy1 = y1 + t0 * dy;
        cx2 = x1 + t1 * dx;
        cy2 = y1 + t1 * dy;
        double cdx = cx2 - cx1, cdy = cy2 - cy1;
        return cdx * cdx + cdy * cdy > 1e-6;
    }

    private static bool IsOnFramePerimeter(
        double x1, double y1, double x2, double y2,
        double minX, double minY, double maxX, double maxY, double edgeTol)
    {
        bool onLeft = Math.Abs(x1 - minX) <= edgeTol && Math.Abs(x2 - minX) <= edgeTol;
        bool onRight = Math.Abs(x1 - maxX) <= edgeTol && Math.Abs(x2 - maxX) <= edgeTol;
        bool onBottom = Math.Abs(y1 - minY) <= edgeTol && Math.Abs(y2 - minY) <= edgeTol;
        bool onTop = Math.Abs(y1 - maxY) <= edgeTol && Math.Abs(y2 - maxY) <= edgeTol;
        return onLeft || onRight || onBottom || onTop;
    }

    public static EngineeringPreviewScene ForSmartMultiPlot(
        IReadOnlyList<SmartRawFrame> rawFrames,
        SmartMultiPlotPlan? plan,
        IReadOnlyCollection<string>? selectedHandles = null,
        IReadOnlyList<SmartPreviewLine>? contentLines = null,
        IReadOnlyList<SmartPreviewCircle>? contentCircles = null,
        bool monochrome = true,
        string? zoomedFrameHandle = null)
    {
        var before = new MutableLayerSet();
        var after = new MutableLayerSet();
        var badges = new List<PreviewKpiBadge>();

        int rawSrc = rawFrames?.Count ?? 0;
        bool isZoomed = !string.IsNullOrWhiteSpace(zoomedFrameHandle);

        int jobSrc = plan?.Jobs.Count ?? 0;
        IReadOnlyList<SmartPlotSheetJob> sourceJobs = plan?.Jobs ?? Array.Empty<SmartPlotSheetJob>();
        if (isZoomed && sourceJobs.Count > 0)
        {
            var matched = sourceJobs.Where(j => string.Equals(j.FrameHandle, zoomedFrameHandle, StringComparison.Ordinal)).ToList();
            if (matched.Count > 0)
                sourceJobs = matched;
            else
                isZoomed = false;
        }

        if (!isZoomed)
        {
            var sampledRaw = SampleUniform(rawFrames ?? Array.Empty<SmartRawFrame>(), EngineeringPreviewLimits.MaxMultiPlotFrames, out _);
            foreach (var rf in sampledRaw)
            {
                double x = Math.Min(rf.MinX, rf.MaxX);
                double y = Math.Min(rf.MinY, rf.MaxY);
                double w = Math.Abs(rf.MaxX - rf.MinX);
                double h = Math.Abs(rf.MaxY - rf.MinY);
                if (w <= 0 || h <= 0) continue;
                before.Rects.Add(new PreviewRect(x, y, w, h, "#64748B", "#F1F5F9", 1.2, Dashed: true));
            }
        }

        var sampledJobs = SampleUniform(sourceJobs, EngineeringPreviewLimits.MaxMultiPlotFrames, out bool truncJob);
        var clickOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        if (selectedHandles != null)
        {
            foreach (string h in selectedHandles)
            {
                if (!string.IsNullOrEmpty(h) && !clickOrder.ContainsKey(h))
                    clickOrder[h] = clickOrder.Count + 1;
            }
        }
        bool hasExplicitSelection = clickOrder.Count > 0;
        int selectedCount = hasExplicitSelection
            ? (plan?.Jobs.Count(j => clickOrder.ContainsKey(j.FrameHandle)) ?? 0)
            : jobSrc;

        int perFrameLineBudget = isZoomed
            ? 1_600
            : Math.Max(40, 1_900 / Math.Max(1, sampledJobs.Count));
        int perFrameCircleBudget = isZoomed
            ? 240
            : Math.Max(10, 260 / Math.Max(1, sampledJobs.Count));

        double maxSheetHeight = 0.0;
        int totalClippedContent = 0;
        int renderedContent = 0;

        foreach (var j in sampledJobs)
        {
            if (j.Height > maxSheetHeight) maxSheetHeight = j.Height;
            bool isSelected = !hasExplicitSelection || selectedHandles!.Contains(j.FrameHandle);

            after.Rects.Add(new PreviewRect(
                j.MinX, j.MinY, j.Width, j.Height,
                StrokeHex: isSelected ? "#2563EB" : "#64748B",
                FillHex: isSelected ? "#FFFFFF" : "#CBD5E1",
                Thickness: isSelected ? 2.2 : 1.1,
                Dashed: !isSelected,
                PreserveColor: true,
                FillAlpha: isSelected ? (byte)255 : (byte)95,
                DropShadow: isSelected));

            if (isSelected)
            {
                double pad = Math.Min(j.Width, j.Height) * 0.018;
                if (pad > 0)
                    after.Rects.Add(new PreviewRect(
                        j.MinX + pad, j.MinY + pad, j.Width - pad * 2, j.Height - pad * 2,
                        StrokeHex: "#E2E8F0", FillHex: null, Thickness: 0.7, Dashed: false, PreserveColor: true));
            }

            double edgeTol = Math.Max(0.5, Math.Min(j.Width, j.Height) * 0.0025);
            double inkThick = isSelected ? (isZoomed ? 1.05 : 0.85) : 0.65;

            if (contentLines != null && contentLines.Count > 0)
            {
                var frameLines = new List<(double X1, double Y1, double X2, double Y2, double LenSq, string? ColorHex)>();
                for (int li = 0; li < contentLines.Count; li++)
                {
                    var seg = contentLines[li];
                    if (Math.Max(seg.X1, seg.X2) < j.MinX || Math.Min(seg.X1, seg.X2) > j.MaxX ||
                        Math.Max(seg.Y1, seg.Y2) < j.MinY || Math.Min(seg.Y1, seg.Y2) > j.MaxY)
                        continue;

                    if (!TryClipSegmentToRect(seg.X1, seg.Y1, seg.X2, seg.Y2, j.MinX, j.MinY, j.MaxX, j.MaxY,
                        out double cx1, out double cy1, out double cx2, out double cy2))
                        continue;

                    if (IsOnFramePerimeter(cx1, cy1, cx2, cy2, j.MinX, j.MinY, j.MaxX, j.MaxY, edgeTol))
                        continue;

                    double dx = cx2 - cx1, dy = cy2 - cy1;
                    frameLines.Add((cx1, cy1, cx2, cy2, dx * dx + dy * dy, seg.ColorHex));
                }

                totalClippedContent += frameLines.Count;
                IReadOnlyList<(double X1, double Y1, double X2, double Y2, double LenSq, string? ColorHex)> pickedLines;
                if (frameLines.Count > perFrameLineBudget)
                {
                    frameLines.Sort((a, b) => b.LenSq.CompareTo(a.LenSq));
                    int topKeep = (int)(perFrameLineBudget * 0.6);
                    var selected = new List<(double, double, double, double, double, string?)>(perFrameLineBudget);
                    for (int k = 0; k < topKeep; k++) selected.Add(frameLines[k]);
                    int remBudget = perFrameLineBudget - topKeep;
                    int remCount = frameLines.Count - topKeep;
                    double step = (double)remCount / Math.Max(1, remBudget);
                    for (int k = 0; k < remBudget; k++)
                    {
                        int idx = topKeep + Math.Min(remCount - 1, (int)(k * step));
                        selected.Add(frameLines[idx]);
                    }
                    pickedLines = selected;
                }
                else
                {
                    pickedLines = frameLines;
                }

                foreach (var fl in pickedLines)
                {
                    string colorHex = !isSelected
                        ? "#64748B"
                        : (monochrome ? "#111827" : NormalizeColorForWhitePaper(fl.ColorHex));
                    after.Lines.Add(new PreviewLine(fl.X1, fl.Y1, fl.X2, fl.Y2, colorHex, inkThick, Dashed: false, PreserveColor: true));
                    renderedContent++;
                }
            }

            if (contentCircles != null && contentCircles.Count > 0)
            {
                var frameCircles = new List<SmartPreviewCircle>();
                double maxRadius = Math.Max(j.Width, j.Height) * 0.55;
                for (int ci = 0; ci < contentCircles.Count; ci++)
                {
                    var cir = contentCircles[ci];
                    if (cir.Radius <= 0 || cir.Radius > maxRadius) continue;
                    if (cir.Cx < j.MinX || cir.Cx > j.MaxX || cir.Cy < j.MinY || cir.Cy > j.MaxY) continue;
                    frameCircles.Add(cir);
                }

                totalClippedContent += frameCircles.Count;
                var pickedCircles = SampleUniform(frameCircles, perFrameCircleBudget, out _);
                foreach (var fc in pickedCircles)
                {
                    double maxLocalR = Math.Max(0.1, Math.Min(
                        Math.Min(fc.Cx - j.MinX, j.MaxX - fc.Cx),
                        Math.Min(fc.Cy - j.MinY, j.MaxY - fc.Cy)));
                    double drawR = Math.Min(fc.Radius, maxLocalR);
                    if (drawR <= 0.05) continue;
                    string colorHex = !isSelected
                        ? "#64748B"
                        : (monochrome ? "#111827" : NormalizeColorForWhitePaper(fc.ColorHex));
                    after.Circles.Add(new PreviewCircle(fc.Cx, fc.Cy, drawR, colorHex, FillHex: null, Thickness: inkThick, PreserveColor: true));
                    renderedContent++;
                }
            }

            string orientTag = j.Width >= j.Height ? "가로" : "세로";
            string labelText;
            if (hasExplicitSelection && clickOrder.TryGetValue(j.FrameHandle, out int userOrder))
            {
                string sht = j.SheetNumber.HasValue ? $" (SHT {j.SheetNumber.Value})" : string.Empty;
                labelText = $"✓ {userOrder}번{sht} · {orientTag} · 1:{F(j.ScaleDenominator, "0.#")}";
            }
            else if (hasExplicitSelection)
            {
                labelText = $"#{j.Index} · {orientTag} · 미선택";
            }
            else
            {
                string sheetLabel = j.SheetNumber.HasValue ? $"#{j.Index} (SHT {j.SheetNumber.Value})" : $"#{j.Index}";
                labelText = $"{sheetLabel} · {orientTag} · 1:{F(j.ScaleDenominator, "0.#")}";
            }
            after.Labels.Add(new PreviewLabel(
                j.MinX,
                j.MaxY + j.Height * 0.045,
                labelText,
                isSelected ? "#E6EDF3" : "#94A3B8",
                isZoomed ? 11.0 : 10.0,
                isSelected));
        }

        badges.Add(new PreviewKpiBadge("인식 도곽", $"{jobSrc}매", IsWarning: jobSrc == 0,
            DetailTooltip: jobSrc == 0
                ? BuildDiagnosticTooltip(
                    "도면 도곽 스캔",
                    "현재 도면에서 인식된 출력 도곽이 0매입니다.",
                    "도면에 도곽(닫힌 폴리선·블록·4선분 사각형)을 그린 뒤 [도곽 스캔]을 누르세요.")
                : null));
        badges.Add(new PreviewKpiBadge("출력 대상",
            hasExplicitSelection ? $"선택 {selectedCount}/{jobSrc}장" : $"전체 {jobSrc}장"));
        if (plan != null && plan.Jobs.Count > 0)
        {
            string orderText = hasExplicitSelection
                ? "클릭 지정 순"
                : plan.SortMode switch
                {
                    "XY_LR_BT" => "좌→우 · 아래→위",
                    "XY_LR_TB" => "좌→우 · 위→아래",
                    "SHEET_THEN_XY" => "도면번호 순",
                    _ => "좌→우"
                };
            badges.Add(new PreviewKpiBadge("출력 순서", orderText));
        }
        badges.Add(new PreviewKpiBadge("출력 모드", monochrome ? "흑백" : "컬러"));
        if (plan != null && plan.Jobs.Count > 0)
            badges.Add(new PreviewKpiBadge("대표 축척", $"1:{F(plan.Jobs[0].ScaleDenominator, "0.#")}"));
        if (plan != null && plan.Errors.Count > 0)
            badges.Add(new PreviewKpiBadge("경고/오류", $"{plan.Errors.Count}건", IsError: true,
                DetailTooltip: ExplainMultiPlotErrors(plan.Errors)));

        var bLayer = before.FreezeAndCap(out bool capB);
        var aLayer = after.FreezeAndCap(out bool capA, EngineeringPreviewLimits.MaxPaperSheetShapes);
        var (minX, minY, maxX, maxY) = aLayer.ShapeCount > 0
            ? ComputeBounds(new PreviewLayerSet(Array.Empty<PreviewLine>(), Array.Empty<PreviewRect>(), Array.Empty<PreviewCircle>(), Array.Empty<PreviewPolygon>(), Array.Empty<PreviewLabel>()), aLayer)
            : ComputeBounds(bLayer, aLayer);
        if (maxSheetHeight > 0)
            maxY += maxSheetHeight * 0.14;

        bool trunc = truncJob || capB || capA || (totalClippedContent > renderedContent);
        int srcTotal = Math.Max(jobSrc, totalClippedContent);
        int rndTotal = Math.Max(sampledJobs.Count, renderedContent);
        return new EngineeringPreviewScene(
            "스마트 멀티출력 미리보기",
            "클릭: 선택 출력 · 더블클릭: 도곽 확대 · 가로/세로 자동 판정",
            minX, minY, maxX, maxY,
            bLayer, aLayer, badges,
            trunc, srcTotal, rndTotal,
            PaperSheetMode: true);
    }

    public static EngineeringPreviewScene ForWorkPage(PageDefinition page, string selectedMode)
    {
        var before = new MutableLayerSet();
        var after = new MutableLayerSet();
        var badges = new List<PreviewKpiBadge>();

        string pVal(string key, string fallback)
            => page.Params.FirstOrDefault(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value ?? fallback;

        switch (page.FeatureKey)
        {
            case "nettank":
            {
                string id = pVal("tank_id", "TNK-1");
                string bz = pVal("bottom_z", "50.0");
                string lv = pVal("level_init", "2.5");
                string dm = pVal("diameter", "2.0");
                before.Lines.Add(new PreviewLine(10, 15, 90, 15, "#78350F", 1.6));
                before.Circles.Add(new PreviewCircle(50, 28, 8, "#94A3B8", null, 1.3));
                before.Labels.Add(new PreviewLabel(20, 44, $"기존 절점 기준면 EL {bz}m", "#64748B", 10.5));

                after.Lines.Add(new PreviewLine(10, 15, 90, 15, "#78350F", 1.6));
                after.Rects.Add(new PreviewRect(32, 15, 36, 32, "#1D4ED8", "#EFF6FF", 2.0));
                after.Rects.Add(new PreviewRect(32, 15, 36, 20, "#0284C7", "#BAE6FD", 1.2));
                after.Labels.Add(new PreviewLabel(32, 50, $"{id} D={dm}m · {selectedMode}", "#1D4ED8", 11.0, true));
                after.Labels.Add(new PreviewLabel(34, 24, $"초기수위 +{lv}m (EL {bz}m)", "#0369A1", 10.0));
                break;
            }
            case "netpipe":
            {
                string dia = pVal("diameter", "300");
                string len = pVal("hydraulic_length", "120.5");
                string st = pVal("start", "N-1");
                string en = pVal("end", "N-2");
                before.Circles.Add(new PreviewCircle(20, 30, 3, "#64748B", "#E2E8F0", 1.5));
                before.Circles.Add(new PreviewCircle(80, 30, 3, "#64748B", "#E2E8F0", 1.5));
                before.Lines.Add(new PreviewLine(23, 30, 77, 30, "#94A3B8", 1.4, Dashed: true));
                before.Labels.Add(new PreviewLabel(20, 36, $"{st} ─── {en} (미연결)", "#64748B", 10.5));

                after.Rects.Add(new PreviewRect(20, 27, 60, 6, "#1D4ED8", "#DBEAFE", 1.8));
                after.Circles.Add(new PreviewCircle(20, 30, 3.5, "#059669", "#D1FAE5", 1.8));
                after.Circles.Add(new PreviewCircle(80, 30, 3.5, "#059669", "#D1FAE5", 1.8));
                after.Labels.Add(new PreviewLabel(22, 38, $"D{dia}mm · L={len}m ({selectedMode})", "#1D4ED8", 11.0, true));
                break;
            }
            case "netpump":
            {
                string id = pVal("link_id", "PM-1");
                string kw = pVal("power_kw", "15.0");
                before.Lines.Add(new PreviewLine(15, 30, 85, 30, "#94A3B8", 1.6, Dashed: true));
                before.Labels.Add(new PreviewLabel(26, 36, "관로 단절 구간 (펌프 미배치)", "#64748B", 10.5));

                after.Lines.Add(new PreviewLine(15, 30, 41, 30, "#2563EB", 2.0));
                after.Lines.Add(new PreviewLine(59, 30, 85, 30, "#2563EB", 2.0));
                after.Circles.Add(new PreviewCircle(50, 30, 9, "#DC2626", "#FEF2F2", 2.0));
                after.Polygons.Add(new PreviewPolygon(new[] { (45.0, 25.0), (57.0, 30.0), (45.0, 35.0) }, "#DC2626", "#FCA5A5", 1.5));
                after.Labels.Add(new PreviewLabel(34, 43, $"{id} {kw}kW · {selectedMode}", "#B91C1C", 11.0, true));
                break;
            }
            case "netvalve":
            {
                string id = pVal("link_id", "VV-1");
                string kind = pVal("kind", "PRV");
                string set = pVal("setting", "45.5");
                before.Lines.Add(new PreviewLine(15, 30, 85, 30, "#64748B", 1.8));
                before.Labels.Add(new PreviewLabel(28, 36, "직통 관로 (제어밸브 없음)", "#64748B", 10.5));

                after.Lines.Add(new PreviewLine(15, 30, 42, 30, "#2563EB", 2.0));
                after.Lines.Add(new PreviewLine(58, 30, 85, 30, "#2563EB", 2.0));
                after.Polygons.Add(new PreviewPolygon(new[] { (42.0, 24.0), (50.0, 30.0), (42.0, 36.0) }, "#7C3AED", "#EDE9FE", 1.8));
                after.Polygons.Add(new PreviewPolygon(new[] { (58.0, 24.0), (50.0, 30.0), (58.0, 36.0) }, "#7C3AED", "#EDE9FE", 1.8));
                after.Labels.Add(new PreviewLabel(32, 41, $"{id} [{kind}={set}] · {selectedMode}", "#6D28D9", 11.0, true));
                break;
            }
            case "conduitedit":
            {
                string id = pVal("link_id", "CP-1");
                string off = pVal("offset", "0.25");
                before.Lines.Add(new PreviewLine(18, 28, 82, 24, "#64748B", 2.0));
                before.Labels.Add(new PreviewLabel(20, 34, $"{id} 기존 관저고 경사 (단차 미반영)", "#64748B", 10.5));

                after.Lines.Add(new PreviewLine(18, 32, 82, 24, "#1D4ED8", 2.2));
                after.Circles.Add(new PreviewCircle(18, 32, 3, "#D97706", "#FEF3C7", 1.8));
                after.Labels.Add(new PreviewLabel(20, 38, $"{id} XData 단차 Δ={off}m 적용 · {selectedMode}", "#B45309", 11.0, true));
                break;
            }
            case "netmodelbuilder":
            {
                string tol = pVal("tolerance", "0.010");
                before.Lines.Add(new PreviewLine(15, 22, 47, 30, "#64748B", 1.5, Dashed: true));
                before.Lines.Add(new PreviewLine(51, 31, 84, 24, "#64748B", 1.5, Dashed: true));
                before.Lines.Add(new PreviewLine(48, 12, 50, 48, "#64748B", 1.5, Dashed: true));
                before.Labels.Add(new PreviewLabel(18, 42, "미정돈 폴리선 (미스냅 · 미분할)", "#64748B", 10.5));

                after.Lines.Add(new PreviewLine(15, 22, 49, 30, "#2563EB", 2.2));
                after.Lines.Add(new PreviewLine(49, 30, 84, 24, "#2563EB", 2.2));
                after.Lines.Add(new PreviewLine(49, 12, 49, 48, "#2563EB", 2.2));
                after.Circles.Add(new PreviewCircle(49, 30, 3.2, "#059669", "#D1FAE5", 1.8));
                after.Labels.Add(new PreviewLabel(18, 42, $"자동 스냅·교차분할 토폴로지 (tol={tol})", "#047857", 10.5, true));
                break;
            }
            default:
            {
                before.Rects.Add(new PreviewRect(15, 16, 70, 28, "#94A3B8", "#F8FAFC", 1.3, Dashed: true));
                before.Lines.Add(new PreviewLine(22, 30, 78, 30, "#64748B", 1.6, Dashed: true));
                before.Labels.Add(new PreviewLabel(20, 36, $"{page.Title} 적용 전 도면 상태", "#64748B", 10.5));

                after.Rects.Add(new PreviewRect(15, 16, 70, 28, "#2563EB", "#EFF6FF", 1.8));
                after.Lines.Add(new PreviewLine(22, 30, 78, 30, "#1D4ED8", 2.2));
                after.Circles.Add(new PreviewCircle(22, 30, 2.8, "#059669", "#D1FAE5", 1.6));
                after.Circles.Add(new PreviewCircle(78, 30, 2.8, "#059669", "#D1FAE5", 1.6));
                after.Labels.Add(new PreviewLabel(20, 36, $"{page.Title} ({page.Command}) · {selectedMode} 반영", "#1E40AF", 11.0, true));
                break;
            }
        }

        badges.Add(new PreviewKpiBadge("기능", page.Title));
        badges.Add(new PreviewKpiBadge("명령", page.Command));
        badges.Add(new PreviewKpiBadge("출력 모드", selectedMode));
        badges.Add(new PreviewKpiBadge("입력 항목", $"{page.BasicCount}/{page.Params.Count}"));
        badges.Add(new PreviewKpiBadge("도면 안전", "적용 전 기존 도면 유지"));

        var bLayer = before.FreezeAndCap(out _);
        var aLayer = after.FreezeAndCap(out _);
        return new EngineeringPreviewScene(
            $"{page.Title} Before → After 미리보기",
            page.Subtitle,
            0, 0, 100, 60,
            bLayer, aLayer, badges,
            false, 1, 1);
    }

        public static EngineeringPreviewScene ForPlanPipe(PlanPipeDrawResult result, bool showCenterline = true)
    {
        var before = new MutableLayerSet();
        var after = new MutableLayerSet();
        var badges = new List<PreviewKpiBadge>();

        if (result == null || result.Pipes.Count == 0)
        {
            var emptyB = before.FreezeAndCap(out _);
            var emptyA = after.FreezeAndCap(out _);
            return new EngineeringPreviewScene(
                "평면 관로 미리보기", "도면에서 선을 선택하세요",
                0, 0, 100, 60, emptyB, emptyA, badges, false, 0, 0);
        }

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        void Grow(double x, double y)
        {
            if (!IsFinite(x) || !IsFinite(y)) return;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }

        foreach (var p in result.Pipes)
        {
            foreach (var pt in p.CenterPoints) Grow(pt.X, pt.Y);
            foreach (var pt in p.LeftWall) Grow(pt.X, pt.Y);
            foreach (var pt in p.RightWall) Grow(pt.X, pt.Y);
            foreach (var mh in p.Manholes)
            {
                double radius = Math.Max(0.0, mh.Radius);
                Grow(mh.Cx - radius, mh.Cy - radius);
                Grow(mh.Cx + radius, mh.Cy + radius);
            }
        }
        if (double.IsPositiveInfinity(minX)) { minX = 0; minY = 0; maxX = 100; maxY = 60; }

        double spanX = Math.Max(1.0, maxX - minX);
        double spanY = Math.Max(1.0, maxY - minY);
        double span = Math.Max(spanX, spanY);
        double visualHalf = Math.Max(result.EffectiveWidthDrawingUnits * 0.5, span * 0.016);
        double worldPerPx = Math.Max(spanX / 440.0, spanY / 280.0);
        bool useVisualOffset = visualHalf > result.EffectiveWidthDrawingUnits * 0.55;
        string pipeHex = result.Style.PreviewHex;
        var occupiedLabelBounds = new List<(double MinX, double MinY, double MaxX, double MaxY, double Height)>();
        var occupiedManholeBounds = new List<(double MinX, double MinY, double MaxX, double MaxY)>();

        PlanPipeDrawResult renderSource = result;
        if (useVisualOffset)
        {
            double rawUnitsSum = 0.0;
            var clList = new List<PlanPipeCenterline>(result.Pipes.Count);
            foreach (var p in result.Pipes)
            {
                var bulges = p.CenterBulges;
                int segs = p.IsClosed ? p.CenterPoints.Count : p.CenterPoints.Count - 1;
                for (int i = 0; i < segs; i++)
                {
                    double b = (bulges != null && i < bulges.Count) ? bulges[i] : 0.0;
                    rawUnitsSum += PlanPipeDrawEngine.ComputeSegmentLength(
                        p.CenterPoints[i], p.CenterPoints[(i + 1) % p.CenterPoints.Count], b);
                }
                clList.Add(new PlanPipeCenterline(p.SourceHandle, p.CenterPoints, p.IsClosed, p.CenterBulges));
            }
            double inferredUnitPerM = result.TotalLengthM > 1e-6 ? Math.Max(1e-3, rawUnitsSum / result.TotalLengthM) : 1.0;
            double baseWidthUnits = Math.Max(1e-6, (result.DiameterMm / 1000.0) * inferredUnitPerM);
            double visualScale = (visualHalf * 2.0) / baseWidthUnits;
            bool hasEndCaps = result.Pipes.Any(x => x.EndCaps.Count > 0);
            var visualRes = PlanPipeDrawEngine.Build(new PlanPipeDrawRequest(
                clList,
                Service: result.Style.Service,
                DiameterMm: result.DiameterMm,
                DrawingUnitPerMeter: inferredUnitPerM,
                WidthScale: visualScale,
                DrawCenterline: showCenterline,
                DrawEndCaps: hasEndCaps,
                DrawLabels: false,
                DrawManholes: false,
                DrawFlowArrows: result.FlowArrowCount > 0,
                CleanTJunctions: (result.TJunctions?.Count ?? 0) > 0,
                PipeMaterial: result.PipeMaterial,
                UseOuterDiameter: result.UsedOuterDiameter,
                ReverseFlow: false,
                UseStandardManholeSize: true));
            if (visualRes.Pipes.Count == result.Pipes.Count)
                renderSource = visualRes;
        }

        for (int idx = 0; idx < result.Pipes.Count; idx++)
        {
            var p = result.Pipes[idx];
            var vp = renderSource.Pipes[idx];

            int cSegs = p.IsClosed ? p.CenterPoints.Count : p.CenterPoints.Count - 1;
            for (int i = 0; i < cSegs; i++)
            {
                var a = p.CenterPoints[i];
                var b = p.CenterPoints[(i + 1) % p.CenterPoints.Count];
                double bulge = (p.CenterBulges != null && i < p.CenterBulges.Count) ? p.CenterBulges[i] : 0.0;
                var sampled = PlanPipeDrawEngine.SampleArcPoints(a, b, bulge);
                for (int s = 0; s + 1 < sampled.Count; s++)
                {
                    var s0 = sampled[s];
                    var s1 = sampled[s + 1];
                    before.Lines.Add(new PreviewLine(s0.X, s0.Y, s1.X, s1.Y, "#94A3B8", 1.3, Dashed: true));
                    if (showCenterline)
                        after.Lines.Add(new PreviewLine(s0.X, s0.Y, s1.X, s1.Y, "#64748B", 1.0, Dashed: true));
                    Grow(s0.X, s0.Y);
                    Grow(s1.X, s1.Y);
                }
            }

            if (vp.WallPaths != null && vp.WallPaths.Count > 0)
            {
                foreach (var wp in vp.WallPaths)
                {
                    var verts = wp.Vertices;
                    if (verts.Count < 2) continue;
                    int wSegs = wp.IsClosed ? verts.Count : verts.Count - 1;
                    for (int i = 0; i < wSegs; i++)
                    {
                        var v0 = verts[i];
                        var v1 = verts[(i + 1) % verts.Count];
                        var sampled = PlanPipeDrawEngine.SampleArcPoints((v0.X, v0.Y), (v1.X, v1.Y), v0.Bulge);
                        for (int s = 0; s + 1 < sampled.Count; s++)
                        {
                            var s0 = sampled[s];
                            var s1 = sampled[s + 1];
                            after.Lines.Add(new PreviewLine(s0.X, s0.Y, s1.X, s1.Y, pipeHex, 2.0, PreserveColor: true));
                            Grow(s0.X, s0.Y);
                            Grow(s1.X, s1.Y);
                        }
                    }
                }
            }
            else
            {
                void AddWall(IReadOnlyList<(double X, double Y)> wall)
                {
                    int wSegs = p.IsClosed ? wall.Count : wall.Count - 1;
                    for (int i = 0; i < wSegs; i++)
                    {
                        var a = wall[i];
                        var b = wall[(i + 1) % wall.Count];
                        after.Lines.Add(new PreviewLine(a.X, a.Y, b.X, b.Y, pipeHex, 2.0, PreserveColor: true));
                        Grow(a.X, a.Y);
                        Grow(b.X, b.Y);
                    }
                }
                AddWall(vp.LeftWall);
                AddWall(vp.RightWall);
            }

            foreach (var (a, b) in vp.EndCaps)
            {
                after.Lines.Add(new PreviewLine(a.X, a.Y, b.X, b.Y, pipeHex, 1.8, PreserveColor: true));
                Grow(a.X, a.Y);
                Grow(b.X, b.Y);
            }

            var arrows = (vp.FlowArrows != null && vp.FlowArrows.Count > 0) ? vp.FlowArrows : p.FlowArrows;
            if (arrows != null)
            {
                foreach (var arr in arrows)
                {
                    after.Lines.Add(new PreviewLine(arr.LeftWingX, arr.LeftWingY, arr.TipX, arr.TipY, "#F8FAFC", 1.5, PreserveColor: true));
                    after.Lines.Add(new PreviewLine(arr.RightWingX, arr.RightWingY, arr.TipX, arr.TipY, "#F8FAFC", 1.5, PreserveColor: true));
                }
            }

            foreach (var mh in p.Manholes)
            {
                double r = Math.Max(mh.Radius, visualHalf * 1.45);
                after.Circles.Add(new PreviewCircle(mh.Cx, mh.Cy, r, "#F59E0B", "#FEF3C7", 1.6, PreserveColor: true));
                occupiedManholeBounds.Add((mh.Cx - r, mh.Cy - r, mh.Cx + r, mh.Cy + r));
                if (mh.CoverRadius > 0)
                {
                    double coverR = Math.Max(r * 0.42, Math.Min(r * 0.72, mh.CoverRadius));
                    after.Circles.Add(new PreviewCircle(mh.Cx, mh.Cy, coverR, "#B45309", "#FDE68A", 1.1, PreserveColor: true));
                }
                Grow(mh.Cx - r, mh.Cy - r);
                Grow(mh.Cx + r, mh.Cy + r);
            }
        }

        const double PipeLabelFontPx = 10.5;
        foreach (var p in result.Pipes)
        {
            foreach (var lb in p.Labels)
            {
                double nx = -Math.Sin(lb.RotationRad);
                double ny = Math.Cos(lb.RotationRad);
                double labelWidthWorld = Math.Max(PipeLabelFontPx, PlanPipeMetadata.EstimateCadTextWidth(lb.Text, PipeLabelFontPx)) * worldPerPx;
                double labelHeightWorld = PipeLabelFontPx * worldPerPx;
                double baseX = lb.X + (useVisualOffset ? nx * visualHalf * 1.2 : 0.0) - labelWidthWorld * 0.5;
                double baseY = lb.Y + (useVisualOffset ? ny * visualHalf * 1.2 : 0.0);
                double placedX = baseX;
                double placedY = baseY;
                double clearance = labelHeightWorld * 0.08;

                if (HasLabelOverlap(placedX, placedY, labelWidthWorld, labelHeightWorld, clearance))
                {
                    double step = labelHeightWorld * 1.28;
                    double normalOffset = Math.Max(visualHalf * 1.2, labelHeightWorld * 0.5);
                    double maxDisplacement = 6.0 * labelHeightWorld;
                    int maxTier = step > 0.0 && IsFinite(step)
                        ? Math.Max(1, (int)Math.Ceiling(maxDisplacement / step))
                        : 0;
                    double bestOverlap = LabelOverlapScore(baseX, baseY, labelWidthWorld, labelHeightWorld, clearance);
                    double bestDistance = 0.0;

                    for (int tier = 1; tier <= maxTier; tier++)
                    {
                        int verticalTier = (tier + 1) / 2;
                        double direction = tier % 2 == 1 ? 1.0 : -1.0;
                        double candidateY = baseY + direction * verticalTier * step;
                        var candidates = new[]
                        {
                            (X: baseX, Y: candidateY),
                            (X: baseX + nx * normalOffset, Y: candidateY + ny * normalOffset),
                            (X: baseX - nx * normalOffset, Y: candidateY - ny * normalOffset),
                        };
                        foreach (var candidate in candidates)
                        {
                            double dx = candidate.X - baseX;
                            double dy = candidate.Y - baseY;
                            double distance = Math.Sqrt(dx * dx + dy * dy);
                            if (distance > maxDisplacement) continue;
                            double overlap = LabelOverlapScore(candidate.X, candidate.Y, labelWidthWorld, labelHeightWorld, clearance);
                            if (overlap < bestOverlap - 1e-9
                                || (Math.Abs(overlap - bestOverlap) <= 1e-9 && distance < bestDistance))
                            {
                                bestOverlap = overlap;
                                bestDistance = distance;
                                placedX = candidate.X;
                                placedY = candidate.Y;
                            }
                            if (overlap <= 1e-9)
                            {
                                placedX = candidate.X;
                                placedY = candidate.Y;
                                tier = maxTier + 1;
                                break;
                            }
                        }
                    }
                }

                after.Labels.Add(new PreviewLabel(placedX, placedY, lb.Text, "#E2E8F0", PipeLabelFontPx, Bold: true));
                GrowLabel(placedX, placedY, lb.Text, PipeLabelFontPx);
                AddOccupiedLabelBounds(placedX, placedY, lb.Text, PipeLabelFontPx);
            }
        }

        foreach (var p in result.Pipes)
        {
            foreach (var mh in p.Manholes)
            {
                if (string.IsNullOrWhiteSpace(mh.Label)) continue;
                double r = Math.Max(mh.Radius, visualHalf * 1.45);
                const double labelHeight = 9.5;
                double labelWidth = Math.Max(labelHeight, PlanPipeMetadata.EstimateCadTextWidth(mh.Label, labelHeight)) * worldPerPx;
                double labelHeightWorld = labelHeight * worldPerPx;
                double labelX = mh.Cx - r * 1.4 - labelWidth;
                double preferredY = mh.Cy - r * 1.15;
                double labelY = preferredY;
                double clearance = labelHeightWorld * 0.2;

                bool HasOverlap(double y) => HasLabelOverlap(labelX, y, labelWidth, labelHeightWorld, clearance);

                if (HasOverlap(labelY))
                {
                    double maxHeight = occupiedLabelBounds.Count == 0
                        ? labelHeightWorld
                        : Math.Max(labelHeightWorld, occupiedLabelBounds.Max(b => b.Height));
                    double step = maxHeight + labelHeightWorld + clearance * 2.0;
                    labelY = FindManholeLabelY(preferredY, step, labelX, labelWidth, labelHeightWorld, clearance);
                }

                after.Labels.Add(new PreviewLabel(labelX, labelY, mh.Label, "#FDE68A", labelHeight, Bold: true));
                GrowLabel(labelX, labelY, mh.Label, labelHeight);
                AddOccupiedLabelBounds(labelX, labelY, mh.Label, labelHeight);

                double FindManholeLabelY(double preferred, double stepSize, double x, double width, double heightWorld, double pad)
                {
                    if (stepSize <= 0.0 || !IsFinite(stepSize)) return preferred;
                    int maxAttempts = occupiedLabelBounds.Count + occupiedManholeBounds.Count + 4;
                    double maxDisplacement = 6.0 * heightWorld;
                    double candidateY = preferred;
                    double bestY = preferred;
                    double bestOverlap = LabelOverlapScore(x, preferred, width, heightWorld, pad);
                    double bestDistance = 0.0;
                    for (int attempt = 1; attempt <= maxAttempts && HasOverlap(candidateY); attempt++)
                    {
                        int tier = (attempt + 1) / 2;
                        double direction = attempt % 2 == 1 ? 1.0 : -1.0;
                        double nextY = preferred + direction * tier * stepSize;
                        if (!IsFinite(nextY) || Math.Abs(nextY - preferred) > maxDisplacement) continue;
                        double overlap = LabelOverlapScore(x, nextY, width, heightWorld, pad);
                        double distance = Math.Abs(nextY - preferred);
                        if (overlap < bestOverlap - 1e-9
                            || (Math.Abs(overlap - bestOverlap) <= 1e-9 && distance < bestDistance))
                        {
                            bestY = nextY;
                            bestOverlap = overlap;
                            bestDistance = distance;
                        }
                        candidateY = nextY;
                        if (overlap <= 1e-9) return nextY;
                    }
                    return bestY;
                }
            }
        }

        void AddOccupiedLabelBounds(double x, double y, string text, double height)
        {
            double width = Math.Max(height, PlanPipeMetadata.EstimateCadTextWidth(text, height)) * worldPerPx;
            double heightWorld = height * worldPerPx;
            occupiedLabelBounds.Add((x, y - heightWorld * 0.5, x + width, y + heightWorld * 0.5, heightWorld));
        }

        bool HasLabelOverlap(double x, double y, double width, double heightWorld, double clearance)
            => LabelOverlapScore(x, y, width, heightWorld, clearance) > 1e-9;

        double LabelOverlapScore(double x, double y, double width, double heightWorld, double clearance)
        {
            double minX = x - clearance;
            double minY = y - heightWorld * 0.5 - clearance;
            double maxX = x + width + clearance;
            double maxY = y + heightWorld * 0.5 + clearance;
            double score = 0.0;
            foreach (var bounds in occupiedLabelBounds.Concat(occupiedManholeBounds.Select(b =>
                (MinX: b.MinX, MinY: b.MinY, MaxX: b.MaxX, MaxY: b.MaxY, Height: 0.0))))
            {
                double overlapWidth = Math.Min(maxX, bounds.MaxX) - Math.Max(minX, bounds.MinX);
                double overlapHeight = Math.Min(maxY, bounds.MaxY) - Math.Max(minY, bounds.MinY);
                if (overlapWidth > 0.0 && overlapHeight > 0.0) score += overlapWidth * overlapHeight;
            }
            return score;
        }

        void GrowLabel(double x, double y, string text, double height)
        {
            double width = Math.Max(height, PlanPipeMetadata.EstimateCadTextWidth(text, height)) * worldPerPx;
            double heightWorld = height * worldPerPx;
            Grow(x, y - heightWorld * 0.5);
            Grow(x + width, y + heightWorld * 0.5);
        }

        double padX = Math.Max(span * 0.14, visualHalf * 3.0);
        double padY = Math.Max(span * 0.18, visualHalf * 3.5);
        badges.Add(new PreviewKpiBadge("용도/관경", $"{result.Style.KoreanName} D{result.DiameterMm}"));
        if (!string.IsNullOrWhiteSpace(result.PipeMaterial))
            badges.Add(new PreviewKpiBadge("관종", result.PipeMaterial));
        badges.Add(new PreviewKpiBadge("관로 수", $"{result.Pipes.Count}노선 ({result.SegmentCount}구간)"));
        badges.Add(new PreviewKpiBadge("총 연장", $"{F(result.TotalLengthM, "0.#")} m"));
        badges.Add(new PreviewKpiBadge("화살표/맨홀", $"{result.FlowArrowCount} / {result.ManholeCount}"));
        if (result.TJunctions != null && result.TJunctions.Count > 0)
            badges.Add(new PreviewKpiBadge("T분기 정리", $"{result.TJunctions.Count}개소"));

        var bLayer = before.FreezeAndCap(out bool capB);
        var aLayer = after.FreezeAndCap(out bool capA);
        return new EngineeringPreviewScene(
            $"평면 관로 미리보기 ({result.Style.KoreanName} D{result.DiameterMm})",
            $"레이어 {result.Style.LayerName}",
            minX - padX, minY - padY, maxX + padX, maxY + padY,
            bLayer, aLayer, badges,
            capB || capA, result.SegmentCount, aLayer.Lines.Count);
    }

    public static EngineeringPreviewScene ForClipCopy(
        ClipBoundary boundary,
        ClipCopyPlan plan,
        IReadOnlyList<ClipCandidate>? allCandidates = null)
    {
        var before = new MutableLayerSet();
        var after = new MutableLayerSet();
        var badges = new List<PreviewKpiBadge>();

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        void Grow(double x, double y)
        {
            if (!IsFinite(x) || !IsFinite(y)) return;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }

        if (boundary?.Vertices != null && boundary.Vertices.Count >= 2)
        {
            int n = boundary.Vertices.Count;
            for (int i = 0; i < n; i++)
            {
                var a = boundary.Vertices[i];
                var b = boundary.Vertices[(i + 1) % n];
                before.Lines.Add(new PreviewLine(a.X, a.Y, b.X, b.Y, "#38BDF8", 1.8, Dashed: true, PreserveColor: true));
                after.Lines.Add(new PreviewLine(a.X, a.Y, b.X, b.Y, "#38BDF8", 1.8, Dashed: true, PreserveColor: true));
                Grow(a.X, a.Y);
                Grow(b.X, b.Y);
            }
        }

        double preSpan = double.IsPositiveInfinity(minX) ? 100.0 : Math.Max(1.0, Math.Max(maxX - minX, maxY - minY));
        double ptMarkerR = Math.Max(preSpan * 0.014, 0.25);

        void RenderEntity(ClipEntityKind kind, IReadOnlyList<ClipPoint> pts, double radius, bool closed, string colorHex, bool dashed, double width)
        {
            if (pts == null || pts.Count == 0) return;
            switch (kind)
            {
                case ClipEntityKind.Circle:
                    double r = Math.Max(radius, ptMarkerR);
                    after.Circles.Add(new PreviewCircle(pts[0].X, pts[0].Y, r, colorHex, null, width, PreserveColor: true));
                    Grow(pts[0].X - r, pts[0].Y - r);
                    Grow(pts[0].X + r, pts[0].Y + r);
                    break;
                case ClipEntityKind.Line:
                case ClipEntityKind.Polyline:
                    if (pts.Count >= 2)
                    {
                        int segs = closed ? pts.Count : pts.Count - 1;
                        for (int i = 0; i < segs; i++)
                        {
                            var a = pts[i];
                            var b = pts[(i + 1) % pts.Count];
                            after.Lines.Add(new PreviewLine(a.X, a.Y, b.X, b.Y, colorHex, width, Dashed: dashed, PreserveColor: true));
                            Grow(a.X, a.Y);
                            Grow(b.X, b.Y);
                        }
                    }
                    else
                    {
                        after.Circles.Add(new PreviewCircle(pts[0].X, pts[0].Y, ptMarkerR, colorHex, colorHex, 1.2, PreserveColor: true));
                        Grow(pts[0].X, pts[0].Y);
                    }
                    break;
                default:
                    after.Circles.Add(new PreviewCircle(pts[0].X, pts[0].Y, ptMarkerR, colorHex, colorHex, 1.2, PreserveColor: true));
                    Grow(pts[0].X, pts[0].Y);
                    break;
            }
        }

        var retainedIds = new HashSet<string>(plan.Retained.Select(r => r.Id), StringComparer.Ordinal);
        if (allCandidates != null)
        {
            foreach (var cand in allCandidates)
            {
                if (!retainedIds.Contains(cand.Id))
                    RenderEntity(cand.Kind, cand.Points, cand.Radius, cand.Closed, "#64748B", dashed: true, width: 1.2);
            }
        }

        foreach (var ret in plan.Retained)
        {
            RenderEntity(ret.Kind, ret.Points, ret.Radius, ret.Closed, "#22C55E", dashed: false, width: 2.0);
        }

        if (double.IsPositiveInfinity(minX)) { minX = 0; minY = 0; maxX = 100; maxY = 60; }
        double span = Math.Max(1.0, Math.Max(maxX - minX, maxY - minY));
        double pad = span * 0.14;

        string predLabel = plan.Predicate switch
        {
            ClipPredicate.CentroidInside => "중심 포함",
            ClipPredicate.Intersects => "걸침 포함",
            _ => "완전 포함",
        };
        badges.Add(new PreviewKpiBadge("보존", $"{plan.Retained.Count}개"));
        badges.Add(new PreviewKpiBadge("제외", $"{plan.Excluded.Count}개"));
        badges.Add(new PreviewKpiBadge("포함 기준", predLabel));
        if (plan.LossReport.Count > 0)
            badges.Add(new PreviewKpiBadge("손실", $"{plan.LossReport.Count}건", IsWarning: true));

        var bLayer = before.FreezeAndCap(out bool capB);
        var aLayer = after.FreezeAndCap(out bool capA);
        return new EngineeringPreviewScene(
            $"클립 복사 미리보기 ({predLabel})",
            $"보존 {plan.Retained.Count}개 · 제외 {plan.Excluded.Count}개 · 도면은 수정되지 않음",
            minX - pad, minY - pad, maxX + pad, maxY + pad,
            bLayer, aLayer, badges,
            capB || capA, plan.Retained.Count + plan.Excluded.Count, aLayer.Lines.Count);
    }

    private static double hypotSafe(double dx, double dy)
    {
        double h = Math.Sqrt(dx * dx + dy * dy);
        return IsFinite(h) ? h : 10.0;
    }
}
