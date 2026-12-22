using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using ZwSoft.Windows;
using ppiep.Core;
using ppiep.Gui;

namespace ppiep.Cad.ZWCAD;

public static class RibbonHost
{
    private const string TabId = "PpiepTab";

        private static bool Dark = true;

    public static void InstallOrDefer()
    {
        if (ComponentManager.Ribbon != null) { Install(); return; }
        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        int attempts = 0;
        timer.Tick += (s, e) =>
        {
            try
            {
                attempts++;
                if (ComponentManager.Ribbon != null) { timer.Stop(); Install(); }
                else if (attempts >= 60) timer.Stop();
            }
            catch { timer.Stop(); }
        };
        timer.Start();
    }

    public static void Install()
    {
        var ribbon = ComponentManager.Ribbon;
        if (ribbon == null) return;
        Dark = ppiep.Gui.HostTheme.IsDark(ppiep.Gui.HostTheme.RibbonBackground(ribbon));
        foreach (var existing in ribbon.Tabs)
            if (existing.Id == TabId) return;

        var style = RibbonStyleSnapshot.Learn(ribbon);
        var tab = new RibbonTab { Title = "PPiep", Id = TabId };

        foreach (var panelSpec in RibbonPlan.Build())
        {
            var source = new RibbonPanelSource { Title = panelSpec.Title };
            var smallRow = new List<RibbonItem>();

            foreach (var item in panelSpec.Items)
            {
                var button = CreateButton(item, style);
                if (item.Size == Core.RibbonItemSize.Large)
                {
                    FlushRow(source, smallRow);
                    source.Items.Add(button);
                }
                else
                {
                    smallRow.Add(button);
                    if (smallRow.Count == 3) FlushRow(source, smallRow);
                }
            }
            FlushRow(source, smallRow);
            tab.Panels.Add(new RibbonPanel { Source = source });
        }

        ribbon.Tabs.Add(tab);
        System.Diagnostics.Debug.WriteLine(
            "PPiep 리본 설치: 패널 " + tab.Panels.Count + " · 리본 기능 " + RibbonPlan.PlacedFeatureCount() +
            " · 검색 진입 1 · 학습스타일=" + style.Learned);
    }

    private static RibbonButton CreateButton(RibbonItemSpec item, RibbonStyleSnapshot style)
    {
        bool isLarge = item.Size == Core.RibbonItemSize.Large;
        var button = new RibbonButton
        {
            Text = item.Label,
            Size = isLarge
                ? ZwSoft.Windows.RibbonItemSize.Large
                : ZwSoft.Windows.RibbonItemSize.Standard,
            Orientation = isLarge
                ? System.Windows.Controls.Orientation.Vertical
                : System.Windows.Controls.Orientation.Horizontal,
            LargeImage = isLarge ? FeatureIcons.FromFile(item.Icon32, Dark) : null,
            Image = !isLarge ? FeatureIcons.FromFile(item.Icon16, Dark) : null,
            ShowText = true,
            ShowImage = true,
            ToolTip = BuildToolTip(item),
            CommandHandler = new RelayCommand(_ => Invoke(item.Command)),
        };
        ApplyStyle(button, style);
        return button;
    }

    private static string BuildToolTip(RibbonItemSpec item)
    {
        return item.Label.Replace("\n", " ") + "\n" + item.ToolTip + "\n명령어: " + item.Command;
    }

    private static void ApplyStyle(object target, RibbonStyleSnapshot style)
    {
        try
        {
            var t = target.GetType();
            var family = t.GetProperty("FontFamily", BindingFlags.Public | BindingFlags.Instance);
            if (family != null && family.CanWrite && family.PropertyType == typeof(FontFamily))
                family.SetValue(target, new FontFamily(style.FontFamily));
            var size = t.GetProperty("FontSize", BindingFlags.Public | BindingFlags.Instance);
            if (size != null && size.CanWrite && size.PropertyType == typeof(double))
                size.SetValue(target, style.LabelFontSize);
            var fore = t.GetProperty("Foreground", BindingFlags.Public | BindingFlags.Instance);
            if (fore != null && fore.CanWrite && style.Foreground != null && fore.PropertyType == typeof(Brush))
                fore.SetValue(target, style.Foreground);
        }
        catch {  }
    }

        private static void FlushRow(RibbonPanelSource source, List<RibbonItem> row)
    {
        if (row.Count == 0) return;
        try
        {
            var rowPanel = new RibbonRowPanel();
            for (int i = 0; i < row.Count; i++)
            {
                if (i > 0) rowPanel.Items.Add(new RibbonRowBreak());
                rowPanel.Items.Add(row[i]);
            }
            source.Items.Add(rowPanel);
        }
        catch
        {
            foreach (var b in row) source.Items.Add(b);
        }
        finally
        {
            row.Clear();
        }
    }

    private static void Invoke(string command)
    {
        switch (command)
        {
            case RibbonPlan.SearchCommand:
                CommandGuard.Run(PpiepSearchCommand.ShowSearch, CommandDispatch.ReportError);
                return;
            case RibbonPlan.DocStampCommand:
                DocStampCommand.ShowOnStartup();
                return;
            case "PPIEPGALLERY":
                CommandGuard.Run(PpiepSearchCommand.ShowSearch, CommandDispatch.ReportError);
                return;
            default:
                PpiepSearchCommand.OpenCommand(command);
                return;
        }
    }

    private static void ShowAllFeaturesMenu()
    {
        var theme = Dark ? HostTheme.Dark : HostTheme.Light;
        var menu = new ContextMenu
        {
            MaxHeight = 620,
            Placement = PlacementMode.Mouse,
            FontFamily = new FontFamily(RibbonPlan.DefaultFontFamily),
            Background = theme.CardBrush,
            Foreground = theme.TextBrush,
            BorderBrush = theme.BorderBrush,
            BorderThickness = new Thickness(1),
        };

        int total = 0;
        foreach (var group in FeatureCatalog.Ordered.GroupBy(f => f.Tier))
        {
            menu.Items.Add(new MenuItem
            {
                Header = PanelTitle(group.Key) + " (" + group.Count().ToString() + ")",
                IsEnabled = false,
                FontWeight = FontWeights.Bold,
                Foreground = theme.AccentBrush,
            });
            foreach (var f in group)
            {
                var cmd = f.Command;
                var icon = FeatureIcons.FromFile("ic_" + f.Key + ".png", Dark);
                var item = new MenuItem
                {
                    Header = f.Title + "   ·   " + cmd,
                    ToolTip = f.Description,
                    Icon = icon == null ? null : new Image { Source = icon, Width = 16, Height = 16 },
                };
                item.Click += (_, _) => PpiepSearchCommand.OpenCommand(cmd);
                menu.Items.Add(item);
                total++;
            }
        }
        menu.PlacementTarget = null;
        menu.IsOpen = true;
        System.Diagnostics.Debug.WriteLine("PPiep 도구 드롭다운: " + total + "개 기능");
    }

    private static string PanelTitle(FeatureTier tier) => tier switch
    {
        FeatureTier.Primary => "주요 실무",
        FeatureTier.Design => "설계·편집",
        FeatureTier.Output => "산출·번들",
        _ => "기능",
    };
}
