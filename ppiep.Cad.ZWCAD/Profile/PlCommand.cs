using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ppiep.Core;
using ppiep.Gui;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ZwRt = ZwSoft.ZwCAD.Runtime;

namespace ppiep.Cad.ZWCAD;

public sealed class PlCommand
{
    private static PlanPipeWindow? _activeWindow;

    [ZwRt.CommandMethod("PPPIPEPLAN", ZwRt.CommandFlags.UsePickSet)]
    public void Run()
    {
        var doc = ZwApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        var ed = doc.Editor;
        try
        {
            if (CadModelessBridge.TryActivateExisting(ref _activeWindow))
                return;

            IReadOnlyList<PlanPipeCenterline> extracted = DrawingDataExtractor.TryReadPickFirstPlanCenterlines(doc, ed, out string summary);
            bool samplePreview = extracted.Count == 0;
            IReadOnlyList<PlanPipeCenterline> initialLines = samplePreview
                ? PlanPipeDrawEngine.CreateSampleCenterlines()
                : extracted;
            IReadOnlyList<PlanPipeExistingMain> existingMains = samplePreview
                ? Array.Empty<PlanPipeExistingMain>()
                : DrawingDataExtractor.ScanExistingPlanPipeMains(doc);
            string initialLabel = samplePreview
                ? "[샘플 미리보기] 선을 먼저 선택한 뒤 실행하거나 좌측 [도면에서 선 선택…]을 누르세요"
                : summary;
            string drawingName = Path.GetFileNameWithoutExtension(doc.Name ?? string.Empty);

            string insunitsName = doc.Database.Insunits.ToString();
            ShowModelessWindow(initialLines, initialLabel, samplePreview, PlanPipeService.SanitarySewer, 500, existingMains, drawingName, insunitsName);
        }
        catch (System.Exception ex)
        {
            ed.WriteMessage(CadUserMessageFormatter.FormatError("평면관로", ex));
        }
    }

    private static void ShowModelessWindow(
        IReadOnlyList<PlanPipeCenterline> centerlines,
        string sourceLabel,
        bool samplePreview,
        PlanPipeService service,
        int diameterMm,
        IReadOnlyList<PlanPipeExistingMain> existingMains,
        string drawingName,
        string? insunitsName = null)
    {
        var window = new PlanPipeWindow(centerlines, sourceLabel, samplePreview, service, diameterMm, existingMains, drawingName, insunitsName);

        window.RequestPickCenterlines = onPicked =>
        {
            CadModelessBridge.DispatchPick(window, activeDoc =>
            {
                IReadOnlyList<PlanPipeCenterline> picked = DrawingDataExtractor.PickPlanCenterlines(
                    activeDoc, activeDoc.Editor, out string pickSummary);
                IReadOnlyList<PlanPipeExistingMain> mains = picked.Count > 0
                    ? DrawingDataExtractor.ScanExistingPlanPipeMains(activeDoc)
                    : Array.Empty<PlanPipeExistingMain>();
                onPicked((picked, pickSummary, mains));
            });
        };

        window.RequestDrawToCad = (planToDraw, drawCenter, replaceOld, onDone) =>
        {
            CadModelessBridge.Dispatch(activeDoc =>
            {
                var ed = activeDoc.Editor;
                try
                {
                    var (walls, capsCenter, flowArrows, manholes, labels, replaced, updatedMains) =
                        PlanPipeDrawer.Draw(activeDoc, planToDraw, drawCenter, replaceOld);
                    int tJuncCount = planToDraw.TJunctions?.Count ?? 0;
                    string repMsg = replaced > 0 ? $" · 기존교체 {replaced}" : string.Empty;
                    string mainMsg = updatedMains > 0 ? $" · 기작도 본관T분할 {updatedMains}" : string.Empty;
                    ed.WriteMessage(
                        $"\n[평면관로] 실도면 작도 완료 — {planToDraw.Style.KoreanName} {planToDraw.PipeMaterial} D{planToDraw.DiameterMm} · {planToDraw.Pipes.Count}노선 · 총 연장 {planToDraw.TotalLengthM:0.#}m · 벽체 {walls} · 마감/중심선 {capsCenter} · 화살표 {flowArrows} · T분기 {tJuncCount} · 맨홀 {manholes} · 라벨 {labels}{repMsg}{mainMsg} (원본 선 보존)");
                    onDone((walls, capsCenter, flowArrows, manholes, labels, replaced, updatedMains, null));
                }
                catch (System.Exception ex)
                {
                    ed.WriteMessage(CadUserMessageFormatter.FormatError("평면관로", ex));
                    onDone((0, 0, 0, 0, 0, 0, 0, ex.Message));
                }
            });
        };

        window.RequestScanDrawingQuantities = onScanned =>
        {
            CadModelessBridge.Dispatch(activeDoc =>
            {
                try
                {
                    IReadOnlyList<PlanPipeXDataMeta> items = DrawingDataExtractor.ScanDrawingPlanPipesWithMeta(activeDoc, out int frozen);
                    onScanned((items, frozen, null));
                }
                catch (System.Exception ex)
                {
                    activeDoc.Editor.WriteMessage(CadUserMessageFormatter.FormatError("관로수량스캔", ex));
                    onScanned((Array.Empty<PlanPipeXDataMeta>(), 0, ex.Message));
                }
            });
        };

        window.RequestInsertQtyTableToCad = (qtyTable, textHeight, onDone) =>
        {
            CadModelessBridge.DispatchPick(window, activeDoc =>
            {
                var ed = activeDoc.Editor;
                try
                {
                    if (!DrawingDataExtractor.TryPickPlacementPoint(ed, "관로 수량표", out double tx, out double ty))
                    {
                        ed.WriteMessage("\n[평면관로] 수량 집계표 배치 위치 선택이 취소되었습니다.");
                        onDone((0, 0, null));
                        return;
                    }

                    var (lines, texts) = PlanPipeDrawer.DrawQuantityTable(activeDoc, qtyTable, tx, ty, textHeight);
                    ed.WriteMessage(
                        $"\n[평면관로] 수량 집계표 작도 완료 — {qtyTable.Rows.Count}규격 · {qtyTable.TotalPipeCount}노선 · 총 연장 {qtyTable.GrandTotalLengthM:0.0}m · 맨홀 {qtyTable.GrandTotalManholes}개소 (선 {lines} · 문자 {texts})");
                    onDone((lines, texts, null));
                }
                catch (System.Exception ex)
                {
                    ed.WriteMessage(CadUserMessageFormatter.FormatError("관로수량표", ex));
                    onDone((0, 0, ex.Message));
                }
            });
        };

        window.RequestOpenSingleProfile = (drawRes, cl) =>
        {
            ProfileSheetData? sheet = BuildLinkedProfileSheet(drawRes, cl);
            if (sheet != null)
            {
                SglCommand.OpenWithLinkedProfile(
                    sheet,
                    $"[평면관로 직통 연계] {drawRes.Style.KoreanName} {drawRes.PipeMaterial} D{drawRes.DiameterMm} · {sheet.Stations.Count}측점");
            }
        };

        window.RequestOpenCrossSection = (drawRes, cl) =>
        {
            ProfileSheetData? sheet = BuildLinkedProfileSheet(drawRes, cl);
            if (sheet != null)
            {
                XscCommand.OpenWithLinkedProfile(
                    sheet,
                    $"[평면관로 직통 연계] {drawRes.Style.KoreanName} {drawRes.PipeMaterial} D{drawRes.DiameterMm} · {sheet.Stations.Count}측점");
            }
        };

        window.RequestOpenHydraulic = drawRes =>
        {
            IReadOnlyList<CadHydraulicPolyline> hydLines = BuildLinkedHydraulicPolylines(drawRes);
            if (hydLines.Count > 0)
            {
                SwmmRunCommand.OpenWithCadNetwork(
                    hydLines,
                    Array.Empty<CadHydraulicNodePoint>(),
                    $"[평면관로 직통 연계] {drawRes.Style.KoreanName} {drawRes.PipeMaterial} D{drawRes.DiameterMm} · {hydLines.Count}노선");
            }
        };

        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;
        };

