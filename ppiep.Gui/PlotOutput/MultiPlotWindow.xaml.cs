using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ppiep.Core;

namespace ppiep.Gui;

public partial class MultiPlotWindow : Window
{
    private IReadOnlyList<SmartRawFrame> _rawFrames;
    private IReadOnlyList<SmartRawSegment> _rawSegments;
    private IReadOnlyList<SmartPlotTextItem> _textItems;
    private IReadOnlyList<SmartPreviewLine> _previewLines;
    private IReadOnlyList<SmartPreviewCircle> _previewCircles;
    private readonly IReadOnlyList<string> _devices;
    private readonly IReadOnlyList<string> _ctbs;
    private readonly Func<string, IReadOnlyList<SmartMediaInfo>> _mediaProvider;
    private readonly string _sourceRevision;
    private readonly string _dwgBaseName;
    private readonly List<string> _selectedHandles = new();
    private string? _zoomedFrameHandle;
    private SmartMultiPlotPlan? _plan;
    private bool _isMono = true;
    private string _paperChoice = "A3";
    private bool _syncingOptions;

    public Func<SmartMultiPlotPlan, string, bool, bool, Action<int, int, string>?, SmartPlotExecutionResult>? ExecutePlot { get; set; }
    public Action<ShowcaseDrawingPlan>? DrawPreview { get; set; }
    public Action? ClearPreview { get; set; }
    public Func<SmartDrawingSnapshot>? RescanDrawing { get; set; }
    public int? ReceiptCount { get; private set; }

    public MultiPlotWindow(
        IReadOnlyList<SmartRawFrame> rawFrames,
        IReadOnlyList<SmartRawSegment> rawSegments,
        IReadOnlyList<SmartPlotTextItem> textItems,
        IReadOnlyList<string> devices,
        Func<string, IReadOnlyList<SmartMediaInfo>> mediaProvider,
        IReadOnlyList<string> ctbs,
        string sourceRevision,
        string dwgBaseName,
        string defaultOutDir,
        IReadOnlyList<SmartPreviewLine>? previewLines = null,
        IReadOnlyList<SmartPreviewCircle>? previewCircles = null)
    {
        _rawFrames = rawFrames;
        _rawSegments = rawSegments;
        _textItems = textItems;
        _previewLines = previewLines ?? Array.Empty<SmartPreviewLine>();
        _previewCircles = previewCircles ?? Array.Empty<SmartPreviewCircle>();
        _devices = devices;
        _ctbs = ctbs;
        _mediaProvider = mediaProvider;
        _sourceRevision = sourceRevision;
        _dwgBaseName = dwgBaseName;

        InitializeComponent();

        _syncingOptions = true;
        foreach (string d in devices) DeviceBox.Items.Add(d);
        var devList = devices.ToList();
        int pdfIdx = devList.FindIndex(d => d.Equals("DWG to PDF.pc5", StringComparison.OrdinalIgnoreCase));
        if (pdfIdx < 0) pdfIdx = devList.FindIndex(d => d.Equals("DWG To PDF.pc3", StringComparison.OrdinalIgnoreCase));
        if (pdfIdx < 0) pdfIdx = devList.FindIndex(d => d.Equals("ZWCAD PDF(High Quality Print).pc5", StringComparison.OrdinalIgnoreCase));
        if (pdfIdx < 0) pdfIdx = devList.FindIndex(d => d.Equals("ZWCAD PDF(General Documentation).pc5", StringComparison.OrdinalIgnoreCase));
        if (pdfIdx < 0) pdfIdx = devList.FindIndex(d => d.IndexOf("PDF", StringComparison.OrdinalIgnoreCase) >= 0);
        if (DeviceBox.Items.Count > 0) DeviceBox.SelectedIndex = pdfIdx >= 0 ? pdfIdx : 0;

        foreach (string c in ctbs) CtbBox.Items.Add(c);
        SelectCtbForColorMode(mono: true);
        PaperPrefBox.SelectedIndex = 2;
        _syncingOptions = false;

        OutDirBox.Text = !string.IsNullOrWhiteSpace(defaultOutDir)
            ? defaultOutDir
            : DefaultPaths.OutputFile("smartplot");

        InfoText.Text = $"도면 '{dwgBaseName}'";
        PreviewCanvas.CompareMode = PreviewCompareMode.After;
        PreviewCanvas.WorldPointClicked += OnPreviewWorldPointClicked;
        PreviewCanvas.WorldPointDoubleClicked += OnPreviewWorldPointDoubleClicked;
        UpdateSimpleToggleStyles();
        Loaded += (_, _) => RunPlanCore(rescan: false);
    }

