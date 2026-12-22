using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using ppiep.Core;

namespace ppiep.Gui;

public partial class SwmmRunWindow : Window
{
    private CancellationTokenSource? _cts;

    public string Receipt { get; private set; } = "";
    public bool DrawCadApproved { get; private set; }
    public SwmmPipelineResult? PipelineResult { get; private set; }
    public ShowcaseDrawingPlan? OverlayPlan { get; private set; }

    public Action<Action<(IReadOnlyList<CadHydraulicPolyline> Lines, IReadOnlyList<CadHydraulicNodePoint> Points, string Summary)?>>? RequestAutoReadCadNetwork { get; set; }
    public Action<Action<(IReadOnlyList<CadHydraulicPolyline> Lines, IReadOnlyList<CadHydraulicNodePoint> Points, string Summary)?>>? RequestPickCadNetwork { get; set; }
    public Action<ShowcaseDrawingPlan, Action<(int Segments, int Circles, int Labels, string? Error)>>? RequestApplyOverlay { get; set; }
    public Action<Action<(int Removed, string? Error)>>? RequestClearOverlay { get; set; }

    public sealed record NodeGridRow(
        string Id,
        string NodeType,
        string AverageDepth,
        string MaximumDepth,
        string MaximumHgl,
        string FloodHours,
        string FloodMaxRate,
        string Status);

    public sealed record LinkGridRow(
        string Id,
        string LinkType,
        string MaxFlow,
        string MaxVelocity,
        string OverFullFlow,
        string OverFullDepth,
        string BothEndsFullHours,
        string Status);

    public SwmmRunWindow()
    {
        InitializeComponent();
        JobDirBox.Text = Path.Combine(DefaultPaths.OutputDirectory, "hydraulic");
        string? engine = PpapSwmmPipeline.FindBundledEngine();
        EngineSourceText.Text = engine == null
            ? "동봉된 수리해석 엔진을 찾을 수 없습니다. PPiep 설치를 확인하세요."
            : "내장 수리해석 엔진 준비됨 · 도면 자동 읽기 및 INP 지원";
        Loaded += (_, _) => ClearOverlayButton.IsEnabled = RequestClearOverlay != null;
    }

        public async void LoadInpAndOptionallyRun(string inpPath, bool autoRun, string? sourceNote = null)
    {
        if (string.IsNullOrWhiteSpace(inpPath) || !RunButton.IsEnabled) return;
        ClearResult();
        InpBox.Text = inpPath;
        if (!string.IsNullOrWhiteSpace(sourceNote))
        {
            KpiSummaryText.Text = sourceNote!;
            PreviewText.Text = sourceNote!;
        }
        else
        {
            PreviewText.Text = "수리해석 INP 준비 완료";
        }
        if (autoRun)
            await RunAnalysisAsync();
    }

        public void LoadCadNetworkAndRun(
        IReadOnlyList<CadHydraulicPolyline> lines,
        IReadOnlyList<CadHydraulicNodePoint> points,
        string sourceSummary)
    {
        if (!RunButton.IsEnabled) return;
        HandleCadNetworkExtracted((lines, points, sourceSummary));
    }

    private bool ReadSettings(out double timeout, out double limit)
    {
        bool timeoutValid = double.TryParse(TimeoutBox.Text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out timeout);
        bool limitValid = double.TryParse(ContinuityBox.Text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out limit);
        if (timeoutValid && limitValid) return true;
        ResultBox.Text = "제한시간과 연속성 오차 한도를 숫자로 입력하세요.";
        ResultTabs.SelectedIndex = 3;
        return false;
    }

    private void ClearResult()
    {
        PipelineResult = null;
        OverlayPlan = null;
        DrawCadApproved = false;
        NodesGrid.ItemsSource = null;
        LinksGrid.ItemsSource = null;
        PreviewCanvas.Scene = null;
        ExportButton.IsEnabled = false;
        DrawCadButton.IsEnabled = false;
        OpenFolderButton.IsEnabled = false;
        KpiSummaryText.Text = "";
        ResultBox.Text = "";
        Receipt = "";
        ResetDiameterStudy();
    }

