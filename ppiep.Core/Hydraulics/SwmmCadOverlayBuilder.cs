using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ppiep.Core;

public sealed record SwmmParsedGeometry(
    IReadOnlyDictionary<string, (double X, double Y)> NodeCoordinates,
    IReadOnlyList<(string Id, string FromNode, string ToNode, string Kind)> Links);

public readonly struct TextObstacleBounds
{
    public double MinX { get; }
    public double MinY { get; }
    public double MaxX { get; }
    public double MaxY { get; }

    public TextObstacleBounds(double minX, double minY, double maxX, double maxY)
    {
        MinX = minX;
        MinY = minY;
        MaxX = maxX;
        MaxY = maxY;
    }
}

public static class SwmmCadOverlayBuilder
{
    public const string LayerFlood = "PPIEP_SWMM_FLOOD";
    public const string LayerSurcharge = "PPIEP_SWMM_SURCHARGE";
    public const string LayerNode = "PPIEP_SWMM_NODE";
    public const string LayerLink = "PPIEP_SWMM_LINK";
    public const string LayerLegend = "PPIEP_SWMM_LEGEND";

    private static readonly HashSet<string> LinkSections = new(StringComparer.OrdinalIgnoreCase)
        { "CONDUITS", "PUMPS", "ORIFICES", "WEIRS", "OUTLETS" };

    public static (int SurchargedCount, int FullDepthCount) SummarizeConduitStates(
        SwmmParsedGeometry geom, SwmmReportParseResult report)
    {
        if (geom == null) throw new ArgumentNullException(nameof(geom));
        if (report == null) throw new ArgumentNullException(nameof(report));

        var linkFlowMap = report.LinkFlows.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        var linkSurSet = new HashSet<string>(report.ConduitSurcharges.Select(x => x.Id), StringComparer.OrdinalIgnoreCase);
        int surchargedCount = 0;
        int fullDepthCount = 0;
        foreach (var (id, _, _, _) in geom.Links)
        {
            linkFlowMap.TryGetValue(id, out var lf);
            bool isFullFlow = (lf?.MaxOverFullFlow ?? 0) >= 1.0;
            bool isTableSurcharged = linkSurSet.Contains(id);
            bool isSurcharged = isFullFlow || isTableSurcharged;
            if (isSurcharged)
                surchargedCount++;
            else if ((lf?.MaxOverFullDepth ?? 0) >= 0.99)
                fullDepthCount++;
        }
        return (surchargedCount, fullDepthCount);
    }

    public static string FormatConduitStateSummary(int surchargedCount, int fullDepthCount) =>
        $"만관 {surchargedCount.ToString(CultureInfo.InvariantCulture)} · 만수 {fullDepthCount.ToString(CultureInfo.InvariantCulture)}";

    public static string FormatFlowUnit(string? flowUnits) => (flowUnits ?? string.Empty).Trim().ToUpperInvariant() switch
    {
        "CMS" => "m³/s",
        "LPS" => "L/s",
        "CFS" => "ft³/s",
        "GPM" => "gal/min",
        "MLD" => "ML/d",
        "MGD" => "Mgal/d",
        _ => (flowUnits ?? string.Empty).Trim(),
    };

    public static string FormatRoutingMethod(string? method) => (method ?? string.Empty).Trim().ToUpperInvariant() switch
    {
        "DYNWAVE" => "동역학파",
        "KINWAVE" => "운동학파",
        "STEADY" => "정류해석",
        _ => (method ?? string.Empty).Trim(),
    };

