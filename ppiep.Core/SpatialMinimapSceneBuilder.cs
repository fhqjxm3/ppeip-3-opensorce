using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ClosedXML.Excel;

namespace ppiep.Core;

public static class SpatialMinimapSceneBuilder
{
    public static EngineeringPreviewScene BuildXyZoom(
        IReadOnlyList<XyRow>? rows,
        XyZoomPlan plan)
    {
        if (plan == null) throw new ArgumentNullException(nameof(plan));
        var pts = new List<(int Row, double X, double Y)>();
        if (rows != null)
        {
            foreach (var r in rows)
            {
                if (r?.X?.Kind == XyCellKind.Number && r.Y?.Kind == XyCellKind.Number
                    && r.X.Number.HasValue && r.Y.Number.HasValue
                    && IsFinite(r.X.Number.Value) && IsFinite(r.Y.Number.Value))
                {
                    pts.Add((r.Row, r.X.Number.Value, r.Y.Number.Value));
                }
            }
        }

        double minX = plan.Extent.MinX;
        double minY = plan.Extent.MinY;
        double maxX = plan.Extent.MaxX;
        double maxY = plan.Extent.MaxY;
        foreach (var p in pts)
        {
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }

        double span = Math.Max(1e-6, Math.Max(maxX - minX, maxY - minY));
        double pad = span * 0.14;
        double ptR = span * 0.013;

        var before = new MutableLayerSet();
        var after = new MutableLayerSet();

        double extW = Math.Max(1e-6, plan.Extent.MaxX - plan.Extent.MinX);
        double extH = Math.Max(1e-6, plan.Extent.MaxY - plan.Extent.MinY);
        var zoomRect = new PreviewRect(
            plan.Extent.MinX, plan.Extent.MinY, extW, extH,
            StrokeHex: "#38BDF8", FillHex: "#1E3A5F", Thickness: 1.8, Dashed: true, PreserveColor: true, FillAlpha: 45);
        before.Rects.Add(zoomRect);
        after.Rects.Add(zoomRect);
        after.Labels.Add(new PreviewLabel(
            plan.Extent.MinX + extW * 0.02,
            plan.Extent.MaxY + span * 0.03,
            $"줌 적용 범위 ({plan.TargetCrs})", "#38BDF8", 10.5, Bold: true));

        if (pts.Count >= 2)
        {
            double rawMinX = pts.Min(p => p.X), rawMaxX = pts.Max(p => p.X);
            double rawMinY = pts.Min(p => p.Y), rawMaxY = pts.Max(p => p.Y);
            if (rawMaxX > rawMinX && rawMaxY > rawMinY)
            {
                after.Rects.Add(new PreviewRect(
                    rawMinX, rawMinY, rawMaxX - rawMinX, rawMaxY - rawMinY,
                    StrokeHex: "#64748B", FillHex: null, Thickness: 1.0, Dashed: true));
            }
        }

        if (pts.Count >= 2 && pts.Count <= 200)
        {
            for (int i = 1; i < pts.Count; i++)
            {
                after.Lines.Add(new PreviewLine(
                    pts[i - 1].X, pts[i - 1].Y, pts[i].X, pts[i].Y,
                    "#475569", Thickness: 1.0, Dashed: true));
            }
        }

        int step = Math.Max(1, (pts.Count + 399) / 400);
        int labelStep = pts.Count <= 12 ? 1 : Math.Max(1, pts.Count / 10);
        int labelCount = 0;
        for (int i = 0; i < pts.Count; i += step)
        {
            var p = pts[i];
            before.Circles.Add(new PreviewCircle(p.X, p.Y, ptR, "#64748B", "#334155", 1.0));
            after.Circles.Add(new PreviewCircle(p.X, p.Y, ptR, "#22D3EE", "#0891B2", 1.5, PreserveColor: true));
            if (i % labelStep == 0 && labelCount < 12)
            {
                after.Labels.Add(new PreviewLabel(p.X + ptR * 1.4, p.Y + ptR * 0.9, $"R{p.Row}", "#CBD5E1", 9.5));
                labelCount++;
            }
        }

        double cx = (plan.Extent.MinX + plan.Extent.MaxX) * 0.5;
        double cy = (plan.Extent.MinY + plan.Extent.MaxY) * 0.5;
        double cross = span * 0.035;
        after.Lines.Add(new PreviewLine(cx - cross, cy, cx + cross, cy, "#F59E0B", 1.6, PreserveColor: true));
        after.Lines.Add(new PreviewLine(cx, cy - cross, cx, cy + cross, "#F59E0B", 1.6, PreserveColor: true));
        after.Labels.Add(new PreviewLabel(
            cx + cross * 0.7, cy - cross * 0.8,
            $"중심 ({Fmt(cx, 2)}, {Fmt(cy, 2)})", "#FBBF24", 10.0, Bold: true));

        var beforeFrozen = before.FreezeAndCap(out bool capB);
        var afterFrozen = after.FreezeAndCap(out bool capA);

        string subtitle = $"유효 {plan.ValidCount}점 · 제외 {plan.ExcludedCount}행 · 여백 {Fmt(plan.AppliedPadding, 3)} ({plan.TargetCrs})";
        var badges = new List<PreviewKpiBadge>
        {
            new("유효 좌표", $"{plan.ValidCount}점"),
            new("제외 행", $"{plan.ExcludedCount}행", IsWarning: plan.ExcludedCount > 0),
            new("적용 여백", Fmt(plan.AppliedPadding, 3)),
            new("좌표계", plan.TargetCrs),
        };

        return new EngineeringPreviewScene(
            "XY 줌 2D 좌표 미니맵",
            subtitle,
            minX - pad, minY - pad, maxX + pad, maxY + pad,
            beforeFrozen, afterFrozen, badges,
            capB || capA || step > 1,
            pts.Count, afterFrozen.ShapeCount);
    }

