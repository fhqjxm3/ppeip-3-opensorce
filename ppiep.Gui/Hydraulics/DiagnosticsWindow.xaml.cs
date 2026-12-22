using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using ppiep.Core;

namespace ppiep.Gui;

public partial class DiagnosticsWindow : Window
{
    private const string ProfileNote = "표고차는 선택 노선 방향의 끝점 표고에서 시작점 표고를 뺀 값입니다. 수리·설계 승인은 아닙니다.";
    private DiagnosticsReport? _lastReport;
    private CadNetworkDiagnosticReport? _lastCadReport;
    private IReadOnlyList<CadHydraulicPolyline> _lastCadLines = Array.Empty<CadHydraulicPolyline>();
    private string? _zipTempDir;

    public Func<(IReadOnlyList<CadHydraulicPolyline> Lines, IReadOnlyList<CadHydraulicNodePoint> Points, string Summary)>? RequestScanDrawing { get; set; }
    public Action<Action<(IReadOnlyList<CadHydraulicPolyline> Lines, IReadOnlyList<CadHydraulicNodePoint> Points, string Summary)>>? RequestPickDrawing { get; set; }
    public Action<double, double, string>? RequestZoomToIssue { get; set; }
    public Action<IReadOnlyList<(double X, double Y, string Severity, string Label)>>? RequestMarkIssues { get; set; }
    public Action? RequestClearMarkers { get; set; }

    public DiagnosticsWindow()
    {
        InitializeComponent();
        NoteText.Text = ProfileNote;
        Closed += (_, __) => CleanupTemp();
        foreach (var path in new[] { NetworkPath, RoutePath, LengthsPath, ElevationsPath })
            path.TextChanged += (_, __) => InvalidateReport();
        PrecisionBox.SelectionChanged += (_, __) => InvalidateReport();
    }

    private void CleanupTemp()
    {
        DeleteTemp(_zipTempDir);
        _zipTempDir = null;
    }

