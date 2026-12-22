using System;

namespace ppiep.Core;

public static class CommandGuard
{
        public static void Run(Action action, Action<string> report)
    {
        if (action == null) throw new ArgumentNullException(nameof(action));
        if (report == null) throw new ArgumentNullException(nameof(report));
        try
        {
            action();
        }
        catch (Exception ex)
        {
            report(ex.Message);
        }
    }
}