    public static EngineeringPreviewScene BuildCoordinateTransform(
        CoordTransformResult result,
        string sourceCrs,
        string targetCrs,
        int displayDigits,
        (double MinX, double MinY, double MaxX, double MaxY)? aoi = null)
    {
        if (result == null) throw new ArgumentNullException(nameof(result));
        int digits = ClampInt(displayDigits, 0, 8);
        var pts = new List<(int Row, double X, double Y)>();
        foreach (var row in result.Rows)
        {
            if (IsFinite(row.OutX) && IsFinite(row.OutY))
                pts.Add((row.Row, row.OutX, row.OutY));
        }

        var before = new MutableLayerSet();
        var after = new MutableLayerSet();
        if (pts.Count == 0)
        {
            var emptyB = before.FreezeAndCap(out _);
            var emptyA = after.FreezeAndCap(out _);
            return new EngineeringPreviewScene(
                "좌표 변환 2D 미니맵",
                $"{sourceCrs} → {targetCrs} · 표시 가능한 유효 변환 좌표 없음",
                0, 0, 100, 100, emptyB, emptyA,
                new[] { new PreviewKpiBadge("변환 행", "0행", IsWarning: true) },
                false, 0, 0);
        }

        double minX = pts.Min(p => p.X), maxX = pts.Max(p => p.X);
        double minY = pts.Min(p => p.Y), maxY = pts.Max(p => p.Y);

        bool drawAoi = aoi.HasValue && string.Equals(sourceCrs, targetCrs, StringComparison.OrdinalIgnoreCase);
        if (drawAoi)
        {
            var box = aoi!.Value;
            if (IsFinite(box.MinX) && IsFinite(box.MinY) && IsFinite(box.MaxX) && IsFinite(box.MaxY) && box.MaxX > box.MinX && box.MaxY > box.MinY)
            {
                minX = Math.Min(minX, box.MinX);
                maxX = Math.Max(maxX, box.MaxX);
                minY = Math.Min(minY, box.MinY);
                maxY = Math.Max(maxY, box.MaxY);
                after.Rects.Add(new PreviewRect(
                    box.MinX, box.MinY, box.MaxX - box.MinX, box.MaxY - box.MinY,
                    StrokeHex: "#F59E0B", FillHex: "#78350F", Thickness: 1.4, Dashed: true, PreserveColor: true, FillAlpha: 35));
            }
        }

        double span = Math.Max(1e-6, Math.Max(maxX - minX, maxY - minY));
        double pad = span * 0.16;
        double ptR = span * 0.014;

        if (pts.Count >= 2 && pts.Count <= 200)
        {
            for (int i = 1; i < pts.Count; i++)
                after.Lines.Add(new PreviewLine(pts[i - 1].X, pts[i - 1].Y, pts[i].X, pts[i].Y, "#475569", 1.1, Dashed: true));
        }

        int step = Math.Max(1, (pts.Count + 399) / 400);
        int labelStep = pts.Count <= 12 ? 1 : Math.Max(1, pts.Count / 10);
        int labelCount = 0;
        for (int i = 0; i < pts.Count; i += step)
        {
            var p = pts[i];
            before.Circles.Add(new PreviewCircle(p.X, p.Y, ptR, "#64748B", "#334155", 1.0));
            after.Circles.Add(new PreviewCircle(p.X, p.Y, ptR, "#34D399", "#059669", 1.6, PreserveColor: true));
            if (i % labelStep == 0 && labelCount < 12)
            {
                after.Labels.Add(new PreviewLabel(p.X + ptR * 1.3, p.Y + ptR * 0.9, $"행{p.Row}", "#A7F3D0", 9.5));
                labelCount++;
            }
        }

        if (maxX > minX && maxY > minY)
        {
            after.Rects.Add(new PreviewRect(minX, minY, maxX - minX, maxY - minY, "#38BDF8", null, 1.0, Dashed: true));
        }
        after.Labels.Add(new PreviewLabel(
            minX, maxY + span * 0.04,
            $"{sourceCrs} → {targetCrs} | 최소 ({Fmt(minX, digits)}, {Fmt(minY, digits)}) ~ 최대 ({Fmt(maxX, digits)}, {Fmt(maxY, digits)})",
            "#E2E8F0", 10.0, Bold: true));

        var beforeFrozen = before.FreezeAndCap(out bool capB);
        var afterFrozen = after.FreezeAndCap(out bool capA);

        int issueCount = result.Losses.Count(l => !string.Equals(l.Kind, "AXIS_STEP_RECORDED", StringComparison.Ordinal));
        var badges = new List<PreviewKpiBadge>
        {
            new("변환 행", $"{pts.Count}행"),
            new("좌표계", $"{sourceCrs} → {targetCrs}"),
            new("제외/확인", $"{issueCount}건", IsWarning: issueCount > 0),
        };

        return new EngineeringPreviewScene(
            "좌표 변환 2D 산점도 미니맵",
            $"{sourceCrs} → {targetCrs} · 변환 {pts.Count}점",
            minX - pad, minY - pad, maxX + pad, maxY + pad,
            beforeFrozen, afterFrozen, badges,
            capB || capA || step > 1,
            pts.Count, afterFrozen.ShapeCount);
    }

