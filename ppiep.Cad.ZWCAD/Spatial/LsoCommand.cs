using System;
using System.Collections.Generic;
using System.IO;
using ppiep.Core;
using ppiep.Gui;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ZwDb = ZwSoft.ZwCAD.DatabaseServices;
using ZwEd = ZwSoft.ZwCAD.EditorInput;
using ZwGe = ZwSoft.ZwCAD.Geometry;
using ZwRt = ZwSoft.ZwCAD.Runtime;

namespace ppiep.Cad.ZWCAD;

public sealed class LsoCommand
{
    private static LsoWindow? _activeWindow;

    [ZwRt.CommandMethod("PPLONGOBSTACLE")]
    public void Run()
    {
        var doc = ZwApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        var ed = doc.Editor;
        try
        {
            if (CadModelessBridge.TryActivateExisting(ref _activeWindow))
                return;

            LsoRequest? extracted = DrawingDataExtractor.TryAutoExtractLongitudinalObstacles(doc, "R1", out string summary);
            LsoRequest req = extracted ?? BuildDefaultRequest("R1");
            string sourceLabel = extracted != null
                ? summary
                : "[샘플 데이터 — 도면 미검출 · 도면에서 선택 가능]";

            ShowModelessWindow(req, sourceLabel);
        }
        catch (System.Exception ex)
        {
            ed.WriteMessage(CadUserMessageFormatter.FormatError("종단지장물", ex));
        }
    }

    private static void ShowModelessWindow(LsoRequest req, string sourceLabel)
    {
        var window = new LsoWindow(req, sourceLabel);
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;

            if (window.PickFromCadRequested)
            {
                CadModelessBridge.Dispatch(activeDoc =>
                {
                    var picked = PickFromDrawing(activeDoc, activeDoc.Editor, window.RouteId, out string pickSummary);
                    if (picked != null)
                        ShowModelessWindow(picked, pickSummary);
                    else
                        ShowModelessWindow(req with { RouteOccurrence = window.RouteId }, sourceLabel);
                });
                return;
            }

            var plan = window.Plan;
            if (plan == null || plan.Errors.Count > 0)
            {
                ZwApp.DocumentManager.MdiActiveDocument?.Editor.WriteMessage(
                    "\n[종단지장물] 취소되었거나 검토 조건이 완료되지 않아 도면을 변경하지 않았습니다.");
                return;
            }

            bool drawCad = window.DrawCadApproved;
            bool exportReport = window.ExportReportApproved;
            var reportData = window.StructuralReportData;
            string routeId = window.RouteId;
            string exportPath = window.ExportReportPath;

            CadModelessBridge.Dispatch(activeDoc =>
            {
                var ed = activeDoc.Editor;
                ed.WriteMessage($"\n[종단지장물] 후보 {plan.Candidates.Count} · 이벤트 {plan.Events.Count} · 총 길이 {plan.TotalLength:G9}.");

                if (drawCad)
                {
                    try
                    {
                        ShowcaseDrawingPlan overlayPlan = ObstacleCadOverlayBuilder.BuildLongitudinalOverlay(req, plan);
                        var (segs, circs, labs) = EngineeringCrossSectionDrawer.Draw(activeDoc, overlayPlan);
                        ed.WriteMessage($"\n[종단지장물] CAD 오버레이 작도 완료 — 선 {segs} · 원 {circs} · 문자 {labs}.");
                    }
                    catch (System.Exception cadEx)
                    {
                        ed.WriteMessage($"\n[종단지장물] CAD 오버레이 작도 실패: {cadEx.Message}");
                    }
                }

                if (exportReport && reportData != null)
                {
                    try
                    {
                        string outPath = string.IsNullOrWhiteSpace(exportPath)
                            ? Path.Combine(
                                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                                $"ppiep_종단지장물구조_{routeId}_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx")
                            : exportPath;
                        StructuralAndObstacleExportReceipt receipt = StructuralAndObstacleReportExporter.Export(
                            outPath, reportData, allowOverwrite: true);
                        ed.WriteMessage($"\n[종단지장물] 구조/지장물 보고서 Excel 저장 완료 — {receipt.OutputPath}");
                    }
                    catch (System.Exception expEx)
                    {
                        ed.WriteMessage($"\n[종단지장물] 보고서 내보내기 오류: {expEx.Message}");
                    }
                }
            });
        };

