using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.EditorInput;
using ZwSoft.ZwCAD.Geometry;
using ZwSoft.ZwCAD.PlottingServices;
using ZwSoft.ZwCAD.Runtime;
using Db = ZwSoft.ZwCAD.DatabaseServices;
using ppiep.Core;
using ppiep.Gui;

[assembly: CommandClass(typeof(ppiep.Cad.ZWCAD.MultiPlotCommand))]

namespace ppiep.Cad.ZWCAD;

public class MultiPlotCommand
{
    private static MultiPlotWindow? _activeWindow;

    [CommandMethod("PPMULTIPLOT")]
    public void Run() => CommandGuard.Run(RunCore, CommandDispatch.ReportError);

    [CommandMethod("PPMULTIPLOTPREVIEW")]
    public void RunPreview() => CommandGuard.Run(RunPreviewCore, CommandDispatch.ReportError);

    [CommandMethod("PPMULTIPLOTCLEAR")]
    public void RunClearPreview() => CommandGuard.Run(RunClearPreviewCore, CommandDispatch.ReportError);

    private void RunCore()
    {
        Document doc = Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        if (CadModelessBridge.TryActivateExisting(ref _activeWindow))
            return;
        Editor ed = doc.Editor;
        Database db = doc.Database;

        SmartDrawingSnapshot snapshot = ScanModelSpace(db);
        string dwgPath = db.Filename ?? string.Empty;
        string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string defaultOutDir = !string.IsNullOrWhiteSpace(desktopDir) && Directory.Exists(desktopDir)
            ? desktopDir
            : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        string dwgBase = !string.IsNullOrWhiteSpace(dwgPath)
            ? Path.GetFileNameWithoutExtension(dwgPath)
            : "Drawing";

        var psv = PlotSettingsValidator.Current;
        List<string> devices = psv.GetPlotDeviceList().Cast<string>().ToList();
        List<string> ctbs = psv.GetPlotStyleSheetList().Cast<string>().ToList();

        var mediaCache = new Dictionary<string, IReadOnlyList<SmartMediaInfo>>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<SmartMediaInfo> GetMediaForDevice(string deviceName)
        {
            if (mediaCache.TryGetValue(deviceName, out var cached)) return cached;
            var list = LoadMediaInfoOnce(db, psv, deviceName);
            mediaCache[deviceName] = list;
            return list;
        }

        string sourceRev = SwmmSnapshotParser.Sha256Hex(
            System.Text.Encoding.UTF8.GetBytes($"{dwgBase}|{snapshot.Frames.Count}|{snapshot.Segments.Count}|{snapshot.Texts.Count}"));

        var window = new MultiPlotWindow(
            snapshot.Frames, snapshot.Segments, snapshot.Texts, devices, GetMediaForDevice, ctbs,
            sourceRev, dwgBase, defaultOutDir, snapshot.PreviewLines, snapshot.PreviewCircles);

        window.RescanDrawing = () =>
        {
            Document active = Application.DocumentManager.MdiActiveDocument ?? doc;
            using (active.LockDocument())
                return ScanModelSpace(active.Database);
        };
        window.DrawPreview = plan =>
        {
            Document active = Application.DocumentManager.MdiActiveDocument ?? doc;
            EngineeringCrossSectionDrawer.Draw(active, plan);
        };
        window.ClearPreview = () =>
        {
            Document active = Application.DocumentManager.MdiActiveDocument ?? doc;
            ClearPreviewEntities(active);
        };
        window.ExecutePlot = (plan, targetPdfPath, mergePdf, writeManifest, onProgress) =>
        {
            Document active = Application.DocumentManager.MdiActiveDocument ?? doc;
            return ExecuteSmartPlot(active, psv, plan, targetPdfPath, mergePdf, writeManifest, active.Editor, onProgress);
        };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;
            Document? active = Application.DocumentManager.MdiActiveDocument;
            if (active != null)
            {
                if (window.ReceiptCount.HasValue)
                    active.Editor.WriteMessage($"\n[PPMULTIPLOT] 완료 — 이력 {window.ReceiptCount.Value}건\n");
                else
                    active.Editor.WriteMessage("\n[PPMULTIPLOT] 미리보기만 또는 취소(도면 변경 없음)\n");
            }
        };

