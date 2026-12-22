using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using ppiep.Core;

namespace ppiep.Gui;

public sealed record XyZoomInputs(
    string Path, string Sheet, string XCol, string YCol, int FirstRow, int LastRow);

public partial class XyZoomWindow : Window
{
    private readonly double _viewWidth;
    private XyZoomPlan? _plan;
    private XyZoomInputs? _inputs;
    private bool _applyRequested;
    private bool _syncing;

        public XyZoomPlan? ApplyPlan => _applyRequested ? _plan : null;

        public XyZoomInputs? Inputs => _inputs;

    public XyZoomWindow(double currentViewWidth)
    {
        _viewWidth = currentViewWidth;
        InitializeComponent();
        string vw = currentViewWidth.ToString("0.###", CultureInfo.InvariantCulture);
        ViewWidthText.Text = "현재 뷰 폭: " + vw;
        ViewWidthStatusText.Text = "뷰 폭 " + vw;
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
        int idx = PaddingPolicyBox?.SelectedIndex ?? 0;
        StyleToggleButton(BtnPadFixed, idx == 0);
        StyleToggleButton(BtnPadPct, idx == 1);
    }

    private void OnSelectPadFixed(object sender, RoutedEventArgs e) => SetPadPolicy(0);
    private void OnSelectPadPct(object sender, RoutedEventArgs e) => SetPadPolicy(1);

    private void SetPadPolicy(int idx)
    {
        _syncing = true;
        PaddingPolicyBox.SelectedIndex = idx;
        _syncing = false;
        UpdateToggleStyles();
    }

