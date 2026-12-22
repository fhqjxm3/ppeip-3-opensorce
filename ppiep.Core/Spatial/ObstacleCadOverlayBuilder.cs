using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ppiep.Core;

public static class ObstacleCadOverlayBuilder
{
    private const string LayerLsoAxis = "PT_LSO_AXIS";
    private const string LayerLsoMarker = "PT_LSO_MARKER";
    private const string LayerLsoLabel = "PT_LSO_LABEL";
    private const string LayerXsoFrame = "PT_XSO_FRAME";
    private const string LayerXsoMarker = "PT_XSO_MARKER";
    private const string LayerXsoLabel = "PT_XSO_LABEL";

    public static ShowcaseDrawingPlan BuildLongitudinalOverlay(
        LsoRequest req,
        LsoResult result,
        double originX = 0.0,
        double originY = 0.0)
    {
        if (req == null) throw new ArgumentNullException(nameof(req));
        if (result == null) throw new ArgumentNullException(nameof(result));
        if (result.Errors.Count > 0 || result.Candidates.Count == 0)
            throw new InvalidOperationException("EMPTY_OBSTACLE_PLAN: 작도할 종단 지장물 교차 후보가 없습니다.");

        var segments = new List<ShowcaseSegment2D>();
        var circles = new List<ShowcaseCircle2D>();
        var labels = new List<ShowcaseLabel2D>();

        double minX = originX;
        double maxX = originX + Math.Max(result.TotalLength, 10.0);
        if (req.Segments != null && req.Segments.Count > 0)
        {
            foreach (LsoSegment s in req.Segments)
            {
                segments.Add(new ShowcaseSegment2D(s.A.X, s.A.Y, s.B.X, s.B.Y, LayerLsoAxis, 4));
            }
        }
        else
        {
            segments.Add(new ShowcaseSegment2D(minX, originY, maxX, originY, LayerLsoAxis, 4));
        }

        IReadOnlyList<ObstacleClearanceItem> items = BuriedPipeStructuralEngine.FromLongitudinalResult(req, result);
        ObstacleClearanceSummary clrSummary = BuriedPipeStructuralEngine.VerifyObstacleClearances(items);
        var statusMap = new Dictionary<string, ObstacleClearanceVerdict>(StringComparer.Ordinal);
        foreach (ObstacleClearanceVerdict v in clrSummary.Verdicts)
            statusMap[v.EntityKey] = v;

        double cumLen = 0.0;
        var segBounds = new List<(string SegId, LsoSegment Seg, double StartSta, double Len)>();
        if (req.Segments != null)
        {
            foreach (LsoSegment s in req.Segments)
            {
                double len = Math.Sqrt(Math.Pow(s.B.X - s.A.X, 2) + Math.Pow(s.B.Y - s.A.Y, 2));
                segBounds.Add((s.SegmentId ?? "", s, cumLen, len));
                cumLen += len;
            }
        }

        for (int i = 0; i < result.Candidates.Count; i++)
        {
            LsoCandidate c = result.Candidates[i];
            double mx = originX + c.StationStart;
            double my = originY;

            if (c.Visit >= 0 && c.Visit < segBounds.Count && segBounds[c.Visit].Len > 1e-9)
            {
                var sb = segBounds[c.Visit];
                double t = Math.Max(0.0, Math.Min(1.0, (c.StationStart - sb.StartSta) / sb.Len));
                mx = sb.Seg.A.X + t * (sb.Seg.B.X - sb.Seg.A.X);
                my = sb.Seg.A.Y + t * (sb.Seg.B.Y - sb.Seg.A.Y);
            }

            short color = 2;
            string clrTag = "PLANAR";
            if (statusMap.TryGetValue(c.EntityKey, out ObstacleClearanceVerdict? v))
            {
                color = v.Status == "PASS" ? (short)3 : (v.Status == "FAIL" ? (short)1 : (short)2);
                clrTag = v.ClearanceM.HasValue ? $"{v.Status} {v.ClearanceM.Value:0.00}m" : v.Status;
            }

            double calloutY = my + 3.5 + (i % 3) * 1.6;
            circles.Add(new ShowcaseCircle2D(mx, my, 0.55, LayerLsoMarker, color));
            segments.Add(new ShowcaseSegment2D(mx, my, mx + 0.8, calloutY, LayerLsoLabel, color));
            segments.Add(new ShowcaseSegment2D(mx + 0.8, calloutY, mx + 7.5, calloutY, LayerLsoLabel, color));
            labels.Add(new ShowcaseLabel2D(
                mx + 0.9,
                calloutY + 0.25,
                $"{c.EntityKey} {RecentSourceStore.FormatStation(c.StationStart)} ({c.Classification}) [{clrTag}]",
                0.42,
                LayerLsoLabel,
                color));
        }

        var artifacts = new[] { $"lso_candidates={result.Candidates.Count}", $"lso_events={result.Events.Count}" };
        var badges = new[]
        {
            "LSO_CAD_OVERLAY",
            clrSummary.Passed ? "KDS57_CLEARANCE_PASS" : "KDS57_CLEARANCE_CHECK"
        };

        return new ShowcaseDrawingPlan(
            $"PPLONGOBSTACLE · {req.RouteOccurrence}",
            $"종단지장물 {result.Candidates.Count}건 · 총연장 {result.TotalLength:0.##}m",
            segments,
            circles,
            labels,
            artifacts,
            badges);
    }

