using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ppiep.Core;
using ppiep.Gui;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ZwDb = ZwSoft.ZwCAD.DatabaseServices;
using ZwEd = ZwSoft.ZwCAD.EditorInput;
using ZwGe = ZwSoft.ZwCAD.Geometry;
using ZwRt = ZwSoft.ZwCAD.Runtime;

namespace ppiep.Cad.ZWCAD;

public sealed class SpeCommand
{
    [ZwRt.CommandMethod("PPSWMMPIPEEXPORT")]
    public void Run()
    {
        var doc = ZwApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        var db = doc.Database;
        var ed = doc.Editor;
        try
        {
            var filter = new ZwEd.SelectionFilter(new[] { new ZwDb.TypedValue(0, "LWPOLYLINE,POLYLINE") });
            var options = new ZwEd.PromptSelectionOptions { MessageForAdding = "\n내보낼 관로 폴리선을 선택하세요: " };
            var selected = ed.GetSelection(options, filter);
            if (selected.Status != ZwEd.PromptStatus.OK || selected.Value == null) return;
            var ids = selected.Value.GetObjectIds().Distinct().ToArray();
            var space = db.CurrentSpaceId;

            SpeOccurrence[] ReadCurrent()
            {
                if (!ReferenceEquals(doc, ZwApp.DocumentManager.MdiActiveDocument) || db.CurrentSpaceId != space)
                    throw new InvalidOperationException("도면 또는 작업 공간이 바뀌었습니다. 다시 선택하세요.");
                var captured = new List<SpeOccurrence>();
                using var read = db.TransactionManager.StartTransaction();
                foreach (var id in ids)
                {
                    var entity = read.GetObject(id, ZwDb.OpenMode.ForRead) as ZwDb.Entity;
                    if (entity == null || entity.OwnerId != space ||
                        (entity is not ZwDb.Polyline && entity is not ZwDb.Polyline2d && entity is not ZwDb.Polyline3d))
                        throw new InvalidOperationException($"객체 {id.Handle}이 현재 작업 공간의 관로 폴리선이 아닙니다.");

                    using var data = entity.GetXDataForApplication(SwmmPipeWorkbook.BindingApp);
                    var raw = data?.AsArray().Select(CaptureField).ToArray() ?? Array.Empty<SpeField>();
                    using var hydraulic = entity.GetXDataForApplication(ConduitHydraulicData.App);
                    var hydraulicFields = hydraulic?.AsArray().Select(CaptureField)
                        .Select(field => field with { Role = "HYDRAULIC" }).ToArray();
                    captured.Add(SwmmPipeWorkbook.Decode(entity.Handle.ToString(), raw) with
                    {
                        HydraulicFields = hydraulicFields,
                    });
                }
                return captured.ToArray();
            }

            var snapshot = ReadCurrent();
            string revision = SwmmPipeWorkbook.Revision(snapshot);
            var window = new SpeWindow(snapshot, () =>
            {
                if (SwmmPipeWorkbook.Revision(ReadCurrent()) != revision)
                    throw new InvalidOperationException("미리 보기 이후 관로 연결 정보가 바뀌었습니다. 다시 선택하세요.");
            }, (path, revision) => CdeCommand.ReadNetworkEdits(doc, path, revision));
            WindowHost.ShowModal(window);
            if (window.SavedPath is string output)
                ed.WriteMessage("\n관거 입력을 저장했습니다. " + output);
        }
        catch (Exception ex)
        {
            ed.WriteMessage("\n관거 입력을 내보내지 못했습니다. " + ex.Message);
        }
    }

    internal static SpeField CaptureField(ZwDb.TypedValue value)
    {
        (string text, string kind) = value.Value switch
        {
            string s => (s, "TEXT"),
            short n => (n.ToString(CultureInfo.InvariantCulture), "INT16"),
            int n => (n.ToString(CultureInfo.InvariantCulture), "INT32"),
            double n => (Number(n), "REAL"),
            byte[] bytes => (BitConverter.ToString(bytes).Replace("-", ""), "HEX"),
            ZwGe.Point3d p => (Number(p.X) + "," + Number(p.Y) + "," + Number(p.Z), "POINT3D"),
            ZwGe.Vector3d v => (Number(v.X) + "," + Number(v.Y) + "," + Number(v.Z), "VECTOR3D"),
            ZwDb.Handle h => (h.ToString(), "HANDLE"),
            ZwDb.ObjectId id => (id.Handle.ToString(), "HANDLE"),
            _ => throw new InvalidOperationException($"그룹 코드 {value.TypeCode}의 값을 읽을 수 없습니다.")
        };
        return new SpeField(value.TypeCode, text, "", kind);
    }

    private static string Number(double n) => n.ToString("R", CultureInfo.InvariantCulture);
}
