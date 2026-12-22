using System;
using System.Collections.Generic;
using System.IO;
using ppiep.Core;
using ppiep.Gui;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ZwRt = ZwSoft.ZwCAD.Runtime;

namespace ppiep.Cad.ZWCAD;

public sealed class XscCommand
{
    private static XscWindow? _activeWindow;
    private const string DefaultRoute = "R1";
    private const string DefaultSec = "S1";
    private const double DefaultOd = 0.5;

    [ZwRt.CommandMethod("PPPIPECROSSSECTION", ZwRt.CommandFlags.UsePickSet)]
    public void Run()
    {
        var doc = ZwApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        var ed = doc.Editor;
        try
        {
            if (CadModelessBridge.TryActivateExisting(ref _activeWindow))
                return;

            (ProfileSheetData sheet, string sourceLabel, bool samplePreview) = ResolveInitialProfile(doc);
            double initOd = ResolveInitialOd(sheet);
            XscRequest req = BuildXscRequest(sheet, DefaultRoute, DefaultSec, initOd);
            ShowModelessWindow(req, sheet, sourceLabel, samplePreview);
        }
        catch (System.Exception ex)
        {
            ed.WriteMessage(CadUserMessageFormatter.FormatError("관로횡단", ex));
        }
    }

        public static void OpenWithLinkedProfile(ProfileSheetData sheet, string sourceLabel)
    {
        if (sheet == null) return;
        if (_activeWindow != null)
        {
            var old = _activeWindow;
            _activeWindow = null;
            try { old.Close(); }
            catch { }
        }
        double initOd = ResolveInitialOd(sheet);
        XscRequest req = BuildXscRequest(sheet, DefaultRoute, DefaultSec, initOd);
        ShowModelessWindow(req, sheet, sourceLabel, samplePreview: false, keepOthersOpen: true);
    }

    private static double ResolveInitialOd(ProfileSheetData sheet)
    {
        if (!sheet.LinkedDiameterMm.HasValue) return DefaultOd;
        KsPipeMaterial mat = PlanPipeMetadata.ResolvePipeMaterial(sheet.LinkedPipeMaterial);
        return PlanPipeMetadata.ResolveOuterDiameterM(mat, sheet.LinkedDiameterMm.Value);
    }

    private static void ShowModelessWindow(XscRequest req, ProfileSheetData sheet, string sourceLabel, bool samplePreview, bool keepOthersOpen = false)
    {
        var window = new XscWindow(req, sheet, AppendActiveDrawingUnitNote(sourceLabel), samplePreview);

        window.RequestPickPolyline = onPicked =>
        {
            if (ZwApp.DocumentManager.MdiActiveDocument == null)
            {
                onPicked((null, string.Empty));
                return;
            }
            CadModelessBridge.DispatchPick(window, activeDoc =>
            {
                ProfileSheetData? picked = DrawingDataExtractor.PickProfilePolyline(
                    activeDoc, activeDoc.Editor, out string pickSummary);
                string summary = CadDrawingUnitHelper.AppendUnitNote(pickSummary, activeDoc.Database.Insunits.ToString());
                onPicked((picked, summary));
            });
        };

        window.RequestDrawToCad = (drawReq, onDone) =>
        {
            if (ZwApp.DocumentManager.MdiActiveDocument == null)
            {
                onDone(new XscDrawResult(false, 0, 0, 0, 0, 0, null, "열린 도면이 없어 작도하지 못했습니다."));
                return;
            }
            CadModelessBridge.DispatchPick(window, activeDoc => onDone(DrawCrossSection(activeDoc, drawReq)));
        };

        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;
        };

