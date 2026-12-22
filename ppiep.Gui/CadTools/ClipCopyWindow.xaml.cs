using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using ppiep.Core;

namespace ppiep.Gui;

public enum ClipPublishMode { HostClipboard, DxfFile, JsonSnapshot }

public sealed record ClipPublishRequest(ClipPublishMode Mode, string? OutputPath);

public partial class ClipCopyWindow : Window
{
    private ClipBoundary? _boundary;
    private IReadOnlyList<ClipCandidate> _candidates;
    private IReadOnlyList<string> _extractionLoss;
    private ClipCopyPlan? _plan;
    private bool _syncing;

    public ClipPublishRequest? PublishRequest { get; private set; }
    public ClipCopyPlan? Plan => _plan;
    public Action<Action<ClipBoundary, IReadOnlyList<ClipCandidate>, IReadOnlyList<string>>>? RequestSelectFromCad { get; set; }
    public Action<ClipPublishRequest, ClipCopyPlan>? RequestPublish { get; set; }

    public ClipCopyWindow()
        : this(null, Array.Empty<ClipCandidate>(), Array.Empty<string>())
    {
    }

    public ClipCopyWindow(
        ClipBoundary? boundary,
        IReadOnlyList<ClipCandidate> candidates,
        IReadOnlyList<string> extractionLoss)
    {
        _boundary = boundary;
        _candidates = candidates ?? Array.Empty<ClipCandidate>();
        _extractionLoss = extractionLoss ?? Array.Empty<string>();
        InitializeComponent();
        PreviewCanvas.CompareMode = PreviewCompareMode.After;
        UpdateCopyButton();
        UpdateToggleStyles();
        RefreshSummaryText();
        LossText.Text = string.Join(" | ", _extractionLoss);

        PredicateBox.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            UpdateToggleStyles();
            if (_boundary != null) RunPlanCore(showDialogOnError: false);
            else InvalidatePlan();
        };
        ToleranceBox.TextChanged += (_, _) =>
        {
            if (_syncing) return;
            if (_boundary != null) RunPlanCore(showDialogOnError: false);
            else InvalidatePlan();
        };
        ModeBox.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            UpdateCopyButton();
            UpdateToggleStyles();
            if (_boundary != null) RunPlanCore(showDialogOnError: false);
            else InvalidatePlan();
        };

        Loaded += (_, _) =>
        {
            if (_boundary != null) RunPlanCore(showDialogOnError: false);
        };
    }

    private void UpdateToggleStyles()
    {
        void StyleBtn(Button btn, bool active)
        {
            btn.Tag = active ? "ActivePreviewMode" : null;
            btn.SetResourceReference(Control.BackgroundProperty, active ? "Host.Accent" : "Host.Bg");
            btn.SetResourceReference(Control.BorderBrushProperty, active ? "Host.Accent" : "Host.Border");
            if (active) btn.Foreground = Brushes.White;
            else btn.SetResourceReference(Control.ForegroundProperty, "Host.Text");
        }

        int pIdx = PredicateBox?.SelectedIndex ?? 0;
        StyleBtn(BtnPredContained, pIdx == 0);
        StyleBtn(BtnPredCentroid, pIdx == 1);
        StyleBtn(BtnPredIntersects, pIdx == 2);

        int mIdx = ModeBox?.SelectedIndex ?? 0;
        StyleBtn(BtnModeClip, mIdx == 0);
        StyleBtn(BtnModeDxf, mIdx == 1);
        StyleBtn(BtnModeJson, mIdx == 2);
    }

    private void OnSelectPredContained(object sender, RoutedEventArgs e) => SetPredicate(0);
    private void OnSelectPredCentroid(object sender, RoutedEventArgs e) => SetPredicate(1);
    private void OnSelectPredIntersects(object sender, RoutedEventArgs e) => SetPredicate(2);

    private void SetPredicate(int idx)
    {
        _syncing = true;
        PredicateBox.SelectedIndex = idx;
        _syncing = false;
        UpdateToggleStyles();
        if (_boundary != null) RunPlanCore(showDialogOnError: false);
    }

    private void OnSelectModeClip(object sender, RoutedEventArgs e) => SetMode(0);
    private void OnSelectModeDxf(object sender, RoutedEventArgs e) => SetMode(1);
    private void OnSelectModeJson(object sender, RoutedEventArgs e) => SetMode(2);

    private void SetMode(int idx)
    {
        _syncing = true;
        ModeBox.SelectedIndex = idx;
        _syncing = false;
        UpdateCopyButton();
        UpdateToggleStyles();
        if (_boundary != null) RunPlanCore(showDialogOnError: false);
    }

    public void ApplySelection(
        ClipBoundary boundary,
        IReadOnlyList<ClipCandidate> candidates,
        IReadOnlyList<string> extractionLoss)
    {
        _boundary = boundary;
        _candidates = candidates ?? Array.Empty<ClipCandidate>();
        _extractionLoss = extractionLoss ?? Array.Empty<string>();
        RefreshSummaryText();
        RunPlanCore(showDialogOnError: false);
    }

    private void RefreshSummaryText()
    {
        if (_boundary == null)
        {
            SummaryText.Text = "닫힌 경계 폴리선과 복사 후보 객체를 선택하면 즉시 영역 미리보기가 표시됩니다.";
            InfoText.Text = "경계·객체 선택 대기";
        }
        else
        {
            SummaryText.Text = $"선택 완료 · 경계 정점 {_boundary.Vertices.Count}개(폐합) · 후보 {_candidates.Count}개";
            InfoText.Text = $"경계 {_boundary.Vertices.Count}정점 · 후보 {_candidates.Count}개";
        }
    }

    private void SelectFromCad_Click(object sender, RoutedEventArgs e)
    {
        if (RequestSelectFromCad == null)
        {
            SetStatus("도면 선택은 CAD 실행 환경에서 동작합니다.", isError: true);
            return;
        }
        SetStatus("CAD 도면에서 경계 폴리선과 후보 객체를 선택하세요...", isError: false);
        RequestSelectFromCad((b, c, l) => Dispatcher.BeginInvoke(new Action(() => ApplySelection(b, c, l))));
    }

    private ClipPublishMode SelectedMode => ModeBox.SelectedIndex switch
    {
        1 => ClipPublishMode.DxfFile,
        2 => ClipPublishMode.JsonSnapshot,
        _ => ClipPublishMode.HostClipboard,
    };

    private void UpdateCopyButton()
    {
        int count = _plan?.Retained.Count ?? 0;
        string suffix = count > 0 ? $" ({count}개)" : "";
        PublishLabel.Text = SelectedMode switch
        {
            ClipPublishMode.DxfFile => $"_DXF 저장{suffix}",
            ClipPublishMode.JsonSnapshot => $"_JSON 저장{suffix}",
            _ => $"_클립보드 복사{suffix}",
        };
    }

    private void InvalidatePlan()
    {
        _plan = null;
        PublishButton.IsEnabled = false;
        RetainedGrid.ItemsSource = null;
        ExcludedGrid.ItemsSource = null;
        PreviewCanvas.Scene = null;
        KpiPanel.Children.Clear();
        GuidePanel.Visibility = Visibility.Visible;
        PreviewCanvas.Visibility = Visibility.Collapsed;
        DetailGridExpander.Visibility = Visibility.Collapsed;
        LossText.Text = string.Join(" | ", _extractionLoss);
        UpdateCopyButton();
    }

    private void Plan_Click(object sender, RoutedEventArgs e) => RunPlanCore(showDialogOnError: true);

    private void RunPlanCore(bool showDialogOnError)
    {
        try
        {
            if (_boundary == null)
            {
                SetStatus("먼저 좌측 [도면에서 경계·객체 선택…]으로 경계와 후보 객체를 선택하세요.", isError: true);
                return;
            }
            if (string.IsNullOrWhiteSpace(ToleranceBox.Text))
                throw new ArgumentException("공차를 명시하세요(기본값 없음).");
            if (!double.TryParse(ToleranceBox.Text.Trim(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out double tol))
                throw new ArgumentException("공차는 숫자여야 합니다.");

            var predicate = PredicateBox.SelectedIndex switch
            {
                1 => ClipPredicate.CentroidInside,
                2 => ClipPredicate.Intersects,
                _ => ClipPredicate.Contained,
            };
            string revision = ClipCopyEngine.ComputeRevision(_boundary, _candidates, _extractionLoss);
            var plan = ClipCopyEngine.Plan(_boundary, _candidates, predicate, tol, "XY", revision,
                useCadClipboard: SelectedMode == ClipPublishMode.HostClipboard);
            _plan = plan with { LossReport = _extractionLoss.Concat(plan.LossReport).ToArray() };

            var retainedRows = new List<ClipRow>(_plan.Retained.Count);
            foreach (var r in _plan.Retained)
                retainedRows.Add(new ClipRow { Id = r.Id, Kind = r.Kind.ToString(), PointCount = r.Points.Count, Closed = r.Closed ? "예" : "아니오" });
            RetainedGrid.ItemsSource = retainedRows;

            var excludedRows = new List<ExcludedRow>(_plan.Excluded.Count);
            foreach (var x in _plan.Excluded)
                excludedRows.Add(new ExcludedRow { Id = x.Id, Reason = x.Reason });
            ExcludedGrid.ItemsSource = excludedRows;

            var scene = EngineeringPreviewBuilder.ForClipCopy(_boundary, _plan, _candidates);
            PreviewCanvas.Scene = scene;
            EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, scene.Badges);
            GuidePanel.Visibility = Visibility.Collapsed;
            PreviewCanvas.Visibility = Visibility.Visible;
            DetailGridExpander.Visibility = Visibility.Visible;

            LossText.Text = string.Join(" | ", _plan.LossReport);
            PublishButton.IsEnabled = _plan.Retained.Count > 0;
            UpdateCopyButton();

            if (_plan.Retained.Count == 0)
                SetStatus("선택한 기준에 포함되는 객체가 없습니다. 포함 기준을 바꾸거나 [상세 목록]을 확인하세요.", isError: true);
            else
                SetStatus($"선별 완료 — 보존 {_plan.Retained.Count}개 · 제외 {_plan.Excluded.Count}개 · 하단 실행 버튼을 누르세요.", isError: false);
        }
        catch (Exception ex)
        {
            InvalidatePlan();
            SetStatus(ex.Message, isError: true);
            if (showDialogOnError)
                MessageBox.Show(this, ex.Message, "빠이프 — 입력 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Publish_Click(object sender, RoutedEventArgs e)
    {
        if (_plan == null || _plan.Retained.Count == 0) return;
        var mode = SelectedMode;
        string? path = null;
        if (mode != ClipPublishMode.HostClipboard)
        {
            var dlg = new SaveFileDialog
            {
                Title = mode == ClipPublishMode.DxfFile ? "클립 복사 DXF 저장(새 파일)" : "클립 복사 JSON 저장(새 파일)",
                Filter = mode == ClipPublishMode.DxfFile ? "DXF 파일 (*.dxf)|*.dxf" : "JSON 파일 (*.json)|*.json",
                FileName = mode == ClipPublishMode.DxfFile ? "clipcopy.dxf" : "clipcopy.json",
                OverwritePrompt = false,
            };
            if (dlg.ShowDialog(this) != true) return;
            if (File.Exists(dlg.FileName))
            {
                MessageBox.Show(this, "기존 파일은 덮어쓸 수 없습니다 — 새 경로를 지정하세요.",
                    "빠이프", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            path = dlg.FileName;
        }
        PublishRequest = new ClipPublishRequest(mode, path);
        if (RequestPublish != null)
        {
            var req = PublishRequest;
            var plan = _plan;
            Close();
            RequestPublish(req, plan);
            return;
        }
        Close();
    }

    private void PreviewOnly_Click(object sender, RoutedEventArgs e)
    {
        PublishRequest = null;
        Close();
    }

    private void SetStatus(string msg, bool isError)
    {
        ErrorText.Text = msg;
        if (isError)
            ErrorText.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
        else
            ErrorText.SetResourceReference(TextBlock.ForegroundProperty, "Host.SubText");
    }
}

public sealed class ClipRow
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "";
    public int PointCount { get; set; }
    public string Closed { get; set; } = "";
}

public sealed class ExcludedRow
{
    public string Id { get; set; } = "";
    public string Reason { get; set; } = "";
}
