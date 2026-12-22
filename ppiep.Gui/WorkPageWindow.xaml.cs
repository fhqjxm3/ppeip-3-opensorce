using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ppiep.Core;

namespace ppiep.Gui;

public partial class WorkPageWindow : Window
{
    private static readonly Regex UnitSuffixRegex = new(@"^(?<num>[-+]?\d+(?:\.\d+)?)\s*(?<unit>mm|cm|m|km|‰|%|deg|°|개|매)$", RegexOptions.Compiled);

    private readonly PageDefinition _page;
    private readonly IPageApplyHost? _host;
    private readonly Action<string>? _runLegacy;
    private readonly List<(Border LabelCell, TextBlock LabelText, Border EditorCell)> _rows = new();
    private bool _hasPreviewRun;

        public WorkPageWindow(PageDefinition page, IPageApplyHost? host = null, Action<string>? runLegacy = null)
    {
        _page = page ?? throw new ArgumentNullException(nameof(page));
        _host = host;
        _runLegacy = runLegacy;
        InitializeComponent();

        var hostBg = HostTheme.TryHostBackground();
        bool isDark = hostBg != null ? HostTheme.IsDark(hostBg) : HostTheme.ResolveHostIsDark();
        HostTheme.Apply(this, isDark);

        Title = "빠이프 — " + page.Title;
        TitleText.Text = page.Title;
        CommandText.Text = page.Command;

        foreach (var p in page.Params)
            (p.Advanced ? AdvParams : BasicParams).Items.Add(BuildPropertyRow(p));

        int adv = page.Params.Count(p => p.Advanced);
        AdvHeader.Text = adv == 0 ? "고급 설정 없음" : $"고급 설정 ({adv})";
        AdvExpander.Visibility = adv > 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var mode in page.Modes)
            ModeCombo.Items.Add(mode);
        if (ModeCombo.Items.Count > 0) ModeCombo.SelectedIndex = 0;
        ModeRowHost.Visibility = page.Modes.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        InspectionList.ItemsSource = page.Inspections;
        InspectionsExpander.Visibility = page.Inspections.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PreviewHintText.Text = string.IsNullOrWhiteSpace(page.Subtitle)
            ? "실시간 미리보기 · 좌측 설정 확인 후 [적용]을 누르세요"
            : $"{page.Subtitle} · 좌측 설정 확인 후 [적용]을 누르세요";
        PreviewCanvas.CompareMode = PreviewCompareMode.After;
        RefreshVisualPreview();

