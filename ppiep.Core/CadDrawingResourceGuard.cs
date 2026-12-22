using System;
using System.Collections.Generic;
using System.Linq;

namespace ppiep.Core;

public sealed record GuardedDrawingPlanResult(
    ShowcaseDrawingPlan Plan,
    bool Truncated,
    int DroppedSegments,
    int DroppedCircles,
    int DroppedLabels,
    int FilteredNonFinite);

public static class CadDrawingResourceGuard
{
    public const int MaxDrawingSegments = EngineeringPreviewLimits.MaxRawSegments;
    public const int MaxDrawingCircles = 5_000;
    public const int MaxDrawingLabels = 10_000;
    public const int MaxPreviewShapes = EngineeringPreviewLimits.MaxShapes;
    public const int MaxPreviewLabels = EngineeringPreviewLimits.MaxLabels;

    public static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    public static bool IsFinitePoint(double x, double y) => IsFinite(x) && IsFinite(y);

    public static GuardedDrawingPlanResult ClampDrawingPlan(
        ShowcaseDrawingPlan plan,
        int maxSegments = MaxDrawingSegments,
        int maxCircles = MaxDrawingCircles,
        int maxLabels = MaxDrawingLabels)
    {
        if (plan == null) throw new ArgumentNullException(nameof(plan));

        int segCap = Math.Max(1, maxSegments);
        int cirCap = Math.Max(1, maxCircles);
        int labCap = Math.Max(1, maxLabels);

        int nonFinite = 0;

        var validSegs = new List<ShowcaseSegment2D>(Math.Min(plan.Segments.Count, segCap));
        foreach (ShowcaseSegment2D s in plan.Segments)
        {
            if (IsFinite(s.X1) && IsFinite(s.Y1) && IsFinite(s.X2) && IsFinite(s.Y2))
                validSegs.Add(s);
            else
                nonFinite++;
        }

        var validCircles = new List<ShowcaseCircle2D>(Math.Min(plan.Circles.Count, cirCap));
        foreach (ShowcaseCircle2D c in plan.Circles)
        {
            if (IsFinite(c.Cx) && IsFinite(c.Cy) && IsFinite(c.Radius) && c.Radius >= 0)
                validCircles.Add(c);
            else
                nonFinite++;
        }

        var validLabels = new List<ShowcaseLabel2D>(Math.Min(plan.Labels.Count, labCap));
        foreach (ShowcaseLabel2D lb in plan.Labels)
        {
            if (IsFinite(lb.X) && IsFinite(lb.Y) && IsFinite(lb.Height) && lb.Height > 0)
                validLabels.Add(lb);
            else
                nonFinite++;
        }

        IReadOnlyList<ShowcaseSegment2D> keptSegs = SampleUniform(validSegs, segCap);
        IReadOnlyList<ShowcaseCircle2D> keptCircles = SampleUniform(validCircles, cirCap);
        IReadOnlyList<ShowcaseLabel2D> keptLabels = SampleUniform(validLabels, labCap);

        int droppedSegs = validSegs.Count - keptSegs.Count;
        int droppedCircles = validCircles.Count - keptCircles.Count;
        int droppedLabels = validLabels.Count - keptLabels.Count;
        bool truncated = droppedSegs > 0 || droppedCircles > 0 || droppedLabels > 0 || nonFinite > 0;

        if (!truncated)
        {
            return new GuardedDrawingPlanResult(plan, false, 0, 0, 0, 0);
        }

        int totalIn = plan.Segments.Count + plan.Circles.Count + plan.Labels.Count;
        int totalOut = keptSegs.Count + keptCircles.Count + keptLabels.Count;
        string note = $"[리소스 보호: {totalOut:N0}/{totalIn:N0}개만 반영]";
        string baseSummary = plan.Summary ?? string.Empty;
        string summary = baseSummary.IndexOf("[리소스 보호", StringComparison.Ordinal) >= 0
            ? baseSummary
            : $"{baseSummary} {note}".Trim();

        var clampedPlan = plan with
        {
            Summary = summary,
            Segments = keptSegs,
            Circles = keptCircles,
            Labels = keptLabels
        };

        return new GuardedDrawingPlanResult(
            clampedPlan,
            true,
            droppedSegs,
            droppedCircles,
            droppedLabels,
            nonFinite);
    }

