using System;
using System.Collections.Generic;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.EditorInput;
using ZwSoft.ZwCAD.Runtime;
using ppiep.Core;
using ppiep.Gui;

[assembly: CommandClass(typeof(ppiep.Cad.ZWCAD.ShpExportCommand))]

namespace ppiep.Cad.ZWCAD;

public class ShpExportCommand
{
    private static ShpExportWindow? _activeWindow;

    [CommandMethod("PPSHPEXPORT")]
    public void Run() => CommandGuard.Run(RunCore, CommandDispatch.ReportError);

    private void RunCore()
    {
        var doc = Application.DocumentManager.MdiActiveDocument;
        if (doc == null)
        {
            System.Windows.MessageBox.Show("도면을 먼저 열거나 새로 만드세요.", "빠이프",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return;
        }
        if (CadModelessBridge.TryActivateExisting(ref _activeWindow))
            return;

        var window = new ShpExportWindow();
        window.RequestSelectEntities = onSelected =>
        {
            CadModelessBridge.DispatchPick(window, activeDoc =>
            {
                onSelected(SelectEntitiesFromDoc(activeDoc));
            });
        };
        window.RequestLoadAllEntities = onLoaded =>
        {
            CadModelessBridge.Dispatch(activeDoc =>
            {
                onLoaded(LoadAllEntitiesFromDoc(activeDoc));
            });
        };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;
            var active = Application.DocumentManager.MdiActiveDocument;
            if (active != null)
            {
                if (window.CommitReceipt != "")
                    active.Editor.WriteMessage("\n빠이프: SHP 내보내기 완료(도면 보존)\n");
                else
                    active.Editor.WriteMessage("\n빠이프: 미리보기/미적용 — 도면 변경 없음\n");
            }
        };

        _activeWindow = window;
        WindowHost.ShowModeless(window);
    }

    private static List<ShpExportEntity>? SelectEntitiesFromDoc(Document doc)
    {
        var sel = doc.Editor.GetSelection(
            new PromptSelectionOptions { MessageForAdding = "\nSHP할 객체를 선택하세요(POINT/폴리선)" },
            new SelectionFilter(new[] { new TypedValue((int)DxfCode.Start, "POINT,LWPOLYLINE") }));
        if (sel.Status != PromptStatus.OK) return null;
        var ents = new List<ShpExportEntity>();
        using var tr = doc.Database.TransactionManager.StartTransaction();
        int n = 0;
        foreach (ObjectId id in sel.Value.GetObjectIds())
        {
            var ent = tr.GetObject(id, OpenMode.ForRead) as Entity;
            if (ent == null) continue;
            string owner = ent.Layer + ":" + id.Handle.Value;
            var attrs = new Dictionary<string, string> { ["OWNER"] = owner, ["LAYER"] = ent.Layer };
            if (ent is DBPoint pt)
                ents.Add(new ShpExportEntity("E" + n, owner, ShpShapeKind.Point,
                    new[] { new[] { new ShpPoint2(pt.Position.X, pt.Position.Y) } }, false, attrs));
            else if (ent is Polyline pl)
            {
                var verts = new List<ShpPoint2>();
                for (int i = 0; i < pl.NumberOfVertices; i++)
                {
                    var p3 = pl.GetPoint3dAt(i);
                    verts.Add(new ShpPoint2(p3.X, p3.Y));
                }
                ents.Add(new ShpExportEntity("E" + n, owner, ShpShapeKind.PolyLine,
                    new[] { verts }, pl.Closed, attrs));
            }
            n++;
        }
        tr.Commit();
        return ents;
    }

    private static List<ShpExportEntity> LoadAllEntitiesFromDoc(Document doc)
    {
        var ents = new List<ShpExportEntity>();
        if (doc?.Database == null) return ents;
        using (doc.LockDocument())
        {
            var filter = new SelectionFilter(new[]
            {
                new TypedValue((int)DxfCode.Start, "POINT,LWPOLYLINE,LINE")
            });
            IReadOnlyList<ObjectId> ids = DrawingDataExtractor.TrySelectAllFilteredWithGuard(
                doc, filter, maxReturn: 500, largeDrawingThreshold: 10000,
                out int totalMatched, out bool isLargeDrawing);

            if (isLargeDrawing)
            {
                doc.Editor.WriteMessage(
                    $"\n빠이프: 대용량 도면 감지(일치 객체 {totalMatched:N0}개) — 상위 {ids.Count}개만 미리보기 적재. 정확한 내보내기는 [객체 선택]을 사용하세요.\n");
            }
            if (ids.Count == 0) return ents;

            using var tr = doc.Database.TransactionManager.StartTransaction();
            int n = 0;
            foreach (ObjectId id in ids)
            {
                if (ents.Count >= 500) break;
                var ent = tr.GetObject(id, OpenMode.ForRead) as Entity;
                if (ent == null || ent.IsErased) continue;
                string owner = ent.Layer + ":" + id.Handle.Value;
                var attrs = new Dictionary<string, string> { ["OWNER"] = owner, ["LAYER"] = ent.Layer };
                if (ent is DBPoint pt)
                {
                    ents.Add(new ShpExportEntity("E" + n, owner, ShpShapeKind.Point,
                        new[] { new[] { new ShpPoint2(pt.Position.X, pt.Position.Y) } }, false, attrs));
                }
                else if (ent is Polyline pl && pl.NumberOfVertices >= 2)
                {
                    var verts = new List<ShpPoint2>(pl.NumberOfVertices);
                    for (int i = 0; i < pl.NumberOfVertices; i++)
                    {
                        var p3 = pl.GetPoint3dAt(i);
                        verts.Add(new ShpPoint2(p3.X, p3.Y));
                    }
                    ents.Add(new ShpExportEntity("E" + n, owner, ShpShapeKind.PolyLine,
                        new[] { verts }, pl.Closed, attrs));
                }
                else if (ent is Line ln)
                {
                    ents.Add(new ShpExportEntity("E" + n, owner, ShpShapeKind.PolyLine,
                        new[] { new[] { new ShpPoint2(ln.StartPoint.X, ln.StartPoint.Y), new ShpPoint2(ln.EndPoint.X, ln.EndPoint.Y) } },
                        false, attrs));
                }
                else
                {
                    continue;
                }
                n++;
            }
            tr.Commit();
        }
        return ents;
    }
}
