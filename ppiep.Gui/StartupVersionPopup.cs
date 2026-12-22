using System;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ppiep.Core;

namespace ppiep.Gui;

public static class StartupVersionPopup
{
    public static void ShowForHost(string cadHost, Assembly assembly, Action<Window> showWindow)
    {
        string? versionText = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(versionText) ||
            !Version.TryParse(assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version, out var version))
            return;

        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ppiep", "startup-version", cadHost + ".txt");
        StartupVersionNotice.ShowIfNewer(path, version, () =>
        {
            var button = new Button
            {
                Content = "_확인", HorizontalAlignment = HorizontalAlignment.Right,
                MinWidth = 88, Padding = new Thickness(12, 6, 12, 6), IsDefault = true,
            };
            var content = new StackPanel { Margin = new Thickness(22) };
            content.Children.Add(new TextBlock
            {
                Text = "설치된 PPiep 버전", FontSize = 16, FontWeight = FontWeights.SemiBold,
            });
            content.Children.Add(new TextBlock
            {
                Text = versionText, FontSize = 16, Margin = new Thickness(0, 5, 0, 18),
                TextWrapping = TextWrapping.Wrap,
            });
            content.Children.Add(button);
            var window = new Window
            {
                Title = "PPiep", Content = content, Width = 365, SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
                ResizeMode = ResizeMode.NoResize,
            };
            button.Click += (_, _) => window.Close();
            window.PreviewKeyDown += (_, args) =>
            {
                if (args.Key != System.Windows.Input.Key.Escape) return;
                args.Handled = true;
                window.Close();
            };
            showWindow(window);
            return window.IsVisible;
        });
    }
}
