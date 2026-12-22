using System;
using System.Collections.Generic;
using System.IO;
using ppiep.Core;
using ppiep.Gui;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ZwRt = ZwSoft.ZwCAD.Runtime;

namespace ppiep.Cad.ZWCAD;

public sealed class SglCommand
{
    private static SglWindow? _activeWindow;

    [ZwRt.CommandMethod("PPSINGLEPROFILE", ZwRt.CommandFlags.UsePickSet)]
    public void Run()
    {
        var doc = ZwApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        var ed = doc.Editor;
        try
        {
            if (CadModelessBridge.TryActivateExisting(ref _activeWindow))
                return;

            const double hScale = 500.0;
            const double vScale = 100.0;
            (ProfileSheetData sheet, string sourceLabel, bool samplePreview) = ResolveInitialProfile(doc);
            SpfRequest baseReq = BuildSpfRequest(sheet, hScale, vScale);
            ShowModelessWindow(baseReq, sheet, sourceLabel, samplePreview);
        }
        catch (System.Exception ex)
        {
            ed.WriteMessage(CadUserMessageFormatter.FormatError("단일종단", ex));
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
        SpfRequest baseReq = BuildSpfRequest(sheet, 500.0, 100.0);
        ShowModelessWindow(baseReq, sheet, sourceLabel, samplePreview: false, keepOthersOpen: true);
    }

    private static void ShowModelessWindow(SpfRequest baseReq, ProfileSheetData sheet, string sourceLabel, bool samplePreview, bool keepOthersOpen = false)
    {
        var window = new SglWindow(baseReq, sheet, AppendActiveDrawingUnitNote(sourceLabel), samplePreview);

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
                onDone(new SglDrawResult(false, 0, 0, 0, 0, null, "열린 도면이 없어 작도하지 못했습니다."));
                return;
            }
            CadModelessBridge.DispatchPick(window, activeDoc => onDone(DrawSingleProfile(activeDoc, drawReq)));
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

        private static SglDrawResult DrawSingleProfile(ZwSoft.ZwCAD.ApplicationServices.Document activeDoc, SglDrawDispatchRequest req)
    {
        var ed = activeDoc.Editor;
        try
        {
            if (!DrawingDataExtractor.TryPickPlacementPoint(ed, "단일종단", out double placeX, out double placeY))
            {
                ed.WriteMessage("\n[단일종단] 배치 위치 선택이 취소되어 도면을 변경하지 않았습니다.");
                return new SglDrawResult(true, 0, 0, 0, 0, null, null);
            }

            ShowcaseDrawingPlan drawPlan;
            if (req.Use14BandAutoDesign && req.AutoDesignResult != null && req.AutoDesignResult.Errors.Count == 0)
            {
                var opts = new Profile14BandOptions(
                    req.HScale, req.VScale, req.PaperSize, DrawHglEgl: true,
                    FrostDepthM: req.FrostDepthM, Crossings: req.Crossings);
                IReadOnlyList<PaginatedProfileSheet> sheets = EngineeringProfile14BandBuilder.Build14BandPlan(req.AutoDesignResult, opts);
                drawPlan = EngineeringProfile14BandBuilder.MergeSheetsToSinglePlan(sheets);
            }
            else
            {
                drawPlan = EngineeringProfileBuilder.BuildDrawingPlan(req.ActiveSheet, req.HScale, req.VScale);
            }

            drawPlan = ShowcaseDrawingPlanTransform.AnchorBottomLeft(drawPlan, placeX, placeY);
            var (segs, circs, labs) = EngineeringProfileDrawer.Draw(activeDoc, drawPlan);
            ed.WriteMessage($"\n[단일종단] 실도면 종단 작도 완료 — 기준점 ({placeX:0.##}, {placeY:0.##}) · 선 {segs} · 원 {circs} · 문자 {labs} · {string.Join(" | ", drawPlan.KdsBadges)}");

            int synced = 0;
            if (!string.IsNullOrWhiteSpace(req.ActiveSheet.LinkedSourceHandle))
            {
                synced = PlanPipeDrawer.UpdatePipeXData(
                    activeDoc, req.ActiveSheet.LinkedSourceHandle!, req.LinkedService, req.LinkedDiameterMm, req.LinkedPipeMaterial);
                if (synced > 0)
                    ed.WriteMessage($"\n[단일종단] 평면관로 XData 역동기화 완료 — {PlanPipeDrawEngine.GetStyle(req.LinkedService).KoreanName} {req.LinkedPipeMaterial} D{req.LinkedDiameterMm} ({synced}객체)");
            }

            string? exportedPath = null;
            if (req.ExportReportRequested && req.AutoDesignResult != null && req.AutoDesignResult.Errors.Count == 0)
            {
                try
                {
                    string outPath = string.IsNullOrWhiteSpace(req.ExportReportPath)
                        ? Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                            $"ppiep_종단수리설계서_{req.ActiveSheet.SheetName}_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx")
                        : req.ExportReportPath;
                    ProfileDesignExportReceipt receipt = ProfileDesignReportExporter.ExportXlsx(req.AutoDesignResult, outPath);
                    exportedPath = receipt.OutputPath;
                    ed.WriteMessage($"\n[단일종단] 수리설계서 Excel 저장 완료 — {receipt.OutputPath}");
                }
                catch (System.Exception exportEx)
                {
                    ed.WriteMessage($"\n[단일종단] CAD 작도 완료(Excel 저장 오류: {exportEx.Message})");
                }
            }

            return new SglDrawResult(false, segs, circs, labs, synced, exportedPath, null);
        }
        catch (System.Exception ex)
        {
            ed.WriteMessage(CadUserMessageFormatter.FormatError("단일종단", ex));
            return new SglDrawResult(false, 0, 0, 0, 0, null, ex.Message);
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
            catch
            {
            }
        }

        ProfileSheetData? extracted = DrawingDataExtractor.TryExtractLongestProfile(doc, out string summary);
        if (extracted != null)
            return (extracted, summary, false);

        return (ProfileExcelLoader.LoadEmbeddedSampleSheet(), "[샘플 데이터 — 미리보기 전용] 실제 엑셀 또는 도면에서 선택하세요.", true);
    }

    private static SpfRequest BuildSpfRequest(ProfileSheetData sheet, double hScale, double vScale)
    {
        var samples = ProfileExcelLoader.ToSpfSamples(sheet);
        var settings = new SpfSettings(
            SpfMode.STANDARD, hScale, vScale, 1.0, 0, 0, 1,
            sheet.Stations[0].Distance, Math.Floor(sheet.Stations[0].Invert) - 2.0,
            sheet.SheetName);
        return new SpfRequest(
            sheet.WorkbookName,
            new List<SpfSheet> { new SpfSheet(sheet.SheetName, "ACTIVE_PROFILE_FORM", sheet.Revision) },
            "SETTINGS_EXPLICIT", settings, samples, sheet.SheetName, sheet.Datum, sheet.Unit,
            sheet.Revision, sheet.Revision);
    }
}
