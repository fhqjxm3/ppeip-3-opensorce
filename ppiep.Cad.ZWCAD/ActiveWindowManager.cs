using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using ppiep.Core;
using ppiep.Gui;

namespace ppiep.Cad.ZWCAD;

internal static class ActiveWindowManager
{
    private static readonly object Sync = new();
    private static readonly List<Window> Registered = new();

        public static bool RegisterAndEnforcePolicy(Window incoming, bool keepOthersOpen = false)
    {
        if (incoming == null) return false;
        string incomingKey = HostTheme.ResolveWindowKey(incoming);

        List<Window> snapshot;
        lock (Sync)
        {
            PruneDeadLocked();
            snapshot = Registered.ToList();
        }

        var byKey = new Dictionary<string, Window>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<WindowSwitchCandidate>(snapshot.Count);
        foreach (var other in snapshot)
        {
            if (ReferenceEquals(other, incoming)) continue;
            string otherKey = HostTheme.ResolveWindowKey(other);
            if (string.IsNullOrWhiteSpace(otherKey)) continue;
            byKey[otherKey] = other;
            candidates.Add(new WindowSwitchCandidate(
                WindowKey: otherKey,
                IsPinned: HostTheme.GetIsPinned(other),
                IsPicking: CadModelessBridge.IsPicking(other),
                IsSameInstance: false));
        }

        WindowSwitchDecision decision = WindowSwitchPolicy.Evaluate(incomingKey, candidates, keepOthersOpen);
        if (decision.ReactivateExistingKey != null
            && byKey.TryGetValue(decision.ReactivateExistingKey, out Window? existing))
        {
            ActivateWindow(existing);
            return false;
        }

        foreach (string closeKey in decision.KeysToClose)
        {
            if (!byKey.TryGetValue(closeKey, out Window? other)) continue;
            try
            {
                if (other.IsVisible || other.IsLoaded)
                    other.Close();
            }
            catch
            {
            }
        }

        lock (Sync)
        {
            PruneDeadLocked();
            if (!Registered.Any(w => ReferenceEquals(w, incoming)))
            {
                Registered.Add(incoming);
                incoming.Closed += (_, _) => Unregister(incoming);
            }
        }

        return true;
    }

    public static bool TryActivateByKey(string windowKey)
    {
        if (string.IsNullOrWhiteSpace(windowKey)) return false;
        Window? match;
        lock (Sync)
        {
            PruneDeadLocked();
            match = Registered.FirstOrDefault(w =>
                string.Equals(HostTheme.ResolveWindowKey(w), windowKey, StringComparison.OrdinalIgnoreCase));
        }
        if (match == null) return false;
        return ActivateWindow(match);
    }

    public static IReadOnlyList<Window> SnapshotActive()
    {
        lock (Sync)
        {
            PruneDeadLocked();
            return Registered.ToList();
        }
    }

    private static void Unregister(Window window)
    {
        lock (Sync)
        {
            Registered.RemoveAll(w => ReferenceEquals(w, window));
        }
    }

    private static void PruneDeadLocked()
    {
        Registered.RemoveAll(w => w == null || (!w.IsLoaded && !w.IsVisible && !CadModelessBridge.IsPicking(w)));
    }

    private static bool ActivateWindow(Window window)
    {
        try
        {
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;
            window.Show();
            window.Activate();
            window.Focus();
            return true;
        }
        catch
        {
            Unregister(window);
            return false;
        }
    }
}
