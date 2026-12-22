using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using ppiep.Core;

namespace ppiep.Gui;

public partial class PlanPipeWindow : Window
{
    public sealed record QtySummaryGridItem(
        string Service,
        string Material,
        string Diameter,
        string PipeCount,
        string LengthM,
        string ManholeSpec,
        string ManholeCount);

    public sealed record QtyDetailGridItem(
        string Index,
        string Handle,
        string Service,
        string Material,
        string Diameter,
        string LengthM,
        string ManholeSpec,
        string ManholeCount);

    public PlanPipeDrawResult? Result { get; private set; }
    public bool WriteApproved { get; private set; }
    public bool PickFromCadRequested { get; private set; }
    public bool InsertQtyTableRequested { get; private set; }
    public bool DrawCenterline => CenterlineBox.IsChecked == true;
    public bool ReplaceExisting => ReplaceExistingBox.IsChecked == true;
    public PlanPipeService SelectedService => _service;
    public int SelectedDiameterMm => _diameterMm;
    public string SelectedPipeMaterial => PlanPipeMetadata.GetMaterialDisplayName(_material);

        public Action<Action<(IReadOnlyList<PlanPipeCenterline> Lines, string Summary, IReadOnlyList<PlanPipeExistingMain> ExistingMains)>>? RequestPickCenterlines { get; set; }
    public Action<PlanPipeDrawResult, bool, bool, Action<(int Walls, int CapsCenter, int Arrows, int Manholes, int Labels, int Replaced, int UpdatedMains, string? Error)>>? RequestDrawToCad { get; set; }
    public Action<Action<(IReadOnlyList<PlanPipeXDataMeta> Items, int FrozenSkipped, string? Error)>>? RequestScanDrawingQuantities { get; set; }
    public Action<PlanPipeQuantityTable, double, Action<(int Lines, int Texts, string? Error)>>? RequestInsertQtyTableToCad { get; set; }
    public Action<PlanPipeDrawResult, PlanPipeCenterline>? RequestOpenSingleProfile { get; set; }
    public Action<PlanPipeDrawResult, PlanPipeCenterline>? RequestOpenCrossSection { get; set; }
    public Action<PlanPipeDrawResult>? RequestOpenHydraulic { get; set; }

    private IReadOnlyList<PlanPipeCenterline> _centerlines;
    private IReadOnlyList<PlanPipeExistingMain> _existingMains;
    private bool _samplePreview;
    private PlanPipeService _service = PlanPipeService.SanitarySewer;
    private KsPipeMaterial _material = KsPipeMaterial.PeDoubleWall;
    private bool _materialManuallyChosen;
    private int _diameterMm = 500;
    private bool _syncing;
    private PlanPipeQuantityTable _activeQtyTable;
    private bool _showingDrawingScannedQty;
    private string _drawingNameHint = string.Empty;
    private string _infoBase = string.Empty;
    private DrawingUnitAdvisory? _unitAdvisory;

    public PlanPipeWindow(
        IReadOnlyList<PlanPipeCenterline> centerlines,
        string? sourceLabel = null,
        bool samplePreview = false,
        PlanPipeService initialService = PlanPipeService.SanitarySewer,
        int initialDiameterMm = 500,
        IReadOnlyList<PlanPipeExistingMain>? existingMains = null,
        string? drawingName = null,
        string? drawingUnitHint = null)
    {
        InitializeComponent();
        _centerlines = centerlines ?? Array.Empty<PlanPipeCenterline>();
        _existingMains = existingMains ?? Array.Empty<PlanPipeExistingMain>();
        _samplePreview = samplePreview;
        _service = initialService;
        _material = PlanPipeMetadata.GetDefaultMaterialForService(initialService);
        _diameterMm = initialDiameterMm >= 50 && initialDiameterMm <= 5000 ? initialDiameterMm : 500;
        _drawingNameHint = drawingName ?? string.Empty;
        _activeQtyTable = PlanPipeQuantityBuilder.Build(Array.Empty<PlanPipeXDataMeta>());

        _syncing = true;
        CustomDnBox.Text = _diameterMm.ToString(CultureInfo.InvariantCulture);
        MaterialBox.SelectedIndex = MaterialToIndex(_material);
        _syncing = false;

        SetInfoText(!string.IsNullOrWhiteSpace(sourceLabel)
            ? sourceLabel
            : (_samplePreview ? "[샘플 미리보기] 도면에서 선을 선택하세요" : $"선택 노선 {_centerlines.Count}건"));
        SetUnitHint(drawingUnitHint);

        PreviewCanvas.CompareMode = PreviewCompareMode.After;
        UpdateToggleStyles();
        Loaded += (_, _) => RebuildPreview();
    }

