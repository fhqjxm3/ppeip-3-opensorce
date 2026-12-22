using System.Drawing;
using ZwSoft.ZwCAD.Windows;
using ppiep.Gui;

namespace ppiep.Cad.ZWCAD;

public static class PaletteHost
{
    private static PaletteSet? _paletteSet;
    private static PpiepPalette? _paletteControl;

    public static void Show()
    {
        if (_paletteSet != null) { _paletteSet.Visible = true; return; }
        var ps = new PaletteSet("빠이프");
        bool darkUi = HostTheme.IsDark(HostTheme.RibbonBackground(ZwSoft.Windows.ComponentManager.Ribbon));
        _paletteControl = new PpiepPalette(
            PpiepSearchCommand.OpenCommand,
            () => ppiep.Core.CommandGuard.Run(PpiepSearchCommand.ShowSearch, CommandDispatch.ReportError),
            key => { PpiepSearchCommand.OpenFeature(key); },
            darkUi);
        ps.AddVisual("빠이프", _paletteControl);
        ps.Dock = DockSides.Left;
        ps.Style = PaletteSetStyles.ShowCloseButton | PaletteSetStyles.Snappable;
        ps.Size = new Size(260, 620);
        ps.Visible = true;
        _paletteSet = ps;
    }

        public static void ApplyTheme(bool dark)
    {
        if (_paletteControl == null) return;
        _paletteControl.Dispatcher.BeginInvoke(new System.Action(() => _paletteControl.ApplyTheme(dark)));
    }
}
