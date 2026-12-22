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

public sealed class XsoCommand
{
    private static XsoWindow? _activeWindow;

    [ZwRt.CommandMethod("PPCROSSOBSTACLE")]
    public void Run()
    {
        var doc = ZwApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        var ed = doc.Editor;
        try
        {
            if (CadModelessBridge.TryActivateExisting(ref _activeWindow))
                return;

            XsoRequest? extracted = DrawingDataExtractor.TryAutoExtractCrossSectionObstacles(doc, "STA 0+020", 15.0, out string summary);
            XsoRequest req = extracted ?? BuildDefaultRequest("STA 0+020", 15.0);
            string sourceLabel = extracted != null
                ? summary
                : "[기본 횡단 예시 — 도면 미검출 · 도면에서 선택 가능]";

            ShowModelessWindow(req, sourceLabel);
        }
        catch (System.Exception ex)
        {
            ed.WriteMessage(CadUserMessageFormatter.FormatError("횡단지장물", ex));
        }
    }

    private static void ShowModelessWindow(XsoRequest req, string sourceLabel)
    {
        var window = new XsoWindow(req, sourceLabel);
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;

            if (window.PickFromCadRequested)
            {
                CadModelessBridge.Dispatch(activeDoc =>
                {
                    var picked = PickFromDrawing(activeDoc, activeDoc.Editor, window.StationId, window.HalfLengthM, out string pickSummary);
                    if (picked != null)
                        ShowModelessWindow(picked, pickSummary);
                    else
                    {
                        XsoFrame f = req.Frame with { HalfLength = window.HalfLengthM };
                        ShowModelessWindow(req with { StationOccurrence = window.StationId, Frame = f }, sourceLabel);
                    }
                });
                return;
            }

            var plan = window.Plan;
            if (plan == null || plan.Errors.Count > 0)
            {
                ZwApp.DocumentManager.MdiActiveDocument?.Editor.WriteMessage(
                    "\n[횡단지장물] 취소되었거나 검토 조건이 완료되지 않아 도면을 변경하지 않았습니다.");
                return;
            }

            bool drawCad = window.DrawCadApproved;
            bool exportReport = window.ExportReportApproved;
            var reportData = window.StructuralReportData;
            string stationId = window.StationId;
            string exportPath = window.ExportReportPath;

            CadModelessBridge.Dispatch(activeDoc =>
            {
                var ed = activeDoc.Editor;
                ed.WriteMessage($"\n[횡단지장물] 후보 {plan.Candidates.Count} · 이벤트 {plan.Events.Count}.");

                if (drawCad)
                {
                    try
                    {
                        ShowcaseDrawingPlan overlayPlan = ObstacleCadOverlayBuilder.BuildCrossSectionOverlay(req, plan);
                        var (segs, circs, labs) = EngineeringCrossSectionDrawer.Draw(activeDoc, overlayPlan);
                        ed.WriteMessage($"\n[횡단지장물] CAD 횡단 오버레이 작도 완료 — 선 {segs} · 원 {circs} · 문자 {labs}.");
                    }
                    catch (System.Exception cadEx)
                    {
                        ed.WriteMessage($"\n[횡단지장물] CAD 오버레이 작도 실패: {cadEx.Message}");
                    }
                }

                if (exportReport && reportData != null)
                {
                    try
                    {
                        string outPath = string.IsNullOrWhiteSpace(exportPath)
                            ? Path.Combine(
                                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                                $"ppiep_횡단지장물구조_{stationId}_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx")
                            : exportPath;
                        StructuralAndObstacleExportReceipt receipt = StructuralAndObstacleReportExporter.Export(
                            outPath, reportData, allowOverwrite: true);
                        ed.WriteMessage($"\n[횡단지장물] 구조/지장물 보고서 Excel 저장 완료 — {receipt.OutputPath}");
                    }
                    catch (System.Exception expEx)
                    {
                        ed.WriteMessage($"\n[횡단지장물] 보고서 내보내기 오류: {expEx.Message}");
                    }
                }
            });
        };