    private void DisplayResult(SwmmPipelineResult pipe)
    {
        PipelineResult = pipe;
        Receipt = pipe.RunResult.Receipt;
        ResultBox.Text = PpapSwmmPipeline.FormatPractitionerSummary(pipe, InpBox.Text.Trim());
        OpenFolderButton.IsEnabled = Directory.Exists(pipe.RunResult.RunDir);
        if (pipe.ParsedReport != null && pipe.VerifiedInputText != null)
        {
            PreviewText.Text = "결과 검증 통과";
            PopulateParsedViews(pipe.ParsedReport, pipe.VerifiedInputText);
            ExportButton.IsEnabled = true;
            ConfigureDiameterStudy(pipe);
            return;
        }
        PreviewText.Text = pipe.RunResult.Errors.FirstOrDefault() ?? "실행 기록 확인";
        ResultTabs.SelectedIndex = 3;
    }

    private void PopulateParsedViews(SwmmReportParseResult rpt, string inpText)
    {
        string Fmt(double? v) => v.HasValue ? v.Value.ToString("0.###", CultureInfo.InvariantCulture) : "-";

        var floodMap = rpt.NodeFloodings.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        var surNodeSet = new HashSet<string>(rpt.NodeSurcharges.Select(x => x.Id), StringComparer.OrdinalIgnoreCase);
        NodesGrid.ItemsSource = rpt.NodeDepths.Select(n =>
        {
            bool fl = floodMap.TryGetValue(n.Id, out var nf);
            bool sr = surNodeSet.Contains(n.Id);
            string status = fl ? "범람" : (sr ? "압력" : "정상");
            return new NodeGridRow(
                n.Id, n.NodeType, Fmt(n.AverageDepth), Fmt(n.MaximumDepth), Fmt(n.MaximumHgl),
                fl ? Fmt(nf!.HoursFlooded) : "-", fl ? Fmt(nf!.MaximumRate) : "-", status);
        }).ToList();

        var surLinkMap = rpt.ConduitSurcharges.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        LinksGrid.ItemsSource = rpt.LinkFlows.Select(l =>
        {
            bool sr = surLinkMap.TryGetValue(l.Id, out var ls);
            bool isFullFlow = (l.MaxOverFullFlow ?? 0) >= 1.0;
            bool isSurcharged = isFullFlow || sr;
            bool isFullDepth = !isSurcharged && (l.MaxOverFullDepth ?? 0) >= 0.99;
            string status = isSurcharged
                ? (sr && !isFullFlow
                    ? "만관 (SWMM 만관표)"
                    : (l.MaxOverFullFlow ?? 0) > 1.0 ? "만관/과부하" : "만관")
                : isFullDepth ? "만수" : "정상";
            return new LinkGridRow(
                l.Id, l.LinkType, Fmt(l.MaxAbsFlow), Fmt(l.MaxVelocity),
                Fmt(l.MaxOverFullFlow), Fmt(l.MaxOverFullDepth),
                sr ? Fmt(ls!.HoursBothEndsFull) : "-",
                status);
        }).ToList();

        var summaryGeometry = SwmmCadOverlayBuilder.ParseGeometry(inpText);
        var conduitStates = SwmmCadOverlayBuilder.SummarizeConduitStates(summaryGeometry, rpt);
        KpiSummaryText.Text =
            $"수리해석 ({SwmmCadOverlayBuilder.FormatRoutingMethod(rpt.RoutingMethod)} · {SwmmCadOverlayBuilder.FormatFlowUnit(rpt.FlowUnits)}) | " +
            $"절점 {rpt.NodeDepths.Count} (범람 {rpt.NodeFloodings.Count}) · 관로 {summaryGeometry.Links.Count} ({SwmmCadOverlayBuilder.FormatConduitStateSummary(conduitStates.SurchargedCount, conduitStates.FullDepthCount)}) · " +
            $"연속성 오차 {Fmt(rpt.RoutingContinuityErrorPct)}%";

        string lengthUnit = rpt.FlowUnits is "CFS" or "GPM" or "MGD" ? "ft" : "m";
        NodeAverageColumn.Header = $"평균수심({lengthUnit})";
        NodeMaximumColumn.Header = $"최대수심({lengthUnit})";
        NodeHglColumn.Header = $"최대HGL({lengthUnit})";
        FloodRateColumn.Header = $"최대범람량({SwmmCadOverlayBuilder.FormatFlowUnit(rpt.FlowUnits)})";
        LinkFlowColumn.Header = $"최대유량({SwmmCadOverlayBuilder.FormatFlowUnit(rpt.FlowUnits)})";
        LinkVelocityColumn.Header = $"최대유속({lengthUnit}/s)";

        try
        {
            var geometry = SwmmCadOverlayBuilder.ParseGeometry(inpText);
            var ids = new HashSet<string>(rpt.NodeDepths.Select(node => node.Id), StringComparer.Ordinal);
            if (!ids.SetEquals(geometry.NodeCoordinates.Keys))
                throw new InvalidDataException("모든 해석 절점에 [COORDINATES] 좌표가 필요합니다.");
            if (new PPAP.Swmm.InpDocument(inpText).Rows("VERTICES").Length > 0)
                throw new InvalidDataException("[VERTICES]가 있는 관로의 CAD 적용은 지원하지 않습니다.");
            OverlayPlan = SwmmCadOverlayBuilder.Build(inpText, rpt);
            PreviewCanvas.Scene = SwmmCadOverlayBuilder.BuildPreviewScene(inpText, rpt, OverlayPlan);
            DrawCadButton.IsEnabled = true;
            ResultTabs.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            OverlayPlan = null;
            PreviewCanvas.EmptyMessage = "도면 미리보기: " + ex.Message;
            ResultBox.Text += Environment.NewLine + PreviewCanvas.EmptyMessage;
            PreviewText.Text = PreviewCanvas.EmptyMessage;
            ResultTabs.SelectedIndex = 1;
        }
    }