    private static void DeleteTemp(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void InvalidateReport()
    {
        _lastReport = null;
        _lastCadReport = null;
        _lastCadLines = Array.Empty<CadHydraulicPolyline>();
        ExportButton.IsEnabled = false;
        SegmentsGrid.ItemsSource = null;
        VisitsGrid.ItemsSource = null;
        IssuesGrid.ItemsSource = null;
        PreviewCanvas.Scene = null;
        GuidePanel.Visibility = Visibility.Visible;
        ResultTabsContainer.Visibility = Visibility.Collapsed;
        SummaryExpander.Visibility = Visibility.Collapsed;
        KpiPanel.Children.Clear();
        foreach (var text in new[] { SumComponents, SumMissing, SumSnapGap, SumPipeCount, SumAdverseSlope,
                                     SumDiameterReduction, SumParallel, SumSelfLoops, SumIsolated, SumRouteStatus,
                                     SumBreaks, SumRepeatedNodes, SumRepeatedLinks, SumUnits })
        {
            text.Text = "";
            text.Visibility = Visibility.Collapsed;
        }
        ErrorText.Text = "";
        NoteText.Text = ProfileNote;
    }

    private void BrowseZip_Click(object sender, RoutedEventArgs e) => PickZip(sender, e);

    private void ScanDrawing_Click(object sender, RoutedEventArgs e)
    {
        if (RequestScanDrawing == null)
        {
            ErrorText.Text = "현재 CAD 도면 진단은 ZWCAD에서 실행할 수 있습니다.";
            return;
        }
        try
        {
            var data = RequestScanDrawing();
            ShowCadReport(data.Lines, data.Points, data.Summary);
        }
        catch (Exception ex)
        {
            InvalidateReport();
            ErrorText.Text = "도면 진단 실패: " + ex.Message;
        }
    }

    private void PickDrawing_Click(object sender, RoutedEventArgs e)
    {
        if (RequestPickDrawing == null)
        {
            ErrorText.Text = "도면에서 관망을 선택하려면 ZWCAD에서 실행하세요.";
            return;
        }
        try
        {
            RequestPickDrawing(data => Dispatcher.BeginInvoke(new Action(() =>
                ShowCadReport(data.Lines, data.Points, data.Summary))));
        }
        catch (Exception ex)
        {
            ErrorText.Text = "관망 선택을 시작하지 못했습니다: " + ex.Message;
        }
    }

    private void ShowCadReport(IReadOnlyList<CadHydraulicPolyline> lines,
        IReadOnlyList<CadHydraulicNodePoint> points, string summary)
    {
        _lastReport = null;
        _lastCadLines = lines ?? Array.Empty<CadHydraulicPolyline>();
        _lastCadReport = NetworkEngineeringDiagnostics.DiagnoseFromCadPolylines(_lastCadLines, points, sourceSummary: summary ?? "현재 도면");
        FillCadReport(_lastCadReport, _lastCadLines);
    }

    private void FillCadReport(CadNetworkDiagnosticReport report, IReadOnlyList<CadHydraulicPolyline> lines)
    {
        IssuesGrid.ItemsSource = report.Issues;
        SegmentsGrid.ItemsSource = report.Segments.Select(s => new SegmentRow
        {
            Index = s.Index,
            OccurrenceId = s.Handle,
            LinkId = s.Handle,
            Direction = "—",
            Length = s.LengthM.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "m",
            DeltaElevation = FormatMeters(s.DeltaElevationM),
            Slope = s.SlopePct.HasValue ? s.SlopePct.Value.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + "%" : "—",
            SlopeStatus = s.StatusText,
            Rounded = "—",
        }).ToList();
        VisitsGrid.ItemsSource = null;
        PreviewCanvas.Scene = NetworkEngineeringDiagnostics.BuildPreviewScene(lines, report);
        GuidePanel.Visibility = Visibility.Collapsed;
        ResultTabsContainer.Visibility = Visibility.Visible;
        SummaryExpander.Visibility = Visibility.Visible;
        ExportButton.IsEnabled = true;
        InfoText.Text = $"관로 {report.PipeCount} · 절점 {report.NodeCount} · 오류 {report.ErrorCount} · 경고 {report.WarningCount}";
        NoteText.Text = report.Has3DElevation ? "도면 관로를 읽기 전용으로 진단했습니다." : "2D 도면은 구배 판정을 보류합니다.";
        int missingEndpointCount = report.Issues.Count(i => i.Code == "MISSING_ENDPOINT");
        int snapGapCount = report.Issues.Count(i => i.Code == "SNAP_GAP");
        int adverseSlopeCount = report.Issues.Count(i => i.Code == "ADVERSE_SLOPE");
        int diameterReductionCount = report.Issues.Count(i => i.Code == "DIAMETER_REDUCTION");
        SetSummaryMetric(SumComponents, $"분리 계통 수: {report.ComponentCount}");
        SetSummaryMetric(SumMissing, $"미접속 단부: {missingEndpointCount}");
        SetSummaryMetric(SumSnapGap, $"스냅 단절: {snapGapCount}");
        SetSummaryMetric(SumPipeCount, $"관로 수: {report.PipeCount}");
        SetSummaryMetric(SumAdverseSlope, report.Has3DElevation ? $"역구배: {adverseSlopeCount}" : "역구배: 판정 보류");
        SetSummaryMetric(SumDiameterReduction, report.Has3DElevation ? $"관경 축소: {diameterReductionCount}" : "관경 축소: -");
        SetSummaryMetric(SumParallel, "", visible: false);
        SetSummaryMetric(SumSelfLoops, "", visible: false);
        SetSummaryMetric(SumIsolated, $"고립 절점: {report.Issues.Count(i => i.Code == "ISOLATED_NODE")}");
        SetSummaryMetric(SumRouteStatus, "", visible: false);
        SetSummaryMetric(SumBreaks, "", visible: false);
        SetSummaryMetric(SumRepeatedNodes, "", visible: false);
        SetSummaryMetric(SumRepeatedLinks, "", visible: false);
        SetSummaryMetric(SumUnits, "", visible: false);
        EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, new[]
        {
            new PreviewKpiBadge("오류", report.ErrorCount.ToString(), IsError: report.ErrorCount > 0),
            new PreviewKpiBadge("경고", report.WarningCount.ToString(), IsWarning: report.WarningCount > 0),
            new PreviewKpiBadge("분리 계통 수", report.ComponentCount.ToString(), IsWarning: report.ComponentCount > 1),
            new PreviewKpiBadge("관로", report.PipeCount.ToString()),
            report.Has3DElevation
                ? new PreviewKpiBadge("역구배", adverseSlopeCount.ToString(), IsError: adverseSlopeCount > 0)
                : new PreviewKpiBadge("역구배", "보류"),
            new PreviewKpiBadge("스냅 단절", snapGapCount.ToString(), IsError: snapGapCount > 0),
            report.Has3DElevation
                ? new PreviewKpiBadge("관경 축소", diameterReductionCount.ToString(), IsError: diameterReductionCount > 0)
                : new PreviewKpiBadge("관경 축소", "-"),
        });
    }

