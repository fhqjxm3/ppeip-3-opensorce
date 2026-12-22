using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ppiep.Core;

namespace ppiep.Gui;

public partial class SglWindow : Window
{
    public string Receipt { get; private set; } = "";
    public SpfResult? Plan { get; private set; }
    public LongitudinalAutoDesignResult? AutoDesignResult { get; private set; }
    public bool WriteApproved { get; private set; }
    public bool PickFromCadRequested { get; private set; }

        public Action<Action<(ProfileSheetData? Sheet, string Summary)>>? RequestPickPolyline { get; set; }

        public Action<SglDrawDispatchRequest, Action<SglDrawResult>>? RequestDrawToCad { get; set; }

    public bool Use14BandAutoDesign => BandModeBox.SelectedIndex == 0;
    public SheetPaperSize SelectedPaperSize => PaperBox.SelectedIndex switch
    {
        1 => SheetPaperSize.A1,
        2 => SheetPaperSize.A3,
        _ => SheetPaperSize.SingleContinuous
    };
    public bool ExportReportRequested => ExportReportBox.IsChecked == true;
    public string ExportReportPath => DefaultPaths.ResolveOutputPath(ReportPathBox.Text, "profile_design_report.xlsx");
    public double HScale => double.TryParse((HScaleBox.Text ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v > 0 ? v : 500.0;
    public double VScale => double.TryParse((VScaleBox.Text ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v > 0 ? v : 100.0;
    public ProfileSheetData? ActiveSheet => _sheet;
    public PlanPipeService SelectedLinkedService => _serviceIndex switch
    {
        1 => PlanPipeService.StormSewer,
        2 => PlanPipeService.CombinedSewer,
        3 => PlanPipeService.WaterSupply,
        _ => PlanPipeService.SanitarySewer,
    };
    public int SelectedLinkedDiameterMm => _linkedDiameterMm;
    public string SelectedLinkedPipeMaterial => PlanPipeMetadata.GetMaterialDisplayName(SelectedPipeMaterial());

    private SpfRequest _base;
    private ProfileSheetData? _sheet;
    private bool _samplePreview;
    private string? _sourceError;
    private int _serviceIndex;
    private int _linkedDiameterMm = 500;
    private bool _materialManuallySelected;
    private string _scalePreset = "AUTO";
    private bool _syncing;

    public SglWindow(SpfRequest baseReq) : this(baseReq, null, null) { }

    public SglWindow(SpfRequest baseReq, ProfileSheetData? sheetData, string? sourceLabel = null, bool samplePreview = false)
    {
        InitializeComponent();
        _base = baseReq;
        _sheet = sheetData;
        _samplePreview = samplePreview;
        UpdateImportedInvertControl();
        ApplyLinkedProfileDefaults(_sheet);
        ReportPathBox.Text = DefaultPaths.OutputFile("profile_design_report.xlsx");
        InfoText.Text = !string.IsNullOrWhiteSpace(sourceLabel)
            ? sourceLabel
            : $"시트 '{_base.WorkbookId}' · 표본 {_base.Samples?.Count ?? 0}건";
        PreviewCanvas.CompareMode = PreviewCompareMode.After;
        ApplyRecommendedScalesIfAuto();
        UpdateToggleStyles();
        Loaded += (_, _) => RunPreviewOnly();
    }

        private void ApplyLinkedProfileDefaults(ProfileSheetData? sheet)
    {
        _syncing = true;
        _materialManuallySelected = false;
        if (sheet?.LinkedPipeService is PlanPipeService linkedSvc)
            _serviceIndex = PlanPipeMetadata.ToPipelineServiceIndex(linkedSvc);
        if (sheet?.LinkedDiameterMm is int linkedDn && linkedDn >= 50 && linkedDn <= 5000)
            _linkedDiameterMm = linkedDn;
        if (PipeMatBox != null)
        {
            string? linkedMaterial = sheet?.LinkedPipeMaterial;
            KsPipeMaterial resolvedMat = linkedMaterial is null || linkedMaterial.Trim().Length == 0
                ? PlanPipeMetadata.GetDefaultMaterialForService(ServiceFromIndex(_serviceIndex))
                : PlanPipeMetadata.ResolvePipeMaterial(linkedMaterial);
            PipeMatBox.SelectedIndex = PipeMaterialToIndex(resolvedMat);
            if (ManningNBox != null)
                ManningNBox.Text = KoreanPipeDesignCatalog.ResolveNearestPipeSpec(resolvedMat, _linkedDiameterMm)
                    .ManningN.ToString("0.000", CultureInfo.InvariantCulture);
        }
        _syncing = false;
    }

        public void ApplyPickedProfile(ProfileSheetData sheet, string summary)
    {
        _sheet = sheet;
        _samplePreview = false;
        _sourceError = null;
        UpdateImportedInvertControl(resetSelection: true);
        ApplyLinkedProfileDefaults(sheet);
        ApplyRecommendedScalesIfAuto();
        _base = BuildBaseRequest(sheet);
        UpdateToggleStyles();
        InfoText.Text = summary;
        ApplyButton.IsEnabled = true;
        RunPreviewOnly();
    }

        private SpfRequest BuildBaseRequest(ProfileSheetData sheet)
    {
        var samples = ProfileExcelLoader.ToSpfSamples(sheet);
        var settings = new SpfSettings(
            SpfMode.STANDARD, HScale, VScale, 1.0, 0, 0, 1,
            sheet.Stations[0].Distance, Math.Floor(sheet.Stations[0].Invert) - 2.0,
            sheet.SheetName);
        return new SpfRequest(
            sheet.WorkbookName,
            new List<SpfSheet> { new SpfSheet(sheet.SheetName, "ACTIVE_PROFILE_FORM", sheet.Revision) },
            "SETTINGS_EXPLICIT", settings, samples, sheet.SheetName, sheet.Datum, sheet.Unit,
            sheet.Revision, sheet.Revision);
    }

        private SglDrawDispatchRequest BuildDrawRequest(ProfileSheetData sheet) => new(
        sheet, HScale, VScale, Use14BandAutoDesign, AutoDesignResult, SelectedPaperSize,
        ExportReportRequested, ExportReportPath, SelectedLinkedService, SelectedLinkedDiameterMm,
        SelectedLinkedPipeMaterial, ParseFrostDepthM(), LongitudinalAutoDesignSolver.ParseCrossings(CrossingBox?.Text));

        private void OnDrawFinished(SglDrawResult done)
    {
        ApplyButton.IsEnabled = true;
        if (done.Error != null)
        {
            SetStatusWithDiagnostic(
                "작도 오류 — 마우스를 올려 원인을 확인하세요.",
                "단일 종단면도 작도",
                done.Error,
                "도면이 열려 있는지와 배치 위치를 확인한 뒤 다시 시도하세요.");
            return;
        }
        if (done.Cancelled)
        {
            ClearStatusDiagnostic("배치 위치 선택이 취소되었습니다. (창 유지)");
            return;
        }
        string sync = done.SyncedPipes > 0 ? $" · 평면관로 XData {done.SyncedPipes}객체 역동기화" : string.Empty;
        string export = done.ExportedPath != null ? $" · 수리설계서 {System.IO.Path.GetFileName(done.ExportedPath)}" : string.Empty;
        ClearStatusDiagnostic($"작도 완료(창 유지) — 선 {done.Segments} · 원 {done.Circles} · 문자 {done.Labels}{sync}{export}");
    }

    private void ApplyRecommendedScalesIfAuto()
    {
        if (!string.Equals(_scalePreset, "AUTO", StringComparison.Ordinal)) return;

        double totalLen = 200.0;
        double elevSpan = 5.0;
        if (_sheet != null && _sheet.Stations.Count >= 2)
        {
            double minD = _sheet.Stations.Min(s => s.Distance);
            double maxD = _sheet.Stations.Max(s => s.Distance);
            double minE = _sheet.Stations.Min(s => Math.Min(s.Ground, s.Invert));
            double maxE = _sheet.Stations.Max(s => Math.Max(s.Ground, s.Invert));
            totalLen = Math.Max(1.0, maxD - minD);
            elevSpan = Math.Max(0.5, maxE - minE);
        }
        else if (_base.Samples != null && _base.Samples.Count >= 2)
        {
            double minD = _base.Samples.Min(s => s.Station);
            double maxD = _base.Samples.Max(s => s.Station);
            var elevs = _base.Samples.Where(s => s.Elevation.HasValue).Select(s => s.Elevation!.Value).ToList();
            totalLen = Math.Max(1.0, maxD - minD);
            if (elevs.Count >= 2) elevSpan = Math.Max(0.5, elevs.Max() - elevs.Min());
        }

        var (hs, vs) = EngineeringPreviewBuilder.RecommendProfileScales(totalLen, elevSpan);
        _syncing = true;
        HScaleBox.Text = hs.ToString("0", CultureInfo.InvariantCulture);
        VScaleBox.Text = vs.ToString("0", CultureInfo.InvariantCulture);
        _syncing = false;
        ScaleSummaryText.Text = $"수평 1:{hs:0} · 수직 1:{vs:0} (노선 자동 추천)";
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

        StyleBtn(BtnSvcSanitary, _serviceIndex == 0);
        StyleBtn(BtnSvcStorm, _serviceIndex == 1);
        StyleBtn(BtnSvcCombined, _serviceIndex == 2);
        StyleBtn(BtnSvcWater, _serviceIndex == 3);

        StyleBtn(BtnScaleAuto, _scalePreset == "AUTO");
        StyleBtn(BtnScale500, _scalePreset == "500");
        StyleBtn(BtnScale1000, _scalePreset == "1000");
    }

    private void OnSelectSvcSanitary(object sender, RoutedEventArgs e) => SelectService(0);
    private void OnSelectSvcStorm(object sender, RoutedEventArgs e) => SelectService(1);
    private void OnSelectSvcCombined(object sender, RoutedEventArgs e) => SelectService(2);
    private void OnSelectSvcWater(object sender, RoutedEventArgs e) => SelectService(3);

    private void SelectService(int idx)
    {
        _serviceIndex = idx;
        if (!_materialManuallySelected && PipeMatBox != null)
        {
            KsPipeMaterial defaultMaterial = PlanPipeMetadata.GetDefaultMaterialForService(ServiceFromIndex(idx));
            _syncing = true;
            PipeMatBox.SelectedIndex = PipeMaterialToIndex(defaultMaterial);
            if (ManningNBox != null)
                ManningNBox.Text = KoreanPipeDesignCatalog.ResolveNearestPipeSpec(defaultMaterial, _linkedDiameterMm)
                    .ManningN.ToString("0.000", CultureInfo.InvariantCulture);
            _syncing = false;
        }
        UpdateToggleStyles();
        RunPreviewOnly();
    }

    private void OnSelectScaleAuto(object sender, RoutedEventArgs e)
    {
        _scalePreset = "AUTO";
        ApplyRecommendedScalesIfAuto();
        UpdateToggleStyles();
        RunPreviewOnly();
    }

    private void OnSelectScale500(object sender, RoutedEventArgs e)
    {
        _scalePreset = "500";
        _syncing = true;
        HScaleBox.Text = "500";
        VScaleBox.Text = "100";
        _syncing = false;
        ScaleSummaryText.Text = "수평 1:500 · 수직 1:100";
        UpdateToggleStyles();
        RunPreviewOnly();
    }

    private void OnSelectScale1000(object sender, RoutedEventArgs e)
    {
        _scalePreset = "1000";
        _syncing = true;
        HScaleBox.Text = "1000";
        VScaleBox.Text = "200";
        _syncing = false;
        ScaleSummaryText.Text = "수평 1:1000 · 수직 1:200";
        UpdateToggleStyles();
        RunPreviewOnly();
    }

    private void OnManualScaleLostFocus(object sender, RoutedEventArgs e)
    {
        if (_syncing || !IsLoaded) return;
        _scalePreset = "MANUAL";
        ScaleSummaryText.Text = $"수평 1:{HScale:0.#} · 수직 1:{VScale:0.#} (직접 지정)";
        UpdateToggleStyles();
        RunPreviewOnly();
    }

    private void OnPipeMaterialChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !IsLoaded) return;
        _materialManuallySelected = true;
        KsPipeSpec spec = KoreanPipeDesignCatalog.ResolveNearestPipeSpec(SelectedPipeMaterial(), _linkedDiameterMm);
        if (ManningNBox != null)
        {
            _syncing = true;
            ManningNBox.Text = spec.ManningN.ToString("0.000", CultureInfo.InvariantCulture);
            _syncing = false;
        }
        RunPreviewOnly();
    }

    private void OnAdvancedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !IsLoaded) return;
        RunPreviewOnly();
    }