        public static ShowcaseDrawingPlan ReflowAgainstObstacles(
        ShowcaseDrawingPlan plan,
        IReadOnlyList<TextObstacleBounds>? externalObstacles,
        IReadOnlyList<(double X1, double Y1, double X2, double Y2)>? segmentObstacles = null)
    {
        if (plan == null) throw new ArgumentNullException(nameof(plan));

        var fixedObstacles = new List<(double MinX, double MinY, double MaxX, double MaxY)>();
        if (externalObstacles != null)
        {
            foreach (TextObstacleBounds obstacle in externalObstacles)
            {
                if (!IsFinite(obstacle.MinX) || !IsFinite(obstacle.MinY)
                    || !IsFinite(obstacle.MaxX) || !IsFinite(obstacle.MaxY)
                    || obstacle.MaxX <= obstacle.MinX || obstacle.MaxY <= obstacle.MinY)
                    continue;

                const double padding = 0.4;
                fixedObstacles.Add((obstacle.MinX - padding, obstacle.MinY - padding,
                    obstacle.MaxX + padding, obstacle.MaxY + padding));
            }
        }

        foreach (ShowcaseCircle2D circle in plan.Circles)
        {
            if (!IsFinite(circle.Cx) || !IsFinite(circle.Cy) || !IsFinite(circle.Radius)) continue;
            double radius = Math.Abs(circle.Radius);
            fixedObstacles.Add((circle.Cx - radius, circle.Cy - radius,
                circle.Cx + radius, circle.Cy + radius));
        }

        var planSegments = plan.Segments
            .Where(line => IsFinite(line.X1) && IsFinite(line.Y1) && IsFinite(line.X2) && IsFinite(line.Y2))
            .Select(line => (line.X1, line.Y1, line.X2, line.Y2))
            .ToArray();
        var externalSegments = (segmentObstacles ?? Array.Empty<(double X1, double Y1, double X2, double Y2)>() )
            .Where(line => IsFinite(line.X1) && IsFinite(line.Y1) && IsFinite(line.X2) && IsFinite(line.Y2))
            .ToArray();
        var allSegments = planSegments.Concat(externalSegments).ToArray();

        var result = plan.Labels.ToArray();
        var addedLeaders = new List<ShowcaseSegment2D>();
        var placedObstacles = new List<(double MinX, double MinY, double MaxX, double MaxY)>();
        var nodeLabels = new List<int>();
        var otherLabels = new List<int>();
        var linkLabels = new List<int>();
        var legendLabels = new List<int>();

        for (int i = 0; i < plan.Labels.Count; i++)
        {
            ShowcaseLabel2D label = plan.Labels[i];
            if (string.Equals(label.Layer, LayerLegend, StringComparison.OrdinalIgnoreCase) && !label.Centered)
            {
                legendLabels.Add(i);
            }
            else if (IsNodeLabel(plan, label))
            {
                nodeLabels.Add(i);
            }
            else if (string.Equals(label.Layer, LayerLink, StringComparison.OrdinalIgnoreCase)
                || string.Equals(label.Layer, LayerSurcharge, StringComparison.OrdinalIgnoreCase))
            {
                linkLabels.Add(i);
            }
            else
            {
                otherLabels.Add(i);
            }
        }

        foreach (int index in nodeLabels)
            PlaceLabel(index, isNodeLabel: true, summary: false);
        foreach (int index in otherLabels)
            PlaceLabel(index, isNodeLabel: false, summary: false);
        foreach (int index in linkLabels.OrderBy(index => plan.Labels[index].X))
            PlaceLabel(index, isNodeLabel: false, summary: false);
        foreach (int index in legendLabels)
            PlaceLabel(index, isNodeLabel: false, summary: true);

        return new ShowcaseDrawingPlan(
            plan.ProjectTitle,
            plan.Summary,
            plan.Segments.Concat(addedLeaders).ToArray(),
            plan.Circles,
            result,
            plan.Artifacts,
            plan.KdsBadges);

        void PlaceLabel(int index, bool isNodeLabel, bool summary)
        {
            ShowcaseLabel2D label = plan.Labels[index];
            double height = SafeTextHeight(label.Height);
            var candidates = new List<(double Dx, double Dy)>();
            var seen = new HashSet<(double Dx, double Dy)>();

            void Add(double dx, double dy)
            {
                if (!IsFinite(dx) || !IsFinite(dy)) return;
                if (seen.Add((dx, dy))) candidates.Add((dx, dy));
            }

            if (isNodeLabel)
            {
                double[] dxSteps = { 0.0, -0.8, 0.8, -1.6, 1.6, -2.8, 2.8, -4.0, 4.0 };
                double[] dySteps = { 0.0, -1.2, 1.2, -2.4, 2.4, -3.6, 3.6, -5.5, 5.5, -8.0, 8.0 };
                foreach (double dyStep in dySteps)
                    foreach (double dxStep in dxSteps)
                        Add(dxStep * height, dyStep * height);
            }
            else
            {
                double[] dxSteps = { 0.0, -1.5, 1.5, -3.0, 3.0, -4.5, 4.5, -6.5, 6.5 };
                double[] dySteps = summary
                    ? new[] { 0.0, 1.2, 2.4, 3.6, 4.8, 6.0, 7.2, 8.4, -1.2, -2.4, -4.5, -5.8 }
                    : new[] { 0.0, 1.2, 2.4, 3.6, 4.8, 6.0, 7.2, 8.4, -1.2, -2.4, -4.5, -5.8 };
                foreach (double dyStep in dySteps)
                    foreach (double dxStep in dxSteps)
                        Add(dxStep * height, dyStep * height);
            }

            var allObstacles = fixedObstacles.Concat(placedObstacles).ToArray();
            var currentSegments = allSegments.Concat(addedLeaders
                .Select(line => (line.X1, line.Y1, line.X2, line.Y2))).ToArray();
            if (summary)
            {
                var extents = new List<(double MinX, double MinY, double MaxX, double MaxY)>(allObstacles);
                foreach (var line in currentSegments)
                    extents.Add((Math.Min(line.X1, line.X2), Math.Min(line.Y1, line.Y2),
                        Math.Max(line.X1, line.X2), Math.Max(line.Y1, line.Y2)));
                if (extents.Count > 0)
                {
                    var current = GetLabelBounds(label.X, label.Y, label.Text, height, label.Centered);
                    double maxY = extents.Max(box => box.MaxY);
                    double minY = extents.Min(box => box.MinY);
                    Add(0.0, maxY + height * 1.0 - current.MinY);
                    Add(0.0, minY - height * 1.0 - current.MaxY);
                }
            }

            double bestScore = double.PositiveInfinity;
            double bestOverlap = double.PositiveInfinity;
            double bestX = label.X;
            double bestY = label.Y;
            bool foundFree = false;
            foreach ((double dx, double dy) in candidates)
            {
                if (!summary && (isNodeLabel || linkLabels.Contains(index))
                    && Math.Sqrt(dx * dx + dy * dy) > 10.0 * height)
                    continue;
                double x = label.X + dx;
                double y = label.Y + dy;
                var bounds = GetLabelBounds(x, y, label.Text, height, label.Centered);
                int segmentCrossings = currentSegments.Count(line => SegmentIntersectsBounds(
                    line.X1, line.Y1, line.X2, line.Y2, bounds));
                double overlap = TotalOverlap(bounds, allObstacles)
                    + segmentCrossings * (Math.Max(1.0, bounds.MaxX - bounds.MinX) * Math.Max(1.0, bounds.MaxY - bounds.MinY));
                bool free = overlap <= 1e-9;
                double score = Math.Abs(dy) + 0.45 * Math.Abs(dx) + (dy < 0.0 ? 1.5 * height : 0.0);
                if (summary && dy < 0.0) score += height * 2.0;

                if (free)
                {
                    if (!foundFree || score < bestScore)
                    {
                        foundFree = true;
                        bestScore = score;
                        bestX = x;
                        bestY = y;
                    }
                }
                else if (!foundFree && (overlap < bestOverlap || (Math.Abs(overlap - bestOverlap) <= 1e-9 && score < bestScore)))
                {
                    bestOverlap = overlap;
                    bestScore = score;
                    bestX = x;
                    bestY = y;
                }
            }

            result[index] = new ShowcaseLabel2D(
                bestX, bestY, label.Text, label.Height, label.Layer, label.ColorIndex, label.Centered);
            placedObstacles.Add(GetLabelBounds(bestX, bestY, label.Text, height, label.Centered));

            if (!summary && (isNodeLabel || linkLabels.Contains(index)))
            {
                double anchorX;
                double anchorY;
                double radius = 0.0;
                if (isNodeLabel)
                {
                    ShowcaseCircle2D? nearest = plan.Circles
                        .OrderBy(circle => SquaredDistance(circle.Cx, circle.Cy, label.X, label.Y))
                        .ThenByDescending(circle => Math.Abs(circle.Radius))
                        .FirstOrDefault();
                    if (nearest != null)
                    {
                        anchorX = nearest.Cx;
                        anchorY = nearest.Cy;
                        radius = Math.Abs(nearest.Radius);
                    }
                    else
                    {
                        anchorX = label.X;
                        anchorY = label.Y;
                    }
                }
                else
                {
                    if (planSegments.Length > 0)
                    {
                        var nearest = planSegments
                            .OrderBy(line => SquaredDistance((line.X1 + line.X2) * 0.5, (line.Y1 + line.Y2) * 0.5, label.X, label.Y))
                            .First();
                        anchorX = (nearest.X1 + nearest.X2) * 0.5;
                        anchorY = (nearest.Y1 + nearest.Y2) * 0.5;
                    }
                    else
                    {
                        anchorX = label.X;
                        anchorY = label.Y;
                    }
                }

                double anchorDistance = Math.Sqrt(SquaredDistance(bestX, bestY, anchorX, anchorY));
                double distanceFromAnchor = isNodeLabel ? Math.Max(0.0, anchorDistance - radius) : anchorDistance;
                if (distanceFromAnchor > 2.5 * height)
                {
                    double labelWidth = Math.Max(height, PlanPipeMetadata.EstimateCadTextWidth(label.Text, height) * 1.35);
                    double labelMinX = label.Centered ? bestX - labelWidth * 0.5 : bestX;
                    double labelMaxX = label.Centered ? bestX + labelWidth * 0.5 : bestX + labelWidth;
                    double labelMinY = bestY - height * 0.72;
                    double labelMaxY = bestY + height * 0.72;
                    double endX = Clamp(anchorX, labelMinX, labelMaxX);
                    double endY = Clamp(anchorY, labelMinY, labelMaxY);
                    double dx = endX - anchorX;
                    double dy = endY - anchorY;
                    double length = Math.Sqrt(dx * dx + dy * dy);
                    if (length > 1e-9)
                    {
                        double startX = anchorX + dx / length * Math.Min(radius, length);
                        double startY = anchorY + dy / length * Math.Min(radius, length);
                        addedLeaders.Add(new ShowcaseSegment2D(startX, startY, endX, endY,
                            isNodeLabel ? LayerNode : label.Layer, label.ColorIndex));
                    }
                }
            }
        }
    }

