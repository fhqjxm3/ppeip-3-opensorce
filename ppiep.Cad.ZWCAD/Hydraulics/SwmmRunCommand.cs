using System;
using System.Collections.Generic;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.EditorInput;
using ZwSoft.ZwCAD.Runtime;
using ppiep.Core;
using ppiep.Gui;

[assembly: CommandClass(typeof(ppiep.Cad.ZWCAD.SwmmRunCommand))]

namespace ppiep.Cad.ZWCAD;

public class SwmmRunCommand
{
    private static SwmmRunWindow? _activeWindow;

    private static readonly HashSet<string> OverlayLayers = new(StringComparer.OrdinalIgnoreCase)
    {
        SwmmCadOverlayBuilder.LayerFlood,
        SwmmCadOverlayBuilder.LayerSurcharge,
        SwmmCadOverlayBuilder.LayerNode,
        SwmmCadOverlayBuilder.LayerLink,
        SwmmCadOverlayBuilder.LayerLegend,
    };

    [CommandMethod("PPSWMM52")]
    public void Run() => CommandGuard.Run(RunCore, CommandDispatch.ReportError);

    private void RunCore()
    {
        if (CadModelessBridge.TryActivateExisting(ref _activeWindow))
            return;

        var window = CreateConfiguredWindow();
        _activeWindow = window;
        WindowHost.ShowModeless(window);
    }

        public static void OpenWithInput(string inpPath, bool autoRun = true, string? sourceNote = null)
    {
        if (string.IsNullOrWhiteSpace(inpPath)) return;

        if (CadModelessBridge.TryActivateExisting(ref _activeWindow) && _activeWindow != null)
        {
            var existing = _activeWindow;
            existing.Dispatcher.BeginInvoke(new Action(() =>
                existing.LoadInpAndOptionallyRun(inpPath, autoRun, sourceNote)));
            return;
        }

        var window = CreateConfiguredWindow();
        _activeWindow = window;
        WindowHost.ShowModeless(window);
        window.Dispatcher.BeginInvoke(new Action(() =>
            window.LoadInpAndOptionallyRun(inpPath, autoRun, sourceNote)));
    }

        public static void OpenWithCadNetwork(
        IReadOnlyList<CadHydraulicPolyline> lines,
        IReadOnlyList<CadHydraulicNodePoint> points,
        string sourceSummary)
    {
        if (lines == null || lines.Count == 0) return;

        if (CadModelessBridge.TryActivateExisting(ref _activeWindow) && _activeWindow != null)
        {
            var existing = _activeWindow;
            existing.Dispatcher.BeginInvoke(new Action(() =>
                existing.LoadCadNetworkAndRun(lines, points ?? Array.Empty<CadHydraulicNodePoint>(), sourceSummary)));
            return;
        }

        var window = CreateConfiguredWindow();
        _activeWindow = window;
        WindowHost.ShowModeless(window, keepOthersOpen: true);
        window.Dispatcher.BeginInvoke(new Action(() =>
            window.LoadCadNetworkAndRun(lines, points ?? Array.Empty<CadHydraulicNodePoint>(), sourceSummary)));
    }

