using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ppiep.Gui;

public static class WindowFit
{
    private const double Margin = 0.96;

        private const double MinUsableWidth = 360;

        private const double MinUsableHeight = 300;

    private static bool _hooked;

        public static void Install()
    {
        if (_hooked) return;
        _hooked = true;
        try
        {
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
                new RoutedEventHandler((s, _) => Clamp(s as Window)), true);

            EventManager.RegisterClassHandler(typeof(Window), UIElement.KeyDownEvent,
                new KeyEventHandler((s, e) => OnKeyDown(s as Window, e)), true);
        }
        catch
        {
        }
    }

        private static void OnKeyDown(Window? w, KeyEventArgs e)
    {
        if (w == null || e.Handled) return;
        if (e.Key != Key.Escape) return;
        try
        {
            if (!w.IsVisible) return;
            e.Handled = true;
            w.Close();
        }
        catch
        {
        }
    }

        public static bool Clamp(Window? w)
    {
        if (w == null) return false;
        try
        {
            var work = SystemParameters.WorkArea;
            if (work.Width <= 0 || work.Height <= 0) return false;

            double maxW = Math.Max(320, work.Width * Margin);
            double maxH = Math.Max(240, work.Height * Margin);

            double curW = w.ActualWidth > 0 ? w.ActualWidth : w.Width;
            double curH = w.ActualHeight > 0 ? w.ActualHeight : w.Height;
            if (double.IsNaN(curW) || double.IsNaN(curH)) return false;

            bool tooWide = curW > maxW;
            bool tooTall = curH > maxH;

            if (double.IsNaN(w.MinWidth) || w.MinWidth < MinUsableWidth) w.MinWidth = MinUsableWidth;
            if (double.IsNaN(w.MinHeight) || w.MinHeight < MinUsableHeight) w.MinHeight = MinUsableHeight;

            if (!tooWide && !tooTall)
            {
                w.UpdateLayout();
                return true;
            }

            if (w.MinWidth > maxW) w.MinWidth = maxW;
            if (w.MinHeight > maxH) w.MinHeight = maxH;

            if (tooWide) w.Width = maxW;
            if (tooTall) w.Height = maxH;

            if (w.WindowStartupLocation == WindowStartupLocation.CenterScreen)
            {
                w.Left = work.Left + (work.Width - (tooWide ? maxW : curW)) / 2;
                w.Top = work.Top + (work.Height - (tooTall ? maxH : curH)) / 2;
            }

            w.UpdateLayout();
            return true;
        }
        catch
        {
            return false;
        }
    }
}