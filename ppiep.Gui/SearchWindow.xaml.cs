using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ppiep.Core;

namespace ppiep.Gui;

public partial class SearchWindow : Window
{
    private enum ScopeFilter { Production, DirectCad, ExportDiag, All }

    private sealed record Row(SearchHit Hit)
    {
        public string Title => Hit.Title;
        public string Description => Hit.Description;
        public string Command => Hit.Command;
        public System.Windows.Media.ImageSource? Icon
            => Icons.TryGetValue(Hit.Key, out var img) ? img : null;
        public FeatureMaturity Maturity => FeatureMaturityRegistry.Get(Hit.Key);
        public string MaturityText => FeatureMaturityRegistry.BadgeText(Maturity);
        public long UsageCount => FeatureUsageTracker.GetCount(Hit.Key);
        public string UsageCountText => $"(누적 사용횟수 : {UsageCount}회)";
        public string LayoutText => Hit.Layout switch
        {
            FeatureLayout.TablePage => "표",
            FeatureLayout.Palette => "팔레트",
            FeatureLayout.Print => "출력",
            FeatureLayout.Catalog => "카탈로그",
            _ => "작업",
        };
    }

        private static readonly Dictionary<string, System.Windows.Media.ImageSource?> Icons = new(StringComparer.Ordinal);

    private readonly Func<SearchHit, bool> _choose;
    private readonly ObservableCollection<Row> _rows = new();
    private FeatureLayout? _layout;
    private ScopeFilter _scope = ScopeFilter.Production;

    private readonly HostColors _colors;
    private bool _ready;

    public SearchWindow(Func<SearchHit, bool> choose, bool? darkUi = null)
    {
        _choose = choose ?? throw new ArgumentNullException(nameof(choose));
        InitializeComponent();
        _colors = HostTheme.Apply(this, darkUi ?? true);
        BuildIconCache();
        BuildFilters();
        ResultList.ItemsSource = _rows;
        _ready = true;
        Refresh();
        Loaded += (_, __) => { QueryBox.Focus(); QueryBox.SelectAll(); };
    }

    private void BuildIconCache()
    {
        bool dark = ParseLuma(_colors.Bg) < 140;
        Icons.Clear();
        foreach (var f in FeatureCatalog.Ordered)
            Icons[f.Key] = FeatureIcons.GetSmall(f.Key, dark) ?? FeatureIcons.GetSmall("generic", dark);
    }

        private static int ParseLuma(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return 0;
        string s = (hex ?? string.Empty).TrimStart('#');
        if (s.Length < 6) return 0;
        if (!int.TryParse(s.Substring(0, 2), System.Globalization.NumberStyles.HexNumber, null, out int r)) return 0;
        if (!int.TryParse(s.Substring(2, 2), System.Globalization.NumberStyles.HexNumber, null, out int g)) return 0;
        if (!int.TryParse(s.Substring(4, 2), System.Globalization.NumberStyles.HexNumber, null, out int b)) return 0;
        return (r * 299 + g * 587 + b * 114) / 1000;
    }

    private void BuildFilters()
    {
        AddScopeChip($"실무 핵심 ({FeatureMaturityRegistry.ProductionCount})", ScopeFilter.Production);
        AddScopeChip($"실작도 ({FeatureMaturityRegistry.DirectCadCount})", ScopeFilter.DirectCad);
        AddScopeChip($"산출·진단 ({FeatureMaturityRegistry.ExportDiagCount})", ScopeFilter.ExportDiag);
        AddScopeChip($"전체 ({FeatureCatalog.Ordered.Count})", ScopeFilter.All);

        AddChip("작업", FeatureLayout.WorkPage);
        AddChip("표", FeatureLayout.TablePage);
        AddChip("팔레트", FeatureLayout.Palette);
        AddChip("출력", FeatureLayout.Print);
        UpdateChipStyles();
    }