        private void SetInfoText(string? text)
    {
        _infoBase = text ?? string.Empty;
        if (_unitAdvisory == null)
        {
            InfoText.Text = _infoBase;
            return;
        }
        InfoText.Text = string.IsNullOrEmpty(_infoBase)
            ? _unitAdvisory.BadgeText
            : $"{_unitAdvisory.BadgeText}  |  {_infoBase}";
    }

        public void SetUnitHint(string? insunitsName)
    {
        _unitAdvisory = string.IsNullOrWhiteSpace(insunitsName) ? null : CadDrawingUnitHelper.Describe(insunitsName);
        InfoText.ToolTip = _unitAdvisory?.DetailHint;
        SetInfoText(_infoBase);
    }

    private static int MaterialToIndex(KsPipeMaterial mat) => mat switch
    {
        KsPipeMaterial.Dcip => 1,
        KsPipeMaterial.Pcp => 2,
        KsPipeMaterial.HpConcrete => 3,
        _ => 0,
    };

    private static KsPipeMaterial IndexToMaterial(int idx) => idx switch
    {
        1 => KsPipeMaterial.Dcip,
        2 => KsPipeMaterial.Pcp,
        3 => KsPipeMaterial.HpConcrete,
        _ => KsPipeMaterial.PeDoubleWall,
    };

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

        StyleBtn(BtnSvcSanitary, _service == PlanPipeService.SanitarySewer);
        StyleBtn(BtnSvcStorm, _service == PlanPipeService.StormSewer);
        StyleBtn(BtnSvcCombined, _service == PlanPipeService.CombinedSewer);
        StyleBtn(BtnSvcWater, _service == PlanPipeService.WaterSupply);

        StyleBtn(BtnDn200, _diameterMm == 200);
        StyleBtn(BtnDn300, _diameterMm == 300);
        StyleBtn(BtnDn400, _diameterMm == 400);
        StyleBtn(BtnDn500, _diameterMm == 500);
        StyleBtn(BtnDn600, _diameterMm == 600);
        StyleBtn(BtnDn800, _diameterMm == 800);
        StyleBtn(BtnDn1000, _diameterMm == 1000);

