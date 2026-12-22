using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.Runtime;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ppiep.Core;
using ppiep.Gui;

[assembly: CommandClass(typeof(ppiep.Cad.ZWCAD.CoordinateTransformCommand))]

namespace ppiep.Cad.ZWCAD;

public class CoordinateTransformCommand
{
    private static CoordinateTransformWindow? _activeWindow;

    [CommandMethod("PPCOORDTRANS")]
    public void Run() => CommandGuard.Run(RunCore, CommandDispatch.ReportError);

    private void RunCore()
    {
        if (CadModelessBridge.TryActivateExisting(ref _activeWindow))
            return;

        var window = new CoordinateTransformWindow();
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;
            var doc = ZwApp.DocumentManager.MdiActiveDocument;
            if (doc != null)
            {
                if (window.Receipt != "") doc.Editor.WriteMessage("\n빠이프: EDIT 완료 — 결과 열(새 파일·원본 보존·저장 검증 일치)\n");
                else doc.Editor.WriteMessage("\n빠이프: PLAN/미적용 — 쓰기 없음\n");
            }
        };

        _activeWindow = window;
        WindowHost.ShowModeless(window);
    }
}