    private void AddScopeChip(string label, ScopeFilter scope)
    {
        var b = new Border
        {
            BorderBrush = _colors.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2),
            Background = _colors.CardBrush,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 5, 4),
            Cursor = Cursors.Hand,
            Tag = scope,
        };
        b.Child = new TextBlock { Text = label, FontSize = 10.5, Foreground = _colors.SubTextBrush };
        b.MouseLeftButtonUp += (_, __) =>
        {
            _scope = scope;
            _layout = null;
            UpdateChipStyles();
            Refresh();
        };
        FilterPanel.Children.Add(b);
    }

    private void AddChip(string label, FeatureLayout? layout)
    {
        var b = new Border
        {
            BorderBrush = _colors.BorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2),
            Background = _colors.CardBrush,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 5, 4),
            Cursor = Cursors.Hand,
            Tag = layout,
        };
        var t = new TextBlock
        {
            Text = label,
            FontSize = 10.5,
            Foreground = _colors.SubTextBrush,
        };
        b.Child = t;
        b.MouseLeftButtonUp += (_, __) =>
        {
            _layout = _layout == layout ? null : layout;
            UpdateChipStyles();
            Refresh();
        };
        FilterPanel.Children.Add(b);
    }

    private void UpdateChipStyles()
    {
        foreach (var child in FilterPanel.Children)
        {
            if (child is Border bd && bd.Child is TextBlock tx)
            {
                bool on = bd.Tag is ScopeFilter sf
                    ? sf == _scope
                    : (bd.Tag as FeatureLayout?) == _layout && _layout.HasValue;
                bd.Background = on ? _colors.AccentBrush : _colors.CardBrush;
                bd.BorderBrush = on ? _colors.AccentBrush : _colors.BorderBrush;
                tx.Foreground = on ? HostTheme.Brush("#FFFFFF") : _colors.SubTextBrush;
            }
        }
    }

        public void ReloadResults() => Refresh();

    private void Refresh()
    {
        if (ResultList == null || CountText == null) return;
        bool prodOnly = _scope == ScopeFilter.Production;
        FeatureMaturity? mat = _scope switch
        {
            ScopeFilter.DirectCad => FeatureMaturity.DirectCad,
            ScopeFilter.ExportDiag => FeatureMaturity.ExportDiag,
            _ => null,
        };
        var hits = FeatureSearch.Query(QueryBox?.Text, limit: 80, layout: _layout, productionOnly: prodOnly, maturity: mat);
        _rows.Clear();
        foreach (var h in hits) _rows.Add(new Row(h));
        if (_rows.Count > 0) ResultList.SelectedIndex = 0;
        CountText.Text = _scope switch
        {
            ScopeFilter.All => $"전체 결과 {_rows.Count} / {FeatureCatalog.Ordered.Count} (실무 핵심 {FeatureMaturityRegistry.ProductionCount})",
            ScopeFilter.DirectCad => $"실작도 {_rows.Count} / {FeatureMaturityRegistry.DirectCadCount} (전체 {FeatureCatalog.Ordered.Count})",
            ScopeFilter.ExportDiag => $"산출·진단 {_rows.Count} / {FeatureMaturityRegistry.ExportDiagCount} (전체 {FeatureCatalog.Ordered.Count})",
            _ => $"실무 핵심 {_rows.Count} / {FeatureMaturityRegistry.ProductionCount} (전체 {FeatureCatalog.Ordered.Count})",
        };
    }

    private void OnQueryChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        Refresh();
    }

        private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; return; }
        if (e.Key == Key.Enter) { ChooseSelected(); e.Handled = true; return; }
        if (e.Key == Key.Down && ResultList.SelectedIndex < _rows.Count - 1)
        {
            ResultList.SelectedIndex++; e.Handled = true; return;
        }
        if (e.Key == Key.Up && ResultList.SelectedIndex > 0)
        {
            ResultList.SelectedIndex--; e.Handled = true;
        }
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e) => ChooseSelected();

    private void ChooseSelected()
    {
        if (ResultList.SelectedItem is not Row row) return;
        var hit = row.Hit;
        if (_choose(hit)) Close();
    }
}