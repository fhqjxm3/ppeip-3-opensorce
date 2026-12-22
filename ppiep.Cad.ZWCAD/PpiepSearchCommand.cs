using ppiep.Core;
using ppiep.Gui;
using ZwApp = ZwSoft.ZwCAD.ApplicationServices.Application;
using ZwRt = ZwSoft.ZwCAD.Runtime;

[assembly: ZwRt.CommandClass(typeof(ppiep.Cad.ZWCAD.PpiepSearchCommand))]

namespace ppiep.Cad.ZWCAD;

public class PpiepSearchCommand
{
    private static SearchWindow? _window;

    [ZwRt.CommandMethod("PPIEP")]
    public void Run() => CommandGuard.Run(ShowSearch, CommandDispatch.ReportError);

        public static void ShowSearch()
    {
        if (CadModelessBridge.TryActivateExisting(ref _window) && _window != null)
        {
            _window.ReloadResults();
            return;
        }
        var w = new SearchWindow(hit => OpenFeature(hit.Key));
        w.Closed += (_, __) =>
        {
            if (ReferenceEquals(_window, w)) _window = null;
        };
        WindowHost.ShowModeless(w);
        if (w.IsVisible) _window = w;
    }

        public static bool OpenFeature(string featureKey)
    {
        if (!CommandDispatch.HasDocument())
        {
            System.Windows.MessageBox.Show("도면을 먼저 열거나 새로 만드세요.", "빠이프",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return false;
        }
        var ok = true;
        CommandGuard.Run(
            () =>
            {
                var route = FeatureRouter.For(featureKey);
                RecentFeatures.Push(featureKey);
                FeatureUsageTracker.RecordUse(featureKey, route.Command, "gui");
                switch (route.Kind)
                {
                    case FeatureRouteKind.TablePage:
                        WindowHost.ShowModal(new TablePageWindow(route.Table!));
                        return;
                    case FeatureRouteKind.PilotPage:
                        WindowHost.ShowModal(new WorkPageWindow(route.Pilot!, new CadApplyHost(),
                            cmd => CommandDispatch.Run(cmd)));
                        return;
                    default:
                        CommandDispatch.Run(route.Command);
                        return;
                }
            },
            m => { ok = false; CommandDispatch.ReportError(m); });
        return ok;
    }

        public static void OpenCommand(string command)
    {
        string canonical = FeatureRouter.Canonical(command);
        foreach (var f in FeatureCatalog.Ordered)
        {
            if (!string.Equals(f.Command, canonical, StringComparison.Ordinal)) continue;
            OpenFeature(f.Key);
            return;
        }
        CommandDispatch.Run(canonical);
    }
}