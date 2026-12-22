using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using ppiep.Core;

namespace ppiep.Gui;

public partial class NumberFindWindow : Window
{
    private readonly IReadOnlyList<BlockRef> _scope;
    private NumberMatchResult? _result;
    private byte[]? _xlsx;
    private bool _syncing;

    public string? ApplyObjectId { get; private set; }
    public CellSnapshot? ApplyCell { get; private set; }
    public (string Path, string Sheet, string Address)? ApplyInputs { get; private set; }

    public NumberFindWindow(IReadOnlyList<BlockRef> scope)
    {
        _scope = scope;
        InitializeComponent();
        InfoText.Text = $"도면 블록 {scope.Count}개 수집됨";
        UpdateToggleStyles();
    }

    private void StyleToggleButton(Button btn, bool active)
    {
        btn.Tag = active ? "ActivePreviewMode" : null;
        btn.SetResourceReference(Control.BackgroundProperty, active ? "Host.Accent" : "Host.Bg");
        btn.SetResourceReference(Control.BorderBrushProperty, active ? "Host.Accent" : "Host.Border");
        if (active) btn.Foreground = Brushes.White;
        else btn.SetResourceReference(Control.ForegroundProperty, "Host.Text");
    }

    private void UpdateToggleStyles()
    {
        int idx = ZeroBox?.SelectedIndex ?? 0;
        StyleToggleButton(BtnZeroKeep, idx == 0);
        StyleToggleButton(BtnZeroNorm, idx == 1);
    }

    private void OnSelectZeroKeep(object sender, RoutedEventArgs e) => SetZeroPolicy(0);
    private void OnSelectZeroNorm(object sender, RoutedEventArgs e) => SetZeroPolicy(1);

    private void SetZeroPolicy(int idx)
    {
        _syncing = true;
        ZeroBox.SelectedIndex = idx;
        _syncing = false;
        UpdateToggleStyles();
    }

    private void OnZeroComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _syncing) return;
        UpdateToggleStyles();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "번호 셀 XLSX 선택",
            Filter = "Excel 파일 (*.xlsx)|*.xlsx|모든 파일 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) == true)
        {
            XlsxPath.Text = dlg.FileName;
            XlsxPath.ToolTip = dlg.FileName;
            InfoText.Text = $"{Path.GetFileName(dlg.FileName)} · 블록 {_scope.Count}개";
            SetInfo($"파일 선택됨: {Path.GetFileName(dlg.FileName)} — [도면에서 번호 찾기]를 누르세요.");
        }
    }

    private void Find_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(XlsxPath.Text)) throw new ArgumentException("XLSX 파일을 먼저 선택하세요.");
            _xlsx = File.ReadAllBytes(XlsxPath.Text);
            var cell = NumberFinder.ReadCell(_xlsx, SheetBox.Text.Trim(), AddressBox.Text.Trim());
            var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in MappingBox.Text.Split('\n'))
            {
                var t = line.Trim();
                if (t.Length == 0) continue;
                var idx = t.IndexOf(':');
                if (idx <= 0 || idx == t.Length - 1)
                    throw new ArgumentException("매핑 줄 형식: 블록이름:속성태그 — " + t);
                mapping[t.Substring(0, idx).Trim()] = t.Substring(idx + 1).Trim();
            }
            var zero = ZeroBox.SelectedIndex switch
            {
                0 => LeadingZeroPolicy.Preserve,
                1 => LeadingZeroPolicy.Normalize,
                _ => throw new ArgumentException("leading-zero 정책 명시 선택 필수."),
            };
            var cas = CaseBox.SelectedIndex switch
            {
                0 => CasePolicy.Sensitive,
                1 => CasePolicy.Insensitive,
                _ => throw new ArgumentException("대소문자 정책 명시 선택 필수."),
            };
            _result = NumberFinder.Find(cell, _scope, mapping, zero, cas);
            StatusText.Text = _result.Status switch
            {
                NumberMatchStatus.NoMatch => "매칭 0건",
                NumberMatchStatus.Unique => "단일 일치 (1건)",
                _ => $"다중 일치 ({_result.Matches.Count}건)",
            };
            var rows = new List<MatchRow>();
            foreach (var m in _result.Matches)
                rows.Add(new MatchRow { ObjectId = m.ObjectId, BlockName = m.BlockName, Tag = m.AttributeTag, Value = m.AttributeValue });
            MatchGrid.ItemsSource = rows;
            GuidePanel.Visibility = Visibility.Collapsed;
            TablePreviewContainer.Visibility = Visibility.Visible;
            ApplyButton.IsEnabled = _result.Matches.Count > 0;

            EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, new[]
            {
                new PreviewKpiBadge("매칭 상태", _result.Status.ToString(), IsWarning: _result.Status != NumberMatchStatus.Unique),
                new PreviewKpiBadge("검색 건수", $"{_result.Matches.Count}건"),
                new PreviewKpiBadge("셀 원문", string.IsNullOrEmpty(cell.RawValue) ? "(빈 셀)" : cell.RawValue),
                new PreviewKpiBadge("도면 블록", $"{_scope.Count}개"),
            });

            if (_result.Status == NumberMatchStatus.NoMatch)
                SetError("매칭 0건 — 고급 설정의 블록:속성 매핑 또는 셀 원문을 확인하세요.");
            else
                SetInfo("표에서 이동할 블록 행을 선택한 뒤 [선택 행 CAD 줌]을 클릭하세요.");
        }
        catch (Exception ex)
        {
            _result = null;
            ApplyButton.IsEnabled = false;
            StatusText.Text = "";
            MatchGrid.ItemsSource = null;
            GuidePanel.Visibility = Visibility.Visible;
            TablePreviewContainer.Visibility = Visibility.Collapsed;
            KpiPanel.Children.Clear();
            SetError("찾기 실패(미적용): " + ex.Message);
        }
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_result == null || MatchGrid.SelectedItem is not MatchRow row)
        {
            SetError("적용할 매칭 행을 표에서 직접 선택하세요(자동 첫 매칭 금지).");
            return;
        }
        ApplyObjectId = row.ObjectId;
        ApplyCell = _result.Cell;
        ApplyInputs = (XlsxPath.Text, SheetBox.Text.Trim(), AddressBox.Text.Trim());
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        ApplyObjectId = null;
        Close();
    }

    private void SetInfo(string msg)
    {
        ErrorText.Text = msg;
        ErrorText.SetResourceReference(TextBlock.ForegroundProperty, "Host.SubText");
    }

    private void SetError(string msg)
    {
        ErrorText.Text = msg;
        ErrorText.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
    }
}

public sealed class MatchRow
{
    public string ObjectId { get; set; } = "";
    public string BlockName { get; set; } = "";
    public string Tag { get; set; } = "";
    public string Value { get; set; } = "";
}