    public static EngineeringPreviewScene BuildDwg2Kml(
        IReadOnlyList<DwgKmlEntity>? entities,
        PolygonOption polygonMode,
        string crs)
    {
        var list = entities ?? Array.Empty<DwgKmlEntity>();
        var before = new MutableLayerSet();
        var after = new MutableLayerSet();

        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        void Expand(double x, double y)
        {
            if (!IsFinite(x) || !IsFinite(y)) return;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }

        foreach (var e in list)
        {
            if (e == null) continue;
            if (e.Kind == KmlEntityKind.Point || e.Kind == KmlEntityKind.Polyline)
            {
                if (e.Vertices != null)
                    foreach (var v in e.Vertices) Expand(v.X, v.Y);
            }
            else if (e.Kind == KmlEntityKind.Circle || e.Kind == KmlEntityKind.Arc)
            {
                double r = Math.Abs(e.Radius);
                Expand(e.CenterX - r, e.CenterY - r);
                Expand(e.CenterX + r, e.CenterY + r);
            }
        }

        if (!IsFinite(minX) || !IsFinite(minY))
        {
            return new EngineeringPreviewScene(
                "DWG → KML 2D 도형 미니맵",
                "선택된 도형 없음",
                0, 0, 100, 100,
                before.FreezeAndCap(out _), after.FreezeAndCap(out _),
                new[] { new PreviewKpiBadge("선택 객체", "0건") },
                false, 0, 0);
        }

        double span = Math.Max(1e-6, Math.Max(maxX - minX, maxY - minY));
        double pad = span * 0.14;
        double ptR = span * 0.012;

        int nPt = 0, nPl = 0, nArcCir = 0, labelCount = 0;
        foreach (var e in list)
        {
            if (e == null) continue;
            if (e.Kind == KmlEntityKind.Point && e.Vertices != null && e.Vertices.Count > 0)
            {
                nPt++;
                var v = e.Vertices[0];
                before.Circles.Add(new PreviewCircle(v.X, v.Y, ptR, "#64748B", null, 1.0));
                after.Circles.Add(new PreviewCircle(v.X, v.Y, ptR, "#34D399", "#059669", 1.5, PreserveColor: true));
                if (labelCount < 16)
                {
                    after.Labels.Add(new PreviewLabel(v.X + ptR * 1.4, v.Y + ptR * 0.8, e.Id, "#A7F3D0", 9.0));
                    labelCount++;
                }
            }
            else if (e.Kind == KmlEntityKind.Polyline && e.Vertices != null && e.Vertices.Count >= 2)
            {
                nPl++;
                var pts = e.Vertices.Where(v => IsFinite(v.X) && IsFinite(v.Y)).Select(v => (v.X, v.Y)).ToList();
                if (pts.Count < 2) continue;

                for (int i = 1; i < pts.Count; i++)
                    before.Lines.Add(new PreviewLine(pts[i - 1].X, pts[i - 1].Y, pts[i].X, pts[i].Y, "#64748B", 1.0, Dashed: true));

                if (e.Closed && polygonMode == PolygonOption.AsPolygon && pts.Count >= 3)
                {
                    if (e.Role == RingRole.Hole)
                    {
                        for (int i = 0; i < pts.Count; i++)
                        {
                            var a = pts[i];
                            var b = pts[(i + 1) % pts.Count];
                            after.Lines.Add(new PreviewLine(a.X, a.Y, b.X, b.Y, "#F87171", 1.8, Dashed: true, PreserveColor: true));
                        }
                    }
                    else
                    {
                        after.Polygons.Add(new PreviewPolygon(pts, "#38BDF8", "#1D4ED8", 1.8));
                    }
                }
                else
                {
                    int segs = e.Closed ? pts.Count : pts.Count - 1;
                    for (int i = 0; i < segs; i++)
                    {
                        var a = pts[i];
                        var b = pts[(i + 1) % pts.Count];
                        after.Lines.Add(new PreviewLine(a.X, a.Y, b.X, b.Y, "#38BDF8", 1.8, PreserveColor: true));
                    }
                }
            }
            else if (e.Kind == KmlEntityKind.Arc && e.Radius > 0)
            {
                nArcCir++;
                double a0 = e.StartAngleDeg;
                double a1 = e.EndAngleDeg;
                if (a1 <= a0) a1 += 360.0;
                const int steps = 24;
                double prevX = e.CenterX + e.Radius * Math.Cos(a0 * Math.PI / 180.0);
                double prevY = e.CenterY + e.Radius * Math.Sin(a0 * Math.PI / 180.0);
                for (int k = 1; k <= steps; k++)
                {
                    double deg = a0 + (a1 - a0) * k / steps;
                    double nx = e.CenterX + e.Radius * Math.Cos(deg * Math.PI / 180.0);
                    double ny = e.CenterY + e.Radius * Math.Sin(deg * Math.PI / 180.0);
                    before.Lines.Add(new PreviewLine(prevX, prevY, nx, ny, "#64748B", 1.0, Dashed: true));
                    after.Lines.Add(new PreviewLine(prevX, prevY, nx, ny, "#A78BFA", 1.8, PreserveColor: true));
                    prevX = nx;
                    prevY = ny;
                }
            }
            else if (e.Kind == KmlEntityKind.Circle && e.Radius > 0)
            {
                nArcCir++;
                before.Circles.Add(new PreviewCircle(e.CenterX, e.CenterY, e.Radius, "#64748B", null, 1.0));
                after.Circles.Add(new PreviewCircle(
                    e.CenterX, e.CenterY, e.Radius,
                    "#F59E0B",
                    polygonMode == PolygonOption.AsPolygon ? "#B45309" : null,
                    1.8, PreserveColor: true));
            }
        }

        string modeLabel = polygonMode == PolygonOption.AsPolygon ? "면 변환" : "선 유지";
        string summary = $"KML 미리보기 · 점 {nPt} · 선/폴리선 {nPl} · 호/원 {nArcCir} ({modeLabel} · {crs})";
        after.Labels.Add(new PreviewLabel(minX, maxY + span * 0.04, summary, "#E2E8F0", 10.0, Bold: true));

        var beforeFrozen = before.FreezeAndCap(out bool capB);
        var afterFrozen = after.FreezeAndCap(out bool capA);
        var badges = new List<PreviewKpiBadge>
        {
            new("선택 객체", $"{list.Count}건"),
            new("점/선/호원", $"{nPt}/{nPl}/{nArcCir}"),
            new("닫힌 도형", modeLabel),
            new("CRS", crs),
        };

        return new EngineeringPreviewScene(
            "DWG → KML 2D 도형 미니맵",
            summary,
            minX - pad, minY - pad, maxX + pad, maxY + pad,
            beforeFrozen, afterFrozen, badges,
            capB || capA,
            list.Count, afterFrozen.ShapeCount);
    }