        _activeWindow = window;
        WindowHost.ShowModeless(window);
    }

    private void RunPreviewCore()
    {
        Document doc = Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        Database db = doc.Database;
        SmartDrawingSnapshot snapshot = ScanModelSpace(db);
        IReadOnlyList<SmartDetectedFrame> detected = SmartMultiPlotEngine.DetectFrames(snapshot.Frames, snapshot.Segments);
        var (sorted, _) = SmartMultiPlotEngine.AttachSheetNumbersAndSort(detected, snapshot.Texts);
        ClearPreviewEntities(doc);
        ShowcaseDrawingPlan previewPlan = SmartMultiPlotEngine.BuildPreviewDrawingPlan(sorted);
        var (segs, _, labs) = EngineeringCrossSectionDrawer.Draw(doc, previewPlan);
        doc.Editor.WriteMessage($"\n[PPMULTIPLOTPREVIEW] 도곽 {sorted.Count}개 미리보기 생성 (선 {segs} · 문자 {labs})\n");
    }

    private void RunClearPreviewCore()
    {
        Document doc = Application.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        int deleted = ClearPreviewEntities(doc);
        doc.Editor.WriteMessage($"\n[PPMULTIPLOTCLEAR] 미리보기 객체 {deleted}개 정리 완료\n");
    }

    private const int MaxPreviewLinesScan = 24_000;
    private const int MaxPreviewCirclesScan = 4_000;
    private const int MaxSubLinesPerBlock = 120;
    private const int MaxSubCirclesPerBlock = 24;

    private static SmartDrawingSnapshot ScanModelSpace(Database db)
    {
        var frames = new List<SmartRawFrame>();
        var segs = new List<SmartRawSegment>();
        var texts = new List<SmartPlotTextItem>();
        var previewLines = new List<SmartPreviewLine>();
        var previewCircles = new List<SmartPreviewCircle>();
        var layerColorCache = new Dictionary<ObjectId, string>();
        int scanned = 0;

        using var tr = db.TransactionManager.StartTransaction();
        var ms = (BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForRead);
        foreach (ObjectId id in ms)
        {
            if (scanned >= EngineeringPreviewLimits.MaxScanEntities) break;
            scanned++;

            if (tr.GetObject(id, OpenMode.ForRead) is not Entity ent) continue;
            if (!ent.Visible) continue;
            string handle = ent.Handle.ToString();
            string layer = ent.Layer ?? "0";
            string colorHex = ResolveEntityColorHex(ent, tr, layerColorCache, null);

            if (ent is Polyline pl)
            {
                int vc = pl.NumberOfVertices;
                if (vc >= 2)
                {
                    var verts = new List<(double X, double Y)>(vc);
                    bool hasBulge = false;
                    for (int i = 0; i < vc; i++)
                    {
                        Point2d p2 = pl.GetPoint2dAt(i);
                        verts.Add((p2.X, p2.Y));
                        if (Math.Abs(pl.GetBulgeAt(i)) > 1e-3) hasBulge = true;
                    }

                    AppendPolylinePreview(verts, pl.Closed, Matrix3d.Identity, colorHex, previewLines, MaxPreviewLinesScan);

                    if (pl.Closed)
                    {
                        if (!hasBulge &&
                            SmartMultiPlotEngine.IsOrthogonalAxisAlignedRectangle(verts, 0.5) &&
                            frames.Count < EngineeringPreviewLimits.MaxScanEntities &&
                            TryGetExtents(ent, out Extents3d ext))
                        {
                            frames.Add(new SmartRawFrame(handle, "LWPOLYLINE", layer, ext.MinPoint.X, ext.MinPoint.Y, ext.MaxPoint.X, ext.MaxPoint.Y));
                        }
                    }
                    else if (vc == 2 && segs.Count < EngineeringPreviewLimits.MaxRawSegments)
                    {
                        double dx = verts[1].X - verts[0].X, dy = verts[1].Y - verts[0].Y;
                        if (dx * dx + dy * dy >= 100.0)
                            segs.Add(new SmartRawSegment(handle, layer, verts[0].X, verts[0].Y, verts[1].X, verts[1].Y));
                    }
                }
            }
            else if (ent is Polyline2d p2d)
            {
                var verts = new List<(double X, double Y)>();
                bool hasBulge = false;
                foreach (ObjectId vid in p2d)
                {
                    if (tr.GetObject(vid, OpenMode.ForRead) is Vertex2d v2d)
                    {
                        verts.Add((v2d.Position.X, v2d.Position.Y));
                        if (Math.Abs(v2d.Bulge) > 1e-3) hasBulge = true;
                    }
                }
                if (verts.Count >= 2)
                {
                    AppendPolylinePreview(verts, p2d.Closed, Matrix3d.Identity, colorHex, previewLines, MaxPreviewLinesScan);
                    if (p2d.Closed && !hasBulge &&
                        SmartMultiPlotEngine.IsOrthogonalAxisAlignedRectangle(verts, 0.5) &&
                        frames.Count < EngineeringPreviewLimits.MaxScanEntities &&
                        TryGetExtents(ent, out Extents3d ext))
                    {
                        frames.Add(new SmartRawFrame(handle, "POLYLINE", layer, ext.MinPoint.X, ext.MinPoint.Y, ext.MaxPoint.X, ext.MaxPoint.Y));
                    }
                }
            }
            else if (ent is BlockReference br)
            {
                if (frames.Count < EngineeringPreviewLimits.MaxScanEntities && TryGetExtents(ent, out Extents3d ext))
                    frames.Add(new SmartRawFrame(handle, "INSERT", layer, ext.MinPoint.X, ext.MinPoint.Y, ext.MaxPoint.X, ext.MaxPoint.Y));

                ExtractBlockPreviewGeometry(br, tr, layerColorCache, colorHex, previewLines, previewCircles);
            }
            else if (ent is Line ln)
            {
                if (previewLines.Count < MaxPreviewLinesScan)
                    previewLines.Add(new SmartPreviewLine(ln.StartPoint.X, ln.StartPoint.Y, ln.EndPoint.X, ln.EndPoint.Y, colorHex));
                if (segs.Count < EngineeringPreviewLimits.MaxRawSegments)
                {
                    double dx = ln.EndPoint.X - ln.StartPoint.X, dy = ln.EndPoint.Y - ln.StartPoint.Y;
                    if (dx * dx + dy * dy >= 100.0)
                        segs.Add(new SmartRawSegment(handle, layer, ln.StartPoint.X, ln.StartPoint.Y, ln.EndPoint.X, ln.EndPoint.Y));
                }
            }
            else if (ent is Circle cir)
            {
                if (previewCircles.Count < MaxPreviewCirclesScan && cir.Radius > 0)
                    previewCircles.Add(new SmartPreviewCircle(cir.Center.X, cir.Center.Y, cir.Radius, colorHex));
            }
            else if (ent is Arc arc)
            {
                AppendArcPreview(arc, Matrix3d.Identity, colorHex, previewLines, MaxPreviewLinesScan);
            }
            else if (ent is Curve curve && (ent is Ellipse || ent is Spline))
            {
                AppendCurvePreview(curve, Matrix3d.Identity, colorHex, previewLines, MaxPreviewLinesScan);
            }
            else if (ent is DBText txt)
            {
                if (texts.Count < EngineeringPreviewLimits.MaxRawTexts)
                    texts.Add(new SmartPlotTextItem(txt.TextString ?? "", txt.Position.X, txt.Position.Y));
                AppendTextProxyPreview(ent, colorHex, previewLines, MaxPreviewLinesScan);
            }
            else if (ent is MText mtxt)
            {
                if (texts.Count < EngineeringPreviewLimits.MaxRawTexts)
                    texts.Add(new SmartPlotTextItem(mtxt.Text ?? "", mtxt.Location.X, mtxt.Location.Y));
                AppendTextProxyPreview(ent, colorHex, previewLines, MaxPreviewLinesScan);
            }
        }
        tr.Commit();
        return new SmartDrawingSnapshot(frames, segs, texts, previewLines, previewCircles);
    }

    private static void ExtractBlockPreviewGeometry(
        BlockReference br,
        Transaction tr,
        Dictionary<ObjectId, string> layerColorCache,
        string parentColorHex,
        List<SmartPreviewLine> previewLines,
        List<SmartPreviewCircle> previewCircles)
    {
        if (previewLines.Count >= MaxPreviewLinesScan && previewCircles.Count >= MaxPreviewCirclesScan)
            return;
        try
        {
            if (br.BlockTableRecord.IsNull) return;
            if (tr.GetObject(br.BlockTableRecord, OpenMode.ForRead) is not BlockTableRecord btr) return;
            Matrix3d xf = br.BlockTransform;
            int localLines = 0;
            int localCircles = 0;

            foreach (ObjectId subId in btr)
            {
                if (localLines >= MaxSubLinesPerBlock && localCircles >= MaxSubCirclesPerBlock) break;
                if (tr.GetObject(subId, OpenMode.ForRead) is not Entity sub || !sub.Visible) continue;
                if (sub is BlockReference) continue;

                string subColor = ResolveEntityColorHex(sub, tr, layerColorCache, parentColorHex);
                if (sub is Line ln && localLines < MaxSubLinesPerBlock && previewLines.Count < MaxPreviewLinesScan)
                {
                    Point3d a = ln.StartPoint.TransformBy(xf);
                    Point3d b = ln.EndPoint.TransformBy(xf);
                    previewLines.Add(new SmartPreviewLine(a.X, a.Y, b.X, b.Y, subColor));
                    localLines++;
                }
                else if (sub is Polyline pl && localLines < MaxSubLinesPerBlock && pl.NumberOfVertices >= 2)
                {
                    int before = previewLines.Count;
                    var verts = new List<(double X, double Y)>(pl.NumberOfVertices);
                    for (int i = 0; i < pl.NumberOfVertices; i++)
                    {
                        Point2d p2 = pl.GetPoint2dAt(i);
                        verts.Add((p2.X, p2.Y));
                    }
                    int cap = Math.Min(MaxPreviewLinesScan, previewLines.Count + (MaxSubLinesPerBlock - localLines));
                    AppendPolylinePreview(verts, pl.Closed, xf, subColor, previewLines, cap);
                    localLines += previewLines.Count - before;
                }
                else if (sub is Circle cir && localCircles < MaxSubCirclesPerBlock && previewCircles.Count < MaxPreviewCirclesScan && cir.Radius > 0)
                {
                    Point3d ctr = cir.Center.TransformBy(xf);
                    Point3d edge = new Point3d(cir.Center.X + cir.Radius, cir.Center.Y, cir.Center.Z).TransformBy(xf);
                    double r = ctr.DistanceTo(edge);
                    if (r > 0)
                    {
                        previewCircles.Add(new SmartPreviewCircle(ctr.X, ctr.Y, r, subColor));
                        localCircles++;
                    }
                }
                else if (sub is Arc arc && localLines < MaxSubLinesPerBlock)
                {
                    int before = previewLines.Count;
                    int cap = Math.Min(MaxPreviewLinesScan, previewLines.Count + (MaxSubLinesPerBlock - localLines));
                    AppendArcPreview(arc, xf, subColor, previewLines, cap);
                    localLines += previewLines.Count - before;
                }
            }
        }
        catch { }
    }

    private static void AppendPolylinePreview(
        List<(double X, double Y)> verts,
        bool closed,
        Matrix3d xf,
        string colorHex,
        List<SmartPreviewLine> dst,
        int maxCap)
    {
        if (verts.Count < 2 || dst.Count >= maxCap) return;
        int stride = verts.Count > 48 ? Math.Max(1, verts.Count / 36) : 1;
        Point3d TransformPt(double x, double y) => xf == Matrix3d.Identity
            ? new Point3d(x, y, 0)
            : new Point3d(x, y, 0).TransformBy(xf);

        Point3d prev = TransformPt(verts[0].X, verts[0].Y);
        Point3d first = prev;
        for (int i = stride; i < verts.Count; i += stride)
        {
            if (dst.Count >= maxCap) return;
            Point3d cur = TransformPt(verts[i].X, verts[i].Y);
            dst.Add(new SmartPreviewLine(prev.X, prev.Y, cur.X, cur.Y, colorHex));
            prev = cur;
        }
        if (verts.Count > 1 && (verts.Count - 1) % stride != 0 && dst.Count < maxCap)
        {
            Point3d last = TransformPt(verts[verts.Count - 1].X, verts[verts.Count - 1].Y);
            dst.Add(new SmartPreviewLine(prev.X, prev.Y, last.X, last.Y, colorHex));
            prev = last;
        }
        if (closed && dst.Count < maxCap)
            dst.Add(new SmartPreviewLine(prev.X, prev.Y, first.X, first.Y, colorHex));
    }

    private static void AppendArcPreview(Arc arc, Matrix3d xf, string colorHex, List<SmartPreviewLine> dst, int maxCap)
    {
        if (dst.Count >= maxCap || arc.Radius <= 0) return;
        try
        {
            double a0 = arc.StartAngle;
            double a1 = arc.EndAngle;
            if (a1 <= a0) a1 += Math.PI * 2.0;
            const int steps = 6;
            double da = (a1 - a0) / steps;
            Point3d Eval(double ang)
            {
                var p = new Point3d(arc.Center.X + arc.Radius * Math.Cos(ang), arc.Center.Y + arc.Radius * Math.Sin(ang), arc.Center.Z);
                return xf == Matrix3d.Identity ? p : p.TransformBy(xf);
            }
            Point3d prev = Eval(a0);
            for (int i = 1; i <= steps && dst.Count < maxCap; i++)
            {
                Point3d cur = Eval(a0 + da * i);
                dst.Add(new SmartPreviewLine(prev.X, prev.Y, cur.X, cur.Y, colorHex));
                prev = cur;
            }
        }
        catch { }
    }

    private static void AppendCurvePreview(Curve curve, Matrix3d xf, string colorHex, List<SmartPreviewLine> dst, int maxCap)
    {
        if (dst.Count >= maxCap) return;
        try
        {
            double p0 = curve.StartParam;
            double p1 = curve.EndParam;
            if (p1 <= p0) return;
            const int steps = 6;
            double dp = (p1 - p0) / steps;
            Point3d prev = curve.GetPointAtParameter(p0);
            if (xf != Matrix3d.Identity) prev = prev.TransformBy(xf);
            for (int i = 1; i <= steps && dst.Count < maxCap; i++)
            {
                Point3d cur = curve.GetPointAtParameter(p0 + dp * i);
                if (xf != Matrix3d.Identity) cur = cur.TransformBy(xf);
                dst.Add(new SmartPreviewLine(prev.X, prev.Y, cur.X, cur.Y, colorHex));
                prev = cur;
            }
        }
        catch { }
    }

    private static void AppendTextProxyPreview(Entity ent, string colorHex, List<SmartPreviewLine> dst, int maxCap)
    {
        if (dst.Count >= maxCap) return;
        if (!TryGetExtents(ent, out Extents3d ext)) return;
        double w = ext.MaxPoint.X - ext.MinPoint.X;
        double h = ext.MaxPoint.Y - ext.MinPoint.Y;
        if (w <= 0.1 || h <= 0.05) return;
        double midY = 0.5 * (ext.MinPoint.Y + ext.MaxPoint.Y);
        dst.Add(new SmartPreviewLine(ext.MinPoint.X, midY, ext.MaxPoint.X, midY, colorHex));
    }

    private static string ResolveEntityColorHex(
        Entity ent,
        Transaction tr,
        Dictionary<ObjectId, string> layerColorCache,
        string? parentBlockColorHex)
    {
        try
        {
            int aci = ent.ColorIndex;
            if (aci == 0 && !string.IsNullOrWhiteSpace(parentBlockColorHex))
                return parentBlockColorHex!;
            if (aci == 256)
            {
                ObjectId lid = ent.LayerId;
                if (!lid.IsNull)
                {
                    if (layerColorCache.TryGetValue(lid, out string? cached))
                        return cached;
                    if (tr.GetObject(lid, OpenMode.ForRead) is LayerTableRecord ltr)
                    {
                        string resolved = CadColorToHex(ltr.Color);
                        layerColorCache[lid] = resolved;
                        return resolved;
                    }
                }
                return "#111827";
            }
            return CadColorToHex(ent.Color);
        }
        catch
        {
            return "#111827";
        }
    }

    private static string CadColorToHex(ZwSoft.ZwCAD.Colors.Color color)
    {
        if (color.IsByAci)
        {
            switch (color.ColorIndex)
            {
                case 1: return "#DC2626";
                case 2: return "#B45309";
                case 3: return "#15803D";
                case 4: return "#0E7490";
                case 5: return "#2563EB";
                case 6: return "#A21CAF";
                case 7: return "#111827";
                case 8: return "#4B5563";
                case 9: return "#6B7280";
            }
        }
        System.Drawing.Color rgb = color.ColorValue;
        return EngineeringPreviewBuilder.NormalizeColorForWhitePaper($"#{rgb.R:X2}{rgb.G:X2}{rgb.B:X2}");
    }

    private static bool TryGetExtents(Entity ent, out Extents3d ext)
    {
        try
        {
            ext = ent.GeometricExtents;
            return true;
        }
        catch
        {
            ext = default;
            return false;
        }
    }

    private static IReadOnlyList<SmartMediaInfo> LoadMediaInfoOnce(Database db, PlotSettingsValidator psv, string deviceName)
    {
        var result = new List<SmartMediaInfo>();
        using var ps = new PlotSettings(true);
        try
        {
            if (!string.IsNullOrWhiteSpace(deviceName))
            {
                psv.SetPlotConfigurationName(ps, deviceName, null);
                psv.RefreshLists(ps);
            }
        }
        catch { }

        var names = psv.GetCanonicalMediaNameList(ps).Cast<string>().ToList();
        if (names.Count == 0 && !string.IsNullOrWhiteSpace(deviceName))
        {
            try
            {
                psv.SetPlotConfigurationName(ps, deviceName, "ISO_full_bleed_A3_(420.00_x_297.00_MM)");
                psv.RefreshLists(ps);
                names = psv.GetCanonicalMediaNameList(ps).Cast<string>().ToList();
            }
            catch { }
        }

        foreach (string name in names)
        {
            Match m = Regex.Match(name, @"(\d+(?:\.\d+)?)\s*[xX_]\s*(\d+(?:\.\d+)?)");
            if (m.Success &&
                double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double w) &&
                double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double h))
            {
                result.Add(new SmartMediaInfo(name, w, h));
            }
            else
            {
                result.Add(new SmartMediaInfo(name, 420.0, 297.0));
            }
        }
        return result;
    }

    private static int ClearPreviewEntities(Document doc)
    {
        int removed = 0;
        using (doc.LockDocument())
        {
            Database db = doc.Database;
            using var tr = db.TransactionManager.StartTransaction();
            var ms = (BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForRead);
            foreach (ObjectId id in ms)
            {
                if (tr.GetObject(id, OpenMode.ForRead) is Entity ent &&
                    string.Equals(ent.Layer, SmartMultiPlotEngine.PreviewLayerName, StringComparison.OrdinalIgnoreCase))
                {
                    ent.UpgradeOpen();
                    ent.Erase();
                    removed++;
                }
            }
            tr.Commit();
        }
        doc.Editor.Regen();
        return removed;
    }

    private static Extents2d ConvertWcsToDcsWindow(double minX, double minY, double maxX, double maxY, Editor ed)
    {
        try
        {
            using ViewTableRecord view = ed.GetCurrentView();
            Point3d target = view.Target;
            Vector3d dir = view.ViewDirection;
            double twist = view.ViewTwist;

            if (Math.Abs(dir.X) < 1e-6 && Math.Abs(dir.Y) < 1e-6 && Math.Abs(twist) < 1e-6)
            {
                return new Extents2d(
                    minX - target.X,
                    minY - target.Y,
                    maxX - target.X,
                    maxY - target.Y);
            }

            Matrix3d xf = Matrix3d.Rotation(twist, Vector3d.ZAxis, Point3d.Origin)
                        * Matrix3d.WorldToPlane(dir)
                        * Matrix3d.Displacement(Point3d.Origin - target);
            var corners = new[]
            {
                new Point3d(minX, minY, 0).TransformBy(xf),
                new Point3d(maxX, minY, 0).TransformBy(xf),
                new Point3d(maxX, maxY, 0).TransformBy(xf),
                new Point3d(minX, maxY, 0).TransformBy(xf),
            };
            double dMinX = corners.Min(p => p.X);
            double dMinY = corners.Min(p => p.Y);
            double dMaxX = corners.Max(p => p.X);
            double dMaxY = corners.Max(p => p.Y);
            return new Extents2d(dMinX, dMinY, dMaxX, dMaxY);
        }
        catch
        {
            return new Extents2d(minX, minY, maxX, maxY);
        }
    }

    private static string ResolveStyleSheet(PlotSettingsValidator psv, string? requested)
    {
        try
        {
            var available = psv.GetPlotStyleSheetList().Cast<string>().ToList();
            if (!string.IsNullOrWhiteSpace(requested))
            {
                string? exact = available.FirstOrDefault(s => string.Equals(s, requested!.Trim(), StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(exact)) return exact!;
                if (requested!.IndexOf("mono", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    string? mono = available.FirstOrDefault(s => s.IndexOf("mono", StringComparison.OrdinalIgnoreCase) >= 0);
                    if (!string.IsNullOrEmpty(mono)) return mono!;
                }
            }
            string? zw = available.FirstOrDefault(s => string.Equals(s, "zwcad.ctb", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s, "acad.ctb", StringComparison.OrdinalIgnoreCase));
            return zw ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static short? TryGetSysVarShort(string name)
    {
        try
        {
            object? val = Application.GetSystemVariable(name);
            return val == null ? (short?)null : Convert.ToInt16(val, CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }

    private static void TrySetSysVar(string name, object value)
    {
        try { Application.SetSystemVariable(name, value); } catch { }
    }

    private static void WriteDiagLog(string message)
    {
        try
        {
            string logPath = Path.Combine(Path.GetTempPath(), "ppiep_smartplot_diag.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}\r\n");
        }
        catch { }
    }

    private static SmartPlotExecutionResult ExecuteSmartPlot(
        Document doc,
        PlotSettingsValidator _,
        SmartMultiPlotPlan plan,
        string targetPdfPath,
        bool mergePdf,
        bool writeManifest,
        Editor ed,
        Action<int, int, string>? onProgress = null)
    {
        var receipts = new List<SmartPlotReceipt>(plan.Jobs.Count);
        string stageDir = Path.Combine(Path.GetTempPath(), "ppiep_smartplot_" + Guid.NewGuid().ToString("N"));
        short? bgPlotOld = TryGetSysVarShort("BACKGROUNDPLOT");
        short? plotStampOld = TryGetSysVarShort("PLOTSTAMP");

        try
        {
            if (doc == null || doc.Database == null)
                return new SmartPlotExecutionResult(receipts, null, "활성 CAD 도면을 찾을 수 없습니다.");
            if (PlotFactory.ProcessPlotState != ProcessPlotState.NotPlotting)
                return new SmartPlotExecutionResult(receipts, null, "다른 출력 작업이 진행 중입니다. 완료 후 다시 시도하세요.");

            PlotSettingsValidator psv = PlotSettingsValidator.Current;
            Database db = doc.Database;
            var okPdfs = new List<string>();
            Directory.CreateDirectory(stageDir);

            using var docLock = doc.LockDocument();
            ObjectId modelLayoutId;
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var ms = (BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForRead);
                modelLayoutId = ms.LayoutId;
                tr.Commit();
            }

            TrySetSysVar("BACKGROUNDPLOT", (short)0);
            TrySetSysVar("PLOTSTAMP", (short)0);

            int totalJobs = plan.Jobs.Count;
            int totalSteps = totalJobs + 1;
            int completed = 0;
            foreach (SmartPlotSheetJob job in plan.Jobs)
            {
                onProgress?.Invoke(completed, totalSteps, $"도면 PDF 출력 중... ({completed + 1}/{totalJobs}장)");
                string sheetPdfPath = Path.Combine(stageDir, $"sheet_{job.Index:D3}.pdf");
                try
                {
                    if (File.Exists(sheetPdfPath)) File.Delete(sheetPdfPath);

                    using var ps = new PlotSettings(true);
                    using (var tr = db.TransactionManager.StartTransaction())
                    {
                        var lo = (Layout)tr.GetObject(modelLayoutId, OpenMode.ForRead);
                        ps.CopyFrom(lo);
                        tr.Commit();
                    }

                    psv.SetPlotConfigurationName(ps, job.DeviceName, job.MediaName);
                    psv.RefreshLists(ps);

                    string resolvedCtb = ResolveStyleSheet(psv, job.StyleSheet);
                    if (!string.IsNullOrWhiteSpace(resolvedCtb))
                    {
                        try { psv.SetCurrentStyleSheet(ps, resolvedCtb); } catch { }
                    }

                    psv.SetPlotPaperUnits(ps, Db.PlotPaperUnit.Millimeters);
                    psv.SetPlotType(ps, Db.PlotType.Window);
                    psv.SetPlotWindowArea(ps, ConvertWcsToDcsWindow(job.MinX, job.MinY, job.MaxX, job.MaxY, ed));
                    psv.SetPlotCentered(ps, job.CenterPlot);
                    psv.SetPlotRotation(ps, job.Rotate90 ? Db.PlotRotation.Degrees090 : Db.PlotRotation.Degrees000);
                    psv.SetUseStandardScale(ps, false);
                    psv.SetCustomPrintScale(ps, new Db.CustomScale(1.0, job.ScaleDenominator));

                    using var pi = new PlotInfo { Layout = modelLayoutId, OverrideSettings = ps };
                    using var piv = new PlotInfoValidator { MediaMatchingPolicy = MatchingPolicy.MatchEnabled };
                    piv.Validate(pi);

                    using var ppd = new PlotProgressDialog(false, 1, true);
                    ppd.IsVisible = false;
                    using (var pe = PlotFactory.CreatePublishEngine())
                    {
                        pe.BeginPlot(ppd, null);
                        pe.BeginDocument(pi, Path.GetFileNameWithoutExtension(sheetPdfPath), null, 1, true, sheetPdfPath);
                        using var ppi = new PlotPageInfo();
                        pe.BeginPage(ppi, pi, true, null);
                        pe.BeginGenerateGraphics(null);
                        pe.EndGenerateGraphics(null);
                        pe.EndPage(null);
                        pe.EndDocument(null);
                        pe.EndPlot(null);
                    }

                    byte[] bytes = File.ReadAllBytes(sheetPdfPath);
                    SmartPlotReceipt rec = SmartMultiPlotEngine.VerifyFileReceipt(job.SheetId, job.AttemptId, sheetPdfPath, bytes);
                    receipts.Add(rec);
                    if (rec.Status == "FILE_VERIFIED") okPdfs.Add(sheetPdfPath);
                    completed++;
                    onProgress?.Invoke(completed, totalSteps, $"시트 {completed}/{totalJobs}장 완료");
                }
                catch (System.Exception ex)
                {
                    WriteDiagLog($"Sheet #{job.Index} ({job.DeviceName} / {job.MediaName}) FAILED: {ex}");
                    receipts.Add(new SmartPlotReceipt(job.SheetId, job.AttemptId, "EXECUTE", "FILE_FAILED", sheetPdfPath, null, ex.Message));
                    completed++;
                }
            }

            if (okPdfs.Count == 0)
            {
                string err = receipts.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.Detail))?.Detail
                    ?? "출력된 PDF 시트가 없습니다.";
                return new SmartPlotExecutionResult(receipts, null, err);
            }

            onProgress?.Invoke(totalJobs, totalSteps, $"PDF 병합 저장 중... ({okPdfs.Count}장)");
            string finalPdfPath;
            if (mergePdf || okPdfs.Count == 1)
            {
                finalPdfPath = SmartMultiPlotEngine.AssembleFinalPdf(okPdfs, targetPdfPath);
                ed.WriteMessage($"\n[PPMULTIPLOT] PDF 저장 완료({okPdfs.Count}장): {finalPdfPath}\n");
            }
            else
            {
                string outDir = Path.GetDirectoryName(targetPdfPath) ?? ".";
                Directory.CreateDirectory(outDir);
                string stem = Path.GetFileNameWithoutExtension(targetPdfPath);
                finalPdfPath = targetPdfPath;
                for (int i = 0; i < okPdfs.Count; i++)
                {
                    string singleOut = Path.Combine(outDir, $"{stem}_{i + 1:D3}.pdf");
                    File.Copy(okPdfs[i], singleOut, overwrite: true);
                    if (i == 0) finalPdfPath = singleOut;
                }
                ed.WriteMessage($"\n[PPMULTIPLOT] 개별 PDF {okPdfs.Count}장 저장 완료: {outDir}\n");
            }
            onProgress?.Invoke(totalSteps, totalSteps, $"PDF 저장 완료 ({okPdfs.Count}장)");

            if (writeManifest && plan.Jobs.Count > 0)
            {
                string outDir = Path.GetDirectoryName(targetPdfPath) ?? ".";
                string csvPath = Path.Combine(outDir, $"SMARTPLOT_MANIFEST_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
                SmartMultiPlotEngine.WriteManifestCsv(csvPath, plan, receipts, allowOverwrite: true);
                ed.WriteMessage($"\n[PPMULTIPLOT] 매니페스트 저장: {csvPath}");
            }

            return new SmartPlotExecutionResult(receipts, finalPdfPath, null);
        }
        catch (System.Exception ex)
        {
            WriteDiagLog($"ExecuteSmartPlot TOP-LEVEL FAILED: {ex}");
            return new SmartPlotExecutionResult(receipts, null, ex.Message);
        }
        finally
        {
            if (bgPlotOld.HasValue) TrySetSysVar("BACKGROUNDPLOT", bgPlotOld.Value);
            if (plotStampOld.HasValue) TrySetSysVar("PLOTSTAMP", plotStampOld.Value);
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }
        }
    }

    private static (SmartPdfMergerKind Kind, string Exe)? FindPdfMerger()
    {
        var candidates = new (SmartPdfMergerKind Kind, string[] Paths)[]
        {
            (SmartPdfMergerKind.Ghostscript, new[] { "gswin64c.exe", "gswin32c.exe", "gs" }),
            (SmartPdfMergerKind.Pdftk, new[] { "pdftk.exe", "pdftk", @"C:\Program Files (x86)\PDFtk Server\bin\pdftk.exe" }),
            (SmartPdfMergerKind.Qpdf, new[] { "qpdf.exe", "qpdf", @"C:\Program Files\qpdf\bin\qpdf.exe" }),
        };

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        string[] dirs = pathEnv.Split(new[] { Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries);

        foreach (var (kind, names) in candidates)
        {
            foreach (string name in names)
            {
                if (File.Exists(name)) return (kind, name);
                foreach (string d in dirs)
                {
                    string full = Path.Combine(d, name);
                    if (File.Exists(full)) return (kind, full);
                }
            }
        }
        return null;
    }
}