    public static EngineeringPreviewScene ClampPreviewScene(EngineeringPreviewScene scene)
    {
        if (scene == null) throw new ArgumentNullException(nameof(scene));

        int maxShapes = scene.PaperSheetMode ? EngineeringPreviewLimits.MaxPaperSheetShapes : MaxPreviewShapes;
        var (before, beforeCapped) = ClampLayerSet(scene.Before, maxShapes);
        var (after, afterCapped) = ClampLayerSet(scene.After, maxShapes);

        bool boundsFixed = !IsFinite(scene.MinX) || !IsFinite(scene.MinY) || !IsFinite(scene.MaxX) || !IsFinite(scene.MaxY);
        double minX = IsFinite(scene.MinX) ? scene.MinX : 0.0;
        double minY = IsFinite(scene.MinY) ? scene.MinY : 0.0;
        double maxX = IsFinite(scene.MaxX) ? scene.MaxX : minX + 100.0;
        double maxY = IsFinite(scene.MaxY) ? scene.MaxY : minY + 100.0;

        if (maxX <= minX) maxX = minX + 1.0;
        if (maxY <= minY) maxY = minY + 1.0;

        bool truncated = scene.Truncated || beforeCapped || afterCapped || boundsFixed;
        int rendered = before.ShapeCount + after.ShapeCount;
        int sourceCount = Math.Max(scene.SourceCount, rendered);

        if (!truncated &&
            ReferenceEquals(before, scene.Before) &&
            ReferenceEquals(after, scene.After) &&
            rendered == scene.RenderedCount &&
            !boundsFixed)
        {
            return scene;
        }

        IReadOnlyList<PreviewKpiBadge> badges = scene.Badges;
        if (truncated && !badges.Any(b => b.Label == "리소스 보호"))
        {
            var list = new List<PreviewKpiBadge>(badges.Count + 1);
            list.AddRange(badges);
            list.Add(new PreviewKpiBadge("리소스 보호", $"{rendered}/{sourceCount} 축약", IsWarning: true));
            badges = list;
        }

        return scene with
        {
            MinX = minX,
            MinY = minY,
            MaxX = maxX,
            MaxY = maxY,
            Before = before,
            After = after,
            Badges = badges,
            Truncated = truncated,
            SourceCount = sourceCount,
            RenderedCount = rendered
        };
    }

    private static (PreviewLayerSet Layer, bool Changed) ClampLayerSet(PreviewLayerSet layer, int maxShapes = MaxPreviewShapes)
    {
        bool dirty = false;

        var rects = new List<PreviewRect>(Math.Min(layer.Rects.Count, maxShapes));
        foreach (var r in layer.Rects)
        {
            if (IsFinite(r.X) && IsFinite(r.Y) && IsFinite(r.Width) && IsFinite(r.Height) && r.Width >= 0 && r.Height >= 0)
                rects.Add(r);
            else
                dirty = true;
        }

        var polys = new List<PreviewPolygon>(Math.Min(layer.Polygons.Count, maxShapes));
        foreach (var p in layer.Polygons)
        {
            if (p.Points.Count >= 2 && p.Points.All(pt => IsFinitePoint(pt.X, pt.Y)))
                polys.Add(p);
            else
                dirty = true;
        }

        var lines = new List<PreviewLine>(Math.Min(layer.Lines.Count, maxShapes));
        foreach (var ln in layer.Lines)
        {
            if (IsFinite(ln.X1) && IsFinite(ln.Y1) && IsFinite(ln.X2) && IsFinite(ln.Y2))
                lines.Add(ln);
            else
                dirty = true;
        }

        var circles = new List<PreviewCircle>(Math.Min(layer.Circles.Count, maxShapes));
        foreach (var c in layer.Circles)
        {
            if (IsFinite(c.Cx) && IsFinite(c.Cy) && IsFinite(c.Radius) && c.Radius >= 0)
                circles.Add(c);
            else
                dirty = true;
        }

        var labels = new List<PreviewLabel>(Math.Min(layer.Labels.Count, MaxPreviewLabels));
        foreach (var lb in layer.Labels)
        {
            if (IsFinite(lb.X) && IsFinite(lb.Y) && IsFinite(lb.FontSize) && lb.FontSize > 0)
                labels.Add(lb);
            else
                dirty = true;
        }

        int totalShapes = rects.Count + polys.Count + lines.Count + circles.Count;
        if (totalShapes > maxShapes)
        {
            dirty = true;
            double ratio = (double)maxShapes / totalShapes;
            int keepRects = Math.Min(rects.Count, Math.Max(rects.Count > 0 ? 1 : 0, (int)(rects.Count * ratio)));
            int keepPolys = Math.Min(polys.Count, Math.Max(polys.Count > 0 ? 1 : 0, (int)(polys.Count * ratio)));
            int keepCircles = Math.Min(circles.Count, Math.Max(circles.Count > 0 ? 1 : 0, (int)(circles.Count * ratio)));
            int used = keepRects + keepPolys + keepCircles;
            int keepLines = Math.Max(0, Math.Min(lines.Count, maxShapes - used));

            rects = SampleUniform(rects, keepRects);
            polys = SampleUniform(polys, keepPolys);
            circles = SampleUniform(circles, keepCircles);
            lines = SampleUniform(lines, keepLines);
        }

        if (labels.Count > MaxPreviewLabels)
        {
            dirty = true;
            labels = SampleUniform(labels, MaxPreviewLabels);
        }

        if (!dirty) return (layer, false);
        return (new PreviewLayerSet(lines, rects, circles, polys, labels), true);
    }

    private static List<T> SampleUniform<T>(List<T> source, int maxCount)
    {
        if (source.Count <= maxCount) return source;
        if (maxCount <= 0) return new List<T>();
        if (maxCount == 1) return new List<T> { source[0] };

        var sampled = new List<T>(maxCount);
        double step = (double)(source.Count - 1) / (maxCount - 1);
        int prevIndex = -1;
        for (int i = 0; i < maxCount; i++)
        {
            int idx = Math.Min(source.Count - 1, (int)Math.Round(i * step));
            if (idx <= prevIndex) idx = Math.Min(source.Count - 1, prevIndex + 1);
            sampled.Add(source[idx]);
            prevIndex = idx;
            if (prevIndex >= source.Count - 1 && sampled.Count < maxCount)
                break;
        }
        return sampled;
    }
}