    private async void OnPlan(object s, RoutedEventArgs e)
    {
        ClearResult();
        if (!ReadSettings(out double timeout, out double limit)) return;
        SetBusyState(true, cancellable: false);
        try
        {
            string inp = InpBox.Text.Trim();
            string root = JobDirBox.Text.Trim();
            var plan = await System.Threading.Tasks.Task.Run(() => PpapSwmmPipeline.Plan(inp, root, timeout, limit));
            ResultBox.Text = PpapSwmmPipeline.FormatPractitionerSummary(plan, inp);
            PreviewText.Text = plan.Errors.Count == 0 ? "입력 검사 통과" : "입력 검사 실패";
            ResultTabs.SelectedIndex = 3;
        }
        finally
        {
            SetBusyState(false);
        }
    }

    private async void OnRun(object s, RoutedEventArgs e) => await RunAnalysisAsync();

    private async Task RunAnalysisAsync()
    {
        ClearResult();
        if (!ReadSettings(out double timeout, out double limit)) return;
        using var cancellation = new CancellationTokenSource();
        _cts = cancellation;
        SetBusyState(true);
        PreviewText.Text = "수리해석 실행 중…";
        try
        {
            var result = await PpapSwmmPipeline.RunAsync(InpBox.Text.Trim(), JobDirBox.Text.Trim(), timeout, limit, cancellation.Token);
            DisplayResult(result);
        }
        catch (Exception ex)
        {
            ClearResult();
            ResultBox.Text = "실행 오류: " + ex.Message;
            ResultTabs.SelectedIndex = 3;
        }
        finally
        {
            _cts = null;
            SetBusyState(false);
        }
    }

    private void OnAutoReadCad(object s, RoutedEventArgs e)
    {
        if (RequestAutoReadCadNetwork == null)
        {
            PreviewText.Text = "CAD 도면이 연결되지 않았습니다.";
            return;
        }
        PreviewText.Text = "현재 CAD 도면에서 관망을 자동 인식하는 중…";
        RequestAutoReadCadNetwork(extracted =>
            Dispatcher.BeginInvoke(new Action(() => HandleCadNetworkExtracted(extracted))));
    }

