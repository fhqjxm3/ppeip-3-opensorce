using System;
using Microsoft.Win32;

namespace ppiep.Cad.ZWCAD;

internal static class TargetPathPrompt
{
        public static Func<string?> For(string title, string filter) => () =>
    {
        var dlg = new SaveFileDialog
        {
            Title = title,
            Filter = filter,
            OverwritePrompt = false,
        };
        return dlg.ShowDialog() == true ? dlg.FileName : null;
    };
}