    private void ZoomIssue_Click(object sender, RoutedEventArgs e)
    {
        if (IssuesGrid.SelectedItem is not DiagnosticIssueItem issue) return;
        if (issue.X.HasValue && issue.Y.HasValue)
            RequestZoomToIssue?.Invoke(issue.X.Value, issue.Y.Value, issue.Category);
        else
            ErrorText.Text = "선택한 항목에는 도면 좌표가 없습니다.";
    }

    private void IssuesGrid_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        => ZoomIssue_Click(sender, e);

    private void MarkIssues_Click(object sender, RoutedEventArgs e)
    {
        if (_lastCadReport == null) return;
        var marks = _lastCadReport.Issues.Where(i => i.X.HasValue && i.Y.HasValue)
            .Select(i => (i.X!.Value, i.Y!.Value, i.SeverityText, i.Category)).ToList();
        RequestMarkIssues?.Invoke(marks);
    }

    private void ClearMarks_Click(object sender, RoutedEventArgs e) => RequestClearMarkers?.Invoke();

    private void PickZip(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "빠이프 검진 번들 ZIP 선택",
            Filter = "검진 번들 ZIP (*.zip)|*.zip|모든 파일 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) != true) return;

        InvalidateReport();
        string? staged = null;
        try
        {
            var parts = BundleReader.ReadDiagnosticsParts(File.ReadAllBytes(dlg.FileName));
            staged = Path.Combine(Path.GetTempPath(), "ppiep-bundle-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staged);
            string network = WriteTemp(staged, parts.Network, BundleParts.Network);
            string route = WriteTemp(staged, parts.Route, BundleParts.Route);
            string lengths = WriteTemp(staged, parts.Lengths, BundleParts.Lengths);
            string elevations = WriteTemp(staged, parts.Elevations, BundleParts.Elevations);

            CleanupTemp();
            _zipTempDir = staged;
            staged = null;
            ZipPath.Text = dlg.FileName;
            ZipPath.ToolTip = dlg.FileName;
            NetworkPath.Text = network;
            RoutePath.Text = route;
            LengthsPath.Text = lengths;
            ElevationsPath.Text = elevations;
            InfoText.Text = Path.GetFileName(dlg.FileName);
            Run_Click(sender, e);
        }
        catch (Exception ex)
        {
            ErrorText.Text = "ZIP 열기 실패: " + ex.Message;
            MessageBox.Show(this, ex.Message, "빠이프 — 검진 번들 ZIP", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            DeleteTemp(staged);
        }
    }

    private static string WriteTemp(string directory, byte[] data, string name)
    {
        string path = Path.Combine(directory, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    private void BrowseNetwork_Click(object sender, RoutedEventArgs e) => Pick(NetworkPath);
    private void BrowseRoute_Click(object sender, RoutedEventArgs e) => Pick(RoutePath);
    private void BrowseLengths_Click(object sender, RoutedEventArgs e) => Pick(LengthsPath);
    private void BrowseElevations_Click(object sender, RoutedEventArgs e) => Pick(ElevationsPath);

    private void Pick(TextBox target)
    {
        var dlg = new OpenFileDialog
        {
            Title = "개별 진단 자료 파일 선택",
            Filter = "JSON 파일 (*.json)|*.json|모든 파일 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) != true) return;
        target.Text = dlg.FileName;
        ZipPath.Text = "";
    }

    private void Run_Click(object sender, RoutedEventArgs e)
    {
        InvalidateReport();
        try
        {
            byte[] n = ReadRequired(NetworkPath.Text, "관망(network)");
            byte[] r = ReadRequired(RoutePath.Text, "노선(route)");
            byte[] l = ReadRequired(LengthsPath.Text, "길이(lengths)");
            byte[] elev = ReadRequired(ElevationsPath.Text, "표고(elevations)");
            int precision = int.Parse(((ComboBoxItem)PrecisionBox.SelectedItem).Content.ToString()!);

            var network = NetworkDiagnostics.Diagnose(n);
            var route = RouteInspector.Inspect(n, r);
            var report = ProfileDiagnostics.Diagnose(n, r, l, elev, precision);
            _lastCadReport = NetworkEngineeringDiagnostics.DiagnoseFromReports(network, route, report);

            FillSummary(network, route, report);
            SegmentsGrid.ItemsSource = report.Segments.Select(s => new SegmentRow
            {
                Index = s.OccurrenceIndex,
                OccurrenceId = s.OccurrenceId,
                LinkId = s.LinkId,
                Direction = s.Direction,
                Length = s.Length,
                DeltaElevation = FormatDeltaElevation(s.DeltaDetail, report.Profile.VerticalUnit),
                Slope = FormatSlopePercent(s.SlopeRatio),
                SlopeStatus = FriendlyDiffStatus(s.SlopeRatio.Status),
                Rounded = s.SlopeRatio.Rounded switch { true => "예", false => "아니오", _ => "—" }
            }).ToList();
            VisitsGrid.ItemsSource = report.Visits.Select(v => new VisitRow
            {
                Index = v.VisitIndex,
                NodeId = v.NodeId,
                Distance = v.Distance,
                GroundNode = Show(v.GroundMinusNodeInvert),
                GroundIncoming = Show(v.GroundMinusIncomingInvert),
                GroundOutgoing = Show(v.GroundMinusOutgoingInvert),
                OutIncoming = Show(v.OutgoingMinusIncoming)
            }).ToList();
            IssuesGrid.ItemsSource = _lastCadReport.Issues;
            PreviewCanvas.Scene = NetworkEngineeringDiagnostics.BuildPreviewScene(Array.Empty<CadHydraulicPolyline>(), _lastCadReport);

            _lastReport = report;
            ExportButton.IsEnabled = true;
            GuidePanel.Visibility = Visibility.Collapsed;
            ResultTabsContainer.Visibility = Visibility.Visible;
            SummaryExpander.Visibility = Visibility.Visible;
            string routeStatus = FriendlyRouteStatus(route.Status);
            InfoText.Text = $"관로 구간 {report.Segments.Count} · 절점 검토 {report.Visits.Count} · 노선 {routeStatus}";
            NoteText.Text = ProfileNote;

            EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, new[]
            {
                new PreviewKpiBadge("오류", _lastCadReport.ErrorCount.ToString(), IsError: _lastCadReport.ErrorCount > 0),
                new PreviewKpiBadge("경고", _lastCadReport.WarningCount.ToString(), IsWarning: _lastCadReport.WarningCount > 0),
                new PreviewKpiBadge("노선 상태", routeStatus, IsError: route.Status == "DISCONNECTED"),
                new PreviewKpiBadge("진단 구간", $"{report.Segments.Count}구간"),
                new PreviewKpiBadge("절점 검토", $"{report.Visits.Count}개"),
                new PreviewKpiBadge("단절/고립", $"{route.Breaks.Count}/{network.IsolatedNodes.Count}", IsWarning: route.Breaks.Count > 0 || network.IsolatedNodes.Count > 0),
            });
        }
        catch (Exception ex)
        {
            InvalidateReport();
            ErrorText.Text = "진단 실패: " + ex.Message;
            MessageBox.Show(this, ex.Message, "빠이프 — 입력 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static byte[] ReadRequired(string path, string label)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException($"{label} 파일을 선택하세요.");
        if (!File.Exists(path))
            throw new FileNotFoundException($"{label} 파일을 찾을 수 없습니다: {path}");
        return File.ReadAllBytes(path);
    }

    private static string Show(DiffResult d) => d.Status == "CALCULATED" ? (d.Value ?? "") : FriendlyDiffStatus(d.Status);

    private static string FriendlyRouteStatus(string status) => status switch
    {
        "CONNECTED" => "연결 정상",
        "DISCONNECTED" => "단절",
        _ => "미확정",
    };

    private static string FriendlyDiffStatus(string status) => status switch
    {
        "CALCULATED" => "계산 완료",
        "MISSING" => "표고 자료 없음",
        "NOT_APPLICABLE" => "해당 없음",
        "UNIT_MISMATCH" => "단위 불일치",
        _ => "미확정",
    };

    private static string FormatMeters(double? value) => value.HasValue
        ? value.Value.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + "m"
        : "—";

    private static string FormatDeltaElevation(DiffResult delta, string unit)
    {
        if (delta.Status != "CALCULATED" || !double.TryParse(delta.Value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double value))
            return "—";
        double metersPerUnit = unit.Trim().ToLowerInvariant() switch
        {
            "mm" => 0.001,
            "cm" => 0.01,
            "m" => 1.0,
            "in" => 0.0254,
            "ft" => 0.3048,
            _ => double.NaN,
        };
        return (!double.IsNaN(metersPerUnit) && !double.IsInfinity(metersPerUnit))
            ? (value * metersPerUnit).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + "m"
            : "—";
    }

    private static string FormatSlopePercent(SlopeResult slope)
    {
        if (slope.Status != "CALCULATED" || !double.TryParse(slope.Value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double ratio))
            return "—";
        return (ratio * 100.0).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + "%";
    }

    private void FillSummary(NetworkReport net, RouteReport route, DiagnosticsReport report)
    {
        SetSummaryMetric(SumComponents, $"분리 계통 수: {net.Components.Count}");
        SetSummaryMetric(SumMissing, $"미접속 단부: {net.MissingEndpoints.Count}");
        SetSummaryMetric(SumParallel, $"병렬 관로: {net.ParallelLinks.Count}");
        SetSummaryMetric(SumSelfLoops, $"동일 절점 순환: {net.SelfLoops.Count}");
        SetSummaryMetric(SumIsolated, $"고립 절점: {net.IsolatedNodes.Count}");
        SetSummaryMetric(SumRouteStatus, $"노선 상태: {FriendlyRouteStatus(route.Status)}");
        SumRouteStatus.SetResourceReference(TextBlock.ForegroundProperty, "Host.Text");
        SetSummaryMetric(SumBreaks, $"노선 단절: {route.Breaks.Count}");
        SetSummaryMetric(SumRepeatedNodes, $"중복 절점: {route.RepeatedNodes.Count}");
        SetSummaryMetric(SumRepeatedLinks, $"중복 관로: {route.RepeatedLinks.Count}");
        SetSummaryMetric(SumUnits, $"단위(거리/수직): {report.Profile.DistanceUnit}/{report.Profile.VerticalUnit}");
        SetSummaryMetric(SumSnapGap, "", visible: false);
        SetSummaryMetric(SumPipeCount, "", visible: false);
        SetSummaryMetric(SumAdverseSlope, "", visible: false);
        SetSummaryMetric(SumDiameterReduction, "", visible: false);
    }

    private static void SetSummaryMetric(TextBlock metric, string text, bool visible = true)
    {
        metric.Text = text;
        metric.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        NetworkPath.Text = RoutePath.Text = LengthsPath.Text = ElevationsPath.Text = ZipPath.Text = "";
        InfoText.Text = "검진 번들 ZIP 또는 4개 항목 선택 대기";
        CleanupTemp();
        InvalidateReport();
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_lastReport == null && _lastCadReport == null) return;
        var dlg = new SaveFileDialog
        {
            Title = "진단 보고서 저장",
            Filter = "JSON 파일 (*.json)|*.json",
            FileName = "diagnostics_report.json"
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            object payload = _lastCadLines.Count > 0 && _lastCadReport != null
                ? _lastCadReport
                : (object?)_lastReport ?? _lastCadReport!;
            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(dlg.FileName, json);
            ErrorText.Text = "";
            MessageBox.Show(this, "저장 완료:\n" + dlg.FileName, "빠이프", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ErrorText.Text = "내보내기 실패: " + ex.Message;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}

public sealed class SegmentRow
{
    public int Index { get; set; }
    public string OccurrenceId { get; set; } = "";
    public string LinkId { get; set; } = "";
    public string Direction { get; set; } = "";
    public string Length { get; set; } = "";
    public string DeltaElevation { get; set; } = "";
    public string Slope { get; set; } = "";
    public string SlopeStatus { get; set; } = "";
    public string Rounded { get; set; } = "";
}

public sealed class VisitRow
{
    public int Index { get; set; }
    public string NodeId { get; set; } = "";
    public string Distance { get; set; } = "";
    public string GroundNode { get; set; } = "";
    public string GroundIncoming { get; set; } = "";
    public string GroundOutgoing { get; set; } = "";
    public string OutIncoming { get; set; } = "";
}