    private void SelectCtbForColorMode(bool mono)
    {
        if (CtbBox.Items.Count == 0) return;
        int idx;
        if (mono)
        {
            idx = _ctbs.ToList().FindIndex(c => c.StartsWith("monochrome", StringComparison.OrdinalIgnoreCase));
            if (idx < 0) idx = _ctbs.ToList().FindIndex(c => c.IndexOf("gray", StringComparison.OrdinalIgnoreCase) >= 0);
        }
        else
        {
            idx = _ctbs.ToList().FindIndex(c => c.Equals("acad.ctb", StringComparison.OrdinalIgnoreCase)
                || c.Equals("zwcad.ctb", StringComparison.OrdinalIgnoreCase)
                || c.Equals("None", StringComparison.OrdinalIgnoreCase));
            if (idx < 0) idx = _ctbs.ToList().FindIndex(c => c.IndexOf("monochrome", StringComparison.OrdinalIgnoreCase) < 0);
        }
        CtbBox.SelectedIndex = idx >= 0 ? idx : 0;
    }

    private void UpdateSimpleToggleStyles()
    {
        void StyleToggle(Button btn, bool active)
        {
            btn.Tag = active ? "ActivePreviewMode" : null;
            btn.SetResourceReference(Control.BackgroundProperty, active ? "Host.Accent" : "Host.Bg");
            btn.SetResourceReference(Control.BorderBrushProperty, active ? "Host.Accent" : "Host.Border");
            if (active) btn.Foreground = Brushes.White;
            else btn.SetResourceReference(Control.ForegroundProperty, "Host.Text");
        }
        StyleToggle(BtnColorMono, _isMono);
        StyleToggle(BtnColorFull, !_isMono);
        StyleToggle(BtnPaperA3, string.Equals(_paperChoice, "A3", StringComparison.OrdinalIgnoreCase));
        StyleToggle(BtnPaperA4, string.Equals(_paperChoice, "A4", StringComparison.OrdinalIgnoreCase));
    }

    private void OnSelectMono(object sender, RoutedEventArgs e)
    {
        _isMono = true;
        _syncingOptions = true;
        SelectCtbForColorMode(mono: true);
        _syncingOptions = false;
        UpdateSimpleToggleStyles();
        RunPlanCore(rescan: false);
    }

    private void OnSelectColor(object sender, RoutedEventArgs e)
    {
        _isMono = false;
        _syncingOptions = true;
        SelectCtbForColorMode(mono: false);
        _syncingOptions = false;
        UpdateSimpleToggleStyles();
        RunPlanCore(rescan: false);
    }

    private void OnSelectA3(object sender, RoutedEventArgs e)
    {
        _paperChoice = "A3";
        _syncingOptions = true;
        PaperPrefBox.SelectedIndex = 2;
        _syncingOptions = false;
        UpdateSimpleToggleStyles();
        RunPlanCore(rescan: false);
    }

    private void OnSelectA4(object sender, RoutedEventArgs e)
    {
        _paperChoice = "A4";
        _syncingOptions = true;
        PaperPrefBox.SelectedIndex = 3;
        _syncingOptions = false;
        UpdateSimpleToggleStyles();
        RunPlanCore(rescan: false);
    }