    public static EngineeringPreviewScene BuildShpExport(
        IReadOnlyList<ShpExportEntity>? entities,
        ShpClosedPolicy closedPolicy,
        string crs)
    {
        var list = entities ?? Array.Empty<ShpExportEntity>();
        var before = new MutableLayerSet();
        var after = new MutableLayerSet();

        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        void Expand(double x, double y)
        {
            if (!IsFinite(x) || !IsFinite(y)) return;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }

        foreach (var e in list)
        {
            if (e?.Parts == null) continue;
            foreach (var part in e.Parts)
            {
                if (part == null) continue;
                foreach (var p in part) Expand(p.X, p.Y);
            }
        }

        if (!IsFinite(minX) || !IsFinite(minY))
        {
            return new EngineeringPreviewScene(
                "SHP 내보내기 2D 미니맵",
                "선택된 도형 없음",
                0, 0, 100, 100,
                before.FreezeAndCap(out _), after.FreezeAndCap(out _),
                new[] { new PreviewKpiBadge("선택 객체", "0개") },
                false, 0, 0);
        }

        double span = Math.Max(1e-6, Math.Max(maxX - minX, maxY - minY));
        double pad = span * 0.14;
        double ptR = span * 0.012;

        int nPt = 0, nLine = 0, nPoly = 0;
        foreach (var e in list)
        {
            if (e?.Parts == null) continue;
            bool isPolygonTarget = e.Kind == ShpShapeKind.Polygon
                || (e.Kind == ShpShapeKind.PolyLine && e.Closed && closedPolicy == ShpClosedPolicy.AsPolygon);

            if (e.Kind == ShpShapeKind.Point)
            {
                nPt++;
                foreach (var part in e.Parts)
                {
                    if (part == null) continue;
                    foreach (var p in part)
                    {
                        if (!IsFinite(p.X) || !IsFinite(p.Y)) continue;
                        before.Circles.Add(new PreviewCircle(p.X, p.Y, ptR, "#64748B", null, 1.0));
                        after.Circles.Add(new PreviewCircle(p.X, p.Y, ptR, "#34D399", "#059669", 1.5, PreserveColor: true));
                    }
                }
            }
            else if (isPolygonTarget)
            {
                nPoly++;
                foreach (var part in e.Parts)
                {
                    if (part == null || part.Count < 3) continue;
                    var pts = part.Where(p => IsFinite(p.X) && IsFinite(p.Y)).Select(p => (p.X, p.Y)).ToList();
                    if (pts.Count < 3) continue;
                    for (int i = 1; i < pts.Count; i++)
                        before.Lines.Add(new PreviewLine(pts[i - 1].X, pts[i - 1].Y, pts[i].X, pts[i].Y, "#64748B", 1.0, Dashed: true));
                    after.Polygons.Add(new PreviewPolygon(pts, "#F59E0B", "#B45309", 1.8));
                }
            }
            else
            {
                nLine++;
                foreach (var part in e.Parts)
                {
                    if (part == null || part.Count < 2) continue;
                    var pts = part.Where(p => IsFinite(p.X) && IsFinite(p.Y)).Select(p => (p.X, p.Y)).ToList();
                    if (pts.Count < 2) continue;
                    int segs = e.Closed ? pts.Count : pts.Count - 1;
                    for (int i = 0; i < segs; i++)
                    {
                        var a = pts[i];
                        var b = pts[(i + 1) % pts.Count];
                        before.Lines.Add(new PreviewLine(a.X, a.Y, b.X, b.Y, "#64748B", 1.0, Dashed: true));
                        after.Lines.Add(new PreviewLine(a.X, a.Y, b.X, b.Y, "#38BDF8", 1.8, PreserveColor: true));
                    }
                }
            }
        }

        string policyLabel = closedPolicy == ShpClosedPolicy.AsPolygon ? "닫힌선→면" : "닫힌선→선";
        string summary = $"SHP 분리 미리보기 · 점(초록) {nPt} · 선(청록) {nLine} · 면(황색) {nPoly} ({policyLabel} · {crs})";
        after.Labels.Add(new PreviewLabel(minX, maxY + span * 0.04, summary, "#E2E8F0", 10.0, Bold: true));

        var beforeFrozen = before.FreezeAndCap(out bool capB);
        var afterFrozen = after.FreezeAndCap(out bool capA);
        var badges = new List<PreviewKpiBadge>
        {
            new("점(Point)", $"{nPt}건"),
            new("선(PolyLine)", $"{nLine}건"),
            new("면(Polygon)", $"{nPoly}건"),
            new("CRS", crs),
        };

        return new EngineeringPreviewScene(
            "SHP 내보내기 2D 미니맵",
            summary,
            minX - pad, minY - pad, maxX + pad, maxY + pad,
            beforeFrozen, afterFrozen, badges,
            capB || capA,
            list.Count, afterFrozen.ShapeCount);
    }

