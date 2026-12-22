using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ppiep.Core;

namespace ppiep.Gui;

public partial class LayerFilterWindow : Window
{
    private readonly IReadOnlyList<string> _layers;
    private readonly LayerFilterStore _store;
    private readonly FilterPurpose? _fixedPurpose;
    private LayerFilterPlan? _plan;
    private List<string>? _defaults;
    private bool _syncing;

        public string? SavedRevision { get; private set; }

    public LayerFilterWindow(IReadOnlyList<string> layers, string configPath, FilterPurpose? fixedPurpose, string title)
    {
        _layers = layers;
        _store = new LayerFilterStore(configPath);
        _fixedPurpose = fixedPurpose;
        InitializeComponent();
        TitleText.Text = title;
        Title = "빠이프 · " + title;
        InfoText.Text = $"도면 레이어 {layers.Count}개 수집됨";

        if (fixedPurpose != null)
        {
            PurposeBox.SelectedIndex = fixedPurpose.Value switch
            {
                FilterPurpose.Elev => 0, FilterPurpose.Obs => 1, _ => 2,
            };
            PurposeBox.IsEnabled = false;
            BtnPurposeElev.IsEnabled = false;
            BtnPurposeObs.IsEnabled = false;
            BtnPurposePave.IsEnabled = false;
        }
        else
        {
            PurposeBox.SelectedIndex = -1;
        }

        UpdateToggleStyles();
        PlanText.Text = "도면 레이어 " + layers.Count + "개(원문):\n" + string.Join("\n", layers.Take(50));
        EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, new[]
        {
            new PreviewKpiBadge("도면 레이어", $"{layers.Count}개"),
            new PreviewKpiBadge("적용 용도", fixedPurpose?.ToString() ?? "미선택"),
        });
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
        int idx = PurposeBox?.SelectedIndex ?? -1;
        StyleToggleButton(BtnPurposeElev, idx == 0);
        StyleToggleButton(BtnPurposeObs, idx == 1);
        StyleToggleButton(BtnPurposePave, idx == 2);
    }

    private void OnSelectPurposeElev(object sender, RoutedEventArgs e) => SetPurpose(0);
    private void OnSelectPurposeObs(object sender, RoutedEventArgs e) => SetPurpose(1);
    private void OnSelectPurposePave(object sender, RoutedEventArgs e) => SetPurpose(2);

    private void SetPurpose(int idx)
    {
        if (_fixedPurpose != null) return;
        _syncing = true;
        PurposeBox.SelectedIndex = idx;
        _syncing = false;
        UpdateToggleStyles();
    }

    private void OnPurposeComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _syncing) return;
        UpdateToggleStyles();
    }

    private void Plan_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            FilterPurpose? purpose = PurposeBox.SelectedIndex switch
            {
                0 => FilterPurpose.Elev, 1 => FilterPurpose.Obs, 2 => FilterPurpose.Pave,
                _ => null,
            };
            _defaults = DefaultsBox.Text.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            List<LayerRule> rules;
            if (StructuredInputParser.LooksLikeJson(RulesBox.Text))
            {
                rules = JsonSerializer.Deserialize<List<LayerRule>>(RulesBox.Text,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new List<LayerRule>();
            }
            else
            {
                rules = StructuredInputParser.ParseCsvLines(RulesBox.Text)
                    .Where(c => c.Length >= 1 && !string.IsNullOrWhiteSpace(c[0]))
                    .Select(c =>
                    {
                        string? nested = c.Length > 1 && !string.IsNullOrWhiteSpace(c[1]) ? c[1] : null;
                        string colorCond = c.Length > 2 && !string.IsNullOrWhiteSpace(c[2]) ? c[2] : "BYLAYER";
                        ColorMode mode = c.Length > 3 && Enum.TryParse<ColorMode>(c[3], true, out var cm) ? cm : ColorMode.Raw;
                        return new LayerRule(c[0], nested, colorCond, mode);
                    })
                    .ToList();
            }
            string? prev = purpose != null ? _store.LatestRevision(purpose.Value) : null;
            _plan = LayerFilterEngine.PlanChange(purpose, _layers, _defaults, rules,
                ViewportCheck.IsChecked == true, prev);
            var lines = new List<string>
            {
                "목적: " + (purpose?.ToString() ?? "(미선택 — 변경 없음)"),
                "적용범위: " + _plan.ApplicationScope,
                "변경 대상 " + _plan.ChangeTargets.Count + "건: " + string.Join(", ", _plan.ChangeTargets),
                "미해결 후보 " + _plan.UnresolvedCandidates.Count + "건:",
            };
            lines.AddRange(_plan.UnresolvedCandidates.Select(x => "  · " + x));
            if (_plan.Errors.Count > 0)
            {
                lines.Add("오류 " + _plan.Errors.Count + "건:");
                lines.AddRange(_plan.Errors.Select(x => "  ✗ " + x));
            }
            lines.Add("new revision: " + _plan.NewRevision);
            PlanText.Text = string.Join("\n", lines);
            RevisionText.Text = _plan.Errors.Count == 0 && _plan.ChangeTargets.Count > 0
                ? "rev " + _plan.NewRevision.Substring(0, 10) + "…" : "";
            SaveButton.IsEnabled = _plan.Errors.Count == 0 && _plan.ChangeTargets.Count > 0;

            EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, new[]
            {
                new PreviewKpiBadge("적용 용도", purpose?.ToString() ?? "미선택", IsWarning: purpose == null),
                new PreviewKpiBadge("도면 레이어", $"{_layers.Count}개"),
                new PreviewKpiBadge("변경 대상", $"{_plan.ChangeTargets.Count}건"),
                new PreviewKpiBadge("미해결 후보", $"{_plan.UnresolvedCandidates.Count}건", IsWarning: _plan.UnresolvedCandidates.Count > 0),
            });

            if (_plan.Errors.Count > 0) SetError(_plan.Errors[0]);
            else SetInfo("변경 계획 검증 완료 — 저장하려면 [새 버전으로 저장]을 클릭하세요.");
        }
        catch (Exception ex)
        {
            _plan = null;
            SaveButton.IsEnabled = false;
            SetError("계획 실패(도면 변경 없음): " + ex.Message);
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_plan == null || _defaults == null) return;
        try
        {
            string? expected = _store.LatestRevision(_plan.Purpose);
            SavedRevision = _store.Save(_plan, _defaults, expected);
            SetInfo("저장 완료 — 이전 설정은 보존되었습니다.");
            MessageBox.Show(this, "저장했습니다. 이전 설정은 보존되었고, 목적별로 따로 저장되었습니다.",
                "빠이프", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            SetError("저장 실패(원본 변경 감지): " + ex.Message);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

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
