using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ppiep.Core;

namespace ppiep.Gui;

public partial class XscWindow : Window
{
    public string Receipt { get; private set; } = "";
    public XscResult? Plan { get; private set; }
    public EngineeringCrossSectionResult? EngineeringPlan { get; private set; }
    public bool WriteApproved { get; private set; }
    public bool PickFromCadRequested { get; private set; }

        public Action<Action<(ProfileSheetData? Sheet, string Summary)>>? RequestPickPolyline { get; set; }

        public Action<XscDrawDispatchRequest, Action<XscDrawResult>>? RequestDrawToCad { get; set; }

    public string? ApprovedExportPath { get; private set; }
    public string RouteId => string.IsNullOrWhiteSpace(RouteIdBox.Text) ? "R1" : RouteIdBox.Text.Trim();
    public ProfileSheetData? ActiveSheet => _sheet;
    public int SelectedLinkedDiameterMm => _lastSpec?.NominalDiameterMm ?? (_sheet?.LinkedDiameterMm ?? 500);
    public string SelectedLinkedPipeMaterial => _lastSpec?.KoreanName
        ?? PlanPipeMetadata.GetMaterialDisplayName(ResolveLinkedPipeMaterial(_sheet));
    public double SelectedActualOdM => _lastSpec?.OuterDiameterM ?? (SelectedLinkedDiameterMm / 1000.0);

    private XscRequest _base;
    private ProfileSheetData? _sheet;
    private bool _samplePreview;
    private string? _sourceError;
    private FrostRegionPreset? _lastFrost;
    private KsPipeSpec? _lastSpec;
    private bool _syncing;

    public XscWindow(XscRequest baseReq) : this(baseReq, null, null) { }

    public XscWindow(XscRequest baseReq, ProfileSheetData? sheetData, string? sourceLabel = null, bool samplePreview = false)
    {
        InitializeComponent();
        _base = baseReq;
        _sheet = sheetData;
        _samplePreview = samplePreview;

        _syncing = true;
        if (!string.IsNullOrWhiteSpace(baseReq.RouteOccurrence))
            RouteIdBox.Text = baseReq.RouteOccurrence;
        ModeBox.SelectedIndex = baseReq.Mode == XscMode.PUBLISH ? 1 : 0;
        ExportBox.IsChecked = baseReq.ExportRequested;
        if (baseReq.PavementThickness.HasValue)
            PaveBox.Text = baseReq.PavementThickness.Value.ToString("0.00", CultureInfo.InvariantCulture);
        KsPipeMaterial initialMat = ResolveLinkedPipeMaterial(_sheet);
        if (PipeMatBox != null)
        {
            PipeMatBox.SelectedIndex = initialMat switch
            {
                KsPipeMaterial.Dcip => 1,
                KsPipeMaterial.Pcp => 2,
                KsPipeMaterial.HpConcrete => 3,
                _ => 0,
            };
        }
        if (_sheet?.LinkedDiameterMm is int linkedDn && linkedDn >= 50 && linkedDn <= 5000)
        {
            KsPipeSpec nearest = KoreanPipeDesignCatalog.ResolveNearestPipeSpec(initialMat, linkedDn);
            int idx = Array.IndexOf(KoreanPipeDesignCatalog.StandardNominalDiametersMm, nearest.NominalDiameterMm);
            if (idx >= 0) PipeDnBox.SelectedIndex = idx;
        }
        else if (baseReq.ActualOd.HasValue && baseReq.ActualOd.Value > 0)
        {
            KsPipeSpec nearest = KoreanPipeDesignCatalog.ResolveNearestPipeSpec(initialMat, baseReq.ActualOd.Value * 1000.0);
            int idx = Array.IndexOf(KoreanPipeDesignCatalog.StandardNominalDiametersMm, nearest.NominalDiameterMm);
            if (idx >= 0) PipeDnBox.SelectedIndex = idx;
        }
        _syncing = false;

        InfoText.Text = !string.IsNullOrWhiteSpace(sourceLabel)
            ? sourceLabel
            : $"노선 '{RouteId}' · 측점 {baseReq.Stations?.Count ?? 0}개소";
        ExportPathBox.Text = DefaultPaths.OutputFile("xsec_qty.xlsx");
        PreviewCanvas.CompareMode = PreviewCompareMode.After;
        UpdateToggleStyles();
        Loaded += (_, _) => RunPreviewOnly();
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

        int dnIdx = PipeDnBox?.SelectedIndex ?? 3;
        StyleBtn(BtnDn300, dnIdx == 1);
        StyleBtn(BtnDn500, dnIdx == 3);
        StyleBtn(BtnDn600, dnIdx == 4);
        StyleBtn(BtnDn800, dnIdx == 5);

        int mIdx = MethodBox?.SelectedIndex ?? 0;
        StyleBtn(BtnMethodAuto, mIdx == 0);
        StyleBtn(BtnMethodSlope, mIdx == 1);
        StyleBtn(BtnMethodLagging, mIdx >= 2);
    }

