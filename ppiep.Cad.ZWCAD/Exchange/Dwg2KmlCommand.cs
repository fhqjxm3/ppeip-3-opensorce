using System;
using System.Collections.Generic;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.EditorInput;
using ZwSoft.ZwCAD.Runtime;
using ppiep.Core;
using ppiep.Gui;

[assembly: CommandClass(typeof(ppiep.Cad.ZWCAD.Dwg2KmlCommand))]

namespace ppiep.Cad.ZWCAD;

public class Dwg2KmlCommand
{
    private static Dwg2KmlWindow? _activeWindow;

    [CommandMethod("PPDWG2KML")]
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

        var window = new Dwg2KmlWindow(string.Empty);
        window.PickTargetPath = TargetPathPrompt.For("KML 대상(.kml — 창에서 옵션 명시)", "KML (*.kml)|*.kml");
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
        window.ViewerLauncher = url =>
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;
            var active = Application.DocumentManager.MdiActiveDocument;
            if (active != null)
            {
                if (window.MainReceipt != null)
                    active.Editor.WriteMessage("\n빠이프: 완료 — KML+목록 파일 저장(DWG 보존)\n");
                else
                    active.Editor.WriteMessage("\n빠이프: 미출력 — 도면 변경 없음\n");
            }
        };

        _activeWindow = window;
        WindowHost.ShowModeless(window);
    }

    private static List<DwgKmlEntity>? SelectEntitiesFromDoc(Document doc)
    {
        var sel = doc.Editor.GetSelection(
            new PromptSelectionOptions { MessageForAdding = "\nKML할 객체를 선택하세요(POINT/폴리선/호/원)" },
            new SelectionFilter(new[] { new TypedValue((int)DxfCode.Start, "POINT,LWPOLYLINE,ARC,CIRCLE") }));
        if (sel.Status != PromptStatus.OK) return null;
        var ents = new List<DwgKmlEntity>();
        using var tr = doc.Database.TransactionManager.StartTransaction();
        int n = 0;
        foreach (ObjectId id in sel.Value.GetObjectIds())
        {
            var ent = tr.GetObject(id, OpenMode.ForRead) as Entity;
            if (ent == null) continue;
            string owner = ent.Layer + ":" + id.Handle.Value;
            string eid = "E" + n;
            if (ent is DBPoint pt)
                ents.Add(new DwgKmlEntity(eid, owner, KmlEntityKind.Point,
                    new[] { new KmlPt(pt.Position.X, pt.Position.Y, null) }, false, 0, 0, 0, 0, 0, RingRole.None));
            else if (ent is Polyline pl)
            {
                var verts = new List<KmlPt>();
                for (int i = 0; i < pl.NumberOfVertices; i++)
                {
                    var p3 = pl.GetPoint3dAt(i);
                    verts.Add(new KmlPt(p3.X, p3.Y, null));
                }
                ents.Add(new DwgKmlEntity(eid, owner, KmlEntityKind.Polyline, verts, pl.Closed, 0, 0, 0, 0, 0, RingRole.None));
            }
            else if (ent is Arc arc)
                ents.Add(new DwgKmlEntity(eid, owner, KmlEntityKind.Arc, Array.Empty<KmlPt>(), false,
                    arc.Center.X, arc.Center.Y, arc.Radius, arc.StartAngle * 180.0 / Math.PI, arc.EndAngle * 180.0 / Math.PI, RingRole.None));
            else if (ent is Circle cir)
                ents.Add(new DwgKmlEntity(eid, owner, KmlEntityKind.Circle, Array.Empty<KmlPt>(), true,
                    cir.Center.X, cir.Center.Y, cir.Radius, 0, 360, RingRole.None));
            n++;
        }
        tr.Commit();
        return ents;
    }

    private static List<DwgKmlEntity> LoadAllEntitiesFromDoc(Document doc)
    {
        var ents = new List<DwgKmlEntity>();
        if (doc?.Database == null) return ents;
        using (doc.LockDocument())
        {
            var filter = new SelectionFilter(new[]
            {
                new TypedValue((int)DxfCode.Start, "POINT,LWPOLYLINE,LINE,ARC,CIRCLE")
            });
            IReadOnlyList<ObjectId> ids = DrawingDataExtractor.TrySelectAllFilteredWithGuard(
                doc, filter, maxReturn: 500, largeDrawingThreshold: 10000,
                out int totalMatched, out bool isLargeDrawing);

            if (isLargeDrawing)
            {
                doc.Editor.WriteMessage(
                    $"\n빠이프: 대용량 도면 감지(일치 객체 {totalMatched:N0}개) — 상위 {ids.Count}개만 미리보기 적재. 정확한 내보내기는 [도면 객체 선택]을 사용하세요.\n");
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
                string eid = "E" + n;
                if (ent is DBPoint pt)
                    ents.Add(new DwgKmlEntity(eid, owner, KmlEntityKind.Point,
                        new[] { new KmlPt(pt.Position.X, pt.Position.Y, null) }, false, 0, 0, 0, 0, 0, RingRole.None));
                else if (ent is Polyline pl && pl.NumberOfVertices >= 2)
                {
                    var verts = new List<KmlPt>(pl.NumberOfVertices);
                    for (int i = 0; i < pl.NumberOfVertices; i++)
                    {
                        var p3 = pl.GetPoint3dAt(i);
                        verts.Add(new KmlPt(p3.X, p3.Y, null));
                    }
                    ents.Add(new DwgKmlEntity(eid, owner, KmlEntityKind.Polyline, verts, pl.Closed, 0, 0, 0, 0, 0, RingRole.None));
                }
                else if (ent is Line ln)
                {
                    ents.Add(new DwgKmlEntity(eid, owner, KmlEntityKind.Polyline,
                        new[] { new KmlPt(ln.StartPoint.X, ln.StartPoint.Y, null), new KmlPt(ln.EndPoint.X, ln.EndPoint.Y, null) },
                        false, 0, 0, 0, 0, 0, RingRole.None));
                }
                else if (ent is Arc arc)
                    ents.Add(new DwgKmlEntity(eid, owner, KmlEntityKind.Arc, Array.Empty<KmlPt>(), false,
                        arc.Center.X, arc.Center.Y, arc.Radius, arc.StartAngle * 180.0 / Math.PI, arc.EndAngle * 180.0 / Math.PI, RingRole.None));
                else if (ent is Circle cir)
                    ents.Add(new DwgKmlEntity(eid, owner, KmlEntityKind.Circle, Array.Empty<KmlPt>(), true,
                        cir.Center.X, cir.Center.Y, cir.Radius, 0, 360, RingRole.None));
                else
                    continue;
                n++;
            }
            tr.Commit();
        }
        return ents;
    }
}
