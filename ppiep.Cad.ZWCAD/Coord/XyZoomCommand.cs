using System;
using System.IO;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.DatabaseServices;
using ZwSoft.ZwCAD.EditorInput;
using ZwSoft.ZwCAD.Geometry;
using ZwSoft.ZwCAD.Runtime;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ppiep.Core;
using ppiep.Gui;

[assembly: CommandClass(typeof(ppiep.Cad.ZWCAD.XyZoomCommand))]

namespace ppiep.Cad.ZWCAD;

public class XyZoomCommand
{
    private static XyZoomWindow? _activeWindow;

    private static string OptionsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ppiep", "options.json");

    [CommandMethod("PPXYZOOM")]
    public void XyZoom() => CommandGuard.Run(Run, CommandDispatch.ReportError);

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

        var ed = doc.Editor;
        double viewWidth;
        using (var current = ed.GetCurrentView())
            viewWidth = current.Width;

        var window = new XyZoomWindow(viewWidth);
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeWindow, window)) _activeWindow = null;
            var plan = window.ApplyPlan;
            var inputs = window.Inputs;
            if (plan == null || inputs == null)
            {
                ZwApp.DocumentManager.MdiActiveDocument?.Editor.WriteMessage("\n빠이프: 줌 적용 안 함 — 계획만 확인(뷰 변경 없음)\n");
                return;
            }
            CadModelessBridge.Dispatch(activeDoc => ExecuteZoom(activeDoc, plan, inputs));
        };

        _activeWindow = window;
        WindowHost.ShowModeless(window);
    }

    private static void ExecuteZoom(Document doc, XyZoomPlan plan, XyZoomInputs inputs)
    {
        var ed = doc.Editor;
        if (!File.Exists(inputs.Path))
        {
            ed.WriteMessage("\n빠이프: 버전 불일치 — 입력 파일 소실. 도면 변경 없음\n");
            return;
        }
        byte[] reread = File.ReadAllBytes(inputs.Path);
        string currentRevision = XyZoomEngine.ComputeRevision(reread, inputs.Sheet, inputs.XCol, inputs.YCol, inputs.FirstRow, inputs.LastRow);
        if (!string.Equals(currentRevision, plan.Revision, StringComparison.Ordinal))
        {
            ed.WriteMessage("\n빠이프: 버전 불일치 — 계획 이후 입력 변경됨. 다시 계획하세요(도면 변경 없음)\n");
            System.Windows.MessageBox.Show("계획 이후 입력 파일/선택이 변경되었습니다(STALE). 다시 진행하세요.",
                "빠이프", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }

        string? o09 = EnsureOption("G-348", "O09");
        if (o09 == null)
        {
            ed.WriteMessage("\n빠이프: O09 선택 취소 — 줌 도면 변경 없음\n");
            return;
        }

        ViewTableRecord? previous = ed.GetCurrentView();
        string effectKey = Guid.NewGuid().ToString("N");
        try
        {
            var ext = plan.Extent;
            double width = ext.MaxX - ext.MinX;
            double height = ext.MaxY - ext.MinY;
            if (width <= 0 || height <= 0)
                throw new InvalidOperationException("extent 폭/높이가 0 — padding 정책 확인 필요");
            double aspect = previous.Height / previous.Width;
            double newWidth = width;
            double newHeight = width * aspect;
            if (newHeight < height) { newHeight = height; newWidth = height / aspect; }
            using var target = new ViewTableRecord
            {
                CenterPoint = new Point2d((ext.MinX + ext.MaxX) / 2, (ext.MinY + ext.MaxY) / 2),
                Width = newWidth,
                Height = newHeight,
            };
            ed.SetCurrentView(target);

            using var after = ed.GetCurrentView();
            bool match = Math.Abs(after.Width - newWidth) <= Math.Max(1e-9, newWidth * 1e-6) &&
                         Math.Abs(after.CenterPoint.X - target.CenterPoint.X) <= Math.Max(1e-9, newWidth * 1e-6) &&
                         Math.Abs(after.CenterPoint.Y - target.CenterPoint.Y) <= Math.Max(1e-9, newWidth * 1e-6);
            if (match)
            {
                var receipt = new ResourceReceipt(effectKey, "viewport", "attempt-1", EffectState.Verified, true, "뷰 readback 일치");
                ed.WriteMessage($"\n빠이프: 줌 적용 완료 — 유효 {plan.ValidCount}점 · 제외 {plan.ExcludedCount} · padding {plan.AppliedPadding}\n");
                System.Windows.MessageBox.Show(
                    $"줌 적용 완료(뷰 다시 읽기 검증).\n유효 {plan.ValidCount}점 · 제외 {plan.ExcludedCount}행\n" +
                    $"extent ({ext.MinX:0.######}, {ext.MinY:0.######}) ~ ({ext.MaxX:0.######}, {ext.MaxY:0.######})\n" +
                    "viewport만 변경되었으며 도형은 생성/수정되지 않았습니다.",
                    "빠이프 — XY 줌", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            }
            else
            {
                string? o03 = EnsureOption("G-348", "O03");
                var receipt = new ResourceReceipt(effectKey, "viewport", "attempt-1", EffectState.UnknownEffect, false,
                    "뷰 readback 불일치 / O03=" + (o03 ?? "취소"));
                ed.WriteMessage("\n빠이프: 줌 UNKNOWN_EFFECT — " + receipt.Diagnostic + "\n");
                RestoreByO09(ed, previous, target, o09);
            }
        }
        catch (System.Exception ex)
        {
            var receipt = new ResourceReceipt(effectKey, "viewport", "attempt-1", EffectState.Failed, false, ex.Message);
            ed.WriteMessage("\n빠이프: 줌 VIEW_FAILED — " + ex.Message + " (O12: 도면 변경 없음 보고)\n");
            RestoreByO09(ed, previous, null, o09);
            System.Windows.MessageBox.Show("줌 적용 실패(VIEW_FAILED): " + ex.Message,
                "빠이프 — 오류", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
        finally
        {
            previous?.Dispose();
        }
    }

    private static void RestoreByO09(Editor ed, ViewTableRecord previous, ViewTableRecord? applied, string o09)
    {
        try
        {
            using var current = ed.GetCurrentView();
            bool unchanged = applied == null ||
                (Math.Abs(current.Width - applied.Width) <= Math.Max(1e-9, applied.Width * 1e-6) &&
                 Math.Abs(current.CenterPoint.X - applied.CenterPoint.X) <= Math.Max(1e-9, applied.Width * 1e-6) &&
                 Math.Abs(current.CenterPoint.Y - applied.CenterPoint.Y) <= Math.Max(1e-9, applied.Width * 1e-6));
            if (o09 == "RESTORE_CHANGED_FIELDS_IF_UNCHANGED_SINCE")
            {
                if (unchanged)
                {
                    ed.SetCurrentView(previous);
                    ed.WriteMessage("\n빠이프: 이전 뷰 복구(O09 RESTORE, 변경 없음 확인)\n");
                }
                else ed.WriteMessage("\n빠이프: 사용자 뷰 변경 감지 — 복구 생략(O09, 후속 변경 보존)\n");
            }
            else
            {
                if (unchanged)
                {
                    ed.SetCurrentView(previous);
                    ed.WriteMessage("\n빠이프: 뷰 불일치 없음 — 이전 뷰 복구 보고(O09 REPORT_DIVERGENCE)\n");
                }
                else ed.WriteMessage("\n빠이프: 뷰 불일치 보고 — 후속 변경 감지, 덮어쓰지 않음(O09 REPORT_DIVERGENCE)\n");
            }
        }
        catch (System.Exception ex)
        {
            CommandDispatch.ReportError("뷰 복구 실패(수동 복구 필요): " + ex.Message);
        }
    }

    private static string? EnsureOption(string featureId, string optionId)
    {
        var store = new FeatureOptionsStore(OptionsPath);
        var load = store.Load();
        if (load.State == OptionsLoadState.Corrupt)
            throw new InvalidOperationException("옵션 저장소 손상 — 줌 적용 불가: " + load.Diagnostic);
        if (store.TryGet(featureId, optionId, out var sel) && sel != null) return sel.AlternativeKey;
        var option = OptionLedger.Find(optionId)
            ?? throw new InvalidOperationException(optionId + " 원장 항목 없음");
        var picker = new OptionChoiceWindow(option);
        WindowHost.ShowModal(picker);
        string? key = picker.SelectedKey;
        if (key == null) return null;
        store.Set(featureId, optionId, key, DateTimeOffset.UtcNow);
        store.Save();
        return key;
    }
}
