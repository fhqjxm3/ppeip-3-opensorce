using System;
using ZwSoft.ZwCAD.ApplicationServices;
using ZwSoft.ZwCAD.Runtime;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ppiep.Core;
using ppiep.Gui;

[assembly: ExtensionApplication(typeof(ppiep.Cad.ZWCAD.PpiepApp))]

namespace ppiep.Cad.ZWCAD;

public class PpiepApp : IExtensionApplication
{
    public void Initialize()
    {
        Try(LocalErrorLog.Install, "예외 로그");
        Try(InstallUiExceptionLog, "UI 예외 로그");

        try
        {
            DependencyResolver.Register(
                System.IO.Path.GetDirectoryName(typeof(PpiepApp).Assembly.Location) ?? ".");
        }
        catch (System.Exception e)
        {
            ZwApp.DocumentManager.MdiActiveDocument?.Editor.WriteMessage(
                "\n빠이프 의존성 해석기 등록 오류: " + e.Message + "\n");
        }
        Try(ppiep.Gui.WindowFit.Install, "창 크기 클램프");
        Try(ppiep.Gui.WindowIcon.Install, "창 아이콘");
        Try(RibbonHost.InstallOrDefer, "리본");
        ZwApp.SystemVariableChanged += OnSystemVariableChanged;
        ZwApp.Idle += ShowStartupVersion;
    }

    public void Terminate()
    {
        ZwApp.SystemVariableChanged -= OnSystemVariableChanged;
        ZwApp.Idle -= ShowStartupVersion;
    }

    private static void OnSystemVariableChanged(object? sender, SystemVariableChangedEventArgs e)
    {
        if (e == null || !string.Equals(e.Name, "COLORTHEME", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            int? theme = ZwApp.GetSystemVariable("COLORTHEME") switch
            {
                short value => value,
                int value => value,
                _ => null,
            };
            bool dark = HostTheme.ResolveHostIsDark(theme is 0 or 1 ? theme == 0 : (bool?)null);
            PaletteHost.ApplyTheme(dark);
            HostTheme.ApplyToAttachedWindows(dark);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("PPiep COLORTHEME sync: " + ex.Message);
        }
    }

    private static void ShowStartupVersion(object? sender, EventArgs args)
    {
        if ((ZwApp.MainWindow?.Handle ?? IntPtr.Zero) == IntPtr.Zero) return;
        ZwApp.Idle -= ShowStartupVersion;
        try
        {
            ppiep.Gui.StartupVersionPopup.ShowForHost("ZWCAD", typeof(PpiepApp).Assembly, WindowHost.ShowModeless);
        }
        catch (System.Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("PPiep startup version popup: " + ex.Message);
        }
    }

        private static void InstallUiExceptionLog()
    {
        System.Windows.Threading.Dispatcher.CurrentDispatcher.UnhandledException += (_, args) =>
        {
            LocalErrorLog.Record("미처리 예외(UI 디스패처)", args.Exception);
        };
    }

    private static void Try(Action action, string label)
    {
        try { action(); }
        catch (System.Exception e)
        {
            var doc = ZwApp.DocumentManager.MdiActiveDocument;
            doc?.Editor.WriteMessage("\n빠이프 " + label + " 초기화 오류: " + e.Message + "\n");
        }
    }
}
