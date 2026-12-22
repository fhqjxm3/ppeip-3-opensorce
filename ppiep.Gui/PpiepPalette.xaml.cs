using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ppiep.Core;

namespace ppiep.Gui;

public partial class PpiepPalette : UserControl
{
    private readonly Action<string> _dispatch;
    private readonly List<(Image Icon, string Key)> _icons = new();
    private bool _dark;

        public PpiepPalette(Action<string> dispatch, Action? openSearch = null, Action<string>? openFeature = null,
        bool? darkUi = null)
    {
        _dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
        InitializeComponent();
        _dark = darkUi ?? true;
        HostTheme.Apply(this, _dark);

        if (openSearch != null)
        {
            var searchButton = new Button
            {
                Style = (Style)Resources["FeatureButton"],
                Content = MakeContent("search", "기능 검색 (ppiep)", "명령·기능명·키워드로 320개 기능 검색", iconSize: 28),
                ToolTip = "PPIEP",
                Margin = new Thickness(0, 0, 0, 4),
            };
            searchButton.Command = new RelayCommand(_ => openSearch());
            FeaturePanel.Children.Add(searchButton);
        }

        if (openFeature != null)
        {
            var recent = RecentFeatures.Items;
            if (recent.Count > 0)
            {
                FeaturePanel.Children.Add(CreateThemedText("최근", "Host.SubText", 10, null, new Thickness(2, 2, 0, 3)));
                foreach (var key in recent)
                {
                    var f = FeatureCatalog.Ordered.FirstOrDefault(x => x.Key == key);
                    if (f == null) continue;
                    var b = new Button
                    {
                        Style = (Style)Resources["FeatureButton"],
                        Content = MakeContent(f.Key, f.Title, f.Command, iconSize: 20),
                        ToolTip = "최근 · " + f.Command,
                    };
                    var captured = f.Key;
                    b.Command = new RelayCommand(_ => openFeature(captured));
                    FeaturePanel.Children.Add(b);
                }
            }
        }

        var production = FeatureCatalog.Ordered.Where(f => FeatureMaturityRegistry.IsProduction(f.Key)).ToList();
        var reviewOnly = FeatureCatalog.Ordered.Where(f => !FeatureMaturityRegistry.IsProduction(f.Key)).ToList();

        FeaturePanel.Children.Add(CreateThemedText($"실무 핵심 기능 ({production.Count})", "Host.AccentText", 10.5, FontWeights.SemiBold, new Thickness(2, 6, 0, 3)));
        foreach (var f in production)
        {
            string badge = FeatureMaturityRegistry.BadgeText(f.Key);
            var desc = $"[{badge}] " + (f.Licensed ? f.Description + " · 라이선스 필요" : f.Description);
            var key = f.Key;
            var cmd = f.Command;
            Action onClick = openFeature != null ? () => openFeature(key) : () => _dispatch(cmd);
            FeaturePanel.Children.Add(MakeButton(key, f.Title, desc, $"{cmd} ({badge})", f.Tier == FeatureTier.Primary, onClick));
        }

        if (reviewOnly.Count > 0)
        {
            FeaturePanel.Children.Add(CreateThemedText($"검토 · 계획 전용 ({reviewOnly.Count})", "Host.SubText", 10.5, FontWeights.SemiBold, new Thickness(2, 10, 0, 3)));
            foreach (var f in reviewOnly)
            {
                var desc = "[검토전용] " + (f.Licensed ? f.Description + " · 라이선스 필요" : f.Description);
                var key = f.Key;
                var cmd = f.Command;
                Action onClick = openFeature != null ? () => openFeature(key) : () => _dispatch(cmd);
                FeaturePanel.Children.Add(MakeButton(key, f.Title, desc, $"{cmd} (검토전용)", false, onClick));
            }
        }

        DocViewerButton.Content = MakeContent("docstamp", "독스탬프 (DOCStamp)",
            "HWP·HWPX·PDF·XLSX·DOCX 열람 및 CAD 스탬프 (DCSP)", iconSize: 24);
        DocViewerButton.Command = new RelayCommand(_ => _dispatch("DCSP"));
        DocViewerButton.ToolTip = "DCSP";

        ShowcaseButton.Content = MakeContent("showcase", "전체 기능 시연 (PPDEMO)",
            "모든 기능을 한 화면에서 시연합니다.", iconSize: 24);
        ShowcaseButton.Command = new RelayCommand(_ => _dispatch(FeatureCatalog.ShowcaseCommand));
        ShowcaseButton.ToolTip = FeatureCatalog.ShowcaseCommand;
    }

    private Button MakeButton(string key, string title, string desc, string command, bool large, Action onClick)
    {
        var b = new Button { Style = (Style)Resources["FeatureButton"], ToolTip = command };
        b.Content = MakeContent(key, title, desc, large ? 28 : 20);
        b.Command = new RelayCommand(_ => onClick());
        return b;
    }

        private object MakeContent(string key, string title, string desc, int iconSize)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var img = new Image
        {
            Source = FeatureIcons.Get(key, _dark),
            Width = iconSize,
            Height = iconSize,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        _icons.Add((img, key));
        Grid.SetColumn(img, 0);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(CreateThemedText(title, "Host.Text", 12, FontWeights.SemiBold, null, wrap: true));
        text.Children.Add(CreateThemedText(desc, "Host.SubText", 10.5, null, new Thickness(0, 1, 0, 0), wrap: true));
        Grid.SetColumn(text, 1);

        grid.Children.Add(img);
        grid.Children.Add(text);
        return grid;
    }

    private static TextBlock CreateThemedText(string text, string brushKey, double fontSize, FontWeight? weight = null, Thickness? margin = null, bool wrap = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = weight ?? FontWeights.Normal,
            Margin = margin ?? new Thickness(0),
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        return tb;
    }

        public void ApplyTheme(bool dark)
    {
        if (_dark == dark) return;
        _dark = dark;
        HostTheme.Apply(this, dark);
        foreach (var (icon, key) in _icons)
            icon.Source = FeatureIcons.Get(key, dark);
    }
}
