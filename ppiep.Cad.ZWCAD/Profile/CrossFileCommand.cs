using System;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.Runtime;
using ppiep.Core;
using ppiep.Gui;

[assembly: CommandClass(typeof(ppiep.Cad.ZWCAD.CrossFileCommand))]

namespace ppiep.Cad.ZWCAD;

public class CrossFileCommand
{
    private static CrossFileWindow? _activeWindow;

    [CommandMethod("PPCROSSFILE")]
    public void Run() => CommandGuard.Run(RunCore, CommandDispatch.ReportError);

    private void RunCore()
    {
        if (CadModelessBridge.TryActivateExisting(ref _activeWindow))
            return;

        var window = new CrossFileWindow(string.Empty, string.Empty);
        window.PickTargetPath = TargetPathPrompt.For("횡단 template 대상 경로(새 파일·충돌 정책은 창에서 명시)", "Excel 파일 (*.xlsx)|*.xlsx");
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;
            var doc = Application.DocumentManager.MdiActiveDocument;
            if (window.SectionCount != null)
                doc?.Editor.WriteMessage("\n빠이프: 완료 — 단면 " + window.SectionCount + "건(원본 보존·미표본 NULL·목록 파일)\n");
            else
                doc?.Editor.WriteMessage("\n빠이프: 미생성 — 검증 거절 또는 취소(도면 변경 없음)\n");
        };

        _activeWindow = window;
        WindowHost.ShowModeless(window);
    }
}