    private void OnPickCad(object s, RoutedEventArgs e)
    {
        if (RequestPickCadNetwork == null)
        {
            PreviewText.Text = "CAD 도면이 연결되지 않았습니다.";
            return;
        }
        PreviewText.Text = "CAD 도면에서 관망 객체(폴리선·선·점)를 선택하세요…";
        RequestPickCadNetwork(extracted =>
            Dispatcher.BeginInvoke(new Action(() => HandleCadNetworkExtracted(extracted))));
    }

    private async void HandleCadNetworkExtracted(
        (IReadOnlyList<CadHydraulicPolyline> Lines, IReadOnlyList<CadHydraulicNodePoint> Points, string Summary)? extracted)
    {
        try
        {
            if (extracted == null || extracted.Value.Lines.Count == 0)
            {
                string msg = "도면에서 관로(폴리선·선)를 찾지 못했습니다. [도면 선택…]으로 지정하거나 [예시]로 시험하세요.";
                KpiSummaryText.Text = msg;
                PreviewText.Text = msg;
                return;
            }

            var conv = CadToSwmmInpBuilder.BuildFromCadPolylines(extracted.Value.Lines, extracted.Value.Points);
            if (!conv.Success)
            {
                string err = conv.ErrorMessage ?? "도면 관망 변환에 실패했습니다.";
                KpiSummaryText.Text = err;
                PreviewText.Text = err;
                ResultBox.Text = err;
                return;
            }

            string workRoot = string.IsNullOrWhiteSpace(JobDirBox.Text)
                ? Path.Combine(DefaultPaths.OutputDirectory, "hydraulic")
                : JobDirBox.Text.Trim();
            string inpDir = Path.Combine(workRoot, "cad_inputs");
            string inpPath = CadToSwmmInpBuilder.SaveInpFile(conv.InpText, inpDir, "cad_hydraulic");
            string srcSummary = string.IsNullOrWhiteSpace(extracted.Value.Summary)
                ? conv.Summary
                : $"{extracted.Value.Summary} → {conv.Summary}";

            ClearResult();
            InpBox.Text = inpPath;
            KpiSummaryText.Text = srcSummary;
            PreviewText.Text = "도면 관망 변환 완료 — 수리해석 자동 실행 중…";
            await RunAnalysisAsync();
            if (conv.Warnings.Count > 0 && PipelineResult?.ParsedReport != null)
                PreviewText.Text = $"도면 수리해석 완료 · {string.Join(" · ", conv.Warnings)}";
        }
        catch (Exception ex)
        {
            PreviewText.Text = "도면 관망 읽기 오류: " + ex.Message;
            ResultBox.Text = "도면 관망 읽기 오류: " + ex.Message;
        }
    }

    private void SetBusyState(bool busy, bool cancellable = true)
    {
        RunButton.IsEnabled = !busy;
        PlanButton.IsEnabled = !busy;
        InputControls.IsEnabled = !busy;
        SettingsControls.IsEnabled = !busy;
        CloseButton.IsEnabled = !busy;
        CancelButton.IsEnabled = busy && cancellable;
        ExportButton.IsEnabled = !busy && PipelineResult?.ParsedReport != null;
        DrawCadButton.IsEnabled = !busy && OverlayPlan != null;
        ClearOverlayButton.IsEnabled = !busy && RequestClearOverlay != null;
        OpenFolderButton.IsEnabled = !busy && Directory.Exists(PipelineResult?.RunResult.RunDir);
        StudyPane.IsEnabled = !busy;
        VerifyHandoffButton.IsEnabled = !busy;
    }

    private void OnCancel(object s, RoutedEventArgs e)
    {
        _cts?.Cancel();
        CancelButton.IsEnabled = false;
        PreviewText.Text = "중단 요청됨 — 정리 중";
    }

