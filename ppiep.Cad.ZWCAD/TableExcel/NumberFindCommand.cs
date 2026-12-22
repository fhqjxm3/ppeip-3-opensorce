using System;
using System.Collections.Generic;
using System.IO;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.EditorInput;
using ZwSoft.ZwCAD.Geometry;
using ZwSoft.ZwCAD.Runtime;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ppiep.Core;
using ppiep.Gui;

[assembly: CommandClass(typeof(ppiep.Cad.ZWCAD.NumberFindCommand))]

namespace ppiep.Cad.ZWCAD;

public class NumberFindCommand
{
    private static NumberFindWindow? _activeWindow;

    [CommandMethod("PPNUMBERFIND")]
    public void NumberFind() => CommandGuard.Run(Run, CommandDispatch.ReportError);

    private void Run()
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

        var db = doc.Database;
        var scope = new List<BlockRef>();
        var idMap = new Dictionary<string, ObjectId>(StringComparer.Ordinal);
        using (var tr = db.TransactionManager.StartTransaction())
        {
            var ms = (BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForRead);
            foreach (ObjectId id in ms)
            {
                if (tr.GetObject(id, OpenMode.ForRead) is not BlockReference br) continue;
                var attrs = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (ObjectId attId in br.AttributeCollection)
                {
                    if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference att)
                        attrs[att.Tag] = att.TextString;
                }
                string key = id.ToString();
                string name = br.Name;
                if (br.IsDynamicBlock)
                {
                    var dyn = (BlockTableRecord)tr.GetObject(br.DynamicBlockTableRecord, OpenMode.ForRead);
                    name = dyn.Name;
                }
                scope.Add(new BlockRef(key, name, attrs));
                idMap[key] = id;
            }
            tr.Commit();
        }

        var window = new NumberFindWindow(scope);
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;
            string? applyId = window.ApplyObjectId;
            var cell = window.ApplyCell;
            var inputs = window.ApplyInputs;
            if (applyId == null || cell == null || inputs == null)
            {
                ZwApp.DocumentManager.MdiActiveDocument?.Editor.WriteMessage("\n빠이프: 번호찾기 적용 안 함 — 매칭만 확인(도면 변경 없음)\n");
                return;
            }
            CadModelessBridge.Dispatch(activeDoc => ExecuteLocate(activeDoc, idMap, applyId, cell, inputs.Value));
        };

        _activeWindow = window;
        WindowHost.ShowModeless(window);
    }

    private static void ExecuteLocate(
        Document doc,
        Dictionary<string, ObjectId> idMap,
        string applyId,
        CellSnapshot cell,
        (string Path, string Sheet, string Address) inputs)
    {
        var ed = doc.Editor;
        var db = doc.Database;

        var reread = NumberFinder.ReadCell(File.ReadAllBytes(inputs.Path), inputs.Sheet, inputs.Address);
        if (!string.Equals(reread.WorkbookRevision, cell.WorkbookRevision, StringComparison.Ordinal) ||
            !string.Equals(reread.RawValue, cell.RawValue, StringComparison.Ordinal))
        {
            ed.WriteMessage("\n빠이프: STALE_CELL — 계획 이후 셀/파일 변경됨. 다시 찾으세요(도면 변경 없음)\n");
            System.Windows.MessageBox.Show("셀 스냅샷이 변경되었습니다(STALE_CELL). 다시 진행하세요.",
                "빠이프", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }
        if (!idMap.TryGetValue(applyId, out var oid))
        {
            CommandDispatch.ReportError("매칭 객체 ID를 도면에서 찾을 수 없습니다(NOT_APPLIED).");
            return;
        }

        ed.SetImpliedSelection(new[] { oid });
        ViewTableRecord? previous = ed.GetCurrentView();
        try
        {
            using var tr = db.TransactionManager.StartTransaction();
            var br = (BlockReference)tr.GetObject(oid, OpenMode.ForRead);
            Extents3d ext = br.GeometricExtents;
            double width = Math.Max(ext.MaxPoint.X - ext.MinPoint.X, 1e-6) * 2.5;
            double height = Math.Max(ext.MaxPoint.Y - ext.MinPoint.Y, 1e-6) * 2.5;
            double aspect = previous.Height / previous.Width;
            if (height < width * aspect) height = width * aspect; else width = height / aspect;
            using var target = new ViewTableRecord
            {
                CenterPoint = new Point2d((ext.MinPoint.X + ext.MaxPoint.X) / 2, (ext.MinPoint.Y + ext.MaxPoint.Y) / 2),
                Width = width,
                Height = height,
            };
            ed.SetCurrentView(target);
            tr.Commit();
            ed.WriteMessage("\n빠이프: 번호찾기 적용 완료 — 선택 1건 + 줌(객체 편집 없음), 셀 원문 '" + cell.RawValue + "'\n");
        }
        catch (System.Exception ex)
        {
            try { ed.SetCurrentView(previous); } catch { }
            CommandDispatch.ReportError("줌 실패 — 이전 뷰 복구 시도: " + ex.Message);
        }
        finally
        {
            previous?.Dispose();
        }
    }
}