        _activeWindow = window;
        WindowHost.ShowModeless(window);
    }

    private static XsoRequest BuildDefaultRequest(string stationOcc, double half)
    {
        var obstacles = new List<XsoObstacle>
        {
            new("COMM-150", "PIPE",
                new[] { new XsoPoint2(3.5, -4.0), new XsoPoint2(3.5, 4.0) },
                false, true, -1.4, 0.35),
        };
        return new XsoRequest(
            XsoMode.QUERY, stationOcc, "r1", "r1",
            new XsoFrame(0, 0, 1, 0, half), true,
            "FLT_ALL", true, obstacles, 1e-9,
            new List<XsoAttrInput>(), false, false);
    }

    private static XsoRequest? PickFromDrawing(
        ZwSoft.ZwCAD.ApplicationServices.Document doc,
        ZwEd.Editor ed,
        string stationOcc,
        double half,
        out string sourceSummary)
    {
        sourceSummary = string.Empty;
        var orgRes = ed.GetPoint("\n[횡단지장물] 횡단 중심점을 도면에서 클릭하세요: ");
        if (orgRes.Status != ZwEd.PromptStatus.OK) return null;
        var nRes = ed.GetPoint("\n[횡단지장물] 횡단 방향점을 도면에서 클릭하세요: ");
        if (nRes.Status != ZwEd.PromptStatus.OK) return null;

        double nx = nRes.Value.X - orgRes.Value.X;
        double ny = nRes.Value.Y - orgRes.Value.Y;
        var obstacles = new List<XsoObstacle>();
        var obSelOpt = new ZwEd.PromptSelectionOptions
        {
            MessageForAdding = "\n[횡단지장물] 교차 지장물 객체(Polyline/Line/Circle)를 선택하세요: "
        };
        var obSelRes = ed.GetSelection(obSelOpt);
        if (obSelRes.Status == ZwEd.PromptStatus.OK && obSelRes.Value != null)
        {
            using var tr = doc.Database.TransactionManager.StartTransaction();
            int idx = 1;
            foreach (ZwEd.SelectedObject? sel in obSelRes.Value)
            {
                if (sel == null || sel.ObjectId.IsNull) continue;
                if (ReadXsoObstacle(tr, sel.ObjectId, $"XOB-{idx:00}") is XsoObstacle ob)
                {
                    obstacles.Add(ob);
                    idx++;
                }
            }
            tr.Commit();
        }
        if (obstacles.Count == 0)
        {
            ed.WriteMessage("\n[횡단지장물] 선택된 교차 지장물이 없어 기준선만 반영합니다.");
        }

        sourceSummary = $"[도면 선택] 단면 기준선 · 지장물 {obstacles.Count}건";
        return new XsoRequest(
            XsoMode.QUERY, stationOcc, "r1", "r1",
            new XsoFrame(orgRes.Value.X, orgRes.Value.Y, nx, ny, half),
            half > 0, "FLT_ALL", true, obstacles, 1e-9,
            new List<XsoAttrInput>(), false, false);
    }

    private static XsoObstacle? ReadXsoObstacle(ZwDb.Transaction tr, ZwDb.ObjectId id, string fallbackKey)
    {
        if (tr.GetObject(id, ZwDb.OpenMode.ForRead) is not ZwDb.Entity ent) return null;
        string key = $"{fallbackKey}_{ent.Handle}";
        if (ent is ZwDb.Polyline pl && pl.NumberOfVertices >= 2)
        {
            var pts = new List<XsoPoint2>(pl.NumberOfVertices);
            double? z = Math.Abs(pl.Elevation) > 1e-6 ? pl.Elevation : (double?)null;
            for (int i = 0; i < pl.NumberOfVertices; i++)
            {
                ZwGe.Point3d p = pl.GetPoint3dAt(i);
                if (!z.HasValue && Math.Abs(p.Z) > 1e-6) z = p.Z;
                pts.Add(new XsoPoint2(p.X, p.Y));
            }
            return new XsoObstacle(key, "POLYLINE", pts, pl.Closed, z.HasValue, z, z.HasValue ? Math.Abs(z.Value) : (double?)null);
        }
        if (ent is ZwDb.Line ln)
        {
            bool hasZ = Math.Abs(ln.StartPoint.Z) > 1e-6 || Math.Abs(ln.EndPoint.Z) > 1e-6;
            double? z = hasZ ? 0.5 * (ln.StartPoint.Z + ln.EndPoint.Z) : (double?)null;
            return new XsoObstacle(key, "LINE",
                new[] { new XsoPoint2(ln.StartPoint.X, ln.StartPoint.Y), new XsoPoint2(ln.EndPoint.X, ln.EndPoint.Y) },
                false, hasZ, z, z.HasValue ? Math.Abs(z.Value) : (double?)null);
        }
        if (ent is ZwDb.Circle cir)
        {
            var pts = new List<XsoPoint2>(8);
            double r = Math.Max(cir.Radius, 0.05);
            for (int k = 0; k < 8; k++)
            {
                double ang = k * Math.PI / 4.0;
                pts.Add(new XsoPoint2(cir.Center.X + r * Math.Cos(ang), cir.Center.Y + r * Math.Sin(ang)));
            }
            bool hasZ = Math.Abs(cir.Center.Z) > 1e-6;
            double? z = hasZ ? cir.Center.Z : (double?)null;
            return new XsoObstacle(key, "CIRCLE", pts, true, hasZ, z, z.HasValue ? Math.Abs(z.Value) : (double?)null);
        }
        return null;
    }
}
