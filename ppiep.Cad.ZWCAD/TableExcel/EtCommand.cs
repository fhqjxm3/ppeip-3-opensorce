using System;
using System.Collections.Generic;
using System.IO;
using ppiep.Core;
using ppiep.Gui;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ZwEd = ZwSoft.ZwCAD.EditorInput;
using ZwRt = ZwSoft.ZwCAD.Runtime;

namespace ppiep.Cad.ZWCAD;

public sealed class EtCommand
{
    private static EtWindow? _activeWindow;

    [ZwRt.CommandMethod("PPEARTHWORKTABLE")]
    public void Run()
    {
        var doc = ZwApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        var ed = doc.Editor;
        try
        {
            if (CadModelessBridge.TryActivateExisting(ref _activeWindow))
                return;

            (IReadOnlyList<EtRow> rows, string sourceLabel) = ResolveInitialRows(doc);

            var baseReq = new EtRequest(rows, new[] { new EtParent("CUT", rows.Count) }, "RT1", "O1", "EARTHWORK_V1", rows[0].Unit, "", "xlsx", EtMode.Edit, "r1", "r1");
            var window = new EtWindow(baseReq, sourceLabel);
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;

                if (window.SavedPath != null)
                    ZwApp.DocumentManager.MdiActiveDocument?.Editor.WriteMessage("\n[토적표] Excel 저장 완료 · " + window.SavedPath + "\n");

                if (window.DrawCadTableRequested && window.ApprovedPlan != null && window.ApprovedPlan.Errors.Count == 0)
                {
                    EtResult approved = window.ApprovedPlan;
                    CadModelessBridge.Dispatch(activeDoc =>
                    {
                        var activeEd = activeDoc.Editor;
                        try
                        {
                            var ptOpt = new ZwEd.PromptPointOptions("\n[토적표] CAD 표 삽입점을 클릭하세요 (Enter=원점 0,0): ")
                            {
                                AllowNone = true
                            };
                            var ptRes = activeEd.GetPoint(ptOpt);
                            if (ptRes.Status == ZwEd.PromptStatus.Cancel) return;
                            double ox = ptRes.Status == ZwEd.PromptStatus.OK ? ptRes.Value.X : 0.0;
                            double oy = ptRes.Status == ZwEd.PromptStatus.OK ? ptRes.Value.Y : 0.0;

                            ShowcaseDrawingPlan tablePlan = EarthworkCadTableBuilder.Build(approved, ox, oy);
                            var (segs, circs, labs) = EngineeringCrossSectionDrawer.Draw(activeDoc, tablePlan);
                            activeEd.WriteMessage($"\n[토적표] CAD 토적표 작도 완료 — 선 {segs} · 문자 {labs}.\n");
                        }
                        catch (System.Exception cadEx)
                        {
                            activeEd.WriteMessage($"\n[토적표] CAD 토적표 작도 실패: {cadEx.Message}\n");
                        }
                    });
                }
            };

            _activeWindow = window;
            WindowHost.ShowModeless(window);
        }
        catch (System.Exception ex)
        {
            ed.WriteMessage(CadUserMessageFormatter.FormatError("토적표", ex));
        }
    }

    private static (IReadOnlyList<EtRow> Rows, string SourceLabel) ResolveInitialRows(ZwSoft.ZwCAD.ApplicationServices.Document doc)
    {
        string? recentCsv = RecentSourceStore.TryGetRecentEarthworkCsv(DrawingDataExtractor.GetDrawingDirectory(doc));
        if (recentCsv != null && !string.IsNullOrWhiteSpace(recentCsv))
        {
            try
            {
                IReadOnlyList<EtRow> parsed = RecentSourceStore.ParseEarthworkCsv(recentCsv);
                if (parsed.Count > 0)
                    return (parsed, $"[최근 CSV] {Path.GetFileName(recentCsv)} · {parsed.Count}행");
            }
            catch
            {
            }
        }

        IReadOnlyList<EtRow>? extracted = DrawingDataExtractor.TryExtractEarthworkFromDrawing(doc, out string summary);
        if (extracted != null && extracted.Count > 0)
            return (extracted, summary);

        IReadOnlyList<EtRow> fallbackRows = RecentSourceStore.BuildEarthworkRowsFromPolylineLengths(
            new[] { 20.0, 20.0, 20.0, 20.0 },
            RecentSourceStore.ResolveStandardTrenchAreaPerM(300));
        return (fallbackRows, "[기본 노선 예시(80m) — CSV/도면 미검출 · CSV 불러오기 가능]");
    }
}
