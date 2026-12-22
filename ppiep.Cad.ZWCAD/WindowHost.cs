using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using ppiep.Gui;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;

namespace ppiep.Cad.ZWCAD;

internal static class WindowHost
{
    private static bool _softwareRenderSet;

        public static void EnsureSoftwareRender()
    {
        if (_softwareRenderSet) return;
        _softwareRenderSet = true;
        try
        {
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        }
        catch
        {
        }
    }

        public static bool? ShowModal(Window window)
    {
        if (window == null) return false;
        if (!LicenseUi.EnsureEntitled(window)) return false;
        HostTheme.AttachWindow(window);
        EnsureSoftwareRender();

        try
        {
            IntPtr main = ZwApp.MainWindow?.Handle ?? IntPtr.Zero;
            if (main != IntPtr.Zero)
            {
                new WindowInteropHelper(window).Owner = main;
            }
        }
        catch
        {
        }

        return window.ShowDialog();
    }

        public static void ShowModeless(Window window) => ShowModeless(window, keepOthersOpen: false);

    public static void ShowModeless(Window window, bool keepOthersOpen)
    {
        if (window == null) return;
        if (!LicenseUi.EnsureEntitled(window)) return;
        HostTheme.AttachWindow(window);
        if (!ActiveWindowManager.RegisterAndEnforcePolicy(window, keepOthersOpen))
            return;
        EnsureSoftwareRender();
        TryEnableModelessKeyboard(window);
        try
        {
            IntPtr main = ZwApp.MainWindow?.Handle ?? IntPtr.Zero;
            if (main != IntPtr.Zero) new WindowInteropHelper(window).Owner = main;
        }
        catch { }
        window.Show();
    }

        public static Dictionary<string, string>? ShowInputForm(string title, string subtitle, params GuiFieldSpec[] fields)
    {
        var dlg = new GuiInputDialog(title, subtitle, fields);
        ShowModal(dlg);
        return dlg.Confirmed ? dlg.Values : null;
    }

    private static void TryEnableModelessKeyboard(Window window)
    {
        try
        {
            var t = Type.GetType(
                "System.Windows.Forms.Integration.ElementHost, WindowsFormsIntegration, Version=4.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35");
            t?.GetMethod("EnableModelessKeyboardInterop", new[] { typeof(Window) })
                ?.Invoke(null, new object[] { window });
        }
        catch
        {
        }
    }
}