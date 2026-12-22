using System;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.EditorInput;
using ZwSoft.ZwCAD.Runtime;
using ppiep.Core;
using ppiep.Gui;

[assembly: CommandClass(typeof(ppiep.Cad.ZWCAD.E2tCommand))]

namespace ppiep.Cad.ZWCAD;

public class E2tCommand
{
    private static E2tWindow? _activeWindow;

    [CommandMethod("PPEXCEL2TABLE")]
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

        var window = new E2tWindow();
        window.RequestPickInsertPoint = onPicked =>
        {
            CadModelessBridge.DispatchPick(window, activeDoc =>
            {
                if (DrawingDataExtractor.TryPickPlacementPoint(activeDoc.Editor, "엑셀→표", out double ox, out double oy))
                    onPicked((ox, oy));
                else
                    onPicked(null);
            });
        };
        window.RequestInsertToCad = (plan, fontSize, alignment, pickedPoint, onDone) =>
        {
            CadModelessBridge.DispatchPick(window, activeDoc =>
            {
                var ed = activeDoc.Editor;
                double ox;
                double oy;
                if (pickedPoint.HasValue)
                {
                    ox = pickedPoint.Value.X;
                    oy = pickedPoint.Value.Y;
                }
                else
                {
                    if (!DrawingDataExtractor.TryPickPlacementPoint(ed, "엑셀→표", out ox, out oy))
                    {
                        ed.WriteMessage("\n빠이프: 엑셀→표 삽입 취소(도면 변경 없음)\n");
                        onDone((true, 0, 0, 0, null));
                        return;
                    }
                    window.Dispatcher.BeginInvoke(new Action(() => window.ApplyInsertPoint((ox, oy))));
                }

                try
                {
                    double viewHeight = 0.0;
                    using (var view = ed.GetCurrentView())
                    {
                        viewHeight = view.Height;
                    }
                    double unitScale = E2tCadTableBuilder.ResolveLegibleUnitScale(
                        fontSize, plan.Grid.Count + 1, viewHeight);
                    ShowcaseDrawingPlan tablePlan = E2tCadTableBuilder.Build(
                        plan, fontSize, alignment, unitScale, ox, oy);
                    var (segments, circles, labels) = EngineeringCrossSectionDrawer.Draw(activeDoc, tablePlan);
                    ed.WriteMessage($"\n빠이프: 엑셀→표 완료 — 선 {segments} · 원 {circles} · 문자 {labels}\n");
                    onDone((false, segments, circles, labels, null));
                }
                catch (System.Exception ex)
                {
                    ed.WriteMessage($"\n빠이프: 엑셀→표 삽입 실패 — {ex.Message}\n");
                    onDone((false, 0, 0, 0, ex.Message));
                }
            });
        };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;
        };

        _activeWindow = window;
        WindowHost.ShowModeless(window);
    }

}
