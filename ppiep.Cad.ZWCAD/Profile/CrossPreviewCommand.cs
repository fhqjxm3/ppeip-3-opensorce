using System;
using System.Collections.Generic;
using System.IO;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.EditorInput;
using ZwSoft.ZwCAD.Geometry;
using ZwSoft.ZwCAD.GraphicsInterface;
using ZwSoft.ZwCAD.GraphicsSystem;
using ZwSoft.ZwCAD.Runtime;
using ppiep.Core;
using ppiep.Gui;

[assembly: CommandClass(typeof(ppiep.Cad.ZWCAD.CrossPreviewCommand))]

namespace ppiep.Cad.ZWCAD;

public class CrossPreviewCommand
{
    private static CrossPreviewWindow? _activeWindow;
    private static readonly List<Entity> ActiveTransients = new();

    [CommandMethod("PPCROSSPREVIEW")]
    public void Run() => CommandGuard.Run(RunCore, CommandDispatch.ReportError);

    private void RunCore()
    {
        if (CadModelessBridge.TryActivateExisting(ref _activeWindow))
            return;

        string path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ppiep", "catalog.json");
        var window = new CrossPreviewWindow(path);

        window.RenderToCad = segments =>
        {
            var activeDoc = Application.DocumentManager.MdiActiveDocument;
            if (activeDoc == null) return;
            try
            {
                using (activeDoc.LockDocument())
                {
                    var manager = TransientManager.CurrentTransientManager;
                    ClearTransientsCore();
                    foreach (var s in segments)
                    {
                        var line = new Line(new Point3d(s.X1, s.Y1, 0), new Point3d(s.X2, s.Y2, 0));
                        line.SetDatabaseDefaults(activeDoc.Database);
                        line.ColorIndex = s.Label == "ground" ? 3
                            : s.Label.StartsWith("dim", StringComparison.OrdinalIgnoreCase) ? 2
                            : s.Label.StartsWith("center", StringComparison.OrdinalIgnoreCase) ? 9
                            : s.Label.IndexOf("inner", StringComparison.OrdinalIgnoreCase) >= 0
                                || s.Label.IndexOf("haunch", StringComparison.OrdinalIgnoreCase) >= 0
                                || s.Label.IndexOf("bench", StringComparison.OrdinalIgnoreCase) >= 0 ? 7 : 4;
                        manager.AddTransient(line, TransientDrawingMode.DirectShortTerm, 128, new IntegerCollection());
                        ActiveTransients.Add(line);
                    }
                }
            }
            catch (System.Exception ex)
            {
                activeDoc.Editor.WriteMessage("\n빠이프: CAD 미리보기 UNSUPPORTED(O12): " + ex.Message + " — 창 렌더만 사용\n");
            }
        };
        window.ClearCad = ClearTransients;
        window.RequestInsertToCad = (spec, result, metrics, completed) =>
            CadModelessBridge.DispatchPick(window, doc => InsertReference(doc, spec, result, metrics, completed));

        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;
            ClearTransients();
            var activeDoc = Application.DocumentManager.MdiActiveDocument;
            if (window.SavedSpecSummary != null)
                activeDoc?.Editor.WriteMessage("\n빠이프: 단면 규격 저장 완료 — " + window.SavedSpecSummary + " · 미리보기와 독립\n");
            else
                activeDoc?.Editor.WriteMessage("\n빠이프: 단면 규격 미리보기만 열었습니다 · 도면 변경 없음 · 저장 없음\n");
        };