    private void OnAdvancedTextLostFocus(object sender, RoutedEventArgs e)
    {
        if (_syncing || !IsLoaded) return;
        RunPreviewOnly();
    }

    private void OnImportedInvertFixedChanged(object sender, RoutedEventArgs e)
    {
        if (_syncing || !IsLoaded) return;
        RunPreviewOnly();
    }

    private void UpdateImportedInvertControl(bool resetSelection = false)
    {
        if (ImportedInvertFixedBox == null) return;
        int totalStationCount = _sheet?.Stations.Count ?? 0;
        int validInvertCount = _sheet?.Stations.Count(pt => !double.IsNaN(pt.Invert) && !double.IsInfinity(pt.Invert)) ?? 0;
        bool hasValidInverts = !_samplePreview && _sheet != null && validInvertCount > 0;
        bool wasSyncing = _syncing;
        _syncing = true;
        if (resetSelection || !hasValidInverts)
            ImportedInvertFixedBox.IsChecked = false;
        ImportedInvertFixedBox.IsEnabled = hasValidInverts;
        ImportedInvertFixedBox.Visibility = hasValidInverts ? Visibility.Visible : Visibility.Collapsed;
        ImportedInvertFixedBox.ToolTip = hasValidInverts
            ? new ToolTip
            {
                Content = new TextBlock
                {
                    Text = $"엑셀 입력 관저고 고정 ({validInvertCount}/{totalStationCount}개소)\n· 정상 구배: 유입·유출 관저고 모두 고정\n· 급경사(최대유속 초과): 유출관저만 고정, 유입은 부관(낙차) 처리\n· 평탄·역구배·완구배(최소구배 미달): 유입·유출 양쪽 입력값 유지",
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 360,
                    FontSize = 11,
                    LineHeight = 16,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC))
                },
                Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x29, 0x3B)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 7, 10, 7),
                MaxWidth = 384
            }
            : null;
        _syncing = wasSyncing;
    }

    private void PickCad_Click(object sender, RoutedEventArgs e)
    {
        if (RequestPickPolyline != null)
        {
            RequestPickPolyline(picked => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (picked.Sheet != null) ApplyPickedProfile(picked.Sheet, picked.Summary);
                else ClearStatusDiagnostic("도면 선택이 취소되었습니다. 현재 미리보기는 그대로 유지됩니다.");
            })));
            return;
        }

        PickFromCadRequested = true;
        WriteApproved = false;
        Close();
    }

    private void LoadExcel_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "종단 Excel(.xlsx) 파일 선택",
            Filter = "Excel 파일 (*.xlsx)|*.xlsx|모든 파일 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            ProfileSheetData sheet = ProfileExcelLoader.LoadSheets(dlg.FileName)[0];
            var samples = ProfileExcelLoader.ToSpfSamples(sheet);
            _sheet = sheet;
            _samplePreview = false;
            _sourceError = null;
            UpdateImportedInvertControl(resetSelection: true);
            (int resolvedService, string? conflictMsg) = ProfileExcelLoader.ClassifyServiceFromNames(
                sheet.SheetName, System.IO.Path.GetFileName(dlg.FileName), _serviceIndex);
            _serviceIndex = sheet.LinkedPipeService is PlanPipeService sheetService
                ? PlanPipeMetadata.ToPipelineServiceIndex(sheetService)
                : resolvedService;
            ApplyLinkedProfileDefaults(sheet);
            UpdateToggleStyles();
            ApplyRecommendedScalesIfAuto();
            var settings = new SpfSettings(
                SpfMode.STANDARD, HScale, VScale, 1.0, 0, 0, 1,
                sheet.Stations[0].Distance, Math.Floor(sheet.Stations[0].Invert) - 2.0,
                sheet.SheetName);
            _base = new SpfRequest(
                sheet.WorkbookName,
                new List<SpfSheet> { new SpfSheet(sheet.SheetName, "ACTIVE_PROFILE_FORM", sheet.Revision) },
                "SETTINGS_EXPLICIT", settings, samples, sheet.SheetName, sheet.Datum, sheet.Unit,
                sheet.Revision, sheet.Revision);
            ApplyButton.IsEnabled = true;
            RecentSourceStore.RecordProfileExcel(dlg.FileName);
            InfoText.Text = conflictMsg == null
                ? $"{System.IO.Path.GetFileName(dlg.FileName)} · 시트 '{sheet.SheetName}' · {samples.Count}측점"
                : $"경고: {conflictMsg} · {System.IO.Path.GetFileName(dlg.FileName)} · 시트 '{sheet.SheetName}' · {samples.Count}측점";
            RunPreviewOnly();
        }
        catch (Exception ex)
        {
            _sourceError = "엑셀 불러오기 오류: " + ex.Message;
            WriteApproved = false;
            Plan = null;
            AutoDesignResult = null;
            Receipt = "";
            PreviewCanvas.Scene = null;
            KpiPanel.Children.Clear();
            GuidePanel.Visibility = Visibility.Visible;
            PreviewCanvas.Visibility = Visibility.Collapsed;
            ApplyButton.IsEnabled = false;
            InfoText.Text = "자료 로드 실패";
            SetStatusWithDiagnostic(_sourceError, "엑셀 파일 읽기", ex.Message, "측점·지반고·관저고 열이 있는 .xlsx 파일을 다시 선택하세요.");
        }
    }

    private void OnRegionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FrostBox == null || _syncing) return;
        FrostRegionPreset preset = KoreanPipeDesignCatalog.GetFrostPreset(SelectedFrostRegion());
        FrostBox.Text = preset.DesignFrostDepthM.ToString("0.00", CultureInfo.InvariantCulture);
        if (IsLoaded) RunPreviewOnly();
    }

    private KoreanFrostRegion SelectedFrostRegion() => RegionBox?.SelectedIndex switch
    {
        1 => KoreanFrostRegion.GangwonInlandMountain,
        2 => KoreanFrostRegion.GangwonEastCoast,
        3 => KoreanFrostRegion.ChungcheongInland,
        4 => KoreanFrostRegion.SouthernPlainCoast,
        _ => KoreanFrostRegion.SeoulGyeonggi
    };

    private KsPipeMaterial SelectedPipeMaterial() => PipeMatBox?.SelectedIndex switch
    {
        1 => KsPipeMaterial.Dcip,
        2 => KsPipeMaterial.Pcp,
        3 => KsPipeMaterial.HpConcrete,
        _ => KsPipeMaterial.PeDoubleWall
    };

    private static PlanPipeService ServiceFromIndex(int index) => index switch
    {
        1 => PlanPipeService.StormSewer,
        2 => PlanPipeService.CombinedSewer,
        3 => PlanPipeService.WaterSupply,
        _ => PlanPipeService.SanitarySewer,
    };

    private static int PipeMaterialToIndex(KsPipeMaterial material) => material switch
    {
        KsPipeMaterial.Dcip => 1,
        KsPipeMaterial.Pcp => 2,
        KsPipeMaterial.HpConcrete => 3,
        _ => 0,
    };

    private void OnApply(object s, RoutedEventArgs e)
    {
        if (_samplePreview)
        {
            SetStatusWithDiagnostic(
                "샘플 미리보기 상태입니다 — 먼저 좌측 [엑셀 불러오기] 또는 [도면에서 선택]으로 내 자료를 불러오세요.",
                "종단 입력 자료 확인",
                "현재 화면은 체험용 샘플 종단입니다.",
                "좌측 [엑셀 불러오기] 또는 [도면에서 선택] 버튼을 눌러 실제 설계 자료를 불러온 뒤 다시 시도하세요.");
            return;
        }
        if (!RunPlanCore(approveWrite: true)) return;

        if (RequestDrawToCad == null)
        {
            Close();
            return;
        }
        if (_sheet == null)
        {
            SetStatusWithDiagnostic(
                "작도할 종단 자료가 없습니다.",
                "단일 종단면도 작도",
                "종단 자료가 불러와지지 않았습니다.",
                "좌측 [엑셀 불러오기] 또는 [도면에서 선택]으로 자료를 먼저 불러오세요.");
            return;
        }

        ApplyButton.IsEnabled = false;
        ClearStatusDiagnostic("도면에서 종단 배치 기준점을 클릭하세요…");
        RequestDrawToCad(BuildDrawRequest(_sheet), done => Dispatcher.BeginInvoke(new Action(() => OnDrawFinished(done))));
    }

    private void RunPreviewOnly() => RunPlanCore(approveWrite: false);

    private void SetStatusWithDiagnostic(string statusText, string location, string cause, string solution)
    {
        PreviewText.Text = statusText;
        PreviewText.ToolTip = EngineeringPreviewBuilder.BuildDiagnosticTooltip(location, cause, solution);
        ToolTipService.SetInitialShowDelay(PreviewText, 150);
        ToolTipService.SetShowDuration(PreviewText, 20000);
        PreviewText.Cursor = Cursors.Help;
    }

    private void ClearStatusDiagnostic(string statusText)
    {
        PreviewText.Text = statusText;
        PreviewText.ToolTip = null;
        PreviewText.Cursor = Cursors.Arrow;
    }

    private bool RunPlanCore(bool approveWrite = false)
    {
        WriteApproved = false;
        if (_sourceError != null)
        {
            GuidePanel.Visibility = Visibility.Visible;
            PreviewCanvas.Visibility = Visibility.Collapsed;
            PreviewText.Text = _sourceError;
            return false;
        }

        try
        {
            var res = SingleProfileEngine.Run(_base);
            Plan = res;

            LongitudinalAutoDesignRequest autoReq = BuildAutoDesignRequest();
            LongitudinalAutoDesignResult autoRes = LongitudinalAutoDesignSolver.Solve(autoReq);
            AutoDesignResult = autoRes;

            FrostRegionPreset frostPreset = KoreanPipeDesignCatalog.GetFrostPreset(SelectedFrostRegion());
            KsPipeSpec pipeSpec = KoreanPipeDesignCatalog.ResolveNearestPipeSpec(SelectedPipeMaterial(), _linkedDiameterMm);
            IReadOnlyList<CrossingUtilityInput> crossings = autoReq.Crossings ?? Array.Empty<CrossingUtilityInput>();

            EngineeringPreviewScene scene = EngineeringPreviewBuilder.ForSingleProfile(
                autoRes, frostPreset, pipeSpec, crossings, includeEngineeringOverlay: true);
            PreviewCanvas.Scene = scene;
            PopulateHydraulicsTable(autoRes, crossings);
            bool isAssumed2D = !_samplePreview && _sheet?.IsAssumedElevation == true;
            EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, BuildKpiBadges(PreviewCanvas.Scene?.Badges ?? scene.Badges, isAssumed2D, _sheet));

            bool hasStations = autoRes.Nodes.Count > 0;
            GuidePanel.Visibility = hasStations ? Visibility.Collapsed : Visibility.Visible;
            PreviewCanvas.Visibility = hasStations ? Visibility.Visible : Visibility.Collapsed;

            string xdataNote = (!_samplePreview && _sheet?.LinkedPipeService is PlanPipeService lSvc && _sheet.LinkedDiameterMm is int lDn)
                ? $" · XData 자동 연동 ({PlanPipeDrawEngine.GetStyle(lSvc).KoreanName} D{lDn})"
                : string.Empty;

            if (isAssumed2D)
            {
                double minCover = autoRes.Nodes.Count > 0
                    ? autoRes.Nodes.Min(nd => nd.CoverDepthM)
                    : KdsPeStandards.MinCoverRoadM;
                SourceSummaryText.Text =
                    $"2D 평면선 불러옴 ({autoRes.Nodes.Count}측점 · {autoRes.TotalLengthM:0.#}m){xdataNote} — 높이(Z) 없음: 임시 지반고(100m)·KDS 최소토피 {minCover:0.##}m 자동설계 적용. 실측 표고는 [엑셀 불러오기]를 사용하세요.";
                SourceSummaryText.SetResourceReference(TextBlock.ForegroundProperty, "Host.WarningText");
            }
            else
            {
                SourceSummaryText.Text = _samplePreview
                    ? $"체험용 샘플 ({autoRes.Nodes.Count}측점) · 내 엑셀 또는 도면 노선을 선택하세요."
                    : $"불러옴 완료 · {autoRes.Nodes.Count}측점 · 연장 {autoRes.TotalLengthM:0.#}m{xdataNote}";
                SourceSummaryText.SetResourceReference(TextBlock.ForegroundProperty, "Host.SubText");
            }
            PreviewHintText.Text = _samplePreview
                ? "샘플 미리보기 · 좌측 [엑셀 불러오기] 또는 [도면에서 선택]으로 내 자료를 불러오세요"
                : $"종단면도 미리보기 (H 1:{HScale:0.#} / V 1:{VScale:0.#}) · [도면에 종단 그리기] 클릭 후 도면 빈 공간을 클릭해 배치";

            Receipt = res.Receipt;
            bool ok = res.Errors.Count == 0 && (!Use14BandAutoDesign || autoRes.Errors.Count == 0);
            WriteApproved = approveWrite && ok;
            if (!ok)
            {
                string err = res.Errors.Count > 0 ? res.Errors[0] : autoRes.Errors[0];
                SetStatusWithDiagnostic(
                    "설계 검증 오류 — 마우스를 올려 원인과 해결 방법을 확인하세요.",
                    "단일 종단면도 설계 검증",
                    err,
                    "엑셀 시트의 측점·지반고·관저고 값과 [고급 설정]의 유량·축척을 확인하세요.");
                return false;
            }
            ClearStatusDiagnostic(WriteApproved
                ? $"작도 준비 완료 — {(Use14BandAutoDesign ? "14행 표준띠표" : "6행 기본")}"
                : (_samplePreview
                    ? "샘플 미리보기 중 — 내 엑셀 또는 도면 노선을 불러오면 바로 작도할 수 있습니다."
                    : $"준비 완료 — H 1:{HScale:0.#} · V 1:{VScale:0.#} · [도면에 종단 그리기] 후 도면에서 배치 위치를 클릭하세요."));
            return ok;
        }
        catch (Exception ex)
        {
            WriteApproved = false;
            SetStatusWithDiagnostic(
                "계산 오류 — 마우스를 올려 원인을 확인하세요.",
                "단일 종단면도 계산",
                ex.Message,
                "입력 파일 형식과 [고급 설정] 값을 확인한 뒤 다시 시도하세요.");
            return false;
        }
    }

    private static IReadOnlyList<PreviewKpiBadge> BuildKpiBadges(
        IReadOnlyList<PreviewKpiBadge> baseBadges,
        bool isAssumed2D,
        ProfileSheetData? sheet)
    {
        bool hasXData = sheet?.LinkedPipeService.HasValue == true && sheet.LinkedDiameterMm.HasValue;
        if (!isAssumed2D && !hasXData) return baseBadges;
        var list = new List<PreviewKpiBadge>(baseBadges.Count + 2);
        list.AddRange(baseBadges);
        if (hasXData)
        {
            var style = PlanPipeDrawEngine.GetStyle(sheet!.LinkedPipeService!.Value);
            list.Add(new PreviewKpiBadge("XData 연동", $"{style.ShortPrefix} D{sheet.LinkedDiameterMm!.Value}"));
        }
        if (isAssumed2D)
            list.Add(EngineeringPreviewBuilder.CreateAssumedElevationBadge());
        return list;
    }

    private void PopulateHydraulicsTable(LongitudinalAutoDesignResult autoRes, IReadOnlyList<CrossingUtilityInput> crossings)
    {
        if (HydraulicsGrid == null || HydraulicsSummaryText == null) return;
        if (autoRes.Errors.Count > 0 || autoRes.Nodes.Count == 0)
        {
            HydraulicsGrid.ItemsSource = null;
            HydraulicsSummaryText.Text = WithImportedInvertSummary(
                autoRes.Errors.FirstOrDefault() ?? "유효한 종단 설계 결과가 없습니다.", autoRes.Diagnostics);
            return;
        }

        var rows = new List<SglHydraulicRow>(autoRes.Nodes.Count);
        for (int i = 0; i < autoRes.Nodes.Count; i++)
        {
            DesignedStationNode nd = autoRes.Nodes[i];
            DesignedPipeSegment? seg = i < autoRes.Segments.Count ? autoRes.Segments[i] : null;
            var hydraulicCells = LongitudinalAutoDesignSolver.FormatSegmentHydraulicCells(autoRes.ServiceType, seg);
            string note = seg != null ? seg.Note : (nd.CoverPass ? "종점" : "토피미달");
            if (!string.IsNullOrWhiteSpace(nd.UtilityNote))
                note = note == "적정" || note == "종점" ? nd.UtilityNote : $"{note} · {nd.UtilityNote}";
            if (nd.DropManholeRequired)
                note = $"부관({nd.DropHeightM:0.00}m) · {note}";

            rows.Add(new SglHydraulicRow(
                nd.StationId,
                nd.ChainageM.ToString("0.#", CultureInfo.InvariantCulture),
                nd.GroundElevM.ToString("0.00", CultureInfo.InvariantCulture),
                nd.OutgoingInvertM.ToString("0.00", CultureInfo.InvariantCulture),
                nd.CoverDepthM.ToString("0.00", CultureInfo.InvariantCulture) + (nd.CoverPass ? "" : "!"),
                $"D{nd.DiameterMm:0}",
                seg != null ? seg.SlopePct.ToString("0.00", CultureInfo.InvariantCulture) : "—",
                hydraulicCells.Velocity,
                hydraulicCells.Filling,
                hydraulicCells.ShearPa,
                note));
        }

        HydraulicsGrid.ItemsSource = rows;
        double minCov = autoRes.Nodes.Min(n => n.CoverDepthM);
        var validVelSegs = autoRes.Segments
            .Where(s => autoRes.ServiceType == PipelineServiceType.WaterPressure || s.Slope > 0.0)
            .ToList();
        int invalidCount = autoRes.Segments.Count - validVelSegs.Count;
        string velocitySummary = validVelSegs.Count == 0 && autoRes.Segments.Count > 0
            ? $"유속 산정 불가(자연유하 불가 {invalidCount}구간)"
            : validVelSegs.Count > 0
                ? $"유속 {validVelSegs.Min(s => s.VelocityMps):0.00}~{validVelSegs.Max(s => s.VelocityMps):0.00}m/s(이탈 {autoRes.VelocityFailCount}구간)" +
                    (invalidCount > 0 ? $" · 자연유하 불가 {invalidCount}구간" : string.Empty)
                : $"유속 0.00~0.00m/s(이탈 {autoRes.VelocityFailCount}구간)";
        HydraulicsSummaryText.Text = WithImportedInvertSummary(
            $"총 연장 {autoRes.TotalLengthM:0.#}m · 최소토피 {minCov:0.00}m(미달 {autoRes.CoverFailCount}개소) · {velocitySummary} · 부관 {autoRes.DropManholeCount} · 보조MH {autoRes.AuxiliaryManholes.Count} · 지장물 {crossings.Count}건",
            autoRes.Diagnostics);
    }

    private string WithImportedInvertSummary(string summary, IReadOnlyList<string>? diagnostics = null)
    {
        int totalStationCount = _sheet?.Stations.Count ?? 0;
        int validInvertCount = _sheet?.Stations.Count(pt => !double.IsNaN(pt.Invert) && !double.IsInfinity(pt.Invert)) ?? 0;
        if (_sheet == null || _samplePreview || validInvertCount == 0) return summary;

        if (ImportedInvertFixedBox.IsChecked != true)
            return $"KDS 자동설계 관저고 적용 중 (엑셀 입력 관저고 {validInvertCount}/{totalStationCount}개소 미고정) · {summary}";

        int slopeWarnCount = diagnostics?.Count(diagnostic =>
            diagnostic.Contains("고정 관저고 기준 자연구배")) ?? 0;
        string fixedSummary = $"엑셀 입력 관저고 고정 적용 중 ({validInvertCount}/{totalStationCount}개소 · 급경사 부관 처리 가능)";
        if (slopeWarnCount > 0)
            fixedSummary += $" · 고정구배 경고 {slopeWarnCount}건";
        return $"{fixedSummary} · {summary}";
    }

    private double ParseFrostDepthM() =>
        double.TryParse((FrostBox?.Text ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double fv) && fv >= 0
            ? fv : 0.60;

    private PipeJointAlignment SelectedJointAlignment() => JointBox?.SelectedIndex switch
    {
        1 => PipeJointAlignment.WaterSurface,
        2 => PipeJointAlignment.Invert,
        _ => PipeJointAlignment.Crown,
    };

        public static IReadOnlyList<CrossingUtilityInput> ParseCrossings(string? raw)
        => LongitudinalAutoDesignSolver.ParseCrossings(raw);

    private LongitudinalAutoDesignRequest BuildAutoDesignRequest()
    {
        PipelineServiceType svc = _serviceIndex switch
        {
            1 => PipelineServiceType.StormSewer,
            2 => PipelineServiceType.CombinedSewer,
            3 => PipelineServiceType.WaterPressure,
            _ => PipelineServiceType.SanitarySewer
        };
        double flow = double.TryParse((FlowBox.Text ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double qv) && qv > 0
            ? qv : 0.08;
        double frost = ParseFrostDepthM();
        KsPipeSpec pipeSpec = KoreanPipeDesignCatalog.ResolveNearestPipeSpec(SelectedPipeMaterial(), _linkedDiameterMm);
        double manningN = double.TryParse((ManningNBox?.Text ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double nv) && nv > 0.005 && nv < 0.1
            ? nv : pipeSpec.ManningN;
        IReadOnlyList<CrossingUtilityInput> crossings = LongitudinalAutoDesignSolver.ParseCrossings(CrossingBox?.Text);
        PipeJointAlignment joint = SelectedJointAlignment();

        if (_sheet != null)
        {
            LongitudinalAutoDesignRequest baseAuto = LongitudinalAutoDesignSolver.FromProfileSheet(
                _sheet, svc, flow, frost, fixImportedInverts: ImportedInvertFixedBox.IsChecked == true);
            return baseAuto with
            {
                JointAlignment = joint,
                ManningN = manningN,
                HazenWilliamsC = pipeSpec.HazenWilliamsC,
                Crossings = crossings.Count > 0 ? crossings : null,
                PipeMaterial = pipeSpec.KoreanName
            };
        }

        var stations = new List<AutoDesignStationInput>();
        if (_base.Samples != null)
        {
            int idx = 0;
            foreach (SpfSample smp in _base.Samples)
            {
                if (!smp.Elevation.HasValue) continue;
                stations.Add(new AutoDesignStationInput(
                    $"St.{idx + 1}",
                    smp.Station,
                    smp.Elevation.Value + 2.5,
                    flow,
                    IsRoadway: true,
                    FixedInvertElevM: smp.Elevation.Value));
                idx++;
            }
        }

        return new LongitudinalAutoDesignRequest(
            _base.ChainId,
            _base.ActualRevision,
            svc,
            stations,
            JointAlignment: joint,
            ManningN: manningN,
            HazenWilliamsC: pipeSpec.HazenWilliamsC,
            FrostDepthM: frost,
            Crossings: crossings.Count > 0 ? crossings : null,
            PipeMaterial: pipeSpec.KoreanName,
            Unit: _base.Unit,
            Datum: _base.Datum);
    }

    private void OnClose(object s, RoutedEventArgs e)
    {
        WriteApproved = false;
        Close();
    }

    private void Browse_Click(object s, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "수리설계서 Excel 저장 경로",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Filter = "Excel 파일 (*.xlsx)|*.xlsx",
            FileName = "profile_design_report.xlsx",
        };
        if (dlg.ShowDialog() == true)
        {
            ReportPathBox.Text = dlg.FileName;
            ExportReportBox.IsChecked = true;
        }
    }
}

internal sealed record SglHydraulicRow(
    string StationId,
    string Chainage,
    string GroundEl,
    string InvertEl,
    string CoverM,
    string Diameter,
    string SlopePct,
    string Velocity,
    string Filling,
    string ShearPa,
    string Note);