    private void OnAdvancedOptionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingOptions || !IsLoaded) return;
        if (ReferenceEquals(sender, PaperPrefBox))
        {
            if (PaperPrefBox.SelectedIndex == 2) _paperChoice = "A3";
            else if (PaperPrefBox.SelectedIndex == 3) _paperChoice = "A4";
            UpdateSimpleToggleStyles();
        }
        RunPlanCore(rescan: false);
    }

    private void OnClearSelection(object sender, RoutedEventArgs e)
    {
        _selectedHandles.Clear();
        RefreshPreviewAndSummary();
    }

    private void OnExitZoom(object sender, RoutedEventArgs e)
    {
        _zoomedFrameHandle = null;
        RefreshPreviewAndSummary();
    }

    private SmartPlotSheetJob? HitTestJob(double wx, double wy)
    {
        if (_plan == null || _plan.Jobs.Count == 0) return null;
        IEnumerable<SmartPlotSheetJob> pool = string.IsNullOrWhiteSpace(_zoomedFrameHandle)
            ? _plan.Jobs
            : _plan.Jobs.Where(j => string.Equals(j.FrameHandle, _zoomedFrameHandle, StringComparison.Ordinal));
        return pool
            .Where(j => wx >= j.MinX && wx <= j.MaxX && wy >= j.MinY && wy <= j.MaxY)
            .OrderBy(j => j.Width * j.Height)
            .FirstOrDefault();
    }

    private void OnPreviewWorldPointClicked(double wx, double wy)
    {
        SmartPlotSheetJob? hit = HitTestJob(wx, wy);
        if (hit == null) return;

        int existingIdx = _selectedHandles.FindIndex(h => string.Equals(h, hit.FrameHandle, StringComparison.Ordinal));
        if (existingIdx >= 0)
            _selectedHandles.RemoveAt(existingIdx);
        else
            _selectedHandles.Add(hit.FrameHandle);

        RefreshPreviewAndSummary();
    }

    private void OnPreviewWorldPointDoubleClicked(double wx, double wy)
    {
        if (!string.IsNullOrWhiteSpace(_zoomedFrameHandle))
        {
            _zoomedFrameHandle = null;
            RefreshPreviewAndSummary();
            return;
        }
        SmartPlotSheetJob? hit = HitTestJob(wx, wy);
        if (hit == null) return;
        _zoomedFrameHandle = hit.FrameHandle;
        RefreshPreviewAndSummary();
    }

    private SmartMultiPlotPlan BuildCurrentPlan()
    {
        string device = DeviceBox.SelectedItem?.ToString() ?? string.Empty;
        string ctb = CtbBox.SelectedItem?.ToString() ?? (_isMono ? "monochrome.ctb" : "acad.ctb");
        IReadOnlyList<SmartMediaInfo> mediaList = string.IsNullOrWhiteSpace(device)
            ? Array.Empty<SmartMediaInfo>()
            : _mediaProvider(device);

        SmartScaleMode scaleMode = ScaleModeBox.SelectedIndex switch
        {
            1 => SmartScaleMode.FitToPaper,
            2 => SmartScaleMode.ForceOneToOne,
            _ => SmartScaleMode.AutoStandardScale
        };
        string? paperPref = PaperPrefBox.SelectedIndex switch
        {
            1 => "A1",
            2 => "A3",
            3 => "A4",
            _ => _paperChoice
        };

        var detectOpt = new SmartFrameDetectOptions(
            FrameLayer: string.IsNullOrWhiteSpace(FrameLayerBox.Text) ? "FRAME" : FrameLayerBox.Text.Trim());

        var req = new SmartMultiPlotRequest(
            _sourceRevision,
            _dwgBaseName,
            OutDirBox.Text.Trim(),
            _rawFrames,
            _rawSegments,
            _textItems,
            _devices,
            device,
            mediaList,
            ctb,
            scaleMode,
            paperPref,
            CenterPlot: CenterPlotBox.IsChecked == true,
            DetectOptions: detectOpt);

        return SmartMultiPlotEngine.BuildPlan(req);
    }

    private void OnPlan(object sender, RoutedEventArgs e) => RunPlanCore(rescan: true);

    private void RunPlanCore(bool rescan)
    {
        try
        {
            if (rescan && RescanDrawing != null)
            {
                SmartDrawingSnapshot scanned = RescanDrawing();
                _rawFrames = scanned.Frames;
                _rawSegments = scanned.Segments;
                _textItems = scanned.Texts;
                _previewLines = scanned.PreviewLines;
                _previewCircles = scanned.PreviewCircles;
                _selectedHandles.Clear();
                _zoomedFrameHandle = null;
            }

            _plan = BuildCurrentPlan();
            if (_plan != null)
            {
                var valid = new HashSet<string>(_plan.Jobs.Select(j => j.FrameHandle), StringComparer.Ordinal);
                if (_selectedHandles.Count > 0)
                    _selectedHandles.RemoveAll(h => !valid.Contains(h));
                if (!string.IsNullOrWhiteSpace(_zoomedFrameHandle) && !valid.Contains(_zoomedFrameHandle!))
                    _zoomedFrameHandle = null;
            }

            RefreshPreviewAndSummary();
        }
        catch (Exception ex)
        {
            StatusText.Text = "도곽 스캔 실패: " + ex.Message;
            StatusText.ToolTip = EngineeringPreviewBuilder.BuildDiagnosticTooltip(
                "도곽 스캔 실행", ex.Message, "도면이 열려 있는지 확인한 뒤 [도곽 스캔]을 다시 누르세요.");
        }
    }

    private void RefreshPreviewAndSummary()
    {
        int totalJobs = _plan?.Jobs.Count ?? 0;
        bool hasFrames = totalJobs > 0;
        bool hasSelection = _selectedHandles.Count > 0;
        bool isZoomed = hasFrames && !string.IsNullOrWhiteSpace(_zoomedFrameHandle);
        int targetCount = hasSelection ? _selectedHandles.Count : totalJobs;

        EngineeringPreviewScene scene = EngineeringPreviewBuilder.ForSmartMultiPlot(
            _rawFrames, _plan, _selectedHandles, _previewLines, _previewCircles, _isMono, _zoomedFrameHandle);
        PreviewCanvas.Scene = scene;
        EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, scene.Badges);

        GuidePanel.Visibility = hasFrames ? Visibility.Collapsed : Visibility.Visible;
        PreviewCanvas.Visibility = hasFrames ? Visibility.Visible : Visibility.Collapsed;
        ClearSelectionButton.Visibility = hasFrames && hasSelection ? Visibility.Visible : Visibility.Collapsed;
        ExitZoomButton.Visibility = isZoomed ? Visibility.Visible : Visibility.Collapsed;

        InfoText.Text = $"도면 '{_dwgBaseName}' · 도곽 {totalJobs}장";

        if (!hasFrames)
        {
            SelectionSummaryText.Text = "인식된 도곽이 없습니다. 도면에 도곽을 배치한 뒤 [도곽 스캔]을 누르세요.";
            PreviewHintText.Text = "1. [도곽 스캔] → 2. 출력할 도곽 클릭(미선택 시 전체) → 3. 색상·용지 선택 후 출력";
            ExecButtonText.Text = "PDF 출력";
        }
        else if (isZoomed)
        {
            SelectionSummaryText.Text = hasSelection
                ? $"전체 {totalJobs}장 중 {targetCount}장 선택됨 (클릭으로 추가·해제)"
                : $"도곽 {totalJobs}장 인식 완료 · 미선택 시 전체 {totalJobs}장이 출력됩니다.";
            PreviewHintText.Text = "확대 보기 중 · 클릭: 선택 토글 · 더블클릭 또는 [전체 도곽 보기]로 복귀";
            ExecButtonText.Text = hasSelection ? $"PDF 출력 (선택 {targetCount}장)" : $"PDF 출력 (전체 {totalJobs}장)";
        }
        else if (hasSelection)
        {
            SelectionSummaryText.Text = $"클릭 순 {targetCount}/{totalJobs}장 선택됨 (재클릭 시 해제·재번호)";
            PreviewHintText.Text = $"클릭한 순서대로 {targetCount}장 출력됩니다(1→2→3) · 더블클릭: 도곽 확대";
            ExecButtonText.Text = $"PDF 출력 (선택 {targetCount}장)";
        }
        else
        {
            SelectionSummaryText.Text = $"도곽 {totalJobs}장 인식 완료 · 미선택 시 전체 {totalJobs}장이 자동 순서로 출력됩니다.";
            PreviewHintText.Text = $"클릭: 순서 지정 선택(1→2→3) · 더블클릭: 도곽 확대 · 미선택 시 전체 {totalJobs}장 자동 순서 출력";
            ExecButtonText.Text = $"PDF 출력 (전체 {totalJobs}장)";
        }

        if (_plan != null && _plan.Errors.Count > 0)
        {
            string tip = EngineeringPreviewBuilder.ExplainMultiPlotErrors(_plan.Errors);
            StatusText.Text = $"경고/오류 {_plan.Errors.Count}건 — 마우스를 올려 원인과 해결 방법을 확인하세요.";
            StatusText.ToolTip = tip;
            ToolTipService.SetInitialShowDelay(StatusText, 150);
            ToolTipService.SetShowDuration(StatusText, 20000);
            StatusText.Cursor = Cursors.Help;
        }
        else
        {
            string colorLabel = _isMono ? "흑백" : "컬러";
            StatusText.Text = $"준비 완료 — {colorLabel} · {_paperChoice}(가로/세로 자동) · 대상 {targetCount}장";
            StatusText.ToolTip = null;
            StatusText.Cursor = Cursors.Arrow;
        }
    }

    private SmartMultiPlotPlan BuildExecutionPlan()
    {
        if (_plan == null) _plan = BuildCurrentPlan();
        return SmartMultiPlotEngine.ApplySelectedOrder(_plan, _selectedHandles);
    }

    private void OnDrawCadPreview(object sender, RoutedEventArgs e)
    {
        try
        {
            SmartMultiPlotPlan targetPlan = BuildExecutionPlan();
            if (targetPlan.Jobs.Count == 0)
            {
                StatusText.Text = "미리보기할 도곽이 없습니다.";
                return;
            }
            var frames = targetPlan.Jobs.Select(j => new SmartDetectedFrame(
                j.FrameHandle, j.Kind, "FRAME", j.MinX, j.MinY, j.MaxX, j.MaxY, j.Width, j.Height, j.SheetNumber)).ToList();
            ShowcaseDrawingPlan drawPlan = SmartMultiPlotEngine.BuildPreviewDrawingPlan(frames);
            DrawPreview?.Invoke(drawPlan);
            StatusText.Text = $"CAD 미리보기 {frames.Count}개 생성 완료";
        }
        catch (Exception ex)
        {
            StatusText.Text = "미리보기 실패: " + ex.Message;
        }
    }

    private void OnClearPreview(object sender, RoutedEventArgs e)
    {
        try
        {
            ClearPreview?.Invoke();
            StatusText.Text = "미리보기 사각형 정리 완료";
        }
        catch (Exception ex)
        {
            StatusText.Text = "미리보기 정리 실패: " + ex.Message;
        }
    }

    private void OnExecute(object sender, RoutedEventArgs e)
    {
        try
        {
            SmartMultiPlotPlan execPlan = BuildExecutionPlan();
            if (execPlan.Errors.Count > 0 || execPlan.Jobs.Count == 0 || ExecutePlot == null)
            {
                RunPlanCore(rescan: false);
                return;
            }

            string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrWhiteSpace(desktopDir) || !System.IO.Directory.Exists(desktopDir))
                desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

            string safeBase = SmartMultiPlotEngine.SanitizeFileNameForOutput(_dwgBaseName);
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "PDF 저장 위치 선택",
                InitialDirectory = desktopDir,
                FileName = $"{safeBase}_출력.pdf",
                DefaultExt = ".pdf",
                Filter = "PDF 파일 (*.pdf)|*.pdf",
                AddExtension = true,
                OverwritePrompt = true
            };

            if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FileName))
            {
                StatusText.Text = "PDF 저장이 취소되었습니다.";
                return;
            }

            string targetPdfPath = dlg.FileName;
            string? chosenDir = System.IO.Path.GetDirectoryName(targetPdfPath);
            if (!string.IsNullOrWhiteSpace(chosenDir)) OutDirBox.Text = chosenDir;

            StatusText.Text = $"PDF 생성 중... ({execPlan.Jobs.Count}장)";
            PlotProgressBar.Visibility = Visibility.Visible;
            PlotProgressBar.Value = 5;
            ExecButton.IsEnabled = false;
            Mouse.OverrideCursor = Cursors.Wait;
            SmartPlotExecutionResult result;
            try
            {
                void ReportProgress(int current, int total, string message)
                {
                    double pct = total > 0 ? Math.Max(5.0, Math.Min(100.0, current * 100.0 / total)) : 5.0;
                    PlotProgressBar.Value = pct;
                    StatusText.Text = message;
                    Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                }

                result = ExecutePlot(
                    execPlan,
                    targetPdfPath,
                    MergePdfBox.IsChecked == true,
                    WriteManifestBox.IsChecked == true,
                    ReportProgress);
            }
            finally
            {
                PlotProgressBar.Visibility = Visibility.Collapsed;
                PlotProgressBar.Value = 0;
                Mouse.OverrideCursor = null;
                ExecButton.IsEnabled = true;
            }

            ReceiptCount = result.Receipts.Count;
            int ok = result.Receipts.Count(r => string.Equals(r.Status, "OK", StringComparison.OrdinalIgnoreCase)
                || r.Status.IndexOf("DONE", StringComparison.OrdinalIgnoreCase) >= 0
                || r.Status.IndexOf("VERIFIED", StringComparison.OrdinalIgnoreCase) >= 0);

            if (!string.IsNullOrWhiteSpace(result.FinalPdfPath) && System.IO.File.Exists(result.FinalPdfPath))
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(result.FinalPdfPath)
                    {
                        UseShellExecute = true
                    });
                    StatusText.Text = $"PDF 저장 및 열기 완료 — {System.IO.Path.GetFileName(result.FinalPdfPath)} ({ok}장)";
                    StatusText.ToolTip = null;
                    StatusText.Cursor = Cursors.Arrow;
                }
                catch (Exception openEx)
                {
                    StatusText.Text = $"PDF 저장 완료(자동 열기 실패: {openEx.Message}) — {System.IO.Path.GetFileName(result.FinalPdfPath)}";
                }
            }
            else
            {
                string err = result.ErrorMessage ?? "PDF 파일을 생성하지 못했습니다.";
                StatusText.Text = $"출력 실패 — {err}";
                StatusText.ToolTip = EngineeringPreviewBuilder.BuildDiagnosticTooltip(
                    "PDF 출력 실행", err, "저장 경로 권한과 [고급 설정 → 플롯터]를 확인한 뒤 다시 시도하세요.");
                ToolTipService.SetInitialShowDelay(StatusText, 150);
                ToolTipService.SetShowDuration(StatusText, 20000);
                StatusText.Cursor = Cursors.Help;
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "출력 실패: " + ex.Message;
            StatusText.ToolTip = EngineeringPreviewBuilder.BuildDiagnosticTooltip(
                "PDF 출력 실행", ex.Message, "출력 폴더 권한과 [고급 설정 → 플롯터]를 확인한 뒤 다시 시도하세요.");
            ToolTipService.SetInitialShowDelay(StatusText, 150);
            ToolTipService.SetShowDuration(StatusText, 20000);
            StatusText.Cursor = Cursors.Help;
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "PDF 출력 폴더 선택",
            Filter = "출력 폴더|*.dir",
            FileName = "선택_폴더_저장위치",
            CheckFileExists = false,
            OverwritePrompt = false,
        };
        if (dlg.ShowDialog() == true)
        {
            string? dir = System.IO.Path.GetDirectoryName(dlg.FileName);
            if (!string.IsNullOrWhiteSpace(dir)) OutDirBox.Text = dir;
        }
    }
}