    private static SwmmRunWindow CreateConfiguredWindow()
    {
        var window = new SwmmRunWindow();
        window.RequestAutoReadCadNetwork = onExtracted =>
        {
            CadModelessBridge.Dispatch(activeDoc =>
            {
                var extracted = DrawingDataExtractor.ExtractHydraulicNetworkAuto(activeDoc);
                onExtracted(extracted);
            });
        };
        window.RequestPickCadNetwork = onExtracted =>
        {
            CadModelessBridge.DispatchPick(window, activeDoc =>
            {
                var extracted = DrawingDataExtractor.PickHydraulicNetwork(activeDoc, activeDoc.Editor);
                onExtracted(extracted);
            });
        };
        window.RequestApplyOverlay = (overlay, onDone) =>
        {
            CadModelessBridge.Dispatch(activeDoc =>
            {
                try
                {
                    var counts = ApplyOverlay(activeDoc, overlay);
                    onDone((counts.Segments, counts.Circles, counts.Labels, null));
                }
                catch (System.Exception ex)
                {
                    activeDoc.Editor.WriteMessage(CadUserMessageFormatter.FormatError("수리해석", ex));
                    onDone((0, 0, 0, ex.Message));
                }
            });
        };
        window.RequestClearOverlay = onDone =>
        {
            CadModelessBridge.Dispatch(activeDoc =>
            {
                try
                {
                    int removed = ClearSwmmOverlay(activeDoc);
                    activeDoc.Editor.WriteMessage(
                        $"\n빠이프: 수리해석 오버레이 {removed}개 객체 정리 완료.\n");
                    onDone((removed, null));
                }
                catch (System.Exception ex)
                {
                    activeDoc.Editor.WriteMessage(CadUserMessageFormatter.FormatError("수리해석", ex));
                    onDone((0, ex.Message));
                }
            });
        };

        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;

            if (window.DrawCadApproved && window.OverlayPlan != null)
            {
                ShowcaseDrawingPlan overlay = window.OverlayPlan;
                CadModelessBridge.Dispatch(activeDoc =>
                {
                    try
                    {
                        ApplyOverlay(activeDoc, overlay);
                    }
                    catch (System.Exception ex)
                    {
                        activeDoc.Editor.WriteMessage(CadUserMessageFormatter.FormatError("수리해석", ex));
                    }
                });
            }
            else if (window.Receipt != "")
            {
                Application.DocumentManager.MdiActiveDocument?.Editor.WriteMessage(
                    "\n빠이프: 수리해석 실행 이력을 확인했습니다.\n");
            }
            else
            {
                Application.DocumentManager.MdiActiveDocument?.Editor.WriteMessage(
                    "\n빠이프: 수리해석 창을 닫았습니다.\n");
            }
        };
        return window;
    }

    private static (int Segments, int Circles, int Labels) ApplyOverlay(
        Document activeDoc,
        ShowcaseDrawingPlan overlay)
    {
        ClearSwmmOverlay(activeDoc);
        var (obstacles, segmentObstacles) = ExtractExistingTextObstacles(activeDoc);
        ShowcaseDrawingPlan placed = SwmmCadOverlayBuilder.ReflowAgainstObstacles(overlay, obstacles, segmentObstacles);
        var counts = EngineeringCrossSectionDrawer.Draw(activeDoc, placed);
        activeDoc.Editor.WriteMessage(
            $"\n빠이프: 수리해석 도면 표시 완료 — 관로 {counts.Segments} · 절점 {counts.Circles} · 라벨 {counts.Labels}.\n");
        return (counts.Segments, counts.Circles, counts.Labels);
    }

    private static (IReadOnlyList<TextObstacleBounds> Obstacles,
        IReadOnlyList<(double X1, double Y1, double X2, double Y2)> SegmentObstacles) ExtractExistingTextObstacles(Document activeDoc)
    {
        var obstacles = new List<TextObstacleBounds>();
        var segmentObstacles = new List<(double X1, double Y1, double X2, double Y2)>();
        if (activeDoc?.Database == null) return (obstacles, segmentObstacles);

        using (activeDoc.LockDocument())
        using (var tr = activeDoc.Database.TransactionManager.StartTransaction())
        {
            var blockTable = (BlockTable)tr.GetObject(activeDoc.Database.BlockTableId, OpenMode.ForRead);
            var modelSpace = (BlockTableRecord)tr.GetObject(
                blockTable[BlockTableRecord.ModelSpace], OpenMode.ForRead);

            foreach (ObjectId id in modelSpace)
            {
                if (tr.GetObject(id, OpenMode.ForRead) is not Entity ent
                    || ent.IsErased
                    || OverlayLayers.Contains(ent.Layer ?? ""))
                    continue;

                string text = ent switch
                {
                    DBText dbText => dbText.TextString,
                    MText mText => mText.Contents,
                    _ => "",
                };
                if (!string.IsNullOrWhiteSpace(text))
                {
                    AddExtents(ent);
                    continue;
                }

                switch (ent)
                {
                    case Line line:
                        AddSegment(line.StartPoint.X, line.StartPoint.Y, line.EndPoint.X, line.EndPoint.Y);
                        break;
                    case Polyline closedPolyline when closedPolyline.Closed:
                        AddExtents(closedPolyline);
                        break;
                    case Polyline openPolyline:
                        for (int i = 0; i + 1 < openPolyline.NumberOfVertices; i++)
                        {
                            var a = openPolyline.GetPoint3dAt(i);
                            var b = openPolyline.GetPoint3dAt(i + 1);
                            AddSegment(a.X, a.Y, b.X, b.Y);
                        }
                        break;
                    case Polyline2d closedPolyline2d when closedPolyline2d.Closed:
                        AddExtents(closedPolyline2d);
                        break;
                    case Polyline2d openPolyline2d:
                    {
                        var vertices = new List<(double X, double Y)>();
                        foreach (ObjectId vertexId in openPolyline2d)
                        {
                            if (tr.GetObject(vertexId, OpenMode.ForRead) is Vertex2d vertex)
                                vertices.Add((vertex.Position.X, vertex.Position.Y));
                        }
                        for (int i = 0; i + 1 < vertices.Count; i++)
                            AddSegment(vertices[i].X, vertices[i].Y, vertices[i + 1].X, vertices[i + 1].Y);
                        break;
                    }
                    case BlockReference:
                    case Hatch:
                    case Circle:
                        AddExtents(ent);
                        break;
                }

                void AddSegment(double x1, double y1, double x2, double y2)
                {
                    if (!IsFinite(x1) || !IsFinite(y1) || !IsFinite(x2) || !IsFinite(y2)) return;
                    segmentObstacles.Add((x1, y1, x2, y2));
                }

                void AddExtents(Entity obstacle)
                {
                    try
                    {
                        var ext = obstacle.GeometricExtents;
                        double minX = ext.MinPoint.X;
                        double minY = ext.MinPoint.Y;
                        double maxX = ext.MaxPoint.X;
                        double maxY = ext.MaxPoint.Y;
                        if (!IsFinite(minX) || !IsFinite(minY) || !IsFinite(maxX) || !IsFinite(maxY)
                            || maxX <= minX || maxY <= minY)
                            return;
                        obstacles.Add(new TextObstacleBounds(minX, minY, maxX, maxY));
                    }
                    catch
                    {
                    }
                }
            }

            tr.Commit();
        }
        return (obstacles, segmentObstacles);
    }

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    private static int ClearSwmmOverlay(Document doc)
    {
        if (doc?.Database == null) return 0;
        int removed = 0;
        using (doc.LockDocument())
        {
            var filter = new SelectionFilter(new[]
            {
                new TypedValue((int)DxfCode.LayerName, "PPIEP_SWMM_*")
            });
            IReadOnlyList<ObjectId> matchedIds = DrawingDataExtractor.SelectObjectIdsByNativeFilter(doc, filter);
            if (matchedIds.Count == 0) return 0;

            using var tr = doc.Database.TransactionManager.StartTransaction();
            foreach (ObjectId id in matchedIds)
            {
                if (tr.GetObject(id, OpenMode.ForRead) is Entity ent && !ent.IsErased && OverlayLayers.Contains(ent.Layer ?? ""))
                {
                    ent.UpgradeOpen();
                    ent.Erase();
                    removed++;
                }
            }
            tr.Commit();
        }
        return removed;
    }
}