    private static bool IsNodeLabel(ShowcaseDrawingPlan plan, ShowcaseLabel2D label)
    {
        if (string.Equals(label.Layer, LayerFlood, StringComparison.OrdinalIgnoreCase)
            || string.Equals(label.Layer, LayerNode, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.Equals(label.Layer, LayerSurcharge, StringComparison.OrdinalIgnoreCase)) return false;
        if (label.Text.Contains(':')) return false;

        double height = SafeTextHeight(label.Height);
        foreach (ShowcaseCircle2D circle in plan.Circles)
        {
            double radius = Math.Abs(circle.Radius);
            double limit = Math.Max(radius * 4.0, height * 6.0);
            double dx = label.X - circle.Cx;
            double dy = label.Y - circle.Cy;
            if (dx * dx + dy * dy <= limit * limit) return true;
        }
        return false;
    }

    private static (double MinX, double MinY, double MaxX, double MaxY) GetLabelBounds(
        double x, double y, string text, double height, bool centered)
    {
        double safeHeight = SafeTextHeight(height);
        double width = Math.Max(safeHeight, PlanPipeMetadata.EstimateCadTextWidth(text, safeHeight) * 1.35);
        double halfHeight = safeHeight * 0.72;
        double padding = safeHeight * 0.48;
        double minX = centered ? x - width * 0.5 : x;
        double maxX = centered ? x + width * 0.5 : x + width;
        return (minX - padding, y - halfHeight - padding,
            maxX + padding, y + halfHeight + padding);
    }

    private static double TotalOverlap(
        (double MinX, double MinY, double MaxX, double MaxY) bounds,
        IReadOnlyList<(double MinX, double MinY, double MaxX, double MaxY)> obstacles)
    {
        double total = 0.0;
        foreach (var obstacle in obstacles)
        {
            double width = Math.Min(bounds.MaxX, obstacle.MaxX) - Math.Max(bounds.MinX, obstacle.MinX);
            double height = Math.Min(bounds.MaxY, obstacle.MaxY) - Math.Max(bounds.MinY, obstacle.MinY);
            if (width > 0.0 && height > 0.0) total += width * height;
        }
        return total;
    }

    private static bool SegmentIntersectsBounds(
        double x1, double y1, double x2, double y2,
        (double MinX, double MinY, double MaxX, double MaxY) bounds)
    {
        double dx = x2 - x1;
        double dy = y2 - y1;
        double tMin = 0.0;
        double tMax = 1.0;
        return Clip(-dx, x1 - bounds.MinX, ref tMin, ref tMax)
            && Clip(dx, bounds.MaxX - x1, ref tMin, ref tMax)
            && Clip(-dy, y1 - bounds.MinY, ref tMin, ref tMax)
            && Clip(dy, bounds.MaxY - y1, ref tMin, ref tMax);

        static bool Clip(double p, double q, ref double lower, ref double upper)
        {
            if (Math.Abs(p) <= 1e-12) return q >= 0.0;
            double ratio = q / p;
            if (p < 0.0)
            {
                if (ratio > upper) return false;
                if (ratio > lower) lower = ratio;
            }
            else
            {
                if (ratio < lower) return false;
                if (ratio < upper) upper = ratio;
            }
            return true;
        }
    }

    private static double SquaredDistance(double x1, double y1, double x2, double y2)
    {
        double dx = x1 - x2;
        double dy = y1 - y2;
        return dx * dx + dy * dy;
    }

    private static double Clamp(double value, double min, double max)
    {
        if (min > max)
            throw new ArgumentException("max must be greater than or equal to min.");
        if (value < min) return min;
        if (value > max) return max;
        return value;
    }

    private static double SafeTextHeight(double height) =>
        height > 0.0 && IsFinite(height) ? height : 0.8;

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    public static SwmmParsedGeometry ParseGeometry(string inpText)
    {
        if (string.IsNullOrWhiteSpace(inpText))
            return new SwmmParsedGeometry(
                new Dictionary<string, (double X, double Y)>(StringComparer.OrdinalIgnoreCase),
                Array.Empty<(string, string, string, string)>());

        var coords = new Dictionary<string, (double X, double Y)>(StringComparer.OrdinalIgnoreCase);
        var links = new List<(string Id, string FromNode, string ToNode, string Kind)>();
        string section = "";

        foreach (string rawLine in inpText.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            int semi = rawLine.IndexOf(';');
            string line = (semi >= 0 ? rawLine.Substring(0, semi) : rawLine).Trim();
            if (line.Length == 0) continue;

            if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
            {
                section = line.Substring(1, line.Length - 2).Trim().ToUpperInvariant();
                continue;
            }

            string[] tok = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (section == "COORDINATES" && tok.Length >= 3)
            {
                if (double.TryParse(tok[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
                    && double.TryParse(tok[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double y)
                    && !double.IsNaN(x) && !double.IsInfinity(x)
                    && !double.IsNaN(y) && !double.IsInfinity(y))
                {
                    coords[tok[0]] = (x, y);
                }
            }
            else if (LinkSections.Contains(section) && tok.Length >= 3)
            {
                links.Add((tok[0], tok[1], tok[2], section));
            }
        }

        return new SwmmParsedGeometry(coords, links);
    }

    public static ShowcaseDrawingPlan Build(
        string inpText,
        SwmmReportParseResult report,
        string? projectTitle = null)
    {
        if (report == null) throw new ArgumentNullException(nameof(report));
        SwmmParsedGeometry geom = ParseGeometry(inpText);
        if (geom.NodeCoordinates.Count == 0)
            throw new InvalidOperationException("NO_COORDINATES: INP 파일에 [COORDINATES] 절점 좌표가 없어 도면을 생성할 수 없습니다.");

        double minX = geom.NodeCoordinates.Values.Min(p => p.X);
        double maxX = geom.NodeCoordinates.Values.Max(p => p.X);
        double minY = geom.NodeCoordinates.Values.Min(p => p.Y);
        double maxY = geom.NodeCoordinates.Values.Max(p => p.Y);
        double span = Math.Max(10.0, Math.Max(maxX - minX, maxY - minY));
        double nodeR = Math.Max(0.8, span * 0.015);
        double textH = Math.Max(0.8, span * 0.0102);

        var floodMap = report.NodeFloodings.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        var nodeSurMap = report.NodeSurcharges.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        var nodeDepthMap = report.NodeDepths.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        var linkFlowMap = report.LinkFlows.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        var linkSurSet = new HashSet<string>(report.ConduitSurcharges.Select(x => x.Id), StringComparer.OrdinalIgnoreCase);
        var conduitStates = SummarizeConduitStates(geom, report);

        string depthUnit = report.FlowUnits is "CFS" or "GPM" or "MGD" ? "ft" : "m";
        var segments = new List<ShowcaseSegment2D>();
        var circles = new List<ShowcaseCircle2D>();
        var labels = new List<ShowcaseLabel2D>();
        var occupiedBoxes = new List<(double MinX, double MinY, double MaxX, double MaxY)>();
        var placedLabelBoxes = new List<(double MinX, double MinY, double MaxX, double MaxY)>();

        foreach (var kv in geom.NodeCoordinates)
        {
            double outerRadius = floodMap.ContainsKey(kv.Key) ? nodeR * 1.65 : nodeR;
            double obstacleRadius = Math.Max(nodeR * 1.25, outerRadius);
            occupiedBoxes.Add((kv.Value.X - obstacleRadius, kv.Value.Y - obstacleRadius,
                kv.Value.X + obstacleRadius, kv.Value.Y + obstacleRadius));
        }

        (double MinX, double MinY, double MaxX, double MaxY) GetLabelBounds(
            double x, double y, string text, double height, bool centered)
        {
            double safeHeight = height > 0.0 && !double.IsNaN(height) && !double.IsInfinity(height) ? height : 0.8;
            double width = Math.Max(safeHeight, PlanPipeMetadata.EstimateCadTextWidth(text, safeHeight) * 1.35);
            double halfH = safeHeight * 0.72;
            double pad = safeHeight * 0.48;
            double minX = centered ? x - width * 0.5 : x;
            double maxX = centered ? x + width * 0.5 : x + width;
            return (minX - pad, y - halfH - pad,
                maxX + pad, y + halfH + pad);
        }

        bool Overlaps((double MinX, double MinY, double MaxX, double MaxY) a,
            (double MinX, double MinY, double MaxX, double MaxY) b) =>
            a.MinX < b.MaxX && a.MaxX > b.MinX && a.MinY < b.MaxY && a.MaxY > b.MinY;

        bool IsLabelPositionFree(double x, double y, string text, double height, bool centered)
        {
            var bounds = GetLabelBounds(x, y, text, height, centered);
            return occupiedBoxes.All(obstacle => !Overlaps(bounds, obstacle));
        }

        void AddPlacedLabel(ShowcaseLabel2D label)
        {
            labels.Add(label);
            var bounds = GetLabelBounds(label.X, label.Y, label.Text, label.Height, label.Centered);
            occupiedBoxes.Add(bounds);
            placedLabelBoxes.Add(bounds);
        }

        foreach (var (id, fromNode, toNode, _) in geom.Links)
        {
            if (!geom.NodeCoordinates.TryGetValue(fromNode, out var p1)
                || !geom.NodeCoordinates.TryGetValue(toNode, out var p2))
                continue;

            linkFlowMap.TryGetValue(id, out var lf);
            bool isFullFlow = (lf?.MaxOverFullFlow ?? 0) >= 1.0;
            bool isTableSurcharged = linkSurSet.Contains(id);
            bool isSurcharged = isFullFlow || isTableSurcharged;
            bool isFullDepth = !isSurcharged && (lf?.MaxOverFullDepth ?? 0) >= 0.99;

            string layer = isSurcharged ? LayerSurcharge : LayerLink;
            short color = isSurcharged ? (short)30 : (short)4;

            segments.Add(new ShowcaseSegment2D(p1.X, p1.Y, p2.X, p2.Y, layer, color));
            if (isSurcharged)
            {
                double dx = p2.X - p1.X, dy = p2.Y - p1.Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len > 1e-6)
                {
                    double ox = (-dy / len) * (nodeR * 0.35);
                    double oy = (dx / len) * (nodeR * 0.35);
                    segments.Add(new ShowcaseSegment2D(p1.X + ox, p1.Y + oy, p2.X + ox, p2.Y + oy, layer, color));
                }
            }

            double mx = (p1.X + p2.X) * 0.5;
            double my = (p1.Y + p2.Y) * 0.5;
            string qTxt = lf?.MaxAbsFlow.HasValue == true
                ? $"{lf.MaxAbsFlow.Value.ToString("0.###", CultureInfo.InvariantCulture)} {FormatFlowUnit(report.FlowUnits)}".Trim()
                : "-";
            string ratioTxt = lf?.MaxOverFullFlow.HasValue == true
                ? $" ({lf.MaxOverFullFlow.Value.ToString("0.##", CultureInfo.InvariantCulture)}x)"
                : "";
            string tag = isFullFlow
                ? " [만관]"
                : isTableSurcharged
                    ? " [SWMM 만관표]"
                    : isFullDepth
                    ? " [만수]"
                    : "";
            string labelText = $"{id}: {qTxt}{ratioTxt}{tag}";
            double labelHeight = textH * 0.9;
            double baseX = mx;
            double baseY = my + Math.Max(nodeR * 2.3, textH * 2.65);
            double placedX = baseX;
            double placedY = baseY;
            bool found = false;
            double[] smallDx = { 0.0, -2.0 * textH, 2.0 * textH, -4.0 * textH, 4.0 * textH };
            for (int tier = 0; tier <= 8 && !found; tier++)
            {
                double candidateY = baseY + tier * textH * 2.15;
                foreach (double dx in smallDx)
                {
                    if (!IsLabelPositionFree(baseX + dx, candidateY, labelText, labelHeight, centered: true)) continue;
                    placedX = baseX + dx;
                    placedY = candidateY;
                    found = true;
                    break;
                }
            }

            double labelWidth = Math.Max(labelHeight, PlanPipeMetadata.EstimateCadTextWidth(labelText, labelHeight));
            double sideOffset = labelWidth * 0.5 + nodeR * 1.25 + labelHeight * 0.35;
            for (int side = 0; side < 2 && !found; side++)
            {
                double candidateX = baseX + (side == 0 ? -sideOffset : sideOffset);
                if (!IsLabelPositionFree(candidateX, baseY, labelText, labelHeight, centered: true)) continue;
                placedX = candidateX;
                found = true;
            }

            for (int tier = 1; tier <= 8 && !found; tier++)
            {
                double candidateY = baseY - tier * textH * 2.15;
                if (!IsLabelPositionFree(baseX, candidateY, labelText, labelHeight, centered: true)) continue;
                placedY = candidateY;
                found = true;
            }

            for (int tier = 9; tier <= 16 && !found; tier++)
            {
                double candidateY = baseY + tier * textH * 2.15;
                if (!IsLabelPositionFree(baseX, candidateY, labelText, labelHeight, centered: true)) continue;
                placedY = candidateY;
                found = true;
            }

            AddPlacedLabel(new ShowcaseLabel2D(
                placedX, placedY, labelText, labelHeight, layer, color, Centered: true));
        }

        foreach (var kv in geom.NodeCoordinates)
        {
            string id = kv.Key;
            var (x, y) = kv.Value;
            bool flooded = floodMap.TryGetValue(id, out var nf);
            bool surcharged = nodeSurMap.ContainsKey(id);
            nodeDepthMap.TryGetValue(id, out var nd);

            string layer = flooded ? LayerFlood : (surcharged ? LayerSurcharge : LayerNode);
            short color = flooded ? (short)1 : (surcharged ? (short)2 : (short)3);

            circles.Add(new ShowcaseCircle2D(x, y, nodeR, layer, color));
            if (flooded)
                circles.Add(new ShowcaseCircle2D(x, y, nodeR * 1.65, LayerFlood, 1));

            string depthTxt = nd?.MaximumDepth.HasValue == true
                ? $"h={nd.MaximumDepth.Value.ToString("0.##", CultureInfo.InvariantCulture)}{depthUnit}"
                : "";
            string label = flooded
                ? $"{id} [범람] Q={nf!.MaximumRate?.ToString("0.###", CultureInfo.InvariantCulture) ?? "-"} {FormatFlowUnit(report.FlowUnits)} / {nf.HoursFlooded?.ToString("0.##", CultureInfo.InvariantCulture) ?? "-"}hr"
                : surcharged
                    ? $"{id} [압력] {depthTxt}"
                    : $"{id} {depthTxt}".Trim();

            double baseLabelY = y - nodeR * 1.6 - textH;
            double labelY = baseLabelY;
            for (int tier = 1; tier <= 16 && !IsLabelPositionFree(x, labelY, label, textH, centered: true); tier++)
                labelY = baseLabelY - tier * textH * 1.6;
            AddPlacedLabel(new ShowcaseLabel2D(x, labelY, label, textH, layer, color, Centered: true));
        }

        string summary =
            $"수리해석 ({FormatRoutingMethod(report.RoutingMethod)} · {FormatFlowUnit(report.FlowUnits)}) | " +
            $"절점 {geom.NodeCoordinates.Count} (범람 {floodMap.Count}) · 관로 {geom.Links.Count} ({FormatConduitStateSummary(conduitStates.SurchargedCount, conduitStates.FullDepthCount)}) · " +
            "판정: Q/Qfull≥1.00 또는 SWMM 만관표는 만관 · d/D≥0.99는 만수 · " +
            $"연속성오차 유출={report.RunoffContinuityErrorPct?.ToString("0.##", CultureInfo.InvariantCulture) ?? "N/A"}% / " +
            $"관망={report.RoutingContinuityErrorPct?.ToString("0.##", CultureInfo.InvariantCulture) ?? "N/A"}%";

        double maxLabelTopY = placedLabelBoxes.Count == 0
            ? double.NegativeInfinity
            : placedLabelBoxes.Max(bounds => bounds.MaxY);
        double summaryY = Math.Max(
            maxY + Math.Max(nodeR * 5.8, textH * 5.2),
            maxLabelTopY + textH * 2.2);
        AddPlacedLabel(new ShowcaseLabel2D(minX, summaryY, summary, textH * 1.05, LayerLegend, 7, Centered: false));

        return new ShowcaseDrawingPlan(
            projectTitle ?? "PPiep 수리해석 결과 도면",
            summary,
            segments,
            circles,
            labels,
            Array.Empty<string>(),
            new[] { $"수리해석 {report.Version}", $"FLOOD:{floodMap.Count}", $"SURCHARGE:{conduitStates.SurchargedCount}", $"FULL_DEPTH:{conduitStates.FullDepthCount}" });
    }

    public static EngineeringPreviewScene BuildPreviewScene(
        string inpText,
        SwmmReportParseResult report,
        ShowcaseDrawingPlan? plan = null)
    {
        ShowcaseDrawingPlan resolvedPlan = ReflowAgainstObstacles(plan ?? Build(inpText, report), null);
        SwmmParsedGeometry geom = ParseGeometry(inpText);

        var before = new MutableLayerSet();
        foreach (var (_, fromNode, toNode, _) in geom.Links)
        {
            if (geom.NodeCoordinates.TryGetValue(fromNode, out var p1)
                && geom.NodeCoordinates.TryGetValue(toNode, out var p2))
            {
                before.Lines.Add(new PreviewLine(p1.X, p1.Y, p2.X, p2.Y, "#94A3B8", 1.2, Dashed: true));
            }
        }
        foreach (var kv in geom.NodeCoordinates)
        {
            before.Circles.Add(new PreviewCircle(kv.Value.X, kv.Value.Y, 1.0, "#64748B", "#E2E8F0", 1.0));
        }

        var after = new MutableLayerSet();
        foreach (var s in resolvedPlan.Segments)
        {
            after.Lines.Add(new PreviewLine(s.X1, s.Y1, s.X2, s.Y2, AciToHex(s.ColorIndex), s.ColorIndex == 30 ? 2.4 : 1.6));
        }
        foreach (var c in resolvedPlan.Circles)
        {
            string hex = AciToHex(c.ColorIndex);
            after.Circles.Add(new PreviewCircle(c.Cx, c.Cy, c.Radius, hex, null, c.ColorIndex == 1 ? 2.2 : 1.4));
        }
        foreach (var l in resolvedPlan.Labels)
        {
            double fontSize = Clamp(l.Height * 10.5, 9.5, 13.0);
            after.Labels.Add(new PreviewLabel(l.X, l.Y, l.Text, AciToHex(l.ColorIndex), fontSize, l.ColorIndex == 1, l.Centered));
        }

        var beforeFrozen = before.FreezeAndCap(out bool capB);
        var afterFrozen = after.FreezeAndCap(out bool capA);

        var allX = geom.NodeCoordinates.Values.Select(p => p.X).ToList();
        var allY = geom.NodeCoordinates.Values.Select(p => p.Y).ToList();
        foreach (ShowcaseLabel2D label in resolvedPlan.Labels)
        {
            double height = label.Height > 0.0 && !double.IsNaN(label.Height) && !double.IsInfinity(label.Height)
                ? label.Height
                : 0.8;
            double width = Math.Max(height, PlanPipeMetadata.EstimateCadTextWidth(label.Text, height) * 1.35);
            double minLabelX = label.Centered ? label.X - width * 0.5 : label.X;
            double maxLabelX = label.Centered ? label.X + width * 0.5 : label.X + width;
            double labelPad = height * 0.48;
            allX.Add(minLabelX - labelPad);
            allX.Add(maxLabelX + labelPad);
            allY.Add(label.Y - height * 0.72 - labelPad);
            allY.Add(label.Y + height * 0.72 + labelPad);
        }
        double minX = allX.Min();
        double maxX = allX.Max();
        double minY = allY.Min();
        double maxY = allY.Max();
        double pad = Math.Max(5.0, Math.Max(maxX - minX, maxY - minY) * 0.15);

        var conduitStates = SummarizeConduitStates(geom, report);
        var badges = new List<PreviewKpiBadge>
        {
            new("판본", report.Version),
            new("범람 절점", report.NodeFloodings.Count.ToString(CultureInfo.InvariantCulture), IsError: report.NodeFloodings.Count > 0),
            new("만관 관로", conduitStates.SurchargedCount.ToString(CultureInfo.InvariantCulture), IsWarning: conduitStates.SurchargedCount > 0),
            new("만수 관로", conduitStates.FullDepthCount.ToString(CultureInfo.InvariantCulture)),
            new("연속성 오차", $"{report.RoutingContinuityErrorPct?.ToString("0.##", CultureInfo.InvariantCulture) ?? "N/A"}%"),
        };

        return new EngineeringPreviewScene(
            resolvedPlan.ProjectTitle,
            resolvedPlan.Summary,
            minX - pad, minY - pad, maxX + pad, maxY + pad,
            beforeFrozen,
            afterFrozen,
            badges,
            capB || capA,
            resolvedPlan.Segments.Count + resolvedPlan.Circles.Count,
            afterFrozen.ShapeCount);
    }

    private static string AciToHex(short aci) => aci switch
    {
        1 => "#DC2626",
        2 => "#D97706",
        3 => "#15803D",
        4 => "#0284C7",
        30 => "#EA580C",
        _ => "#1E293B",
    };
}