        _activeWindow = window;
        WindowHost.ShowModeless(window);
    }

    private static ProfileSheetData? BuildLinkedProfileSheet(PlanPipeDrawResult drawRes, PlanPipeCenterline cl)
    {
        if (drawRes == null || cl == null) return null;
        PlanPipeGeometry? geom = drawRes.Pipes.FirstOrDefault(p =>
            string.Equals(p.SourceHandle, cl.Handle, StringComparison.OrdinalIgnoreCase))
            ?? drawRes.Pipes.FirstOrDefault();

        IReadOnlyList<(double X, double Y)> sourcePts = (geom != null && geom.CenterPoints.Count >= 2)
            ? geom.CenterPoints
            : cl.Points;
        if (sourcePts == null || sourcePts.Count < 2) return null;

        var pts3d = new List<(double X, double Y, double Z)>(sourcePts.Count);
        foreach (var (x, y) in sourcePts)
            pts3d.Add((x, y, 0.0));

        return RecentSourceStore.BuildProfileFromPolylineVertices(
            $"평면관로 {drawRes.Style.KoreanName} D{drawRes.DiameterMm}",
            pts3d,
            defaultDiameterMm: drawRes.DiameterMm,
            linkedPipeService: drawRes.Style.Service,
            linkedDiameterMm: drawRes.DiameterMm,
            linkedPipeMaterial: drawRes.PipeMaterial,
            linkedSourceHandle: cl.Handle);
    }

    private static IReadOnlyList<CadHydraulicPolyline> BuildLinkedHydraulicPolylines(PlanPipeDrawResult drawRes)
    {
        if (drawRes == null || drawRes.Pipes.Count == 0)
            return Array.Empty<CadHydraulicPolyline>();

        var list = new List<CadHydraulicPolyline>(drawRes.Pipes.Count);
        foreach (PlanPipeGeometry pipe in drawRes.Pipes)
        {
            if (pipe.CenterPoints == null || pipe.CenterPoints.Count < 2) continue;
            var pts3d = new List<(double X, double Y, double Z)>(pipe.CenterPoints.Count);
            foreach (var (x, y) in pipe.CenterPoints)
                pts3d.Add((x, y, 0.0));
            list.Add(new CadHydraulicPolyline(
                pipe.SourceHandle,
                pts3d,
                drawRes.DiameterMm,
                drawRes.Style.LayerName,
                drawRes.Style.Service,
                drawRes.PipeMaterial));
        }
        return list;
    }
}