        if (page.Params.Count > 0)
            SetHelp(page.Params[0].Label, BuildParamHelp(page.Params[0]));
        else
            SetHelp(page.Title, page.Subtitle);
    }

    private void RefreshVisualPreview()
    {
        var scene = EngineeringPreviewBuilder.ForWorkPage(_page, CurrentMode());
        PreviewCanvas.Scene = scene;

        EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, scene.Badges);
        KpiPanel.Visibility = scene.Badges.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private FrameworkElement BuildPropertyRow(PageParam p)
    {
        var rowBorder = new Border { BorderThickness = new Thickness(0, 0, 0, 1) };
        rowBorder.SetResourceReference(Border.BorderBrushProperty, "Host.LineSoft");

        var g = new Grid { MinHeight = 27 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var labelCell = new Border
        {
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(8, 0, 6, 0),
            Background = Brushes.Transparent,
        };
        labelCell.SetResourceReference(Border.BorderBrushProperty, "Host.LineSoft");

        var lab = new TextBlock
        {
            Text = p.Label,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        lab.SetResourceReference(TextBlock.ForegroundProperty, "Host.Text");
        labelCell.Child = lab;
        Grid.SetColumn(labelCell, 0);

        var editorCell = new Border
        {
            Padding = new Thickness(6, 0, 6, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
        };

        var match = UnitSuffixRegex.Match(p.Value.Trim());
        var innerGrid = new Grid();
        innerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        innerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var tb = new TextBox
        {
            Text = match.Success ? match.Groups["num"].Value : p.Value,
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            FontFamily = new FontFamily("Consolas, JetBrains Mono"),
            FontSize = 11.5,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = match.Success ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Padding = new Thickness(0),
        };
        tb.SetResourceReference(Control.ForegroundProperty,
            p.Value.Contains("미입력") ? "Host.WarningText" : "Host.Text");
        tb.SetResourceReference(TextBox.CaretBrushProperty, "Host.Text");
        Grid.SetColumn(tb, 0);
        innerGrid.Children.Add(tb);

        if (match.Success)
        {
            var unitTb = new TextBlock
            {
                Text = match.Groups["unit"].Value,
                FontFamily = new FontFamily("Consolas, JetBrains Mono"),
                FontSize = 11,
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            unitTb.SetResourceReference(TextBlock.ForegroundProperty, "Host.SubText");
            Grid.SetColumn(unitTb, 1);
            innerGrid.Children.Add(unitTb);
        }

        editorCell.Child = innerGrid;
        Grid.SetColumn(editorCell, 1);

        var entry = (labelCell, lab, editorCell);
        _rows.Add(entry);

        void ActivateRow()
        {
            HighlightRow(entry);
            SetHelp(p.Label, BuildParamHelp(p));
        }

        labelCell.MouseLeftButtonDown += (_, _) => { ActivateRow(); tb.Focus(); tb.SelectAll(); };
        tb.GotKeyboardFocus += (_, _) => ActivateRow();

        g.Children.Add(labelCell);
        g.Children.Add(editorCell);
        rowBorder.Child = g;
        return rowBorder;
    }

    private void HighlightRow((Border LabelCell, TextBlock LabelText, Border EditorCell) active)
    {
        foreach (var r in _rows)
        {
            bool on = r.LabelCell == active.LabelCell;
            if (on)
            {
                r.LabelCell.SetResourceReference(Border.BackgroundProperty, "Host.Accent");
                r.LabelText.Foreground = Brushes.White;
                r.EditorCell.SetResourceReference(Border.BackgroundProperty, "Host.EditBg");
                r.EditorCell.SetResourceReference(Border.BorderBrushProperty, "Host.Accent");
                r.EditorCell.BorderThickness = new Thickness(1);
            }
            else
            {
                r.LabelCell.Background = Brushes.Transparent;
                r.LabelText.SetResourceReference(TextBlock.ForegroundProperty, "Host.Text");
                r.EditorCell.Background = Brushes.Transparent;
                r.EditorCell.BorderThickness = new Thickness(0);
            }
        }
    }

    private void SetHelp(string title, string desc)
    {
        HelpTitle.Text = title;
        HelpDesc.Text = string.IsNullOrWhiteSpace(desc) ? _page.Subtitle : desc;
    }

    private string BuildParamHelp(PageParam p)
    {
        string scope = p.Advanced ? "고급 설정" : "필수 설정";
        return $"{scope} · 기본값 {p.Value} ({_page.Subtitle})";
    }

    private void OnModeComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        RefreshVisualPreview();
        SetHelp("산출 방식", $"선택됨: {ModeCombo.SelectedItem}");
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnPreview(object sender, RoutedEventArgs e)
    {
        EnsurePreviewSynced();
        StatusText.Text = "미리보기 갱신 완료 · " + _page.Command;
    }

    private void EnsurePreviewSynced()
    {
        _ = PilotPages.RunPreview(_page.FeatureKey);
        _hasPreviewRun = true;
        RefreshVisualPreview();
    }

    private string CurrentMode()
    {
        int idx = ModeCombo.SelectedIndex;
        return idx >= 0 ? "M" + (idx + 1) : "M1";
    }

    private void OnApply(object sender, RoutedEventArgs e)
    {
        if (_runLegacy != null && PilotPages.Find(_page.FeatureKey) == null)
        {
            StatusText.Text = "실행 · " + _page.Command;
            ApplyLog.Append(_page.FeatureKey, _page.Command, "dispatch=LEGACY_COMMAND");
            Close();
            _runLegacy(_page.Command);
            return;
        }

        if (!_hasPreviewRun) EnsurePreviewSynced();

        if (_host == null)
        {
            StatusText.Text = "미리보기 확인 완료 · CAD 연결 시 도면에 반영됩니다.";
            ApplyLog.Append(_page.FeatureKey, _page.Command, "저장 상태: 미반영 (미리보기 전용 · CAD 미연결)");
            return;
        }

        string receipt = _host.Apply(_page, CurrentMode());
        bool applied = receipt.Contains("APPLIED_VERIFIED");
        bool rolled = receipt.Contains("ROLLED_BACK");
        bool refused = receipt.Contains("REFUSED");
        StatusText.Text = applied ? $"도면 적용 완료 ({_page.Command}) · Ctrl+Z 1회 복구 가능"
            : rolled ? "검증 불일치로 변경분을 원복했습니다."
            : refused ? "적용 조건을 충족하지 못했습니다."
            : $"도면 적용 완료 ({_page.Command})";
        ApplyLog.Append(_page.FeatureKey, _page.Command, receipt);
    }
}