    private void OnLoadSample(object s, RoutedEventArgs e)
    {
        try
        {
            string sampleDir = Path.Combine(DefaultPaths.OutputDirectory, "samples");
            Directory.CreateDirectory(sampleDir);
            byte[] bytes = SwmmEngineLocator.ReadEmbeddedSampleInp();
            string samplePath = Path.Combine(sampleDir, $"ppap_swmm_{Guid.NewGuid():N}.inp");
            File.WriteAllBytes(samplePath, bytes);
            ClearResult();
            InpBox.Text = samplePath;
            PreviewText.Text = "내장 수리해석 도시배수 예시 INP 준비 완료";
        }
        catch (Exception ex)
        {
            ResultBox.Text = "예시 관망 불러오기 오류: " + ex.Message;
        }
    }

    private void OnExportExcel(object s, RoutedEventArgs e)
    {
        if (PipelineResult?.ParsedReport == null) return;
        var dlg = new SaveFileDialog
        {
            Filter = "Excel 통합 문서 (*.xlsx)|*.xlsx|CSV 파일 (*.csv)|*.csv",
            FileName = $"ppiep_수리해석_결과_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx",
            InitialDirectory = DefaultPaths.OutputDirectory,
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            SwmmReportExportReceipt rec = dlg.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
                ? SwmmReportExporter.ExportCsv(dlg.FileName, PipelineResult.ParsedReport, allowOverwrite: true)
                : SwmmReportExporter.ExportXlsx(dlg.FileName, PipelineResult.ParsedReport, allowOverwrite: true);
            PreviewText.Text = $"{rec.Format} 저장 완료 ({rec.RowCount}행): {rec.OutputPath}";
        }
        catch (Exception ex)
        {
            ResultBox.Text = "내보내기 오류: " + ex.Message;
        }
    }

    private void OnBrowseInp(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "수리해석 입력 (*.inp)|*.inp" };
        if (dlg.ShowDialog() != true) return;
        ClearResult();
        InpBox.Text = dlg.FileName;
        PreviewText.Text = "INP 선택됨";
    }

    private void OnOpenFolder(object s, RoutedEventArgs e)
    {
        string? folder = PipelineResult?.RunResult.RunDir;
        if (folder == null || !Directory.Exists(folder)) return;
        try
        {
            using var explorer = Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            PreviewText.Text = "결과 폴더 열기 오류: " + ex.Message;
        }
    }

    private void OnDrawCad(object s, RoutedEventArgs e)
    {
        if (OverlayPlan == null || PipelineResult?.ParsedReport == null) return;
        if (RequestApplyOverlay != null)
        {
            ShowcaseDrawingPlan plan = OverlayPlan;
            PreviewText.Text = "CAD 도면에 수리해석 범람·만관 오버레이를 적용하는 중…";
            RequestApplyOverlay(plan, res => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!string.IsNullOrEmpty(res.Error))
                {
                    PreviewText.Text = "CAD 도면 적용 오류: " + res.Error;
                    return;
                }
                DrawCadApproved = false;
                ClearOverlayButton.IsEnabled = RequestClearOverlay != null;
                PreviewText.Text = $"CAD 도면 적용 완료 — 관로 {res.Segments} · 절점 {res.Circles} · 라벨 {res.Labels}";
            })));
            return;
        }
        DrawCadApproved = true;
        Close();
    }

    private void OnClearOverlay(object s, RoutedEventArgs e)
    {
        if (RequestClearOverlay == null) return;
        PreviewText.Text = "CAD 도면의 수리해석 오버레이를 정리하는 중…";
        RequestClearOverlay(res => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!string.IsNullOrEmpty(res.Error))
            {
                PreviewText.Text = "오버레이 지우기 오류: " + res.Error;
                return;
            }
            PreviewText.Text = res.Removed > 0
                ? $"수리해석 오버레이 {res.Removed}개 객체 정리 완료"
                : "지울 수리해석 오버레이 객체가 없습니다.";
        })));
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!RunButton.IsEnabled)
        {
            _cts?.Cancel();
            e.Cancel = true;
        }
        base.OnClosing(e);
    }

    private void OnClose(object s, RoutedEventArgs e) => Close();
}
