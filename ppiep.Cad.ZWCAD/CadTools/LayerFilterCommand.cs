using System;
using System.Collections.Generic;
using System.IO;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.Runtime;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ppiep.Core;
using ppiep.Gui;

[assembly: CommandClass(typeof(ppiep.Cad.ZWCAD.LayerFilterCommand))]

namespace ppiep.Cad.ZWCAD;

public class LayerFilterCommand
{
    private static LayerFilterWindow? _activeWindow;

    [CommandMethod("PPLAYERFILTER")]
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

        var db = doc.Database;
        var layers = new List<string>();
        using (var tr = db.TransactionManager.StartTransaction())
        {
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            foreach (ObjectId id in lt)
            {
                if (tr.GetObject(id, OpenMode.ForRead) is LayerTableRecord ltr)
                    layers.Add(ltr.Name);
            }
            tr.Commit();
        }
        string path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ppiep", "layerfilter-config.json");
        var window = new LayerFilterWindow(layers, path, null, "레이어필터(공통 ELEV/OBS/PAVE)");
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;
            var activeDoc = ZwApp.DocumentManager.MdiActiveDocument;
            if (window.SavedRevision != null)
                activeDoc?.Editor.WriteMessage("\n빠이프: 저장 완료 — 도면 객체는 그대로 두고 목적별 설정만 저장\n");
            else
                activeDoc?.Editor.WriteMessage("\n빠이프: 미저장 — 계획만 또는 취소(도면 변경 없음)\n");
        };

        _activeWindow = window;
        WindowHost.ShowModeless(window);
    }
}