        _activeWindow = window;
        WindowHost.ShowModeless(window);
    }

    private static LsoRequest BuildDefaultRequest(string routeId)
    {
        var segments = new List<LsoSegment>
        {
            new("SEG1", new LsoPoint2(0, 0), new LsoPoint2(30, 0)),
            new("SEG2", new LsoPoint2(30, 0), new LsoPoint2(60, 0)),
        };
        var obstacles = new List<LsoObstacle>
        {
            new("GAS-200", new[] { new LsoPoint2(18, -8), new LsoPoint2(18, 8) }, false, true, 0.45),
            new("WATER-300", new[] { new LsoPoint2(42, -10), new LsoPoint2(42, 10) }, false, true, 0.25),
        };
        return new LsoRequest(
            LsoMode.QUERY, routeId, "r1", "r1", segments, true,
            "FLT_ALL", true, obstacles, 1e-9,
            new List<LsoAttrInput>(), false, false);
    }

    private static LsoRequest? PickFromDrawing(
        ZwSoft.ZwCAD.ApplicationServices.Document doc,
        ZwEd.Editor ed,
        string routeId,
        out string sourceSummary)
    {
        sourceSummary = string.Empty;
        var routeEntOpt = new ZwEd.PromptEntityOptions("\n[종단지장물] 도면에서 노선 Polyline/Line을 선택하세요: ");
        var routeEntRes = ed.GetEntity(routeEntOpt);
        if (routeEntRes.Status != ZwEd.PromptStatus.OK || routeEntRes.ObjectId.IsNull) return null;

        var segments = new List<LsoSegment>();
        using (var tr = doc.Database.TransactionManager.StartTransaction())
        {
            if (tr.GetObject(routeEntRes.ObjectId, ZwDb.OpenMode.ForRead) is ZwDb.Polyline pl)
            {
                for (int i = 0; i + 1 < pl.NumberOfVertices; i++)
                {
                    ZwGe.Point3d a = pl.GetPoint3dAt(i);
                    ZwGe.Point3d b = pl.GetPoint3dAt(i + 1);
                    segments.Add(new LsoSegment($"SEG{i + 1}", new LsoPoint2(a.X, a.Y), new LsoPoint2(b.X, b.Y)));
                }
            }
            else if (tr.GetObject(routeEntRes.ObjectId, ZwDb.OpenMode.ForRead) is ZwDb.Line ln)
            {
                segments.Add(new LsoSegment("SEG1",
                    new LsoPoint2(ln.StartPoint.X, ln.StartPoint.Y),
                    new LsoPoint2(ln.EndPoint.X, ln.EndPoint.Y)));
            }
            tr.Commit();
        }
        if (segments.Count == 0) return null;

        var obstacles = new List<LsoObstacle>();
        var obSelOpt = new ZwEd.PromptSelectionOptions
        {
            MessageForAdding = "\n[종단지장물] 도면에서 교차 지장물 객체(Polyline/Line/Circle)를 선택하세요: "
        };
        var obSelRes = ed.GetSelection(obSelOpt);
        if (obSelRes.Status == ZwEd.PromptStatus.OK && obSelRes.Value != null)
        {
            using var tr = doc.Database.TransactionManager.StartTransaction();
            int idx = 1;
            foreach (ZwEd.SelectedObject? sel in obSelRes.Value)
            {
                if (sel == null || sel.ObjectId.IsNull) continue;
                if (ReadLsoObstacle(tr, sel.ObjectId, $"OB-{idx:00}") is LsoObstacle ob)
                {
                    obstacles.Add(ob);
                    idx++;
                }
            }
            tr.Commit();
        }
        if (obstacles.Count == 0)
        {
            ed.WriteMessage("\n[종단지장물] 선택된 교차 지장물이 없어 노선만 반영합니다.");
        }

        sourceSummary = $"[도면 선택] 노선 {segments.Count}구간 · 지장물 {obstacles.Count}건";
        return new LsoRequest(
            LsoMode.QUERY, routeId, "r1", "r1", segments, true,
            "FLT_ALL", true, obstacles, 1e-9,
            new List<LsoAttrInput>(), false, false);
    }

    private static LsoObstacle? ReadLsoObstacle(ZwDb.Transaction tr, ZwDb.ObjectId id, string fallbackKey)
    {
        if (tr.GetObject(id, ZwDb.OpenMode.ForRead) is not ZwDb.Entity ent) return null;
        string key = $"{fallbackKey}_{ent.Handle}";
        if (ent is ZwDb.Polyline pl && pl.NumberOfVertices >= 2)
        {
            var pts = new List<LsoPoint2>(pl.NumberOfVertices);
            bool hasZ = Math.Abs(pl.Elevation) > 1e-6;
            for (int i = 0; i < pl.NumberOfVertices; i++)
            {
                ZwGe.Point3d p = pl.GetPoint3dAt(i);
                if (Math.Abs(p.Z) > 1e-6) hasZ = true;
                pts.Add(new LsoPoint2(p.X, p.Y));
            }
            double? clr = hasZ ? Math.Abs(pl.Elevation) : (double?)null;
            return new LsoObstacle(key, pts, pl.Closed, hasZ, clr);
        }
        if (ent is ZwDb.Line ln)
        {
            bool hasZ = Math.Abs(ln.StartPoint.Z) > 1e-6 || Math.Abs(ln.EndPoint.Z) > 1e-6;
            double? clr = hasZ ? Math.Min(Math.Abs(ln.StartPoint.Z), Math.Abs(ln.EndPoint.Z)) : (double?)null;
            return new LsoObstacle(key,
                new[] { new LsoPoint2(ln.StartPoint.X, ln.StartPoint.Y), new LsoPoint2(ln.EndPoint.X, ln.EndPoint.Y) },
                false, hasZ, clr);
        }
        if (ent is ZwDb.Circle cir)
        {
            var pts = new List<LsoPoint2>(8);
            double r = Math.Max(cir.Radius, 0.05);
            for (int k = 0; k < 8; k++)
            {
                double ang = k * Math.PI / 4.0;
                pts.Add(new LsoPoint2(cir.Center.X + r * Math.Cos(ang), cir.Center.Y + r * Math.Sin(ang)));
            }
            bool hasZ = Math.Abs(cir.Center.Z) > 1e-6;
            double? clr = hasZ ? Math.Abs(cir.Center.Z) : (double?)null;
            return new LsoObstacle(key, pts, true, hasZ, clr);
        }
        return null;
    }
}
