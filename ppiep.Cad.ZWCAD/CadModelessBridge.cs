using System;
using System.Collections.Concurrent;
using System.Windows;
using ppiep.Core;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.Runtime;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;

[assembly: CommandClass(typeof(ppiep.Cad.ZWCAD.CadModelessBridge))]

namespace ppiep.Cad.ZWCAD;

public sealed class CadModelessBridge
{
    private static readonly ConcurrentQueue<Action<Document>> PendingActions = new();
    private static readonly ConcurrentDictionary<Window, int> PickingWindows = new();

        public static bool IsPicking(Window? window) =>
        window != null && PickingWindows.TryGetValue(window, out int count) && count > 0;

    [CommandMethod("_PPIEP_EXEC")]
    public void ExecutePending()
    {
        while (PendingActions.TryDequeue(out Action<Document>? action))
        {
            Document? doc = ZwApp.DocumentManager.MdiActiveDocument;
            if (doc == null)
            {
                System.Windows.MessageBox.Show(
                    "도면을 먼저 열거나 새로 만드세요.", "빠이프",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                continue;
            }
            CommandGuard.Run(() => action(doc), CommandDispatch.ReportError);
        }
    }

        public static void Dispatch(Action<Document> action)
    {
        if (action == null) return;
        Document? doc = ZwApp.DocumentManager.MdiActiveDocument;
        if (doc == null)
        {
            System.Windows.MessageBox.Show(
                "도면을 먼저 열거나 새로 만드세요.", "빠이프",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        PendingActions.Enqueue(action);
        doc.SendStringToExecute("\x03\x03_PPIEP_EXEC\n", true, false, false);
    }

        public static void DispatchPick(Window window, Action<Document> pickAction)
    {
        if (window == null || pickAction == null) return;
        bool isClosed = false;
        void ReleasePick()
        {
            PickingWindows.AddOrUpdate(window, 0, (_, v) => Math.Max(0, v - 1));
            if (PickingWindows.TryGetValue(window, out int left) && left <= 0)
                PickingWindows.TryRemove(window, out _);
        }
        void OnClosed(object? s, EventArgs e)
        {
            isClosed = true;
            PickingWindows.TryRemove(window, out _);
        }
        window.Closed += OnClosed;
        PickingWindows.AddOrUpdate(window, 1, (_, v) => v + 1);

        try { window.Hide(); }
        catch { }

        Dispatch(doc =>
        {
            try
            {
                pickAction(doc);
            }
            finally
            {
                window.Dispatcher.BeginInvoke(new Action(() =>
                {
                    window.Closed -= OnClosed;
                    ReleasePick();
                    if (isClosed) return;
                    try
                    {
                        if (window.WindowState == WindowState.Minimized)
                            window.WindowState = WindowState.Normal;
                        window.Show();
                        window.Activate();
                    }
                    catch { }
                }));
            }
        });
    }

        public static bool TryActivateExisting<T>(ref T? slot) where T : Window
    {
        if (slot == null) return false;
        if (!slot.IsLoaded && !slot.IsVisible)
        {
            slot = null;
            return false;
        }
        try
        {
            if (slot.WindowState == WindowState.Minimized)
                slot.WindowState = WindowState.Normal;
            slot.Show();
            slot.Activate();
            slot.Focus();
            return true;
        }
        catch
        {
            slot = null;
            return false;
        }
    }
}