        _activeWindow = window;
        WindowHost.ShowModeless(window);
    }

    private static void ClearTransients()
    {
        try
        {
            var activeDoc = Application.DocumentManager.MdiActiveDocument;
            if (activeDoc != null)
            {
                using (activeDoc.LockDocument())
                {
                    ClearTransientsCore();
                }
            }
            else
            {
                ClearTransientsCore();
            }
        }
        catch {  }
    }

    private static void ClearTransientsCore()
    {
        if (ActiveTransients.Count == 0) return;
        try
        {
            var manager = TransientManager.CurrentTransientManager;
            foreach (var t in ActiveTransients)
            {
                manager.EraseTransient(t, new IntegerCollection());
                t.Dispose();
            }
        }
        catch {  }
        ActiveTransients.Clear();
    }

    private static void InsertReference(Document doc, CatalogSpec spec, CrossPreviewResult result,
        CrossSectionEngineeringMetrics metrics, Action<string> completed)
    {
        try
        {
            var prompt = new PromptPointOptions("\n참고 단면 삽입 기준점을 지정하세요: ");
            PromptPointResult picked = doc.Editor.GetPoint(prompt);
            if (picked.Status != PromptStatus.OK)
            {
                completed("참고 단면 삽입을 취소했습니다.");
                return;
            }

            using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
            {
                LayerTable layers = (LayerTable)tr.GetObject(doc.Database.LayerTableId, OpenMode.ForRead);
                if (!layers.Has("PPIEP_XSEC_REF"))
                {
                    layers.UpgradeOpen();
                    var layer = new LayerTableRecord
                    {
                        Name = "PPIEP_XSEC_REF",
                        Color = ZwSoft.ZwCAD.Colors.Color.FromColorIndex(ZwSoft.ZwCAD.Colors.ColorMethod.ByAci, 4),
                    };
                    layers.Add(layer);
                    tr.AddNewlyCreatedDBObject(layer, true);
                }
                var modelSpace = (BlockTableRecord)tr.GetObject(
                    SymbolUtilityServices.GetBlockModelSpaceId(doc.Database), OpenMode.ForWrite);
                foreach (PreviewSegment segment in result.RenderPlan)
                {
                    var line = new Line(
                        new Point3d(picked.Value.X + segment.X1, picked.Value.Y + segment.Y1, picked.Value.Z),
                        new Point3d(picked.Value.X + segment.X2, picked.Value.Y + segment.Y2, picked.Value.Z));
                    line.SetDatabaseDefaults(doc.Database);
                    line.Layer = "PPIEP_XSEC_REF";
                    line.ColorIndex = ColorFor(segment.Label);
                    modelSpace.AppendEntity(line);
                    tr.AddNewlyCreatedDBObject(line, true);
                }

                double textHeight = Math.Max(1.5, Math.Max(1.0, result.RenderPlan.Count == 0 ? 1.0 :
                    result.RenderPlan.Max(s => Math.Max(Math.Abs(s.X1), Math.Abs(s.X2))) * 0.018));
                var specText = new DBText
                {
                    Position = new Point3d(picked.Value.X, picked.Value.Y - textHeight * 2.0, picked.Value.Z),
                    Height = textHeight,
                    TextString = CatalogStore.FormatOfficialSpecName(spec),
                };
                specText.SetDatabaseDefaults(doc.Database);
                specText.Layer = "PPIEP_XSEC_REF";
                specText.ColorIndex = 4;
                modelSpace.AppendEntity(specText);
                tr.AddNewlyCreatedDBObject(specText, true);

                var metricsText = new DBText
                {
                    Position = new Point3d(picked.Value.X, picked.Value.Y - textHeight * 3.5, picked.Value.Z),
                    Height = textHeight * 0.8,
                    TextString = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "A={0:0.000}m² Q(1%)={1:0.000}m³/s R={2:0.000}m 토피={3:0.00}m",
                        metrics.AreaM2, metrics.FullFlowM3s, metrics.HydraulicRadiusM, metrics.CoverDepthM),
                };
                metricsText.SetDatabaseDefaults(doc.Database);
                metricsText.Layer = "PPIEP_XSEC_REF";
                metricsText.ColorIndex = 2;
                modelSpace.AppendEntity(metricsText);
                tr.AddNewlyCreatedDBObject(metricsText, true);
                tr.Commit();
            }
            completed("참고 단면을 PPIEP_XSEC_REF 레이어에 삽입했습니다.");
        }
        catch (System.Exception ex)
        {
            completed("참고 단면을 삽입하지 못했습니다: " + ex.Message);
        }
    }

    private static short ColorFor(string label)
    {
        if (label == "ground") return 3;
        if (label.StartsWith("dim", StringComparison.OrdinalIgnoreCase)) return 2;
        if (label.StartsWith("center", StringComparison.OrdinalIgnoreCase)) return 9;
        if (label.IndexOf("inner", StringComparison.OrdinalIgnoreCase) >= 0
            || label.IndexOf("haunch", StringComparison.OrdinalIgnoreCase) >= 0
            || label.IndexOf("bench", StringComparison.OrdinalIgnoreCase) >= 0) return 7;
        return 4;
    }
}
