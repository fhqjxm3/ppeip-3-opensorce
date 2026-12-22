using System;
using System.Collections.Generic;
using System.Windows;
using ppiep.Core;

namespace ppiep.Gui;

public static class LicenseUi
{
        public static string StorePath => LicensePaths.DefaultStorePath;

        public static IReadOnlyList<string> TrialPaths => LicensePaths.DefaultTrialPaths;

        public static EntitlementResult CurrentEntitlement()
        => new EntitlementGate().Evaluate(StorePath, TrialPaths, MachineId.Current(), DateTimeOffset.UtcNow);

        public static bool IsEntitled() => CurrentEntitlement().Kind != EntitlementKind.None;

        public static bool ShowActivation()
    {
        var window = new LicenseWindow(StorePath);
        HostTheme.AttachWindow(window);
        window.ShowDialog();
        return window.IsActivated;
    }

        public static bool EnsureEntitled(Window? candidate = null)
        => EnsureEntitled(candidate, CurrentEntitlement, ShowActivation);

    internal static bool EnsureEntitled(
        Window? candidate,
        Func<EntitlementResult> evaluate,
        Func<bool> showActivation)
    {
        if (candidate is LicenseWindow or DiagnosticsWindow) return true;
        if (evaluate().Kind != EntitlementKind.None) return true;
        return showActivation();
    }

        public static void RunEntitled(Func<Window> factory, Action<Window> show)
    {
        if (!EnsureEntitled(null)) return;
        show(factory());
    }
}