        _activeWindow = window;
        WindowHost.ShowModeless(window, keepOthersOpen: keepOthersOpen);
    }

        private static string AppendActiveDrawingUnitNote(string label)
    {
        var doc = ZwApp.DocumentManager.MdiActiveDocument;
        return doc == null ? label : CadDrawingUnitHelper.AppendUnitNote(label, doc.Database.Insunits.ToString());
    }

        private static XscDrawResult DrawCrossSection(ZwSoft.ZwCAD.ApplicationServices.Document activeDoc, XscDrawDispatchRequest req)
    {
        var ed = activeDoc.Editor;
        try
        {
            EngineeringCrossSectionResult engRes = req.EngineeringPlan
                ?? EngineeringCrossSectionEngine.Run(EngineeringCrossSectionEngine.FromProfileSheet(req.ActiveSheet, req.RouteId, DefaultOd));
            if (engRes.Errors.Count > 0)
            {
                string err = string.Join("; ", engRes.Errors);
                ed.WriteMessage("\n[관로횡단] 횡단 작도 실패: " + err);
                return new XscDrawResult(false, engRes.Stations.Count, 0, 0, 0, 0, null, err);
            }

            if (!DrawingDataExtractor.TryPickPlacementPoint(ed, "관로횡단", out double placeX, out double placeY))
            {
                ed.WriteMessage("\n[관로횡단] 배치 위치 선택이 취소되어 도면을 변경하지 않았습니다.");
                return new XscDrawResult(true, engRes.Stations.Count, 0, 0, 0, 0, null, null);
            }

            ShowcaseDrawingPlan drawPlan = EngineeringCrossSectionBuilder.BuildDrawingPlan(engRes);
            drawPlan = ShowcaseDrawingPlanTransform.AnchorBottomLeft(drawPlan, placeX, placeY);
            var (segs, circs, labs) = EngineeringCrossSectionDrawer.Draw(activeDoc, drawPlan);
            ed.WriteMessage($"\n[관로횡단] 전 측점({engRes.Stations.Count}개소) CAD 횡단 작도 완료 — 기준점 ({placeX:0.##}, {placeY:0.##}) · 선 {segs} · 원 {circs} · 문자 {labs} · {string.Join(" | ", drawPlan.KdsBadges)}");

            int synced = 0;
            if (!string.IsNullOrWhiteSpace(req.ActiveSheet.LinkedSourceHandle))
            {
                synced = PlanPipeDrawer.UpdatePipeXData(
                    activeDoc, req.ActiveSheet.LinkedSourceHandle!, req.ActiveSheet.LinkedPipeService, req.LinkedDiameterMm, req.LinkedPipeMaterial);
                if (synced > 0)
                    ed.WriteMessage($"\n[관로횡단] 평면관로 XData 역동기화 완료 — {req.LinkedPipeMaterial} D{req.LinkedDiameterMm} ({synced}객체)");
            }

            string? exportedPath = null;
            if (req.ApprovedExportPath is string outPath)
            {
                try
                {
                    CrossSectionExportReceipt receipt = CrossSectionQuantityExporter.ExportXlsx(engRes, outPath, conflictPolicy: null);
                    exportedPath = receipt.OutputPath;
                    ed.WriteMessage($"\n[관로횡단] Excel 수량산출서 저장 완료 — {receipt.OutputPath}");
                }
                catch (System.Exception exportEx)
                {
                    ed.WriteMessage($"\n[관로횡단] CAD 작도 완료(Excel 저장 오류: {exportEx.Message})");
                }
            }

            return new XscDrawResult(false, engRes.Stations.Count, segs, circs, labs, synced, exportedPath, null);
        }
        catch (System.Exception ex)
        {
            ed.WriteMessage(CadUserMessageFormatter.FormatError("관로횡단", ex));
            return new XscDrawResult(false, 0, 0, 0, 0, 0, null, ex.Message);
        }
    }

    private static (ProfileSheetData Sheet, string SourceLabel, bool SamplePreview) ResolveInitialProfile(ZwSoft.ZwCAD.ApplicationServices.Document doc)
    {
        string? recentPath = RecentSourceStore.TryGetRecentProfileExcel(DrawingDataExtractor.GetDrawingDirectory(doc));
        if (recentPath != null && !string.IsNullOrWhiteSpace(recentPath))
        {
            try
            {
                IReadOnlyList<ProfileSheetData> loaded = ProfileExcelLoader.LoadSheets(recentPath);
                if (loaded.Count > 0)
                {
                    ProfileSheetData sheet = loaded[0];
                    return (sheet, $"[최근 엑셀] {Path.GetFileName(recentPath)} · {sheet.Stations.Count}측점", false);
                }
            }
            catch { }
        }

        ProfileSheetData? extracted = DrawingDataExtractor.TryExtractLongestProfile(doc, out string summary);
        if (extracted != null)
            return (extracted, summary, false);

        return (ProfileExcelLoader.LoadEmbeddedSampleSheet(), "[샘플 데이터 — 미리보기 전용] 실제 엑셀 또는 도면에서 선택하세요.", true);
    }

    private static XscRequest BuildXscRequest(ProfileSheetData sheet, string routeId, string secId, double od)
    {
        IReadOnlyList<XscStation> stations = ProfileExcelLoader.ToXscStations(sheet);
        int dnMm = sheet.LinkedDiameterMm is >= 50 and <= 5000 ? sheet.LinkedDiameterMm.Value : (int)Math.Round(od * 1000.0);
        string matCode = PlanPipeMetadata.GetShortMaterialCode(PlanPipeMetadata.ResolvePipeMaterial(sheet.LinkedPipeMaterial));
        return new XscRequest(
            XscMode.CREATE, routeId, secId,
            sheet.Revision, sheet.Revision, true,
            true, sheet.Unit, sheet.Datum,
            stations, $"D{dnMm}", true, od, matCode,
            true, 1.3, true, 0.2, new List<XscMaterialInterval>(),
            XscIntegration.PRISMOID, true, true, "1:500",
            true, 0.0, true, false, false, false, false, false, false);
    }
}
