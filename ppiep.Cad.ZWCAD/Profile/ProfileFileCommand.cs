using System;
using ZwSoft.ZwCAD.Runtime;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ppiep.Core;
using ppiep.Gui;

[assembly: CommandClass(typeof(ppiep.Cad.ZWCAD.ProfileFileCommand))]

namespace ppiep.Cad.ZWCAD;

public class ProfileFileCommand
{
    private static ProfileFileWindow? _activeWindow;

    [CommandMethod("PPPROFILEFILE")]
    public void ProfileFile() => CommandGuard.Run(Run, CommandDispatch.ReportError);

    private void Run()
    {
        if (CadModelessBridge.TryActivateExisting(ref _activeWindow))
            return;

        var window = new ProfileFileWindow();
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;
            var doc = ZwApp.DocumentManager.MdiActiveDocument;
            if (window.SavedXlsxPath != null)
                doc?.Editor.WriteMessage("\n빠이프: 종단파일 저장 완료 — " + window.SavedXlsxPath +
                    " / receipt " + window.SavedReceiptPath + " (원본 불변)\n");
            else if (window.SavedDxfPath != null)
                doc?.Editor.WriteMessage("\n빠이프: 종단 DXF 저장 완료 — " + window.SavedDxfPath + " (원본 보존)\n");
            else
                doc?.Editor.WriteMessage("\n빠이프: 종단파일 미저장 — 생성 취소 또는 미리보기만(도면 변경 없음)\n");
        };

        _activeWindow = window;
        WindowHost.ShowModeless(window);
    }
}