        public static string SaveSampleSurveyWorkbook(string targetDirectory, bool forTransform)
    {
        string dir = string.IsNullOrWhiteSpace(targetDirectory)
            ? Path.Combine(Path.GetTempPath(), "ppiep", "samples")
            : targetDirectory;
        Directory.CreateDirectory(dir);

        string name = forTransform
            ? $"ppiep_coord_sample_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N").Substring(0, 4)}.xlsx"
            : $"ppiep_xyzoom_sample_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N").Substring(0, 4)}.xlsx";
        string fullPath = Path.Combine(dir, name);

        var coords = new (string Id, double X, double Y)[]
        {
            ("MH-01", 200100.0, 450100.0),
            ("MH-02", 200190.0, 450135.0),
            ("MH-03", 200285.0, 450180.0),
            ("MH-04", 200360.0, 450265.0),
            ("MH-05", 200440.0, 450340.0),
            ("MH-06", 200520.0, 450410.0),
        };

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Sheet1");
        if (forTransform)
        {
            ws.Cell(1, 1).Value = "측점";
            ws.Cell(1, 2).Value = "X_5186";
            ws.Cell(1, 3).Value = "Y_5186";
            for (int i = 0; i < coords.Length; i++)
            {
                ws.Cell(i + 2, 1).Value = coords[i].Id;
                ws.Cell(i + 2, 2).Value = coords[i].X;
                ws.Cell(i + 2, 3).Value = coords[i].Y;
            }
        }
        else
        {
            ws.Cell(1, 1).Value = "X_5186";
            ws.Cell(1, 2).Value = "Y_5186";
            ws.Cell(1, 3).Value = "측점";
            for (int i = 0; i < coords.Length; i++)
            {
                ws.Cell(i + 2, 1).Value = coords[i].X;
                ws.Cell(i + 2, 2).Value = coords[i].Y;
                ws.Cell(i + 2, 3).Value = coords[i].Id;
            }
        }
        wb.SaveAs(fullPath);
        return fullPath;
    }

    private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
    private static int ClampInt(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);
    private static string Fmt(double v, int digits)
        => v.ToString(digits <= 0 ? "0" : "0." + new string('#', digits), CultureInfo.InvariantCulture);
}