        UpdateSpecHint();
    }

    private void UpdateSpecHint()
    {
        int safeDn = _diameterMm >= 50 && _diameterMm <= 5000 ? _diameterMm : 500;
        double odMm = Math.Round(PlanPipeMetadata.ResolveOuterDiameterM(_material, safeDn) * 1000.0, 0);
        var mhSpec = PlanPipeMetadata.ResolveManholeSpec(safeDn);
        double nVal = PlanPipeMetadata.ResolveManningN(PlanPipeMetadata.GetMaterialDisplayName(_material));
        SpecHintText.Text = $"내경 D{safeDn} · KS 실외경 Φ{odMm:0}mm · {mhSpec.KoreanName} 원형맨홀 · n={nVal:0.000}";
    }

    public void ApplyPickedCenterlines(
        IReadOnlyList<PlanPipeCenterline> lines,
        string sourceLabel,
        IReadOnlyList<PlanPipeExistingMain>? existingMains = null)
    {
        if (lines != null && lines.Count > 0)
        {
            _centerlines = lines;
            _samplePreview = false;
            _showingDrawingScannedQty = false;
            if (!string.IsNullOrWhiteSpace(sourceLabel))
                SetInfoText(sourceLabel);
        }
        if (existingMains != null)
            _existingMains = existingMains;

        RebuildPreview();
    }

    private void OnPickFromCad(object sender, RoutedEventArgs e)
    {
        if (RequestPickCenterlines != null)
        {
            ClearStatusDiagnostic("도면에서 변환할 선(Line/Polyline/Arc)을 선택하세요...");
            RequestPickCenterlines(picked =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (picked.Lines != null && picked.Lines.Count > 0)
                    {
                        ApplyPickedCenterlines(picked.Lines, picked.Summary, picked.ExistingMains);
                    }
                    else
                    {
                        ClearStatusDiagnostic("선 선택이 취소되어 기존 선택을 유지합니다.");
                    }
                }));
            });
            return;
        }

        WriteApproved = false;
        InsertQtyTableRequested = false;
        PickFromCadRequested = true;
        Close();
    }

    private void OnInsertQtyTable(object sender, RoutedEventArgs e)
    {
        if (RequestInsertQtyTableToCad != null)
        {
            if (_activeQtyTable.Rows.Count == 0 && Result != null)
                BindQuantityTable(PlanPipeQuantityBuilder.FromDrawResult(Result, SelectedPipeMaterial), "현재 선택 노선 기준 집계");

            if (_activeQtyTable.Rows.Count == 0)
            {
                SetStatusWithDiagnostic(
                    "삽입할 수량 집계 데이터가 없습니다.",
                    "수량 집계표 CAD 삽입",
                    "집계된 관로가 0건입니다.",
                    "[도면 전체 관로 스캔]을 누르거나 먼저 도면에 관로를 작도하세요.");
                return;
            }

            double textHeight = ComputeQuantityTableTextHeight();
            ClearStatusDiagnostic("도면에서 수량 집계표를 배치할 좌측 하단 위치를 클릭하세요...");
            RequestInsertQtyTableToCad(_activeQtyTable, textHeight, done =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!string.IsNullOrEmpty(done.Error))
                    {
                        SetStatusWithDiagnostic("CAD 표 삽입 오류 — 마우스를 올려 확인하세요.", "수량 집계표 CAD 삽입", done.Error!, "배치 위치를 다시 선택해 시도하세요.");
                    }
                    else if (done.Lines == 0 && done.Texts == 0)
                    {
                        ClearStatusDiagnostic("수량 집계표 배치 위치 선택이 취소되었습니다.");
                    }
                    else
                    {
                        ClearStatusDiagnostic($"수량 집계표 CAD 삽입 완료 — {_activeQtyTable.Rows.Count}규격 · 총 {_activeQtyTable.GrandTotalLengthM:0.0}m · 선 {done.Lines} · 문자 {done.Texts}");
                    }
                }));
            });
            return;
        }

        WriteApproved = false;
        PickFromCadRequested = false;
        InsertQtyTableRequested = true;
        Close();
    }

    private void OnScanDrawingQuantities(object sender, RoutedEventArgs e)
    {
        if (RequestScanDrawingQuantities == null)
        {
            if (Result != null)
                BindQuantityTable(PlanPipeQuantityBuilder.FromDrawResult(Result, SelectedPipeMaterial), "현재 선택 노선 기준 집계 (오프라인 모드)");
            return;
        }

        ClearStatusDiagnostic("CAD 네이티브 필터로 도면 내 평면 관로(PPIEP_PLANPIPE) 집계 중...");
        RequestScanDrawingQuantities(scan =>
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!string.IsNullOrEmpty(scan.Error))
                {
                    SetStatusWithDiagnostic("도면 스캔 오류 — 마우스를 올려 확인하세요.", "수량 집계 스캔", scan.Error!, "도면 상태를 확인한 뒤 다시 시도하세요.");
                    return;
                }

                var table = PlanPipeQuantityBuilder.Build(scan.Items);
                _showingDrawingScannedQty = true;
                string frozenNote = scan.FrozenSkipped > 0 ? $" · 동결 레이어 {scan.FrozenSkipped}개 제외됨" : string.Empty;
                if (table.Rows.Count == 0)
                {
                    BindQuantityTable(table, $"도면 전체 스캔 완료 — 작도된 평면 관로 0건{frozenNote}");
                    ClearStatusDiagnostic($"도면에 작도된 평면 관로가 없습니다{frozenNote}. 먼저 관로를 그린 뒤 다시 스캔하세요.");
                }
                else
                {
                    BindQuantityTable(table, $"도면 전체 스캔 완료 — {table.Rows.Count}규격 · {table.TotalPipeCount}노선 · 총 {table.GrandTotalLengthM:0.0}m · 맨홀 {table.GrandTotalManholes}개소{frozenNote}");
                    ClearStatusDiagnostic($"도면 전체 수량 스캔 완료 — {table.TotalPipeCount}노선 · 총 연장 {table.GrandTotalLengthM:0.0}m{frozenNote}");
                }
            }));
        });
    }

    private void OnUseCurrentQuantities(object sender, RoutedEventArgs e)
    {
        _showingDrawingScannedQty = false;
        if (Result != null)
        {
            var table = PlanPipeQuantityBuilder.FromDrawResult(Result, SelectedPipeMaterial);
            BindQuantityTable(table, _samplePreview ? "현재 체험 샘플 노선 기준 집계" : $"현재 선택 노선 기준 집계 ({table.TotalPipeCount}노선)");
            ClearStatusDiagnostic($"현재 선택 노선 기준 수량표로 전환했습니다 ({table.GrandTotalLengthM:0.0}m).");
        }
    }

    private void OnExportQtyExcel(object sender, RoutedEventArgs e)
    {
        if (_activeQtyTable.Rows.Count == 0 && Result != null)
            BindQuantityTable(PlanPipeQuantityBuilder.FromDrawResult(Result, SelectedPipeMaterial), "현재 선택 노선 기준 집계");

        if (_activeQtyTable.Rows.Count == 0)
        {
            SetStatusWithDiagnostic(
                "저장할 수량 데이터가 없습니다.",
                "Excel 수량 집계표 저장",
                "집계된 관로가 0건입니다.",
                "[도면 전체 관로 스캔]을 누르거나 노선을 선택한 뒤 다시 저장하세요.");
            return;
        }

        try
        {
            Directory.CreateDirectory(DefaultPaths.OutputDirectory);
            string defaultFile = $"관로수량집계표_{DateTime.Now:yyyyMMdd_HHmm}.xlsx";
            var dlg = new SaveFileDialog
            {
                Title = "관로 수량 집계표 Excel(.xlsx) 저장",
                Filter = "Excel 통합 문서 (*.xlsx)|*.xlsx",
                FileName = defaultFile,
                InitialDirectory = DefaultPaths.OutputDirectory
            };
            if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FileName))
                return;

            var receipt = PlanPipeQuantityExcelExporter.ExportXlsx(_activeQtyTable, dlg.FileName, _drawingNameHint);
            ClearStatusDiagnostic($"Excel 저장 완료 — {Path.GetFileName(receipt.OutputPath)} ({receipt.SpecRowCount}규격 · {receipt.DetailRowCount}노선 · 총 {receipt.GrandTotalLengthM:0.0}m)");
        }
        catch (Exception ex)
        {
            SetStatusWithDiagnostic("Excel 저장 오류 — 마우스를 올려 확인하세요.", "Excel 내보내기", ex.Message, "파일이 다른 프로그램에서 열려 있지 않은지 확인하세요.");
        }
    }

    private void OnOpenSingleProfile(object sender, RoutedEventArgs e)
    {
        if (Result == null || _centerlines.Count == 0) return;
        if (RequestOpenSingleProfile != null)
        {
            RequestOpenSingleProfile(Result, _centerlines[0]);
            ClearStatusDiagnostic($"단일종단 창을 현재 노선({Result.Style.KoreanName} {SelectedPipeMaterial} D{Result.DiameterMm})으로 열었습니다.");
        }
    }

    private void OnOpenCrossSection(object sender, RoutedEventArgs e)
    {
        if (Result == null || _centerlines.Count == 0) return;
        if (RequestOpenCrossSection != null)
        {
            RequestOpenCrossSection(Result, _centerlines[0]);
            ClearStatusDiagnostic($"관로횡단 창을 현재 노선({SelectedPipeMaterial} D{Result.DiameterMm} · KS 실외경)으로 열었습니다.");
        }
    }

    private void OnOpenHydraulic(object sender, RoutedEventArgs e)
    {
        if (Result == null || _centerlines.Count == 0) return;
        if (RequestOpenHydraulic != null)
        {
            RequestOpenHydraulic(Result);
            ClearStatusDiagnostic($"수리해석 창을 현재 관망({Result.Pipes.Count}노선 · {SelectedPipeMaterial})으로 실행했습니다.");
        }
    }

    private void OnSelectSanitary(object sender, RoutedEventArgs e) => SetService(PlanPipeService.SanitarySewer);
    private void OnSelectStorm(object sender, RoutedEventArgs e) => SetService(PlanPipeService.StormSewer);
    private void OnSelectCombined(object sender, RoutedEventArgs e) => SetService(PlanPipeService.CombinedSewer);
    private void OnSelectWater(object sender, RoutedEventArgs e) => SetService(PlanPipeService.WaterSupply);

    private void SetService(PlanPipeService svc)
    {
        _service = svc;
        if (!_materialManuallyChosen)
        {
            _material = PlanPipeMetadata.GetDefaultMaterialForService(svc);
            _syncing = true;
            MaterialBox.SelectedIndex = MaterialToIndex(_material);
            _syncing = false;
        }
        UpdateToggleStyles();
        RebuildPreview();
    }

    private void OnMaterialSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _syncing) return;
        _material = IndexToMaterial(MaterialBox.SelectedIndex);
        _materialManuallyChosen = true;
        UpdateSpecHint();
        RebuildPreview();
    }

    private void OnSelectDn200(object sender, RoutedEventArgs e) => SetDiameter(200);
    private void OnSelectDn300(object sender, RoutedEventArgs e) => SetDiameter(300);
    private void OnSelectDn400(object sender, RoutedEventArgs e) => SetDiameter(400);
    private void OnSelectDn500(object sender, RoutedEventArgs e) => SetDiameter(500);
    private void OnSelectDn600(object sender, RoutedEventArgs e) => SetDiameter(600);
    private void OnSelectDn800(object sender, RoutedEventArgs e) => SetDiameter(800);
    private void OnSelectDn1000(object sender, RoutedEventArgs e) => SetDiameter(1000);

    private void SetDiameter(int dn)
    {
        _diameterMm = dn;
        _syncing = true;
        CustomDnBox.Text = dn.ToString(CultureInfo.InvariantCulture);
        _syncing = false;
        UpdateToggleStyles();
        RebuildPreview();
    }

    private void OnOptionChanged(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && !_syncing) RebuildPreview();
    }

    private void OnAdvancedSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && !_syncing) RebuildPreview();
    }

    private void OnAdvancedChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _syncing) return;
        if (int.TryParse((CustomDnBox.Text ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int customDn))
        {
            _diameterMm = customDn;
            UpdateToggleStyles();
        }
        RebuildPreview();
    }

    public double ComputeQuantityTableTextHeight()
    {
        double unitPerM = UnitBox.SelectedIndex == 1 ? 1000.0 : 1.0;
        double baseH = QtyScaleBox.SelectedIndex switch
        {
            1 => 3.2,
            2 => 0.8,
            3 => Result != null ? Math.Max(1.2, Math.Min(4.0, (Result.EffectiveWidthDrawingUnits / unitPerM) * 2.4)) : 1.8,
            _ => 1.8
        };
        return Math.Round(baseH * unitPerM, 3);
    }

    private void OnApply(object sender, RoutedEventArgs e)
    {
        if (_samplePreview)
        {
            SetStatusWithDiagnostic(
                "샘플 미리보기 상태입니다 — 먼저 좌측 [도면에서 선 선택…]으로 변환할 선을 고르세요.",
                "평면 관로 대상 선 선택",
                "현재 화면은 체험용 샘플 노선입니다.",
                "좌측 [도면에서 선 선택…] 버튼을 눌러 도면 위 Line, Polyline 또는 Arc를 선택한 뒤 다시 실행하세요.");
            return;
        }

        if (!RebuildPreview(approveWrite: true) || Result == null)
            return;

        if (RequestDrawToCad != null)
        {
            PlanPipeDrawResult planToDraw = Result;
            bool drawCenter = DrawCenterline;
            bool replaceOld = ReplaceExisting;
            ApplyButton.IsEnabled = false;
            ClearStatusDiagnostic("도면에 평면 관로를 작도하고 있습니다...");
            RequestDrawToCad(planToDraw, drawCenter, replaceOld, done =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    ApplyButton.IsEnabled = true;
                    if (!string.IsNullOrEmpty(done.Error))
                    {
                        SetStatusWithDiagnostic("도면 작도 오류 — 마우스를 올려 원인을 확인하세요.", "평면 관로 작도", done.Error!, "레이어 잠금 상태나 선택 객체를 확인하세요.");
                    }
                    else
                    {
                        string repNote = done.Replaced > 0 ? $" · 기존교체 {done.Replaced}" : string.Empty;
                        string mainNote = done.UpdatedMains > 0 ? $" · 기작도 본관T분할 {done.UpdatedMains}" : string.Empty;
                        ClearStatusDiagnostic($"작도 완료(창 유지) — {planToDraw.Style.KoreanName} {planToDraw.PipeMaterial} D{planToDraw.DiameterMm} · {planToDraw.Pipes.Count}노선 · 벽체 {done.Walls} · 맨홀 {done.Manholes} · 라벨 {done.Labels}{repNote}{mainNote}");
                    }
                }));
            });
            return;
        }

        Close();
    }

    private void BindQuantityTable(PlanPipeQuantityTable table, string sourceCaption)
    {
        _activeQtyTable = table;
        QtySourceText.Text = sourceCaption;

        var summaryItems = new List<QtySummaryGridItem>(table.Rows.Count + 1);
        foreach (var r in table.Rows)
        {
            string mhSpec = string.IsNullOrWhiteSpace(r.ManholeSpec)
                ? PlanPipeMetadata.ResolveManholeSpec(r.DiameterMm).KoreanName
                : r.ManholeSpec;
            summaryItems.Add(new QtySummaryGridItem(
                r.ServiceKoreanName,
                r.PipeMaterial,
                $"D{r.DiameterMm}",
                r.PipeCount.ToString(CultureInfo.InvariantCulture),
                r.TotalLengthM.ToString("0.0", CultureInfo.InvariantCulture),
                mhSpec,
                r.ManholeCount.ToString(CultureInfo.InvariantCulture)));
        }
        if (table.Rows.Count > 0)
        {
            summaryItems.Add(new QtySummaryGridItem(
                "합계", "-", "-",
                table.TotalPipeCount.ToString(CultureInfo.InvariantCulture),
                table.GrandTotalLengthM.ToString("0.0", CultureInfo.InvariantCulture),
                "-",
                table.GrandTotalManholes.ToString(CultureInfo.InvariantCulture)));
        }
        QtySummaryGrid.ItemsSource = summaryItems;

        var mhSummary = table.ManholeSummary;
        if (mhSummary != null && mhSummary.Count > 0)
        {
            ManholeSummaryText.Text = "표준 맨홀 호수별 집계: " +
                string.Join("  ·  ", mhSummary.Select(m => $"{m.SpecLabel} {m.Count}개소")) +
                $"  (총 {table.GrandTotalManholes}개소)";
        }
        else
        {
            ManholeSummaryText.Text = "표준 맨홀 호수별 집계: 집계된 맨홀 없음 (좌측 '절점 KS 표준 맨홀·번호' 체크 시 집계)";
        }

        var detailItems = new List<QtyDetailGridItem>();
        if (table.DetailItems != null)
        {
            for (int i = 0; i < table.DetailItems.Count; i++)
            {
                var d = table.DetailItems[i];
                var style = PlanPipeDrawEngine.GetStyle(d.Service);
                var mhSpec = PlanPipeMetadata.ResolveManholeSpec(d.DiameterMm);
                detailItems.Add(new QtyDetailGridItem(
                    (i + 1).ToString(CultureInfo.InvariantCulture),
                    string.IsNullOrWhiteSpace(d.SourceHandle) ? "-" : d.SourceHandle,
                    style.KoreanName,
                    d.PipeMaterial,
                    $"D{d.DiameterMm}",
                    d.LengthM.ToString("0.00", CultureInfo.InvariantCulture),
                    mhSpec.KoreanName,
                    d.ManholeCount.ToString(CultureInfo.InvariantCulture)));
            }
        }
        QtyDetailGrid.ItemsSource = detailItems;
    }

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

    private bool RebuildPreview(bool approveWrite = false)
    {
        WriteApproved = false;
        try
        {
            double unitPerM = UnitBox.SelectedIndex == 1 ? 1000.0 : 1.0;
            double widthScale = WidthScaleBox.SelectedIndex switch
            {
                1 => 2.0,
                2 => 3.0,
                _ => 1.0
            };
            double labelH = double.TryParse((LabelHeightBox.Text ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double lh) && lh > 0
                ? lh : 0.0;
            string mhPrefix = string.IsNullOrWhiteSpace(ManholePrefixBox.Text)
                ? "MH-" : ManholePrefixBox.Text.Trim();
            int mhStart = int.TryParse((ManholeStartBox.Text ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ms) && ms >= 0
                ? ms : 1;

            IReadOnlyList<PlanPipeExistingMain>? extMains =
                (CleanExistingMainBox.IsChecked == true && !_samplePreview && _existingMains.Count > 0)
                    ? _existingMains
                    : null;

            var req = new PlanPipeDrawRequest(
                _centerlines,
                Service: _service,
                DiameterMm: _diameterMm,
                DrawingUnitPerMeter: unitPerM,
                WidthScale: widthScale,
                DrawCenterline: CenterlineBox.IsChecked == true,
                DrawEndCaps: EndCapBox.IsChecked == true,
                DrawLabels: LabelsBox.IsChecked == true,
                DrawManholes: ManholesBox.IsChecked == true,
                LabelHeight: labelH,
                DrawFlowArrows: FlowArrowsBox.IsChecked == true,
                CleanTJunctions: TJunctionBox.IsChecked == true,
                ManholePrefix: mhPrefix,
                ManholeStartNumber: mhStart,
                PipeMaterial: SelectedPipeMaterial,
                UseOuterDiameter: UseOdWidthBox.IsChecked == true,
                IncludeMaterialInLabel: LabelMaterialBox.IsChecked == true,
                ReverseFlow: ReverseFlowBox.IsChecked == true,
                UseStandardManholeSize: true,
                ExistingMains: extMains);

            PlanPipeDrawResult res = PlanPipeDrawEngine.Build(req);
            Result = res;

            bool hasPipes = res.Pipes.Count > 0 && res.Errors.Count == 0;
            GuidePanel.Visibility = hasPipes ? Visibility.Collapsed : Visibility.Visible;
            PreviewCanvas.Visibility = hasPipes ? Visibility.Visible : Visibility.Collapsed;

            if (hasPipes)
            {
                EngineeringPreviewScene scene = EngineeringPreviewBuilder.ForPlanPipe(res, req.DrawCenterline);
                PreviewCanvas.Scene = scene;
                EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, scene.Badges);

                ApplyButtonText.Text = $"도면에 관로 그리기 ({res.Pipes.Count}노선)";
                string extMainInfo = (res.ExistingMainUpdates?.Count ?? 0) > 0
                    ? $" · 기작도 본관 T분기 {res.ExistingMainUpdates!.Count}건"
                    : string.Empty;
                SourceSummaryText.Text = _samplePreview
                    ? $"체험용 샘플 ({res.TotalLengthM:0.#}m) · 도면에서 변환할 선을 선택하세요."
                    : $"선택 완료 · {res.Pipes.Count}노선 · 총 연장 {res.TotalLengthM:0.#}m{extMainInfo}";
                PreviewHintText.Text = _samplePreview
                    ? $"샘플 미리보기 ({res.Style.KoreanName} · {res.PipeMaterial} · D{res.DiameterMm}) · 좌측 [도면에서 선 선택…]으로 내 도면 선을 고르세요"
                    : $"이중선 관로 미리보기 ({res.Style.KoreanName} · {res.PipeMaterial} · D{res.DiameterMm} · 레이어 {res.Style.LayerName}) · 원본 선은 보존됩니다";

                if (!_showingDrawingScannedQty)
                {
                    BindQuantityTable(
                        PlanPipeQuantityBuilder.FromDrawResult(res, res.PipeMaterial),
                        _samplePreview ? "현재 체험 샘플 노선 기준 집계" : $"현재 선택 노선 기준 집계 ({res.Pipes.Count}노선)");
                }
            }
            else
            {
                PreviewCanvas.Scene = null;
                KpiPanel.Children.Clear();
                ApplyButtonText.Text = "도면에 관로 그리기";
            }

            if (res.Errors.Count > 0)
            {
                SetStatusWithDiagnostic(
                    "입력 확인 필요 — 마우스를 올려 원인과 해결 방법을 확인하세요.",
                    "평면 관로 설정 확인",
                    res.Errors[0],
                    "도면에서 2점 이상의 Line/Polyline/Arc를 선택하고 관경(50~5000mm)을 확인하세요.");
                return false;
            }

            WriteApproved = approveWrite;
            ClearStatusDiagnostic(WriteApproved
                ? $"작도 준비 완료 — {res.Style.KoreanName} {res.PipeMaterial} D{res.DiameterMm} · {res.Pipes.Count}노선"
                : (_samplePreview
                    ? "샘플 미리보기 중 — [도면에서 선 선택…]을 누르거나 선 선택 후 아이콘을 실행하세요."
                    : $"준비 완료 — {res.Style.KoreanName} {res.PipeMaterial} D{res.DiameterMm} · 총 연장 {res.TotalLengthM:0.#}m · [도면에 관로 그리기 ({res.Pipes.Count}노선)]를 누르세요."));
            return true;
        }
        catch (Exception ex)
        {
            WriteApproved = false;
            SetStatusWithDiagnostic(
                "계산 오류 — 마우스를 올려 원인을 확인하세요.",
                "평면 관로 계산",
                ex.Message,
                "[고급 설정]의 관경·글자 높이를 확인한 뒤 다시 시도하세요.");
            return false;
        }
    }

    private void OnClose(object sender, RoutedEventArgs e)
    {
        WriteApproved = false;
        Close();
    }
}