    private void OnPadComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _syncing) return;
        UpdateToggleStyles();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "좌표 XLSX 선택",
            Filter = "Excel 파일 (*.xlsx)|*.xlsx|모든 파일 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) == true)
        {
            XlsxPath.Text = dlg.FileName;
            XlsxPath.ToolTip = dlg.FileName;
            InfoText.Text = Path.GetFileName(dlg.FileName);
            SetInfo($"파일 선택됨: {Path.GetFileName(dlg.FileName)} — [줌 범위 계산]을 누르세요.");
        }
    }

    private void Sample_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string sampleDir = Path.Combine(DefaultPaths.OutputDirectory, "samples");
            string path = SpatialMinimapSceneBuilder.SaveSampleSurveyWorkbook(sampleDir, forTransform: false);
            XlsxPath.Text = path;
            XlsxPath.ToolTip = path;
            SheetBox.Text = "Sheet1";
            XColBox.Text = "A";
            YColBox.Text = "B";
            FirstRowBox.Text = "2";
            LastRowBox.Text = "7";
            SourceCrsBox.Text = "EPSG:5186";
            TargetCrsBox.Text = "EPSG:5186";
            PaddingValueBox.Text = "25.0";
            InfoText.Text = Path.GetFileName(path);
            Plan_Click(sender, e);
        }
        catch (Exception ex)
        {
            SetError("기준 좌표 생성 실패: " + ex.Message);
        }
    }

    private void Plan_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(XlsxPath.Text)) throw new ArgumentException("XLSX 파일을 선택하세요.");
            if (!File.Exists(XlsxPath.Text)) throw new FileNotFoundException("파일을 찾을 수 없습니다: " + XlsxPath.Text);
            if (!int.TryParse(FirstRowBox.Text.Trim(), out int first) || first < 1)
                throw new ArgumentException("첫 행은 1 이상의 정수.");
            if (!int.TryParse(LastRowBox.Text.Trim(), out int last) || last < first)
                throw new ArgumentException("끝 행이 첫 행보다 작거나 형식 오류.");
            double padding = 0;
            if (!string.IsNullOrWhiteSpace(PaddingValueBox.Text) &&
                !double.TryParse(PaddingValueBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out padding))
                throw new ArgumentException("padding 값은 숫자여야 합니다.");

            byte[] raw = File.ReadAllBytes(XlsxPath.Text);
            string sheet = SheetBox.Text.Trim();
            string xCol = XColBox.Text.Trim();
            string yCol = YColBox.Text.Trim();
            var rows = XyZoomEngine.ReadColumns(raw, sheet, xCol, yCol, first, last);
            string revision = XyZoomEngine.ComputeRevision(raw, sheet, xCol, yCol, first, last);
            var crsPolicy = CrsPolicyBox.SelectedIndex == 1
                ? CrsPolicy.ExternalTransformedInput : CrsPolicy.AssignAndValidate;
            var paddingPolicy = PaddingPolicyBox.SelectedIndex == 1
                ? PaddingPolicy.ViewPercent : PaddingPolicy.FixedPadding;
            string? provenance = string.IsNullOrWhiteSpace(ProvenanceBox.Text) ? null : ProvenanceBox.Text.Trim();

            _plan = XyZoomEngine.Plan(rows, SourceCrsBox.Text.Trim(), TargetCrsBox.Text.Trim(),
                crsPolicy, provenance, paddingPolicy, padding, _viewWidth, revision);
            _inputs = new XyZoomInputs(XlsxPath.Text, sheet, xCol, yCol, first, last);

            var ext = _plan.Extent;
            ExtentText.Text = string.Format(CultureInfo.InvariantCulture,
                "범위: ({0:0.###}, {1:0.###}) ~ ({2:0.###}, {3:0.###}) · 유효 {4}점 · 제외 {5}행",
                ext.MinX, ext.MinY, ext.MaxX, ext.MaxY, _plan.ValidCount, _plan.ExcludedCount);
            var rowsList = new List<XyExcludedRow>();
            foreach (var x in _plan.Excluded)
                rowsList.Add(new XyExcludedRow { Row = x.Row, Reason = x.Reason });
            ExcludedGrid.ItemsSource = rowsList;
            MinimapCanvas.Scene = SpatialMinimapSceneBuilder.BuildXyZoom(rows, _plan);
            TableTab.Header = $"제외 행 표 ({_plan.ExcludedCount})";
            PreviewTabs.SelectedIndex = 0;
            GuidePanel.Visibility = Visibility.Collapsed;
            PreviewTabs.Visibility = Visibility.Visible;
            LossText.Text = string.Join(" | ", _plan.LossReport);
            ApplyButton.IsEnabled = true;
            InfoText.Text = $"유효 {_plan.ValidCount}점 · 제외 {_plan.ExcludedCount}행";
            SetInfo("줌 범위 계산 완료 — [줌 적용 (뷰만 이동)]을 클릭하세요.");

            EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, new[]
            {
                new PreviewKpiBadge("유효 좌표", $"{_plan.ValidCount}점"),
                new PreviewKpiBadge("제외 행", $"{_plan.ExcludedCount}행", IsWarning: _plan.ExcludedCount > 0),
                new PreviewKpiBadge("적용 여백", _plan.AppliedPadding.ToString("0.###", CultureInfo.InvariantCulture)),
                new PreviewKpiBadge("현재 뷰 폭", _viewWidth.ToString("0.###", CultureInfo.InvariantCulture)),
            });
        }
        catch (Exception ex)
        {
            _plan = null;
            _inputs = null;
            ApplyButton.IsEnabled = false;
            ExtentText.Text = "";
            ExcludedGrid.ItemsSource = null;
            MinimapCanvas.Scene = null;
            GuidePanel.Visibility = Visibility.Visible;
            PreviewTabs.Visibility = Visibility.Collapsed;
            KpiPanel.Children.Clear();
            SetError("계획 실패(미적용): " + ex.Message);
            MessageBox.Show(this, ex.Message, "빠이프 — 입력 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_plan == null) return;
        _applyRequested = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _applyRequested = false;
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

public sealed class XyExcludedRow
{
    public int Row { get; set; }
    public string Reason { get; set; } = "";
}
