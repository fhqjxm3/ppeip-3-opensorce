using System;
using System.Collections.Generic;

namespace ppiep.Core;

public sealed record WindowSwitchCandidate(
    string WindowKey,
    bool IsPinned,
    bool IsPicking = false,
    bool IsSameInstance = false);

public sealed record WindowSwitchDecision(
    string? ReactivateExistingKey,
    IReadOnlyList<string> KeysToClose,
    IReadOnlyList<string> KeysToKeep);

public static class WindowSwitchPolicy
{
    public static WindowSwitchDecision Evaluate(
        string incomingKey,
        IEnumerable<WindowSwitchCandidate> existingWindows,
        bool keepOthersOpen = false)
    {
        string key = (incomingKey ?? string.Empty).Trim();
        var toClose = new List<string>();
        var toKeep = new List<string>();
        if (existingWindows == null)
            return new WindowSwitchDecision(null, toClose, toKeep);

        var candidates = new List<WindowSwitchCandidate>();
        foreach (var c in existingWindows)
        {
            if (c == null || c.IsSameInstance || string.IsNullOrWhiteSpace(c.WindowKey))
                continue;
            candidates.Add(c);
        }

        if (!string.IsNullOrWhiteSpace(key))
        {
            foreach (var c in candidates)
            {
                if (string.Equals(c.WindowKey.Trim(), key, StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var other in candidates)
                        toKeep.Add(other.WindowKey);
                    return new WindowSwitchDecision(c.WindowKey, Array.Empty<string>(), toKeep);
                }
            }
        }

        foreach (var c in candidates)
        {
            if (keepOthersOpen || c.IsPinned || c.IsPicking)
                toKeep.Add(c.WindowKey);
            else
                toClose.Add(c.WindowKey);
        }

        return new WindowSwitchDecision(null, toClose, toKeep);
    }

    public static IReadOnlyList<string> DecideToClose(
        string incomingKey,
        IEnumerable<WindowSwitchCandidate> existingWindows,
        bool keepOthersOpen = false) =>
        Evaluate(incomingKey, existingWindows, keepOthersOpen).KeysToClose;
}
