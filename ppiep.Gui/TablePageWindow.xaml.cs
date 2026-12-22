using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using ppiep.Core;

namespace ppiep.Gui;

public partial class TablePageWindow : Window
{
    private readonly TablePageDefinition _page;
    private readonly ObservableCollection<Dictionary<string, string>> _rows = new();

    public TablePageWindow(TablePageDefinition page)
    {
        _page = page ?? throw new ArgumentNullException(nameof(page));
        InitializeComponent();
        var hostBg = HostTheme.TryHostBackground();
        if (hostBg != null) HostTheme.Apply(this, HostTheme.IsDark(hostBg));
        Title = "빠이프 — " + page.Title;
        TitleText.Text = page.Title;
        BadgeText.Text = page.Badge;
        SubText.Text = page.Subtitle;
        CommandText.Text = page.Command;

        foreach (var c in page.Columns)
        {
            Grid.Columns.Add(new DataGridTextColumn
            {
                Header = c.Header,
                Binding = new Binding("[" + c.Key + "]"),
                IsReadOnly = true,
                Width = c.Numeric ? new DataGridLength(120) : new DataGridLength(140),
                ElementStyle = MakeCellStyle(c.Numeric),
            });
        }

        foreach (var r in page.SampleRows) _rows.Add(r);
        Grid.ItemsSource = _rows;
        Grid.SelectionChanged += OnSelectionChanged;
        StatusText.Text = "행 " + _rows.Count + " · " + page.FeatureKey + " · 기본 자료";
        PreviewKeyDown += OnKey;
    }

    private static Style MakeCellStyle(bool numeric)
    {
        var st = new Style(typeof(TextBlock));
        st.Setters.Add(new Setter(TextBlock.TextAlignmentProperty,
            numeric ? TextAlignment.Right : TextAlignment.Left));
        st.Setters.Add(new Setter(TextBlock.PaddingProperty, new Thickness(6, 0, 6, 0)));
        st.Setters.Add(new Setter(TextBlock.ForegroundProperty,
            new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE7, 0xED, 0xF9))));
        return st;
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Grid.SelectedItem is not Dictionary<string, string> row)
        {
            RowInfo.Text = "행을 선택하세요";
            return;
        }
        var parts = new List<string>();
        foreach (var c in _page.Columns)
        {
            row.TryGetValue(c.Key, out var v);
            parts.Add(c.Header + " " + (v ?? "-"));
        }
        RowInfo.Text = string.Join("\n", parts);
        InspectText.Text = "표본 행 · 실제 검사는 호스트 데이터 로드 후 실행(NOT_RUN)";
        StatusText.Text = "선택 " + (Grid.SelectedIndex + 1) + "/" + _rows.Count +
                          " · " + _page.FeatureKey + " · 기본 자료";
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; }
        else if (e.Key == Key.E && Keyboard.Modifiers == ModifierKeys.Control) { OnExport(sender, e); e.Handled = true; }
    }

    private void OnExport(object sender, RoutedEventArgs e)
    {
        string receipt = ApplyReceipt.Refused(_page.FeatureKey, _page.Command, "EXPORT_IS_PLAN_ONLY");
        ExportNote.Text = "계획만 생성했습니다 — 파일 쓰기·행 로드는 호스트 단계에서 실행(NOT_RUN).";
        ApplyLog.Append(_page.FeatureKey, _page.Command, receipt);
        StatusText.Text = "내보내기 계획 · " + _page.FeatureKey + " · EXPORT_IS_PLAN_ONLY";
    }

    private void OnReceipts(object sender, RoutedEventArgs e)
    {
        var w = new ReceiptsWindow();
        HostTheme.AttachWindow(w);
        w.ShowDialog();
    }
}
