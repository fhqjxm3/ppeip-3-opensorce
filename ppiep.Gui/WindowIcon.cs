using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ppiep.Gui;

public static class WindowIcon
{
    private const string ResourceName = "ppiep.Gui.Resources.ppiep_window.png";

    private static ImageSource? _icon;
    private static bool _hooked;
    private static bool _loadFailed;

        public static void Install()
    {
        if (_hooked) return;
        _hooked = true;
        try
        {
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
                new RoutedEventHandler((s, _) => Apply(s as Window)), true);
        }
        catch
        {
        }
    }

        public static bool Apply(Window? w)
    {
        if (w == null) return false;
        try
        {
            if (w.Icon != null) return false;
            var icon = Load();
            if (icon == null) return false;
            w.Icon = icon;
            return true;
        }
        catch
        {
            return false;
        }
    }

        private static ImageSource? Load()
    {
        if (_icon != null || _loadFailed) return _icon;
        try
        {
            var asm = typeof(WindowIcon).Assembly;
            using var s = asm.GetManifestResourceStream(ResourceName);
            if (s == null) { _loadFailed = true; return null; }

            var dec = BitmapDecoder.Create(s, BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            if (dec.Frames.Count == 0) { _loadFailed = true; return null; }
            var best = dec.Frames[0];
            foreach (var f in dec.Frames)
                if (f.PixelWidth > best.PixelWidth) best = f;
            _icon = best;
            if (_icon == null) _loadFailed = true;
        }
        catch
        {
            _loadFailed = true;
        }
        return _icon;
    }
}