    private void OnSelectDn300(object sender, RoutedEventArgs e) => SelectDnIndex(1);
    private void OnSelectDn500(object sender, RoutedEventArgs e) => SelectDnIndex(3);
    private void OnSelectDn600(object sender, RoutedEventArgs e) => SelectDnIndex(4);
    private void OnSelectDn800(object sender, RoutedEventArgs e) => SelectDnIndex(5);

    private void SelectDnIndex(int idx)
    {
        _syncing = true;
        PipeDnBox.SelectedIndex = idx;
        _syncing = false;
        UpdateToggleStyles();
        RunPreviewOnly();
    }

    private void OnSelectMethodAuto(object sender, RoutedEventArgs e) => SelectMethodIndex(0);
    private void OnSelectMethodSlope(object sender, RoutedEventArgs e) => SelectMethodIndex(1);
    private void OnSelectMethodLagging(object sender, RoutedEventArgs e) => SelectMethodIndex(2);

    private void SelectMethodIndex(int idx)
    {
        _syncing = true;
        MethodBox.SelectedIndex = idx;
        _syncing = false;
        UpdateToggleStyles();
        RunPreviewOnly();
    }

    private void OnPipeDnComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !IsLoaded) return;
        UpdateToggleStyles();
        RunPreviewOnly();
    }

    private void OnMethodComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !IsLoaded) return;
        UpdateToggleStyles();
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

    private void OnPrevStation(object sender, RoutedEventArgs e)
    {
        if (PreviewStationBox.Items.Count <= 1) return;
        int cur = PreviewStationBox.SelectedIndex;
        PreviewStationBox.SelectedIndex = cur > 0 ? cur - 1 : PreviewStationBox.Items.Count - 1;
    }

    private void OnNextStation(object sender, RoutedEventArgs e)
    {
        if (PreviewStationBox.Items.Count <= 1) return;
        int cur = PreviewStationBox.SelectedIndex;
        PreviewStationBox.SelectedIndex = (cur + 1) % PreviewStationBox.Items.Count;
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
            _sheet = sheet;
            ApplyLinkedPipeSelection(sheet);
            double od = SelectedPipeSpec().OuterDiameterM;
            IReadOnlyList<XscStation> stations = ProfileExcelLoader.ToXscStations(sheet);
            _base = _base with
            {
                RouteOccurrence = RouteId,
                ActualRevision = sheet.Revision,
                ExpectedRevision = sheet.Revision,
                Unit = sheet.Unit,
                Datum = sheet.Datum,
                Stations = stations,
                ActualOd = od,
            };
            _samplePreview = false;
            _sourceError = null;
            ApplyButton.IsEnabled = true;
            RecentSourceStore.RecordProfileExcel(dlg.FileName);
            InfoText.Text = $"{Path.GetFileName(dlg.FileName)} · 노선 '{RouteId}' · {stations.Count}개소";
            RunPreviewOnly();
        }
        catch (Exception ex)
        {
            _sourceError = "엑셀 불러오기 오류: " + ex.Message;
            WriteApproved = false;
            Plan = null;
            EngineeringPlan = null;
            Receipt = "";
            PreviewCanvas.Scene = null;
            KpiPanel.Children.Clear();
            GuidePanel.Visibility = Visibility.Visible;
            PreviewCanvas.Visibility = Visibility.Collapsed;
            ApplyButton.IsEnabled = false;
            InfoText.Text = "자료 로드 실패";
            SetStatusWithDiagnostic(_sourceError, "엑셀 파일 읽기", ex.Message, "측점·지반고·관저고가 있는 .xlsx 파일을 다시 선택하세요.");
        }
    }

        public void ApplyPickedProfile(ProfileSheetData sheet, string summary)
    {
        _sheet = sheet;
        _samplePreview = false;
        _sourceError = null;
        ApplyLinkedPipeSelection(sheet);
        double od = SelectedPipeSpec().OuterDiameterM;
        _base = _base with
        {
            RouteOccurrence = RouteId,
            ActualRevision = sheet.Revision,
            ExpectedRevision = sheet.Revision,
            Unit = sheet.Unit,
            Datum = sheet.Datum,
            Stations = ProfileExcelLoader.ToXscStations(sheet),
            ActualOd = od,
        };
        UpdateToggleStyles();
        InfoText.Text = summary;
        ApplyButton.IsEnabled = true;
        RunPreviewOnly();
    }

        private void ApplyLinkedPipeSelection(ProfileSheetData sheet)
    {
        KsPipeMaterial mat = ResolveLinkedPipeMaterial(sheet);
        _syncing = true;
        if (PipeMatBox != null)
        {
            PipeMatBox.SelectedIndex = mat switch
            {
                KsPipeMaterial.Dcip => 1,
                KsPipeMaterial.Pcp => 2,
                KsPipeMaterial.HpConcrete => 3,
                _ => 0,
            };
        }
        if (sheet.LinkedDiameterMm is int dn && dn >= 50 && dn <= 5000 && PipeDnBox != null)
        {
            KsPipeSpec nearest = KoreanPipeDesignCatalog.ResolveNearestPipeSpec(mat, dn);
            int idx = Array.IndexOf(KoreanPipeDesignCatalog.StandardNominalDiametersMm, nearest.NominalDiameterMm);
            if (idx >= 0) PipeDnBox.SelectedIndex = idx;
        }
        _syncing = false;
    }

    private static KsPipeMaterial ResolveLinkedPipeMaterial(ProfileSheetData? sheet)
    {
        string? linkedMaterial = sheet?.LinkedPipeMaterial;
        if (linkedMaterial is not null && linkedMaterial.Trim().Length > 0)
            return PlanPipeMetadata.ResolvePipeMaterial(linkedMaterial);
        return sheet?.LinkedPipeService is PlanPipeService service
            ? PlanPipeMetadata.GetDefaultMaterialForService(service)
            : KsPipeMaterial.PeDoubleWall;
    }

        private XscDrawDispatchRequest BuildDrawRequest(ProfileSheetData sheet) => new(
        sheet, RouteId, EngineeringPlan, ApprovedExportPath, SelectedLinkedDiameterMm, SelectedLinkedPipeMaterial);

        private void OnDrawFinished(XscDrawResult done)
    {
        ApplyButton.IsEnabled = true;
        if (done.Error != null)
        {
            SetStatusWithDiagnostic(
                "작도 오류 — 마우스를 올려 원인을 확인하세요.",
                "관로 횡단면도 작도",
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
        string export = done.ExportedPath != null ? $" · 수량산출서 {Path.GetFileName(done.ExportedPath)}" : string.Empty;
        ClearStatusDiagnostic($"작도 완료(창 유지) — 측점 {done.StationCount}개소 · 선 {done.Segments} · 원 {done.Circles} · 문자 {done.Labels}{sync}{export}");
    }

    private KoreanFrostRegion SelectedFrostRegion() => RegionBox?.SelectedIndex switch
    {
        1 => KoreanFrostRegion.GangwonInlandMountain,
        2 => KoreanFrostRegion.GangwonEastCoast,
        3 => KoreanFrostRegion.ChungcheongInland,
        4 => KoreanFrostRegion.SouthernPlainCoast,
        _ => KoreanFrostRegion.SeoulGyeonggi
    };

    private KsPipeSpec SelectedPipeSpec()
    {
        KsPipeMaterial mat = PipeMatBox?.SelectedIndex switch
        {
            1 => KsPipeMaterial.Dcip,
            2 => KsPipeMaterial.Pcp,
            3 => KsPipeMaterial.HpConcrete,
            _ => KsPipeMaterial.PeDoubleWall
        };
        int[] dns = KoreanPipeDesignCatalog.StandardNominalDiametersMm;
        int idx = PipeDnBox != null && PipeDnBox.SelectedIndex >= 0 && PipeDnBox.SelectedIndex < dns.Length
            ? PipeDnBox.SelectedIndex : 3;
        return KoreanPipeDesignCatalog.GetPipeSpec(mat, dns[idx]);
    }

    private void OnStationPreviewChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || EngineeringPlan == null || _lastFrost == null || _lastSpec == null) return;
        int idx = Math.Max(0, PreviewStationBox.SelectedIndex);
        EngineeringPreviewScene scene = EngineeringPreviewBuilder.ForCrossSection(EngineeringPlan, idx, _lastFrost, _lastSpec);
        PreviewCanvas.Scene = scene;
        bool isAssumed2D = !_samplePreview && _sheet?.IsAssumedElevation == true;
        EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, BuildKpiBadges(scene.Badges, isAssumed2D, _sheet));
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

    private void OnApply(object s, RoutedEventArgs e)
    {
        if (_samplePreview)
        {
            SetStatusWithDiagnostic(
                "샘플 미리보기 상태입니다 — 먼저 좌측 [엑셀 불러오기] 또는 [도면에서 선택]으로 내 자료를 불러오세요.",
                "횡단 입력 자료 확인",
                "현재 화면은 체험용 샘플 횡단입니다.",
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
                "작도할 횡단 자료가 없습니다.",
                "관로 횡단면도 작도",
                "횡단 자료가 불러와지지 않았습니다.",
                "좌측 [엑셀 불러오기] 또는 [도면에서 선택]으로 자료를 먼저 불러오세요.");
            return;
        }

        ApplyButton.IsEnabled = false;
        ClearStatusDiagnostic("도면에서 횡단 배치 기준점을 클릭하세요…");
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
        ApprovedExportPath = null;
        if (_sourceError != null)
        {
            GuidePanel.Visibility = Visibility.Visible;
            PreviewCanvas.Visibility = Visibility.Collapsed;
            PreviewText.Text = _sourceError;
            return false;
        }

        try
        {
            var mode = ModeBox.SelectedIndex == 1 ? XscMode.PUBLISH : XscMode.CREATE;
            bool exportRequested = ExportBox.IsChecked == true;
            string? exportPath = null;
            if (exportRequested)
            {
                exportPath = Path.GetFullPath(DefaultPaths.ResolveOutputPath(ExportPathBox.Text, "xsec_qty.xlsx"));
                if (!string.Equals(Path.GetExtension(exportPath), ".xlsx", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("수량산출서 출력 경로의 확장자는 .xlsx로 지정하세요.");
                if (approveWrite && (Directory.Exists(exportPath) || File.Exists(exportPath)
                    || File.Exists(Path.ChangeExtension(exportPath, ".receipt.json"))))
                    throw new InvalidOperationException("수량산출서 또는 확인 파일이 이미 있습니다. 새 Excel 경로를 지정하세요.");
            }

            var req = _base with
            {
                Mode = mode,
                Publishing = mode == XscMode.PUBLISH,
                ExportRequested = exportRequested,
                ExportParamsExplicit = exportPath != null,
                PublishConsented = true,
                CreateConsented = true
            };
            var res = PipeCrossSectionEngine.Run(req);
            Plan = res;

            KsPipeSpec spec = SelectedPipeSpec();
            FrostRegionPreset frostPreset = KoreanPipeDesignCatalog.GetFrostPreset(SelectedFrostRegion());
            EngineeringCrossSectionRequest engReq = BuildEngineeringRequest(spec);
            EngineeringCrossSectionResult engRes = EngineeringCrossSectionEngine.Run(engReq);
            EngineeringPlan = engRes;
            _lastFrost = frostPreset;
            _lastSpec = spec;

            int prevIdx = Math.Max(0, PreviewStationBox.SelectedIndex);
            PreviewStationBox.Items.Clear();
            if (engRes.Stations.Count > 0)
            {
                foreach (var st in engRes.Stations) PreviewStationBox.Items.Add(st.StationId);
                PreviewStationBox.SelectedIndex = Math.Min(prevIdx, engRes.Stations.Count - 1);
            }
            else
            {
                PreviewStationBox.Items.Add("측점 없음");
                PreviewStationBox.SelectedIndex = 0;
            }

            EngineeringPreviewScene scene = EngineeringPreviewBuilder.ForCrossSection(
                engRes, Math.Max(0, PreviewStationBox.SelectedIndex), frostPreset, spec);
            PreviewCanvas.Scene = scene;
            PopulateQuantityTable(engRes);
            bool isAssumed2D = !_samplePreview && _sheet?.IsAssumedElevation == true;
            EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, BuildKpiBadges(PreviewCanvas.Scene?.Badges ?? scene.Badges, isAssumed2D, _sheet));

            bool hasStations = engRes.Stations.Count > 0;
            GuidePanel.Visibility = hasStations ? Visibility.Collapsed : Visibility.Visible;
            PreviewCanvas.Visibility = hasStations ? Visibility.Visible : Visibility.Collapsed;
            ApplyButtonText.Text = hasStations ? $"도면에 횡단 그리기 ({engRes.Stations.Count}개소)" : "도면에 횡단 그리기";
            string xdataNote = (!_samplePreview && _sheet?.LinkedPipeService is PlanPipeService lSvc && _sheet.LinkedDiameterMm is int lDn)
                ? $" · XData 자동 연동 ({PlanPipeDrawEngine.GetStyle(lSvc).KoreanName} D{lDn})"
                : string.Empty;
            if (isAssumed2D)
            {
                double cover0 = engRes.Stations.Count > 0 ? engRes.Stations[0].Pipe.CoverDepthM : 0.0;
                SourceSummaryText.Text =
                    $"2D 평면선 불러옴 ({engRes.Stations.Count}개소 · D{spec.NominalDiameterMm}){xdataNote} — 높이(Z) 없음: 임시 지반고(100m)·매설심도 2.0m(실제 토피 {cover0:0.##}m) 적용. 실측 표고는 [엑셀 불러오기]를 사용하세요.";
                SourceSummaryText.SetResourceReference(TextBlock.ForegroundProperty, "Host.WarningText");
            }
            else
            {
                SourceSummaryText.Text = _samplePreview
                    ? $"체험용 샘플 ({engRes.Stations.Count}개소) · 내 엑셀 또는 도면 노선을 선택하세요."
                    : $"불러옴 완료 · {engRes.Stations.Count}개소 · D{spec.NominalDiameterMm}{xdataNote}";
                SourceSummaryText.SetResourceReference(TextBlock.ForegroundProperty, "Host.SubText");
            }
            PreviewHintText.Text = _samplePreview
                ? "샘플 미리보기 · [◀]/[▶]로 측점을 확인하고 내 자료를 불러오세요"
                : $"측점별 횡단면도 미리보기 ({engRes.Stations.Count}개소) · [도면에 횡단 그리기] 클릭 후 도면 빈 공간을 클릭해 배치";

            Receipt = res.Receipt;
            bool ok = res.Errors.Count == 0 && engRes.Errors.Count == 0;
            WriteApproved = approveWrite && ok;
            ApprovedExportPath = WriteApproved ? exportPath : null;
            if (!ok)
            {
                string err = res.Errors.Count > 0 ? res.Errors[0] : engRes.Errors[0];
                SetStatusWithDiagnostic(
                    "횡단 검증 오류 — 마우스를 올려 원인과 해결 방법을 확인하세요.",
                    "관로 횡단면도 검증",
                    err,
                    "입력 측점의 지반고·관저고와 [고급 설정]의 관경·토피·포장 값을 확인하세요.");
                return false;
            }
            ClearStatusDiagnostic(WriteApproved
                ? $"작도 준비 완료 · {engRes.Stations.Count}개소 · D{spec.NominalDiameterMm}"
                : (_samplePreview
                    ? "샘플 미리보기 중 — 내 엑셀 또는 도면 노선을 불러오면 바로 작도할 수 있습니다."
                    : $"준비 완료 — D{spec.NominalDiameterMm} · {engRes.Stations.Count}개소 · [도면에 횡단 그리기] 후 도면에서 배치 위치를 클릭하세요."));
            return true;
        }
        catch (Exception ex)
        {
            WriteApproved = false;
            SetStatusWithDiagnostic(
                "계산 오류 — 마우스를 올려 원인을 확인하세요.",
                "관로 횡단면도 계산",
                ex.Message,
                "입력 파일 형식과 [고급 설정] 값을 확인한 뒤 다시 시도하세요.");
            return false;
        }
    }

    private EngineeringCrossSectionRequest BuildEngineeringRequest(KsPipeSpec spec)
    {
        ExcavationMethod method = MethodBox.SelectedIndex switch
        {
            1 => ExcavationMethod.OpenCutSlope,
            2 => ExcavationMethod.TimberLagging,
            3 => ExcavationMethod.HPileLagging,
            4 => ExcavationMethod.SheetPile,
            _ => ExcavationMethod.Auto
        };
        BeddingKind bedding = BeddingBox.SelectedIndex switch
        {
            1 => BeddingKind.SandCompacted,
            2 => BeddingKind.Concrete180,
            3 => BeddingKind.Concrete360,
            4 => BeddingKind.None,
            _ => BeddingKind.SandStandard
        };
        SoilLayerKind soil = SoilBox.SelectedIndex switch
        {
            1 => SoilLayerKind.CohesiveSoil,
            2 => SoilLayerKind.WeatheredRock,
            3 => SoilLayerKind.SoftRock,
            4 => SoilLayerKind.HardRock,
            _ => SoilLayerKind.SandySoil
        };
        SoilLayerKind? lowerSoil = SubSoilBox?.SelectedIndex switch
        {
            1 => SoilLayerKind.WeatheredRock,
            2 => SoilLayerKind.SoftRock,
            3 => SoilLayerKind.HardRock,
            _ => null,
        };
        double? lowerDepth = double.TryParse((SubSoilDepthBox?.Text ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double ldv) && ldv > 0.05
            ? ldv : null;
        double? gwDepth = double.TryParse((GwDepthBox?.Text ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double gwv) && gwv >= 0.0
            ? gwv : null;
        bool isRoadway = (RoadwayBox?.SelectedIndex ?? 0) == 0;
        double? slope = double.TryParse((SlopeBox.Text ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sv) && sv >= 0
            ? sv : null;
        double paveT = double.TryParse((PaveBox.Text ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double pv) && pv >= 0
            ? pv : 0.20;

        if (_sheet != null)
        {
            return EngineeringCrossSectionEngine.FromProfileSheet(
                _sheet, RouteId, spec.OuterDiameterM, method, bedding, paveT, slope, soil,
                gwDepth, lowerDepth, lowerSoil, isRoadway);
        }

        IReadOnlyList<SoilLayerBand> layers =
            lowerDepth is double ld && lowerSoil is SoilLayerKind lk && lk != soil
                ? new[] { new SoilLayerBand(soil, ld), new SoilLayerBand(lk, 12.0) }
                : new[] { new SoilLayerBand(soil, 12.0) };

        double od = spec.OuterDiameterM;
        var stations = new List<CrossSectionStationInput>();
        if (_base.Stations != null)
        {
            foreach (XscStation st in _base.Stations)
            {
                double eg = st.Eg ?? 100.0;
                stations.Add(new CrossSectionStationInput(
                    st.StationId,
                    st.Offset,
                    eg,
                    st.Fg ?? 97.5,
                    od,
                    PipeWallThicknessM: spec.WallThicknessM,
                    GroundwaterElevM: gwDepth.HasValue ? eg - gwDepth.Value : null,
                    IsRoadway: isRoadway,
                    SoilLayers: layers));
            }
        }

        double sT = Math.Min(0.05, paveT);
        double bT = Math.Min(0.10, Math.Max(0.0, paveT - sT));
        double subT = Math.Max(0.0, paveT - sT - bT);

        return new EngineeringCrossSectionRequest(
            _base.RouteOccurrence,
            _base.ActualRevision,
            stations,
            method,
            SideSlopeOverrideHPerV: slope,
            Bedding: new BeddingSpec(bedding),
            Pavement: new PavementLayerSpec(sT, bT, subT));
    }

    private void PopulateQuantityTable(EngineeringCrossSectionResult engRes)
    {
        if (XscQuantityGrid == null || XscSummaryText == null) return;
        if (engRes.Errors.Count > 0 || engRes.Stations.Count == 0)
        {
            XscQuantityGrid.ItemsSource = null;
            XscSummaryText.Text = engRes.Errors.FirstOrDefault() ?? "유효한 횡단 산정 결과가 없습니다.";
            return;
        }

        var rows = new List<XscStationQtyRow>(engRes.Stations.Count);
        foreach (StationQuantityResult st in engRes.Stations)
        {
            string methodKor = st.Shoring.ResolvedMethod switch
            {
                ExcavationMethod.OpenCutSlope => "사면굴착",
                ExcavationMethod.TimberLagging => "토류판가시설",
                ExcavationMethod.HPileLagging => "H-Pile토류판",
                ExcavationMethod.SheetPile => "시트파일",
                _ => st.Shoring.ResolvedMethod.ToString(),
            };
            string layerDesc = string.Join(" + ", st.Layers.Select(l => $"{l.KoreanName}({l.ThicknessM:0.##}m)"));
            rows.Add(new XscStationQtyRow(
                st.StationId,
                methodKor,
                $"{st.Shoring.BottomWidthM:0.00}/{st.Shoring.TopWidthM:0.00}",
                st.Shoring.ExcavationDepthM.ToString("0.00", CultureInfo.InvariantCulture),
                $"{st.Pipe.CoverDepthM:0.00}m ({(st.Pipe.CoverPass ? "PASS" : "미달")})",
                st.TotalGrossAreaM2.ToString("0.00", CultureInfo.InvariantCulture),
                st.BeddingAreaM2.ToString("0.00", CultureInfo.InvariantCulture),
                (st.CushionAreaM2 + st.GeneralBackfillAreaM2).ToString("0.00", CultureInfo.InvariantCulture),
                st.SpoilLooseAreaM2.ToString("0.00", CultureInfo.InvariantCulture),
                layerDesc));
        }
        XscQuantityGrid.ItemsSource = rows;

        var s0 = engRes.Summary;
        string soilParts = string.Join(" · ",
            s0.ExcavationBySoilM3.OrderBy(kv => (int)kv.Key)
                .Where(kv => kv.Value > 1e-6)
                .Select(kv => $"{KdsPeStandards.Preset(kv.Key).KoreanName} {kv.Value:0.00}m³"));
        if (string.IsNullOrEmpty(soilParts)) soilParts = "지층 내역 없음";
        XscSummaryText.Text =
            $"총 연장 {s0.TotalLengthM:0.##}m · 총 굴착 {s0.TotalExcavationM3:0.00}m³ ({soilParts}) · 관기초 {s0.BeddingM3:0.00}m³ · 되메움 {s0.CushionBackfillM3 + s0.GeneralBackfillM3:0.00}m³ · 잔토(L) {s0.SpoilLooseM3:0.00}m³ · 포장복구 {s0.PavementRestoreAreaM2:0.00}㎡";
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
            Title = "관로횡단 수량산출서 저장 경로",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Filter = "Excel 파일 (*.xlsx)|*.xlsx",
            FileName = "xsec_qty.xlsx",
        };
        if (dlg.ShowDialog() == true)
        {
            ExportPathBox.Text = dlg.FileName;
            ExportBox.IsChecked = true;
        }
    }
}

internal sealed record XscStationQtyRow(
    string StationId,
    string Method,
    string WidthBT,
    string DepthH,
    string Cover,
    string GrossArea,
    string BeddingArea,
    string BackfillArea,
    string SpoilArea,
    string LayerSummary);
