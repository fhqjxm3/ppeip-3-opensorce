using System;
using System.Collections.Generic;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.Geometry;
using ZwSoft.ZwCAD.GraphicsInterface;
using ZwSoft.ZwCAD.Runtime;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ppiep.Core;
using ppiep.Gui;

[assembly: CommandClass(typeof(ppiep.Cad.ZWCAD.ProbeCommand))]

namespace ppiep.Cad.ZWCAD;

public class ProbeCommand
{
    private static DiagnosticsWindow? _activeDiagWindow;
    private static BundleWindow? _activeBundleWindow;
    private static readonly List<Entity> _issueTransients = new();

    private static void ShowDiagnosticsModeless()
    {
        if (CadModelessBridge.TryActivateExisting(ref _activeDiagWindow))
            return;

        var window = new DiagnosticsWindow();
        window.RequestScanDrawing = () =>
        {
            var doc = ZwApp.DocumentManager.MdiActiveDocument;
            return DrawingDataExtractor.ExtractHydraulicNetworkAuto(doc);
        };
        window.RequestPickDrawing = onPicked => CadModelessBridge.DispatchPick(window, doc =>
            onPicked(DrawingDataExtractor.PickHydraulicNetwork(doc, doc.Editor)));
        window.RequestZoomToIssue = (x, y, label) => CadModelessBridge.Dispatch(doc => ZoomAndPulseMarker(doc, x, y, label));
        window.RequestMarkIssues = items => CadModelessBridge.Dispatch(doc => DrawIssueTransients(doc, items));
        window.RequestClearMarkers = () => CadModelessBridge.Dispatch(doc => ClearIssueTransients(doc));
        window.Closed += (_, _) =>
        {
            ClearIssueTransients(ZwApp.DocumentManager.MdiActiveDocument);
            if (ReferenceEquals(_activeDiagWindow, window)) _activeDiagWindow = null;
        };
        _activeDiagWindow = window;
        WindowHost.ShowModeless(window);
    }

    [CommandMethod("PPDIAG")]
    public void Diagnose() => CommandGuard.Run(ShowDiagnosticsModeless, CommandDispatch.ReportError);

    [CommandMethod("PPBUNDLE")]
    public void Bundle() => CommandGuard.Run(() =>
    {
        if (CadModelessBridge.TryActivateExisting(ref _activeBundleWindow))
            return;

        LicenseUi.RunEntitled(() => new BundleWindow(), w =>
        {
            if (w is BundleWindow bw)
            {
                bw.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_activeBundleWindow, bw)) _activeBundleWindow = null;
                };
                _activeBundleWindow = bw;
            }
            WindowHost.ShowModeless(w);
        });
    }, CommandDispatch.ReportError);

    [CommandMethod("PPSTATION")]
    public void Station() => CommandGuard.Run(
        () => LicenseUi.RunEntitled(() => new StationWindow(), w => WindowHost.ShowModal(w)),
        CommandDispatch.ReportError);

    [CommandMethod("PPPROBE")]
    public void Probe() => CommandGuard.Run(ShowDiagnosticsModeless, CommandDispatch.ReportError);

    private static void ZoomAndPulseMarker(Document doc, double x, double y, string label)
    {
        if (doc == null || doc.Database == null) return;
        try
        {
            double radius = 2.0;
            using (ViewTableRecord view = doc.Editor.GetCurrentView())
            {
                radius = Math.Max(0.5, view.Height * 0.025);
                view.CenterPoint = new Point2d(x, y);
                view.Height = Math.Max(radius * 24.0, 20.0);
                doc.Editor.SetCurrentView(view);
            }
            DrawIssueTransients(doc, new[] { (x, y, "오류", string.IsNullOrWhiteSpace(label) ? "진단 위치" : label) });
        }
        catch {  }
    }

    private static void DrawIssueTransients(Document doc,
        IReadOnlyList<(double X, double Y, string Severity, string Label)> items)
    {
        if (doc?.Database == null || items == null) return;
        try
        {
            using (doc.LockDocument())
            {
                ClearIssueTransientsCore();
                var manager = TransientManager.CurrentTransientManager;
                foreach (var item in items)
                {
                    int color = item.Severity == "오류" ? 1 : item.Severity == "경고" ? 30 : 4;
                    double radius = 1.5;
                    var circle = new Circle(new Point3d(item.X, item.Y, 0), Vector3d.ZAxis, radius)
                    {
                        ColorIndex = color,
                    };
                    circle.SetDatabaseDefaults(doc.Database);
                    manager.AddTransient(circle, TransientDrawingMode.DirectShortTerm, 128, new IntegerCollection());
                    _issueTransients.Add(circle);

                    var label = new DBText
                    {
                        Position = new Point3d(item.X + radius * 1.4, item.Y + radius * 1.4, 0),
                        Height = 2.0,
                        TextString = string.IsNullOrWhiteSpace(item.Label) ? "진단" : item.Label,
                        ColorIndex = color,
                    };
                    label.SetDatabaseDefaults(doc.Database);
                    manager.AddTransient(label, TransientDrawingMode.DirectShortTerm, 128, new IntegerCollection());
                    _issueTransients.Add(label);
                }
            }
        }
        catch
        {
            try
            {
                using (doc.LockDocument()) ClearIssueTransientsCore();
            }
            catch { DisposeIssueTransients(); }
        }
    }

    private static void ClearIssueTransients(Document? doc)
    {
        try
        {
            if (doc?.Database != null)
            {
                using (doc.LockDocument()) ClearIssueTransientsCore();
            }
            else
            {
                foreach (Entity entity in _issueTransients)
                {
                    try { entity.Dispose(); } catch { }
                }
                _issueTransients.Clear();
            }
        }
        catch
        {
            DisposeIssueTransients();
        }
    }

    private static void ClearIssueTransientsCore()
    {
        if (_issueTransients.Count == 0) return;
        TransientManager manager = TransientManager.CurrentTransientManager;
        foreach (Entity entity in _issueTransients)
        {
            try { manager.EraseTransient(entity, new IntegerCollection()); } catch { }
            try { entity.Dispose(); } catch { }
        }
        _issueTransients.Clear();
    }

    private static void DisposeIssueTransients()
    {
        foreach (Entity entity in _issueTransients)
        {
            try { entity.Dispose(); } catch { }
        }
        _issueTransients.Clear();
    }
}
