using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using UglyToad.PdfPig.Writer;

namespace ppiep.Core;

public static class SmartMultiPlotEngine
{
    public const string PreviewLayerName = "PP_SMARTPLOT_PREVIEW";

    private const double IsoASeriesRatio = 1.4142135623730951;
    public const double DefaultIsoARatioMin = IsoASeriesRatio * 0.985;
    public const double DefaultIsoARatioMax = IsoASeriesRatio * 1.015;

    private static readonly int[] StandardCivilScaleDenominators =
    {
        1, 2, 5, 10, 20, 25, 40, 50, 100, 200, 250, 300, 400, 500, 600, 750, 1000, 1200, 1500, 2000, 2500, 3000, 5000, 10000
    };

    private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

        public static IReadOnlyList<SmartDetectedFrame> DetectFrames(
        IReadOnlyList<SmartRawFrame> rawFrames,
        IReadOnlyList<SmartRawSegment> rawSegments,
        SmartFrameDetectOptions? options = null)
    {
        SmartFrameDetectOptions opt = options ?? new SmartFrameDetectOptions();
        double minSize = opt.MinSize > 0 ? opt.MinSize : 100.0;
        double tol = opt.SegmentTolerance > 0 ? opt.SegmentTolerance : 0.5;
        double ratioMin = opt.RatioMin > 0 ? opt.RatioMin : DefaultIsoARatioMin;
        double ratioMax = opt.RatioMax >= ratioMin ? opt.RatioMax : DefaultIsoARatioMax;
        double dupTol = opt.DuplicateTolerance > 0 ? opt.DuplicateTolerance : 5.0;
        double overlapThresh = (opt.DuplicateOverlapRatio >= 0.90 && opt.DuplicateOverlapRatio <= 0.999)
            ? opt.DuplicateOverlapRatio : 0.98;
        string targetLayer = string.IsNullOrWhiteSpace(opt.FrameLayer) ? "FRAME" : opt.FrameLayer.Trim();

        bool TryLayerPass(bool filterByFrameLayer, out List<SmartDetectedFrame> found)
        {
            found = new List<SmartDetectedFrame>();
            if (rawFrames != null)
            {
                foreach (SmartRawFrame rf in rawFrames)
                {
                    if (rf == null || IsDefpoints(rf.Layer)) continue;
                    if (filterByFrameLayer && !string.Equals(rf.Layer?.Trim(), targetLayer, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!IsFinite(rf.MinX) || !IsFinite(rf.MinY) || !IsFinite(rf.MaxX) || !IsFinite(rf.MaxY))
                        continue;
                    double minX = Math.Min(rf.MinX, rf.MaxX);
                    double minY = Math.Min(rf.MinY, rf.MaxY);
                    double maxX = Math.Max(rf.MinX, rf.MaxX);
                    double maxY = Math.Max(rf.MinY, rf.MaxY);
                    double w = maxX - minX;
                    double h = maxY - minY;
                    if (w <= minSize || h <= minSize) continue;
                    double ratio = Math.Max(w, h) / Math.Max(1e-9, Math.Min(w, h));
                    if (ratio < ratioMin || ratio > ratioMax) continue;

                    found.Add(new SmartDetectedFrame(
                        rf.Handle ?? string.Empty,
                        string.IsNullOrWhiteSpace(rf.Kind) ? "FRAME_OBJ" : rf.Kind,
                        rf.Layer ?? "0",
                        minX, minY, maxX, maxY, w, h, null));
                }
            }

            if (rawSegments != null && rawSegments.Count > 0)
            {
                found.AddRange(DetectRectanglesFromSegmentsLinear(
                    rawSegments, filterByFrameLayer ? targetLayer : null, tol, minSize, ratioMin, ratioMax));
            }
            return found.Count > 0;
        }

        List<SmartDetectedFrame> cands;
        if (!TryLayerPass(true, out cands))
            TryLayerPass(false, out cands);

        if (cands.Count == 0) return Array.Empty<SmartDetectedFrame>();

        List<SmartDetectedFrame> noNested = RemoveNestedFrames(cands, tol);
        return RemoveDuplicateFrames(noNested, dupTol, overlapThresh);
    }

    private static List<SmartDetectedFrame> DetectRectanglesFromSegmentsLinear(
        IReadOnlyList<SmartRawSegment> rawSegments,
        string? requiredLayer,
        double tol,
        double minSize,
        double ratioMin,
        double ratioMax)
    {
        double bucketStep = Math.Max(tol * 2.0, 1e-3);
        long Quant(double val) => (long)Math.Round(val / bucketStep, MidpointRounding.AwayFromZero);

        var horizBySpan = new Dictionary<(long MinX, long MaxX), List<(string Handle, string Layer, double Y, double MinX, double MaxX)>>();
        var vertByX = new Dictionary<long, List<(string Handle, string Layer, double X, double MinY, double MaxY)>>();

        foreach (SmartRawSegment seg in rawSegments)
        {
            if (seg == null || IsDefpoints(seg.Layer)) continue;
            if (requiredLayer != null && !string.Equals(seg.Layer?.Trim(), requiredLayer, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!IsFinite(seg.X1) || !IsFinite(seg.Y1) || !IsFinite(seg.X2) || !IsFinite(seg.Y2))
                continue;

            double dx = Math.Abs(seg.X2 - seg.X1);
            double dy = Math.Abs(seg.Y2 - seg.Y1);
            if (dy <= tol && dx > minSize)
            {
                double y = 0.5 * (seg.Y1 + seg.Y2);
                double lo = Math.Min(seg.X1, seg.X2);
                double hi = Math.Max(seg.X1, seg.X2);
                var key = (Quant(lo), Quant(hi));
                if (!horizBySpan.TryGetValue(key, out var list))
                    horizBySpan[key] = list = new List<(string, string, double, double, double)>();
                list.Add((seg.Handle ?? "", seg.Layer ?? "0", y, lo, hi));
            }
            else if (dx <= tol && dy > minSize)
            {
                double x = 0.5 * (seg.X1 + seg.X2);
                double lo = Math.Min(seg.Y1, seg.Y2);
                double hi = Math.Max(seg.Y1, seg.Y2);
                long qx = Quant(x);
                if (!vertByX.TryGetValue(qx, out var list))
                    vertByX[qx] = list = new List<(string, string, double, double, double)>();
                list.Add((seg.Handle ?? "", seg.Layer ?? "0", x, lo, hi));
            }
        }

        var rects = new List<SmartDetectedFrame>();
        var seenRectSets = new HashSet<string>(StringComparer.Ordinal);

        foreach (var kv in horizBySpan)
        {
            var hBucket = kv.Value;
            if (hBucket.Count < 2) continue;

            for (int i = 0; i < hBucket.Count; i++)
            {
                for (int j = i + 1; j < hBucket.Count; j++)
                {
                    var h1 = hBucket[i];
                    var h2 = hBucket[j];
                    if (Math.Abs(h1.MinX - h2.MinX) > tol || Math.Abs(h1.MaxX - h2.MaxX) > tol) continue;
                    double h = Math.Abs(h2.Y - h1.Y);
                    if (h <= minSize) continue;

                    double left = 0.5 * (h1.MinX + h2.MinX);
                    double right = 0.5 * (h1.MaxX + h2.MaxX);
                    double w = right - left;
                    if (w <= minSize) continue;

                    double ratio = Math.Max(w, h) / Math.Max(1e-9, Math.Min(w, h));
                    if (ratio < ratioMin || ratio > ratioMax) continue;

                    double bottom = Math.Min(h1.Y, h2.Y);
                    double top = Math.Max(h1.Y, h2.Y);

                    string? vLeftHandle = FindMatchingVertical(vertByX, Quant(left), left, bottom, top, tol);
                    if (vLeftHandle == null) continue;
                    string? vRightHandle = FindMatchingVertical(vertByX, Quant(right), right, bottom, top, tol);
                    if (vRightHandle == null) continue;

                    string[] handles = { h1.Handle, h2.Handle, vLeftHandle, vRightHandle };
                    Array.Sort(handles, StringComparer.Ordinal);
                    string rectSig = string.Join("|", handles);
                    if (!seenRectSets.Add(rectSig)) continue;

                    rects.Add(new SmartDetectedFrame(
                        rectSig, "SEGRECT", h1.Layer, left, bottom, right, top, w, h, null));
                }
            }
        }

        return rects;
    }

    private static string? FindMatchingVertical(
        Dictionary<long, List<(string Handle, string Layer, double X, double MinY, double MaxY)>> vertByX,
        long centerBucket,
        double targetX,
        double bottom,
        double top,
        double tol)
    {
        for (long b = centerBucket - 1; b <= centerBucket + 1; b++)
        {
            if (!vertByX.TryGetValue(b, out var list)) continue;
            foreach (var v in list)
            {
                if (Math.Abs(v.X - targetX) <= tol &&
                    Math.Abs(v.MinY - bottom) <= tol &&
                    Math.Abs(v.MaxY - top) <= tol)
                {
                    return v.Handle;
                }
            }
        }
        return null;
    }

        public static bool IsOrthogonalAxisAlignedRectangle(IReadOnlyList<(double X, double Y)> vertices, double tol = 0.5)
    {
        if (vertices == null || vertices.Count < 4) return false;
        double t = Math.Max(1e-6, tol);
        double tSq = t * t;

        var pts = new List<(double X, double Y)>(vertices.Count);
        foreach (var v in vertices)
        {
            if (!IsFinite(v.X) || !IsFinite(v.Y)) return false;
            if (pts.Count > 0)
            {
                double dx = v.X - pts[pts.Count - 1].X;
                double dy = v.Y - pts[pts.Count - 1].Y;
                if (dx * dx + dy * dy <= tSq) continue;
            }
            pts.Add(v);
        }

        while (pts.Count > 1)
        {
            double dx = pts[pts.Count - 1].X - pts[0].X;
            double dy = pts[pts.Count - 1].Y - pts[0].Y;
            if (dx * dx + dy * dy <= tSq)
                pts.RemoveAt(pts.Count - 1);
            else
                break;
        }

        if (pts.Count != 4) return false;

        double[] ex = new double[4];
        double[] ey = new double[4];
        double[] len = new double[4];
        const double maxSinTilt = 0.0262;

        for (int i = 0; i < 4; i++)
        {
            var a = pts[i];
            var b = pts[(i + 1) & 3];
            ex[i] = b.X - a.X;
            ey[i] = b.Y - a.Y;
            len[i] = Math.Sqrt(ex[i] * ex[i] + ey[i] * ey[i]);
            if (len[i] <= t) return false;

            double axisTol = Math.Max(t, len[i] * maxSinTilt);
            bool horiz = Math.Abs(ey[i]) <= axisTol;
            bool vert = Math.Abs(ex[i]) <= axisTol;
            if (!horiz && !vert) return false;
        }

        for (int i = 0; i < 4; i++)
        {
            int next = (i + 1) & 3;
            double dot = ex[i] * ex[next] + ey[i] * ey[next];
            double cosAngle = Math.Abs(dot) / (len[i] * len[next]);
            if (cosAngle > maxSinTilt) return false;
        }

        double lenTol0 = Math.Max(t * 2.0, Math.Max(len[0], len[2]) * 0.01);
        double lenTol1 = Math.Max(t * 2.0, Math.Max(len[1], len[3]) * 0.01);
        return Math.Abs(len[0] - len[2]) <= lenTol0 && Math.Abs(len[1] - len[3]) <= lenTol1;
    }

    private static List<SmartDetectedFrame> RemoveNestedFrames(List<SmartDetectedFrame> list, double tol)
    {
        var multiContainerIdx = new HashSet<int>();
        for (int i = 0; i < list.Count; i++)
        {
            SmartDetectedFrame outer = list[i];
            var children = new List<SmartDetectedFrame>();
            for (int j = 0; j < list.Count; j++)
            {
                if (i == j) continue;
                SmartDetectedFrame inner = list[j];
                if (inner.MinX >= outer.MinX - tol && inner.MinY >= outer.MinY - tol &&
                    inner.MaxX <= outer.MaxX + tol && inner.MaxY <= outer.MaxY + tol &&
                    (outer.Width > inner.Width + 1e-6 || outer.Height > inner.Height + 1e-6))
                {
                    children.Add(inner);
                }
            }
            if (children.Count >= 2)
            {
                bool hasIndependentPair = false;
                for (int a = 0; a < children.Count && !hasIndependentPair; a++)
                {
                    for (int b = a + 1; b < children.Count; b++)
                    {
                        if (BboxOverlapRatio(children[a], children[b]) < 0.50)
                        {
                            hasIndependentPair = true;
                            break;
                        }
                    }
                }
                if (hasIndependentPair)
                    multiContainerIdx.Add(i);
            }
        }

        var filtered = multiContainerIdx.Count == 0
            ? list
            : list.Where((_, idx) => !multiContainerIdx.Contains(idx)).ToList();

        var keepList = new List<SmartDetectedFrame>(filtered.Count);
        for (int i = 0; i < filtered.Count; i++)
        {
            SmartDetectedFrame a = filtered[i];
            bool nestedInsideBigger = false;
            for (int j = 0; j < filtered.Count; j++)
            {
                if (i == j) continue;
                SmartDetectedFrame b = filtered[j];
                if (a.MinX >= b.MinX - tol && a.MinY >= b.MinY - tol &&
                    a.MaxX <= b.MaxX + tol && a.MaxY <= b.MaxY + tol &&
                    (b.Width > a.Width + 1e-6 || b.Height > a.Height + 1e-6))
                {
                    nestedInsideBigger = true;
                    break;
                }
            }
            if (!nestedInsideBigger) keepList.Add(a);
        }
        return keepList;
    }

    private static List<SmartDetectedFrame> RemoveDuplicateFrames(
        List<SmartDetectedFrame> list,
        double dupTol,
        double overlapThreshold)
    {
        var result = new List<SmartDetectedFrame>(list.Count);
        foreach (SmartDetectedFrame a in list)
        {
            bool isDup = false;
            foreach (SmartDetectedFrame b in result)
            {
                if (BboxSimilar(a, b, dupTol))
                {
                    isDup = true;
                    break;
                }
                if (BboxOverlapRatio(a, b) >= overlapThreshold && BboxSimilar(a, b, dupTol * 2.0))
                {
                    isDup = true;
                    break;
                }
            }
            if (!isDup) result.Add(a);
        }
        return result;
    }

    private static bool BboxSimilar(SmartDetectedFrame a, SmartDetectedFrame b, double tol)
    {
        double ax = 0.5 * (a.MinX + a.MaxX), ay = 0.5 * (a.MinY + a.MaxY);
        double bx = 0.5 * (b.MinX + b.MaxX), by = 0.5 * (b.MinY + b.MaxY);
        double dist = Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
        return dist <= tol && Math.Abs(a.Width - b.Width) <= tol && Math.Abs(a.Height - b.Height) <= tol;
    }

    private static double BboxOverlapRatio(SmartDetectedFrame a, SmartDetectedFrame b)
    {
        double xOv = Math.Max(0.0, Math.Min(a.MaxX, b.MaxX) - Math.Max(a.MinX, b.MinX));
        double yOv = Math.Max(0.0, Math.Min(a.MaxY, b.MaxY) - Math.Max(a.MinY, b.MinY));
        double ovArea = xOv * yOv;
        double minArea = Math.Min(a.Width * a.Height, b.Width * b.Height);
        return minArea > 1e-9 ? ovArea / minArea : 0.0;
    }

    public static int? ExtractSheetNumberFromText(string? rawText, bool fallbackAnyNumber = false)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return null;
        string u = rawText!.Trim().ToUpperInvariant();
        var keys = new (string Key, int Score)[]
        {
            ("SHEET", 100),
            ("도면번호", 100),
            ("SHT", 95),
            ("시트", 90),
            ("도면", 85),
        };

        int? best = null;
        int bestScore = -1;
        bool ambiguous = false;

        foreach (var (key, score) in keys)
        {
            int pos = u.IndexOf(key, StringComparison.Ordinal);
            if (pos < 0) continue;
            int? parsed = ExtractFirstPositiveInt(u, pos + key.Length);
            if (!parsed.HasValue || parsed.Value <= 0 || parsed.Value > 99999) continue;

            if (score > bestScore)
            {
                best = parsed;
                bestScore = score;
                ambiguous = false;
            }
            else if (score == bestScore && best.HasValue && parsed.Value != best.Value)
            {
                ambiguous = true;
            }
        }

        if (!best.HasValue && fallbackAnyNumber)
        {
            int? parsed = ExtractFirstPositiveInt(u, 0);
            if (parsed.HasValue && parsed.Value > 0 && parsed.Value <= 99999)
                best = parsed;
        }

        return ambiguous ? null : best;
    }

    private static int? ExtractFirstPositiveInt(string text, int startIdx)
    {
        int i = Math.Max(0, startIdx);
        while (i < text.Length && (text[i] < '0' || text[i] > '9'))
            i++;
        if (i >= text.Length) return null;
        int end = i;
        while (end < text.Length && text[end] >= '0' && text[end] <= '9')
            end++;
        return int.TryParse(text.Substring(i, end - i), NumberStyles.Integer, CultureInfo.InvariantCulture, out int val)
            ? val : (int?)null;
    }

    public static (IReadOnlyList<SmartDetectedFrame> SortedFrames, string SortMode) AttachSheetNumbersAndSort(
        IReadOnlyList<SmartDetectedFrame> frames,
        IReadOnlyList<SmartPlotTextItem>? texts,
        double sheetSortMinRatio = 0.80,
        bool fallbackAnyNumber = false)
    {
        if (frames == null || frames.Count == 0)
            return (Array.Empty<SmartDetectedFrame>(), "XY_ONLY");

        var withNumbers = new List<SmartDetectedFrame>(frames.Count);
        foreach (SmartDetectedFrame f in frames)
        {
            int? sheetNo = f.SheetNumber;
            if (!sheetNo.HasValue && texts != null && texts.Count > 0)
            {
                var candidates = new List<int>();
                foreach (SmartPlotTextItem txt in texts)
                {
                    if (txt == null) continue;
                    if (txt.X < f.MinX || txt.X > f.MaxX || txt.Y < f.MinY || txt.Y > f.MaxY) continue;
                    int? parsed = ExtractSheetNumberFromText(txt.Text, fallbackAnyNumber);
                    if (parsed.HasValue) candidates.Add(parsed.Value);
                }
                var distinct = candidates.Distinct().ToList();
                if (distinct.Count == 1) sheetNo = distinct[0];
            }
            withNumbers.Add(f with { SheetNumber = sheetNo });
        }

        var (xySorted, dirTag) = SortBySpatialOrder(withNumbers);

        var numbered = xySorted.Where(x => x.SheetNumber.HasValue).ToList();
        var unnumbered = xySorted.Where(x => !x.SheetNumber.HasValue).ToList();
        double ratio = (double)numbered.Count / Math.Max(1, xySorted.Count);

        if (numbered.Count > 0 && ratio >= sheetSortMinRatio)
        {
            numbered = numbered.OrderBy(x => x.SheetNumber!.Value).ToList();
            numbered.AddRange(unnumbered);
            return (numbered, "SHEET_THEN_XY");
        }

        return (xySorted, dirTag);
    }

        public static (List<SmartDetectedFrame> Ordered, string DirectionTag) SortBySpatialOrder(List<SmartDetectedFrame> items)
    {
        if (items == null || items.Count == 0)
            return (new List<SmartDetectedFrame>(), "XY_LR");
        if (items.Count == 1)
            return (new List<SmartDetectedFrame>(items), "XY_LR");

        var byCenterY = items
            .OrderBy(f => 0.5 * (f.MinY + f.MaxY))
            .ThenBy(f => f.MinX)
            .ToList();

        var rows = new List<(double MinY, double MaxY, List<SmartDetectedFrame> Items)>();
        foreach (SmartDetectedFrame f in byCenterY)
        {
            int bestRow = -1;
            double bestOverlapRatio = 0.0;
            for (int r = 0; r < rows.Count; r++)
            {
                double rowH = Math.Max(1e-6, rows[r].MaxY - rows[r].MinY);
                double ov = Math.Min(rows[r].MaxY, f.MaxY) - Math.Max(rows[r].MinY, f.MinY);
                double ratio = ov / Math.Max(1e-6, Math.Min(f.Height, rowH));
                if (ratio >= 0.35 && ratio > bestOverlapRatio)
                {
                    bestOverlapRatio = ratio;
                    bestRow = r;
                }
            }
            if (bestRow < 0)
            {
                rows.Add((f.MinY, f.MaxY, new List<SmartDetectedFrame> { f }));
            }
            else
            {
                var row = rows[bestRow];
                row.Items.Add(f);
                rows[bestRow] = (Math.Min(row.MinY, f.MinY), Math.Max(row.MaxY, f.MaxY), row.Items);
            }
        }

        string dirTag;
        if (rows.Count <= 1)
        {
            dirTag = "XY_LR";
        }
        else
        {
            double globalMinY = items.Min(f => f.MinY);
            double globalMaxY = items.Max(f => f.MaxY);
            double midY = 0.5 * (globalMinY + globalMaxY);
            double avgH = items.Average(f => f.Height);
            double eps = Math.Max(1.0, avgH * 0.05);

            int upperCount = items.Count(f => 0.5 * (f.MinY + f.MaxY) > midY + eps);
            int lowerCount = items.Count(f => 0.5 * (f.MinY + f.MaxY) < midY - eps);

            bool bottomToTop;
            if (upperCount > lowerCount)
                bottomToTop = true;
            else if (lowerCount > upperCount)
                bottomToTop = false;
            else
            {
                bottomToTop = globalMinY >= -avgH * 0.5 && globalMinY <= avgH * 0.5 && globalMaxY > avgH;
            }

            rows = bottomToTop
                ? rows.OrderBy(r => r.Items.Average(f => 0.5 * (f.MinY + f.MaxY))).ToList()
                : rows.OrderByDescending(r => r.Items.Average(f => 0.5 * (f.MinY + f.MaxY))).ToList();
            dirTag = bottomToTop ? "XY_LR_BT" : "XY_LR_TB";
        }

        var ordered = new List<SmartDetectedFrame>(items.Count);
        foreach (var row in rows)
        {
            ordered.AddRange(row.Items
                .OrderBy(f => f.MinX)
                .ThenBy(f => 0.5 * (f.MinX + f.MaxX))
                .ThenBy(f => f.Handle, StringComparer.Ordinal));
        }
        return (ordered, dirTag);
    }

    public static SmartMediaScaleChoice SelectBestMediaAndScale(
        double frameWidth,
        double frameHeight,
        IReadOnlyList<SmartMediaInfo> mediaList,
        SmartScaleMode scaleMode = SmartScaleMode.AutoStandardScale,
        string? preferredPaperTag = null)
    {
        if (mediaList == null || mediaList.Count == 0)
            return new SmartMediaScaleChoice(false, "", false, 1.0, 0, "NO_MEDIA_AVAILABLE: 출력 장치에 사용 가능한 용지 규격이 없습니다.");

        double frameLong = Math.Max(frameWidth, frameHeight);
        double frameShort = Math.Max(1e-6, Math.Min(frameWidth, frameHeight));
        double frameRatio = frameLong / frameShort;

        var isoMedia = mediaList
            .Where(m => m != null && IsIsoPaper(m.CanonicalName) && m.WidthMm > 0 && m.HeightMm > 0)
            .ToList();
        List<SmartMediaInfo> pool = isoMedia.Count > 0
            ? isoMedia
            : mediaList.Where(m => m != null && m.WidthMm > 0 && m.HeightMm > 0).ToList();

        if (pool.Count == 0)
            return new SmartMediaScaleChoice(false, "", false, 1.0, 0, "NO_MEDIA_AVAILABLE: 유효한 치수의 용지가 없습니다.");

        SmartMediaInfo bestMedia = pool[0];
        double bestScore = double.PositiveInfinity;
        bool bestRotate90 = false;

        foreach (SmartMediaInfo m in pool)
        {
            double mediaLong = Math.Max(m.WidthMm, m.HeightMm);
            double mediaShort = Math.Max(1e-6, Math.Min(m.WidthMm, m.HeightMm));
            double mediaRatio = mediaLong / mediaShort;

            double score = Math.Abs(mediaRatio - frameRatio) * 4000.0;
            if (IsFullBleed(m.CanonicalName)) score -= 5000.0;
            if (!string.IsNullOrWhiteSpace(preferredPaperTag) &&
                m.CanonicalName.IndexOf(preferredPaperTag!.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
            {
                score -= 8000.0;
            }

            if (scaleMode == SmartScaleMode.ForceOneToOne)
            {
                bool fits0 = m.WidthMm + 0.5 >= frameWidth && m.HeightMm + 0.5 >= frameHeight;
                bool fits90 = m.HeightMm + 0.5 >= frameWidth && m.WidthMm + 0.5 >= frameHeight;
                if (fits0 || fits90)
                {
                    score -= 3000.0;
                    double waste0 = fits0 ? Math.Abs(m.WidthMm - frameWidth) + Math.Abs(m.HeightMm - frameHeight) : double.PositiveInfinity;
                    double waste90 = fits90 ? Math.Abs(m.HeightMm - frameWidth) + Math.Abs(m.WidthMm - frameHeight) : double.PositiveInfinity;
                    score += Math.Min(waste0, waste90);
                }
                else
                {
                    score += 50000.0;
                }
            }

            bool frameLandscape = frameWidth >= frameHeight;
            bool mediaLandscape = m.WidthMm >= m.HeightMm;
            bool rot90 = frameLandscape != mediaLandscape;

            if (score < bestScore)
            {
                bestScore = score;
                bestMedia = m;
                bestRotate90 = rot90;
            }
        }

        double effW = bestRotate90 ? bestMedia.HeightMm : bestMedia.WidthMm;
        double effH = bestRotate90 ? bestMedia.WidthMm : bestMedia.HeightMm;
        double rawDenom = Math.Max(frameWidth / effW, frameHeight / effH);

        if (scaleMode == SmartScaleMode.ForceOneToOne)
        {
            if (rawDenom > 1.005)
            {
                return new SmartMediaScaleChoice(
                    false, bestMedia.CanonicalName, bestRotate90, rawDenom, bestMedia.WidthMm > 0 ? bestMedia.WidthMm : 0,
                    string.Format(CultureInfo.InvariantCulture,
                        "SCALE_OVERFLOW: 1:1 출력 불가 — 도곽({0:0.##}x{1:0.##}mm)이 선택 용지 '{2}'({3:0.#}x{4:0.#}mm)를 초과합니다(필요 축척 1:{5:0.#}).",
                        frameWidth, frameHeight, bestMedia.CanonicalName, effW, effH, rawDenom));
            }
            return new SmartMediaScaleChoice(true, bestMedia.CanonicalName, bestRotate90, 1.0, IsFullBleed(bestMedia.CanonicalName) ? 0.0 : 5.0, "");
        }

        double chosenDenom = rawDenom;
        if (scaleMode == SmartScaleMode.AutoStandardScale)
        {
            chosenDenom = SnapToStandardScaleDenominator(rawDenom);
        }

        return new SmartMediaScaleChoice(
            true,
            bestMedia.CanonicalName,
            bestRotate90,
            chosenDenom,
            IsFullBleed(bestMedia.CanonicalName) ? 0.0 : 5.0,
            string.Empty);
    }

    private static double SnapToStandardScaleDenominator(double rawDenom)
    {
        if (rawDenom <= 1.02) return 1.0;
        foreach (int s in StandardCivilScaleDenominators)
        {
            if (s >= rawDenom * 0.97)
                return s;
        }
        return Math.Ceiling(rawDenom);
    }

    public static SmartMultiPlotPlan BuildPlan(SmartMultiPlotRequest req)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        if (req == null)
        {
            return new SmartMultiPlotPlan(
                Array.Empty<SmartPlotSheetJob>(), "XY_ONLY", "", "", "",
                new[] { "STALE_DRAWING: 요청 객체가 비어 있습니다." }, Array.Empty<string>());
        }

        if (string.IsNullOrWhiteSpace(req.SourceRevision))
            errors.Add("STALE_DRAWING: 도면 revision 명시가 필요합니다.");

        if (string.IsNullOrWhiteSpace(req.DeviceName) ||
            req.KnownDevices == null ||
            !req.KnownDevices.Any(d => string.Equals(d, req.DeviceName, StringComparison.OrdinalIgnoreCase)))
        {
            errors.Add($"DEVICE_UNSUPPORTED: 지원 출력 장치 목록에 '{req.DeviceName}'이(가) 없습니다.");
        }

        IReadOnlyList<SmartDetectedFrame> detected = DetectFrames(req.RawFrames, req.RawSegments, req.DetectOptions);
        if (detected.Count == 0)
            errors.Add("NO_FRAMES_DETECTED: ModelSpace에서 유효 도곽(닫힌 폴리선/블록/4선분 사각형)을 찾지 못했습니다.");

        if (errors.Count > 0)
        {
            return new SmartMultiPlotPlan(
                Array.Empty<SmartPlotSheetJob>(), "XY_ONLY", "", req.SourceRevision ?? "", "",
                errors, warnings);
        }

        var (sorted, sortMode) = AttachSheetNumbersAndSort(
            detected, req.TextItems, req.SheetSortMinRatio, req.FallbackAnyNumber);

        string outDir = string.IsNullOrWhiteSpace(req.OutputDirectory) ? "." : req.OutputDirectory.Trim();
        string dwgBase = SanitizeFileName(req.DwgBaseName);
        string stamp = string.IsNullOrWhiteSpace(req.TimestampTag)
            ? DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)
            : req.TimestampTag!.Trim();

        var jobs = new List<SmartPlotSheetJob>(sorted.Count);
        var dsd = new StringBuilder();
        dsd.AppendLine("[DSD]");
        dsd.AppendLine("Version=1.0");
        dsd.AppendLine($"SortMode={sortMode}");

        for (int i = 0; i < sorted.Count; i++)
        {
            SmartDetectedFrame f = sorted[i];
            int index = i + 1;
            string sheetId = $"S{index:000}";
            string attemptId = SwmmSnapshotParser.Sha256Hex(
                Encoding.UTF8.GetBytes($"{req.SourceRevision}|{f.Handle}|{index}")).Substring(0, 16);

            SmartMediaScaleChoice match = SelectBestMediaAndScale(
                f.Width, f.Height, req.MediaList, req.ScaleMode, req.PreferredPaperTag);

            if (!match.Matched)
            {
                errors.Add($"{sheetId}({f.Handle}): {match.Error}");
                continue;
            }

            string tag = (req.UseSheetNoInFileName && f.SheetNumber.HasValue)
                ? $"S{f.SheetNumber.Value:000}_I{index:000}"
                : $"I{index:000}";
            string pdfPath = Path.Combine(outDir, $"{dwgBase}_SHEET_{tag}_{stamp}.pdf");

            jobs.Add(new SmartPlotSheetJob(
                index,
                sheetId,
                attemptId,
                f.Handle,
                f.Kind,
                f.SheetNumber,
                f.MinX, f.MinY, f.MaxX, f.MaxY,
                f.Width, f.Height,
                req.DeviceName,
                match.MediaName,
                string.IsNullOrWhiteSpace(req.StyleSheet) ? "monochrome.ctb" : req.StyleSheet,
                match.Rotate90,
                match.ScaleDenominator,
                req.CenterPlot,
                pdfPath));

            dsd.AppendLine($"[Sheet:{index}]");
            dsd.AppendLine($"AttemptId={attemptId}");
            dsd.AppendLine($"SheetId={sheetId}");
            dsd.AppendLine($"FrameHandle={f.Handle}");
            dsd.AppendLine($"Media={match.MediaName}");
            dsd.AppendLine($"Rotate90={match.Rotate90}");
            dsd.AppendLine($"Scale=1:{match.ScaleDenominator.ToString("0.###", CultureInfo.InvariantCulture)}");
            dsd.AppendLine($"OutputPdf={pdfPath}");
        }

        string dsdContent = dsd.ToString();
        string fp = SwmmSnapshotParser.Sha256Hex(Encoding.UTF8.GetBytes(dsdContent));
        return new SmartMultiPlotPlan(jobs, sortMode, dsdContent, req.SourceRevision, fp, errors, warnings);
    }

    public static ShowcaseDrawingPlan BuildPreviewDrawingPlan(IReadOnlyList<SmartDetectedFrame> frames)
    {
        if (frames == null || frames.Count == 0)
            throw new InvalidOperationException("NO_FRAMES_DETECTED: 미리보기를 생성할 도곽이 없습니다.");

        var segs = new List<ShowcaseSegment2D>(frames.Count * 4);
        var circles = new List<ShowcaseCircle2D>();
        var labels = new List<ShowcaseLabel2D>(frames.Count);

        for (int i = 0; i < frames.Count; i++)
        {
            SmartDetectedFrame f = frames[i];
            segs.Add(new ShowcaseSegment2D(f.MinX, f.MinY, f.MaxX, f.MinY, PreviewLayerName, 1));
            segs.Add(new ShowcaseSegment2D(f.MaxX, f.MinY, f.MaxX, f.MaxY, PreviewLayerName, 1));
            segs.Add(new ShowcaseSegment2D(f.MaxX, f.MaxY, f.MinX, f.MaxY, PreviewLayerName, 1));
            segs.Add(new ShowcaseSegment2D(f.MinX, f.MaxY, f.MinX, f.MinY, PreviewLayerName, 1));

            double txtH = Math.Max(2.0, Math.Min(f.Height * 0.04, 150.0));
            string tag = f.SheetNumber.HasValue ? $"#{i + 1} (S{f.SheetNumber.Value:000})" : $"#{i + 1}";
            labels.Add(new ShowcaseLabel2D(
                0.5 * (f.MinX + f.MaxX),
                f.MaxY + txtH * 0.8,
                $"{tag} {f.Kind}",
                txtH,
                PreviewLayerName,
                1,
                Centered: true));
        }

        return new ShowcaseDrawingPlan(
            "PPMULTIPLOTPREVIEW",
            $"스마트 멀티출력 도곽 미리보기 {frames.Count}개",
            segs, circles, labels,
            new[] { $"frames={frames.Count}" },
            new[] { "SMART_MULTIPLOT_PREVIEW" });
    }

    public static SmartPlotReceipt VerifyFileReceipt(string sheetId, string attemptId, string pdfPath, byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0)
        {
            return new SmartPlotReceipt(sheetId, attemptId, "VERIFY", "FILE_EMPTY", pdfPath, null,
                "PDF 파일이 0바이트입니다.");
        }
        string sha = SwmmSnapshotParser.Sha256Hex(bytes);
        return new SmartPlotReceipt(sheetId, attemptId, "VERIFY", "FILE_VERIFIED", pdfPath, sha,
            $"SHA-256 검증 완료 ({bytes.Length} bytes)");
    }

    public static string WriteManifestCsv(
        string manifestPath,
        SmartMultiPlotPlan plan,
        IReadOnlyList<SmartPlotReceipt> receipts,
        bool allowOverwrite = false)
    {
        if (plan == null) throw new ArgumentNullException(nameof(plan));
        if (string.IsNullOrWhiteSpace(manifestPath) ||
            !string.Equals(Path.GetExtension(manifestPath), ".csv", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("INVALID_MANIFEST_PATH: 매니페스트 경로는 .csv 확장자여야 합니다.", nameof(manifestPath));
        }

        string fullPath = Path.GetFullPath(manifestPath);
        if (File.Exists(fullPath) && !allowOverwrite)
            throw new InvalidOperationException($"TARGET_CONFLICT: 매니페스트 파일이 이미 존재합니다 — '{fullPath}'.");

        var receiptMap = new Dictionary<string, SmartPlotReceipt>(StringComparer.Ordinal);
        if (receipts != null)
        {
            foreach (SmartPlotReceipt r in receipts)
            {
                if (r != null) receiptMap[r.SheetId] = r;
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine($"SORT_MODE,\"{plan.SortMode}\"");
        sb.AppendLine("INDEX,SHEET_NO,TYPE,MIN_X,MIN_Y,MAX_X,MAX_Y,WIDTH,HEIGHT,MEDIA,ROT90,SCALE_DENOM,PDF_PATH,STATUS");
        foreach (SmartPlotSheetJob j in plan.Jobs)
        {
            receiptMap.TryGetValue(j.SheetId, out SmartPlotReceipt? rec);
            string status = rec?.Status ?? "PLANNED";
            sb.AppendLine(string.Join(",", new[]
            {
                j.Index.ToString(CultureInfo.InvariantCulture),
                j.SheetNumber.HasValue ? j.SheetNumber.Value.ToString(CultureInfo.InvariantCulture) : "",
                CsvQ(j.Kind),
                j.MinX.ToString("0.######", CultureInfo.InvariantCulture),
                j.MinY.ToString("0.######", CultureInfo.InvariantCulture),
                j.MaxX.ToString("0.######", CultureInfo.InvariantCulture),
                j.MaxY.ToString("0.######", CultureInfo.InvariantCulture),
                j.Width.ToString("0.######", CultureInfo.InvariantCulture),
                j.Height.ToString("0.######", CultureInfo.InvariantCulture),
                CsvQ(j.MediaName),
                j.Rotate90 ? "90" : "0",
                j.ScaleDenominator.ToString("0.###", CultureInfo.InvariantCulture),
                CsvQ(j.OutputPdfPath),
                CsvQ(status),
            }));
        }

        byte[] csvBytes = new UTF8Encoding(false).GetBytes(sb.ToString());
        string dir = Path.GetDirectoryName(fullPath) ?? ".";
        Directory.CreateDirectory(dir);
        WBlockBatchEngine.AtomicWrite(fullPath, csvBytes);

        string receiptPath = fullPath + ".receipt.json";
        byte[] recBytes = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["schema"] = "ppiep.smart-multiplot-manifest.v1",
            ["sortMode"] = plan.SortMode,
            ["jobCount"] = plan.Jobs.Count,
            ["outputSha256"] = SwmmSnapshotParser.Sha256Hex(csvBytes),
        }, new JsonSerializerOptions { WriteIndented = true });
        WBlockBatchEngine.AtomicWrite(receiptPath, recBytes);

        return fullPath;
    }

    public static SmartMergeCommand BuildMergeInvocation(
        IReadOnlyList<string> pdfPaths,
        string mergedOutputPath,
        SmartPdfMergerKind mergerKind,
        string executablePath)
    {
        if (pdfPaths == null || pdfPaths.Count < 2)
            throw new InvalidOperationException("INSUFFICIENT_PDF_FOR_MERGE: PDF 병합에는 2개 이상의 성공 파일이 필요합니다.");
        if (string.IsNullOrWhiteSpace(mergedOutputPath))
            throw new ArgumentException("병합 출력 PDF 경로를 지정하세요.", nameof(mergedOutputPath));

        string quoted = string.Join(" ", pdfPaths.Select(p => $"\"{p}\""));
        string args = mergerKind switch
        {
            SmartPdfMergerKind.Ghostscript => $"-dBATCH -dNOPAUSE -q -sDEVICE=pdfwrite -sOutputFile=\"{mergedOutputPath}\" {quoted}",
            SmartPdfMergerKind.Pdftk => $"{quoted} cat output \"{mergedOutputPath}\"",
            SmartPdfMergerKind.Qpdf => $"--empty --pages {quoted} -- \"{mergedOutputPath}\"",
            _ => throw new ArgumentOutOfRangeException(nameof(mergerKind))
        };

        return new SmartMergeCommand(mergerKind, executablePath ?? "", args, mergedOutputPath);
    }

    private static string CsvQ(string? s)
    {
        string safe = (s ?? string.Empty).Replace("\"", "'");
        return $"\"{safe}\"";
    }

    private static bool IsDefpoints(string? layer) =>
        string.Equals((layer ?? string.Empty).Trim(), "DEFPOINTS", StringComparison.OrdinalIgnoreCase);

    private static bool IsIsoPaper(string name)
    {
        string u = (name ?? string.Empty).ToUpperInvariant();
        if (u.Contains("ANSI") || u.Contains("ARCH")) return false;
        return u.Contains("ISO") || u.Contains("A0") || u.Contains("A1") || u.Contains("A2") ||
               u.Contains("A3") || u.Contains("A4") || u.Contains("420") || u.Contains("841");
    }

    private static bool IsFullBleed(string name)
    {
        string u = (name ?? string.Empty).ToUpperInvariant();
        return u.Contains("FULL BLEED") || u.Contains("FULL_BLEED") || u.Contains("FULLBLEED");
    }

    public static string SanitizeFileNameForOutput(string? name) => SanitizeFileName(name);

        public static SmartMultiPlotPlan ApplySelectedOrder(
        SmartMultiPlotPlan plan,
        IReadOnlyList<string>? selectedHandlesOrdered)
    {
        if (plan == null) throw new ArgumentNullException(nameof(plan));
        if (selectedHandlesOrdered == null || selectedHandlesOrdered.Count == 0)
            return plan;

        var byHandle = new Dictionary<string, SmartPlotSheetJob>(StringComparer.Ordinal);
        foreach (SmartPlotSheetJob j in plan.Jobs)
        {
            if (!byHandle.ContainsKey(j.FrameHandle))
                byHandle[j.FrameHandle] = j;
        }

        var ordered = new List<SmartPlotSheetJob>(selectedHandlesOrdered.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string h in selectedHandlesOrdered)
        {
            if (string.IsNullOrEmpty(h) || !seen.Add(h)) continue;
            if (byHandle.TryGetValue(h, out SmartPlotSheetJob? job))
                ordered.Add(job with { Index = ordered.Count + 1 });
        }

        return ordered.Count == 0
            ? plan
            : plan with { Jobs = ordered, SortMode = "USER_CLICK_ORDER" };
    }

        public static string AssembleFinalPdf(IReadOnlyList<string> inputPdfPaths, string targetPdfPath)
    {
        if (inputPdfPaths == null || inputPdfPaths.Count == 0)
            throw new ArgumentException("병합할 PDF 파일 목록이 비어 있습니다.", nameof(inputPdfPaths));
        if (string.IsNullOrWhiteSpace(targetPdfPath))
            throw new ArgumentException("저장할 PDF 경로가 비어 있습니다.", nameof(targetPdfPath));

        foreach (string p in inputPdfPaths)
        {
            if (string.IsNullOrWhiteSpace(p) || !File.Exists(p))
                throw new FileNotFoundException("출력된 시트 PDF를 찾을 수 없습니다.", p);
            byte[] head = new byte[5];
            using (var fs = File.OpenRead(p))
            {
                if (fs.Read(head, 0, 5) < 5 || head[0] != '%' || head[1] != 'P' || head[2] != 'D' || head[3] != 'F' || head[4] != '-')
                    throw new InvalidDataException($"유효한 PDF 파일이 아닙니다: {p}");
            }
        }

        string? dir = Path.GetDirectoryName(targetPdfPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

        string tmpPath = targetPdfPath + ".ppiep_tmp";
        if (File.Exists(tmpPath)) File.Delete(tmpPath);
        try
        {
            if (inputPdfPaths.Count == 1)
            {
                File.Copy(inputPdfPaths[0], tmpPath, overwrite: true);
            }
            else
            {
                using (var outStream = File.Create(tmpPath))
                {
                    PdfMerger.Merge(outStream, inputPdfPaths.ToArray());
                }
            }

            var fi = new FileInfo(tmpPath);
            if (!fi.Exists || fi.Length < 100)
                throw new InvalidDataException("생성된 PDF 크기가 비정상입니다.");

            byte[] outHead = new byte[5];
            using (var check = File.OpenRead(tmpPath))
            {
                if (check.Read(outHead, 0, 5) < 5 || outHead[0] != '%' || outHead[1] != 'P' || outHead[2] != 'D' || outHead[3] != 'F' || outHead[4] != '-')
                    throw new InvalidDataException("생성된 PDF 헤더 검증에 실패했습니다.");
            }

            if (File.Exists(targetPdfPath)) File.Delete(targetPdfPath);
            File.Move(tmpPath, targetPdfPath);
            return targetPdfPath;
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }

    private static string SanitizeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "DRAWING";
        string bad = "\\/:*?\"<>|";
        var sb = new StringBuilder(name!.Length);
        foreach (char c in name)
            sb.Append(bad.IndexOf(c) >= 0 ? '_' : c);
        string cleaned = sb.ToString().Trim(' ', '.');
        return string.IsNullOrEmpty(cleaned) ? "DRAWING" : cleaned;
    }
}

public enum SmartScaleMode
{
    AutoStandardScale,
    FitToPaper,
    ForceOneToOne
}

public enum SmartPdfMergerKind
{
    Ghostscript,
    Pdftk,
    Qpdf
}

public sealed record SmartRawFrame(string Handle, string Kind, string Layer, double MinX, double MinY, double MaxX, double MaxY);
public sealed record SmartRawSegment(string Handle, string Layer, double X1, double Y1, double X2, double Y2);
public sealed record SmartPlotTextItem(string Text, double X, double Y);
public sealed record SmartMediaInfo(string CanonicalName, double WidthMm, double HeightMm);

public sealed record SmartFrameDetectOptions(
    string FrameLayer = "FRAME",
    double MinSize = 100.0,
    double SegmentTolerance = 0.5,
    double RatioMin = SmartMultiPlotEngine.DefaultIsoARatioMin,
    double RatioMax = SmartMultiPlotEngine.DefaultIsoARatioMax,
    double DuplicateTolerance = 5.0,
    double DuplicateOverlapRatio = 0.98);

public sealed record SmartPreviewLine(double X1, double Y1, double X2, double Y2, string? ColorHex = null);
public sealed record SmartPreviewCircle(double Cx, double Cy, double Radius, string? ColorHex = null);
public sealed record SmartDrawingSnapshot(
    IReadOnlyList<SmartRawFrame> Frames,
    IReadOnlyList<SmartRawSegment> Segments,
    IReadOnlyList<SmartPlotTextItem> Texts,
    IReadOnlyList<SmartPreviewLine> PreviewLines,
    IReadOnlyList<SmartPreviewCircle> PreviewCircles);

public sealed record SmartDetectedFrame(
    string Handle,
    string Kind,
    string Layer,
    double MinX,
    double MinY,
    double MaxX,
    double MaxY,
    double Width,
    double Height,
    int? SheetNumber);

public sealed record SmartMediaScaleChoice(
    bool Matched,
    string MediaName,
    bool Rotate90,
    double ScaleDenominator,
    double MarginMm,
    string Error);

public sealed record SmartPlotSheetJob(
    int Index,
    string SheetId,
    string AttemptId,
    string FrameHandle,
    string Kind,
    int? SheetNumber,
    double MinX,
    double MinY,
    double MaxX,
    double MaxY,
    double Width,
    double Height,
    string DeviceName,
    string MediaName,
    string StyleSheet,
    bool Rotate90,
    double ScaleDenominator,
    bool CenterPlot,
    string OutputPdfPath);

public sealed record SmartMultiPlotRequest(
    string SourceRevision,
    string DwgBaseName,
    string OutputDirectory,
    IReadOnlyList<SmartRawFrame> RawFrames,
    IReadOnlyList<SmartRawSegment> RawSegments,
    IReadOnlyList<SmartPlotTextItem> TextItems,
    IReadOnlyList<string> KnownDevices,
    string DeviceName,
    IReadOnlyList<SmartMediaInfo> MediaList,
    string StyleSheet = "monochrome.ctb",
    SmartScaleMode ScaleMode = SmartScaleMode.AutoStandardScale,
    string? PreferredPaperTag = null,
    bool CenterPlot = false,
    bool UseSheetNoInFileName = true,
    double SheetSortMinRatio = 0.80,
    bool FallbackAnyNumber = false,
    SmartFrameDetectOptions? DetectOptions = null,
    string? TimestampTag = null);

public sealed record SmartMultiPlotPlan(
    IReadOnlyList<SmartPlotSheetJob> Jobs,
    string SortMode,
    string DsdContent,
    string SourceRevision,
    string PlanFingerprint,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings);

public sealed record SmartPlotReceipt(
    string SheetId,
    string AttemptId,
    string Stage,
    string Status,
    string? FilePath,
    string? FileSha256,
    string Detail);

public sealed record SmartMergeCommand(
    SmartPdfMergerKind MergerKind,
    string ExecutablePath,
    string Arguments,
    string MergedOutputPath);

public sealed record SmartPlotExecutionResult(
    IReadOnlyList<SmartPlotReceipt> Receipts,
    string? FinalPdfPath,
    string? ErrorMessage);