    public static ShowcaseDrawingPlan BuildCrossSectionOverlay(XsoRequest req, XsoResult result)
    {
        if (req == null) throw new ArgumentNullException(nameof(req));
        if (result == null) throw new ArgumentNullException(nameof(result));
        if (result.Errors.Count > 0 || result.Candidates.Count == 0)
            throw new InvalidOperationException("EMPTY_OBSTACLE_PLAN: 작도할 횡단 지장물 교차 후보가 없습니다.");

        XsoFrame f = req.Frame;
        double nLen = Math.Sqrt(f.NormalX * f.NormalX + f.NormalY * f.NormalY);
        double nx = nLen > 1e-9 ? f.NormalX / nLen : 1.0;
        double ny = nLen > 1e-9 ? f.NormalY / nLen : 0.0;

        var segments = new List<ShowcaseSegment2D>();
        var circles = new List<ShowcaseCircle2D>();
        var labels = new List<ShowcaseLabel2D>();

        double sx1 = f.OriginX - nx * f.HalfLength;
        double sy1 = f.OriginY - ny * f.HalfLength;
        double sx2 = f.OriginX + nx * f.HalfLength;
        double sy2 = f.OriginY + ny * f.HalfLength;
        segments.Add(new ShowcaseSegment2D(sx1, sy1, sx2, sy2, LayerXsoFrame, 4));
        circles.Add(new ShowcaseCircle2D(f.OriginX, f.OriginY, 0.35, LayerXsoFrame, 4));

        IReadOnlyList<ObstacleClearanceItem> items = BuriedPipeStructuralEngine.FromCrossSectionResult(req, result);
        ObstacleClearanceSummary clrSummary = BuriedPipeStructuralEngine.VerifyObstacleClearances(items);
        var statusMap = new Dictionary<string, ObstacleClearanceVerdict>(StringComparer.Ordinal);
        foreach (ObstacleClearanceVerdict v in clrSummary.Verdicts)
            statusMap[v.EntityKey] = v;

        for (int i = 0; i < result.Candidates.Count; i++)
        {
            XsoCandidate c = result.Candidates[i];
            double offset = 0.5 * (c.IntervalStart + c.IntervalEnd);
            double hx = f.OriginX + nx * offset;
            double hy = f.OriginY + ny * offset;

            short color = 2;
            string clrTag = "PLANAR";
            if (statusMap.TryGetValue(c.EntityKey, out ObstacleClearanceVerdict? v))
            {
                color = v.Status == "PASS" ? (short)3 : (v.Status == "FAIL" ? (short)1 : (short)2);
                clrTag = v.ClearanceM.HasValue ? $"{v.Status} {v.ClearanceM.Value:0.00}m" : v.Status;
            }

            double dirSign = (i % 2 == 0) ? 1.0 : -1.0;
            double calloutX = hx - ny * (dirSign * (2.5 + (i % 3) * 1.2));
            double calloutY = hy + nx * (dirSign * (2.5 + (i % 3) * 1.2));

            circles.Add(new ShowcaseCircle2D(hx, hy, 0.45, LayerXsoMarker, color));
            segments.Add(new ShowcaseSegment2D(hx, hy, calloutX, calloutY, LayerXsoLabel, color));
            labels.Add(new ShowcaseLabel2D(
                calloutX + 0.3,
                calloutY + 0.15,
                $"{c.EntityKey} off={offset:+0.##;-0.##;0}m ({c.Kind}) [{clrTag}]",
                0.38,
                LayerXsoLabel,
                color));
        }

        return new ShowcaseDrawingPlan(
            $"PPCROSSOBSTACLE · {req.StationOccurrence}",
            $"횡단지장물 {result.Candidates.Count}건 · 이벤트 {result.Events.Count}건",
            segments,
            circles,
            labels,
            new[] { $"xso_candidates={result.Candidates.Count}" },
            new[] { "XSO_CAD_OVERLAY", clrSummary.Passed ? "KDS57_CLEARANCE_PASS" : "KDS57_CLEARANCE_CHECK" });
    }
}
