using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using ppiep.Core;

namespace ppiep.Gui;

public partial class CrossPreviewWindow : Window
{
    private readonly CatalogStore _store;
    private CatalogSpec? _spec;
    private CrossPreviewResult? _result;
    private double _lastFrameW = 400.0;
    private double _lastFrameH = 300.0;
    private double _lastWidth = 600.0;
    private double _lastHeight = 600.0;
    private double _lastDepth = 1200.0;
    private double? _lastWallThickness;
    private string _lastUnit = "mm";
    private string _kindDefaultUnit = "mm";
    private CatalogKind _kindDefaultKind = CatalogKind.Pipe;
    private bool _syncing;
    private bool _specNameEdited;
    private bool _writingAutoName;

        public Action<IReadOnlyList<PreviewSegment>>? RenderToCad { get; set; }

        public Action? ClearCad { get; set; }

    private Action<CatalogSpec, CrossPreviewResult, CrossSectionEngineeringMetrics, Action<string>>? _requestInsertToCad;
    public Action<CatalogSpec, CrossPreviewResult, CrossSectionEngineeringMetrics, Action<string>>? RequestInsertToCad
    {
        get => _requestInsertToCad;
        set
        {
            _requestInsertToCad = value;
            if (InsertToCadButton != null) InsertToCadButton.IsEnabled = value != null;
        }
    }

        public string? SavedRevision { get; private set; }

        public string? SavedSpecSummary { get; private set; }

        private readonly DispatcherTimer _liveTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    public CrossPreviewWindow(string catalogPath)
    {
        _store = new CatalogStore(catalogPath);
        InitializeComponent();
        PresetBox.ItemsSource = new[] { new PresetOption("직접 입력", null) }
            .Concat(CrossSectionStandardPresets.All.Select(p => new PresetOption(p.DisplayName, p))).ToList();
        PresetBox.SelectedIndex = 0;
        UpdateToggleStyles();
        _liveTimer.Tick += OnLiveTimerTick;
        Loaded += (_, _) =>
        {
            RunPreview(pushToCad: false);
            RefreshSavedSpecsList();
        };
        Closed += (_, _) =>
        {
            _liveTimer.Stop();
            ClearCad?.Invoke();
        };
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
        int kIdx = KindBox?.SelectedIndex ?? 0;
        StyleToggleButton(BtnKindPipe, kIdx == 0);
        StyleToggleButton(BtnKindCulvert, kIdx == 1);
        StyleToggleButton(BtnKindManhole, kIdx == 2);

        int sIdx = StyleBox?.SelectedIndex ?? 1;
        StyleToggleButton(BtnStyleDim, sIdx == 1);
        StyleToggleButton(BtnStyleSchematic, sIdx == 0);

        bool pipe = kIdx == 0;
        if (WidthLabel != null) WidthLabel.Text = pipe ? "관 외경(W)" : "내공 폭(W)";
        if (HeightLabel != null) HeightLabel.Text = pipe ? "관 외경(H)" : "내공 높이(H)";
        if (DimHeightBox != null)
        {
            bool wasSyncing = _syncing;
            _syncing = true;
            try
            {
                DimHeightBox.IsEnabled = !pipe;
                if (pipe && DimWidthBox != null)
                    DimHeightBox.Text = DimWidthBox.Text;
            }
            finally
            {
                _syncing = wasSyncing;
            }
        }
    }

    private void OnSelectKindPipe(object sender, RoutedEventArgs e) => SetKind(0);
    private void OnSelectKindCulvert(object sender, RoutedEventArgs e) => SetKind(1);
    private void OnSelectKindManhole(object sender, RoutedEventArgs e) => SetKind(2);

    private void SetKind(int idx)
    {
        CatalogKind previousKind = _kindDefaultKind;
        CatalogKind selectedKind = KindFromIndex(idx);
        string unit = (DimUnitBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "mm";
        var previousDefaults = CrossSectionPreviewEngine.ResolveDefaultKindInputs(previousKind, _kindDefaultUnit);
        var selectedDefaults = CrossSectionPreviewEngine.ResolveDefaultKindInputs(selectedKind, unit);

        _syncing = true;
        try
        {
            PresetBox.SelectedIndex = 0;
            KindBox.SelectedIndex = idx;
            string cur = (SpecIdBox.Text ?? string.Empty).Trim();
            if (cur is "" or "PIPE-600" or "BOX-1500x1500" or "MH-1200")
                SpecIdBox.Text = idx switch { 1 => "BOX-1500x1500", 2 => "MH-1200", _ => "PIPE-600" };

            if (MatchesKindDefault(DimWidthBox.Text, previousDefaults.Width))
                DimWidthBox.Text = FormatDefaultInput(selectedDefaults.Width);
            if (MatchesKindDefault(DimHeightBox.Text, previousDefaults.Height))
                DimHeightBox.Text = FormatDefaultInput(selectedDefaults.Height);
            if (MatchesKindDefault(DimDepthBox.Text, previousDefaults.Depth))
                DimDepthBox.Text = FormatDefaultInput(selectedDefaults.Depth);

            if (MatchesKindDefault(WallThicknessBox.Text, previousDefaults.WallThickness))
            {
                if (selectedDefaults.WallThickness is double wallThickness)
                    WallThicknessBox.Text = FormatDefaultInput(wallThickness);
                else
                {
                    WallThicknessBox.Text = string.Empty;
                }
            }
        }
        finally
        {
            _syncing = false;
        }
        _kindDefaultKind = selectedKind;
        _kindDefaultUnit = unit;
        UpdateToggleStyles();
        RunPreview(pushToCad: CadOverlayCheck.IsChecked == true);
    }

    private static CatalogKind KindFromIndex(int index) => index switch
    {
        1 => CatalogKind.Culvert,
        2 => CatalogKind.Manhole,
        _ => CatalogKind.Pipe,
    };

    private static bool MatchesKindDefault(string? text, double? defaultValue)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        return defaultValue.HasValue
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            && Math.Abs(value - defaultValue.Value) < 1e-9;
    }

    private static string FormatDefaultInput(double value) => value.ToString("G", CultureInfo.InvariantCulture);

    private static double UnitToMeters(string unit) => unit.Trim().ToLowerInvariant() switch
    {
        "mm" => 0.001,
        "cm" => 0.01,
        "m" => 1.0,
        "in" => 0.0254,
        "ft" => 0.3048,
        _ => throw new ArgumentException("지원하지 않는 치수 단위입니다.", nameof(unit)),
    };

    private static double ConvertUnitValue(double value, string fromUnit, string toUnit) =>
        value * UnitToMeters(fromUnit) / UnitToMeters(toUnit);

    private static double ToUnit(double meters, string unit) => meters / UnitToMeters(unit);

    private string SelectedUnit() =>
        (DimUnitBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? string.Empty;

    private void OnSelectStyleDim(object sender, RoutedEventArgs e) => SetStyle(1);
    private void OnSelectStyleSchematic(object sender, RoutedEventArgs e) => SetStyle(0);

    private void SetStyle(int idx)
    {
        _syncing = true;
        StyleBox.SelectedIndex = idx;
        _syncing = false;
        UpdateToggleStyles();
        RunPreview(pushToCad: CadOverlayCheck.IsChecked == true);
    }

    private void OnComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _syncing) return;
        if (ReferenceEquals(sender, DimUnitBox))
        {
            string nextUnit = SelectedUnit();
            if (!string.Equals(_lastUnit, nextUnit, StringComparison.OrdinalIgnoreCase))
            {
                _syncing = true;
                try
                {
                    ConvertInputBox(DimWidthBox, _lastUnit, nextUnit);
                    ConvertInputBox(DimHeightBox, _lastUnit, nextUnit);
                    ConvertInputBox(DimDepthBox, _lastUnit, nextUnit);
                    ConvertInputBox(WallThicknessBox, _lastUnit, nextUnit);
                }
                finally
                {
                    _syncing = false;
                }
                _kindDefaultUnit = nextUnit;
                _lastUnit = nextUnit;
            }
            SetKind(KindBox.SelectedIndex);
            return;
        }
        if (ReferenceEquals(sender, KindBox))
        {
            SetKind(KindBox.SelectedIndex);
            return;
        }
        UpdateToggleStyles();
        RunPreview(pushToCad: CadOverlayCheck.IsChecked == true);
    }

    private static void ConvertInputBox(TextBox box, string fromUnit, string toUnit)
    {
        if (string.IsNullOrWhiteSpace(box.Text)
            || !double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            || (double.IsNaN(value) || double.IsInfinity(value)))
            return;
        box.Text = ConvertUnitValue(value, fromUnit, toUnit).ToString("G", CultureInfo.InvariantCulture);
    }

    private void PreviewCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_result != null && _result.Errors.Count == 0 && _spec != null)
            RenderCanvasOnly();
    }

    private void Preview_Click(object sender, RoutedEventArgs e)
    {
        RunPreview(pushToCad: CadOverlayCheck.IsChecked == true);
    }

        private void DimInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || _syncing) return;
        if (ReferenceEquals(sender, DimWidthBox) && KindBox.SelectedIndex == 0)
        {
            _syncing = true;
            try { DimHeightBox.Text = DimWidthBox.Text; }
            finally { _syncing = false; }
        }
        if (PresetBox.SelectedIndex > 0)
        {
            PresetBox.SelectedIndex = 0;
            if (SpecIdBox.Text.StartsWith("KS-", StringComparison.OrdinalIgnoreCase))
                SpecIdBox.Text = "CUSTOM";
            SetSpecNameText(string.Empty, userEdited: false);
        }
        _liveTimer.Stop();
        _liveTimer.Start();
    }

    private void WallInput_TextChanged(object sender, TextChangedEventArgs e) => DimInput_TextChanged(sender, e);

    private void PresetBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _syncing || PresetBox.SelectedItem is not PresetOption option || option.Preset == null) return;
        ApplyPreset(option.Preset);
    }

    private void ApplyPreset(CrossSectionStandardPreset preset)
    {
        _syncing = true;
        try
        {
            KindBox.SelectedIndex = preset.Kind switch { CatalogKind.Culvert => 1, CatalogKind.Manhole => 2, _ => 0 };
            SpecIdBox.Text = preset.SpecId;
            DimWidthBox.Text = preset.Width.ToString(CultureInfo.InvariantCulture);
            DimHeightBox.Text = preset.Height.ToString(CultureInfo.InvariantCulture);
            DimDepthBox.Text = preset.Depth.ToString(CultureInfo.InvariantCulture);
            WallThicknessBox.Text = preset.WallThickness.ToString(CultureInfo.InvariantCulture);
            DimUnitBox.SelectedIndex = preset.Unit switch { "cm" => 1, "m" => 2, "in" => 3, "ft" => 4, _ => 0 };
            SetSpecNameText(preset.DisplayName, userEdited: true);
            _kindDefaultKind = preset.Kind;
            _kindDefaultUnit = SelectedUnit();
            _lastUnit = _kindDefaultUnit;
        }
        finally
        {
            _syncing = false;
        }
        UpdateToggleStyles();
        RunPreview(pushToCad: CadOverlayCheck.IsChecked == true);
    }

    private void OnLiveTimerTick(object? sender, EventArgs e)
    {
        _liveTimer.Stop();
        RunPreview(pushToCad: CadOverlayCheck.IsChecked == true);
    }

    private void RunPreview(bool pushToCad)
    {
        try
        {
            var kind = KindBox.SelectedIndex switch
            {
                1 => CatalogKind.Culvert,
                2 => CatalogKind.Manhole,
                _ => CatalogKind.Pipe,
            };
            var style = StyleBox.SelectedIndex == 1 ? RenderStyle.Dimensioned : RenderStyle.Schematic;
            string unit = (DimUnitBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "mm";

            if (!double.TryParse(DimWidthBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double dw) || dw <= 0)
                throw new InvalidOperationException("폭 치수를 양수로 입력하세요.");
            if (!double.TryParse(DimHeightBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double dh) || dh <= 0)
                throw new InvalidOperationException("높이 치수를 양수로 입력하세요.");
            if (!double.TryParse(DimDepthBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double dd) || dd <= 0)
                throw new InvalidOperationException("매설 깊이를 양수로 입력하세요.");

            var dims = new List<CatalogDimension>
            {
                new(DimensionRole.Width, dw, unit, false),
                new(DimensionRole.Height, dh, unit, false),
                new(DimensionRole.Depth, dd, unit, false),
            };
            double? wallThickness = null;
            if (!string.IsNullOrWhiteSpace(WallThicknessBox.Text))
            {
                if (!double.TryParse(WallThicknessBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double wt) || wt <= 0)
                    throw new InvalidOperationException("벽체 두께는 비우거나 0보다 큰 값으로 입력하세요.");
                wallThickness = wt;
                dims.Add(new CatalogDimension(DimensionRole.WallThickness, wt, unit, false));
            }

            if (!double.TryParse(FrameWBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double fw) || fw <= 0
                || !double.TryParse(FrameHBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double fh) || fh <= 0)
                throw new InvalidOperationException("도면 영역 크기를 양수로 입력하세요.");

            string? rev = _store.LatestRevision();
            string specId = string.IsNullOrWhiteSpace(SpecIdBox.Text) ? "SPEC-1" : SpecIdBox.Text.Trim();
            _spec = new CatalogSpec(specId, kind, dims, rev ?? "rev-initial");
            if (!_specNameEdited)
                SetSpecNameText(CatalogStore.FormatOfficialSpecName(_spec), userEdited: false);
            _result = CrossSectionPreviewEngine.Preview(_spec, style, fw, fh);
            _lastFrameW = fw;
            _lastFrameH = fh;
            _lastWidth = dw;
            _lastHeight = dh;
            _lastDepth = dd;
            _lastWallThickness = wallThickness;
            _lastUnit = unit;

            string kindKo = kind switch { CatalogKind.Culvert => "암거", CatalogKind.Manhole => "맨홀", _ => "원형관" };
            InfoText.Text = $"{specId} · {kindKo} ({dw:0.##}×{dh:0.##} {unit})";

            if (_result.Errors.Count > 0)
            {
                ReceiptText.Text = $"입력 오류 {_result.Errors.Count}건";
                SetError(string.Join(" / ", _result.Errors.Select(msg => ToFriendlyMessage(msg))));
                SaveButton.IsEnabled = false;
                PreviewCanvas.Children.Clear();
                return;
            }

            ReceiptText.Text = $"선분 {_result.RenderPlan.Count}개 · {specId}";
            if (_result.Warnings.Count > 0)
                SetWarn(string.Join(" / ", _result.Warnings.Select(ToFriendlyWarning).Distinct(StringComparer.Ordinal)));
            else
                SetInfo($"2D 참고 단면 준비됨 — {kindKo} {dw:0.##}×{dh:0.##} {unit}, 매설 깊이 {dd:0.##} {unit}");
            SaveButton.IsEnabled = true;

            RenderCanvasOnly();

            CrossSectionEngineeringMetrics metrics = CrossSectionEngineeringMetrics.ComputeEngineeringMetrics(_spec);
            bool minimumCoverApplied = _result.Warnings.Any(w => w.StartsWith("MINIMUM_COVER_PREVIEW", StringComparison.Ordinal));
            double defaultWall = kind switch
            {
                CatalogKind.Culvert => Math.Max(Math.Min(dw, dh) * 0.133, ToUnit(0.20, unit)),
                CatalogKind.Manhole => Math.Max(Math.Min(dw, dh) * 0.12, 1e-6),
                _ => Math.Max(Math.Min(dw, dh) * 0.08, 1e-6),
            };
            double structuralHeight = kind == CatalogKind.Pipe ? dh : dh + 2.0 * (wallThickness ?? defaultWall);
            double appliedDepth = structuralHeight + ToUnit(1.20, unit);
            string depthSummary = minimumCoverApplied
                ? $"{dd:0.##}→{appliedDepth:0.##} {unit} (최소토피)"
                : $"{dd:0.##} {unit}";

            EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, new[]
            {
                new PreviewKpiBadge("구조물", kindKo),
                new PreviewKpiBadge("단면 규격", $"{dw:0.##}×{dh:0.##} {unit}"),
                new PreviewKpiBadge("매설/적용 깊이", depthSummary),
                new PreviewKpiBadge("입력 토피고", $"{metrics.CoverDepthM:0.00}m", IsWarning: !metrics.MeetsMinimumCover,
                    DetailTooltip: "입력 매설 깊이를 기준으로 계산했습니다. 참고도는 최소 토피 1.20m 미만일 때 표시 깊이를 조정합니다."),
                new PreviewKpiBadge("유수단면 A", $"{metrics.AreaM2:0.000}m²"),
                new PreviewKpiBadge("만관유량(n=0.013, S=1.0%)", $"{metrics.FullFlowM3s:0.000}m³/s"),
                new PreviewKpiBadge("벽체단면", $"{metrics.WallAreaM2:0.000}m²"),
            });

            if (pushToCad)
                RenderToCad?.Invoke(_result.RenderPlan);
        }
        catch (Exception ex)
        {
            _result = null;
            SaveButton.IsEnabled = false;
            SetError("미리보기 오류: " + ToFriendlyMessage(ex.Message));
        }
    }

    private void RenderCanvasOnly()
    {
        if (_result == null || _spec == null) return;

        PreviewCanvas.Children.Clear();
        double cw = PreviewCanvas.ActualWidth > 40 ? PreviewCanvas.ActualWidth : 640;
        double chh = PreviewCanvas.ActualHeight > 40 ? PreviewCanvas.ActualHeight : 380;

        var gridBrush = new SolidColorBrush(Color.FromRgb(0x25, 0x2D, 0x37));
        const double gridStep = 28.0;
        for (double gx = gridStep; gx < cw; gx += gridStep)
            PreviewCanvas.Children.Add(new Line { X1 = gx, Y1 = 0, X2 = gx, Y2 = chh, Stroke = gridBrush, StrokeThickness = 0.6 });
        for (double gy = gridStep; gy < chh; gy += gridStep)
            PreviewCanvas.Children.Add(new Line { X1 = 0, Y1 = gy, X2 = cw, Y2 = gy, Stroke = gridBrush, StrokeThickness = 0.6 });

        double pad = 46.0;
        double scale = Math.Min((cw - pad * 2) / Math.Max(_lastFrameW, 1e-6), (chh - pad * 2) / Math.Max(_lastFrameH, 1e-6));
        double ox = (cw - _lastFrameW * scale) / 2.0;
        double oy = (chh - _lastFrameH * scale) / 2.0;

        double Tx(double x) => ox + x * scale;
        double Ty(double y) => oy + (_lastFrameH - y) * scale;

        double groundY = oy + 40;
        bool hasBody = false;
        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;

        foreach (var s in _result.RenderPlan.Where(seg => string.Equals(seg.Label, "ground", StringComparison.OrdinalIgnoreCase)))
        {
            groundY = Ty(s.Y1);
        }
        IEnumerable<PreviewSegment> outline = _spec.Kind switch
        {
            CatalogKind.Pipe => _result.RenderPlan.Where(seg => seg.Label.StartsWith("pipe-outer-", StringComparison.OrdinalIgnoreCase)),
            CatalogKind.Culvert => _result.RenderPlan.Where(seg => seg.Label.StartsWith("Culvert-", StringComparison.OrdinalIgnoreCase)),
            _ => _result.RenderPlan.Where(seg => seg.Label.StartsWith("manhole-wall-", StringComparison.OrdinalIgnoreCase)),
        };
        foreach (var s in outline)
        {
            hasBody = true;
            minX = Math.Min(minX, Math.Min(Tx(s.X1), Tx(s.X2)));
            maxX = Math.Max(maxX, Math.Max(Tx(s.X1), Tx(s.X2)));
            minY = Math.Min(minY, Math.Min(Ty(s.Y1), Ty(s.Y2)));
            maxY = Math.Max(maxY, Math.Max(Ty(s.Y1), Ty(s.Y2)));
        }

        var occupiedLabelRects = new List<Rect>();
        if (hasBody && maxX > minX && maxY > minY)
            occupiedLabelRects.Add(new Rect(minX, minY, maxX - minX, maxY - minY));
        foreach (var segment in _result.RenderPlan.Where(seg => !seg.Label.StartsWith("dim", StringComparison.OrdinalIgnoreCase)))
        {
            double x1 = Tx(segment.X1), y1 = Ty(segment.Y1), x2 = Tx(segment.X2), y2 = Ty(segment.Y2);
            var geometryRect = new Rect(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));
            geometryRect.Inflate(2, 2);
            occupiedLabelRects.Add(geometryRect);
        }

        var groundBrush = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
        var groundHatchBrush = new SolidColorBrush(Color.FromArgb(0x55, 0x4A, 0xDE, 0x80));
        double gx1 = Math.Max(14, ox);
        double gx2 = Math.Min(cw - 14, ox + _lastFrameW * scale);
        PreviewCanvas.Children.Add(new Line
        {
            X1 = gx1, Y1 = groundY, X2 = gx2, Y2 = groundY,
            Stroke = groundBrush, StrokeThickness = 1.8
        });
        for (double hx = gx1 + 6; hx < gx2 - 6; hx += 16)
        {
            PreviewCanvas.Children.Add(new Line
            {
                X1 = hx, Y1 = groundY, X2 = hx - 6, Y2 = groundY + 7,
                Stroke = groundHatchBrush, StrokeThickness = 1.0
            });
        }
        var glLabel = new TextBlock
        {
            Text = "GL (지표면)",
            Foreground = groundBrush,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.NoWrap,
        };
        glLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Rect glRect = FindNonOverlappingLabelRect(glLabel,
            Math.Max(gx1 + 4, gx2 - glLabel.DesiredSize.Width), groundY - glLabel.DesiredSize.Height - 4,
            cw, chh, occupiedLabelRects);
        Canvas.SetLeft(glLabel, glRect.X);
        Canvas.SetTop(glLabel, glRect.Y);
        occupiedLabelRects.Add(glRect);
        PreviewCanvas.Children.Add(glLabel);

        if (hasBody && maxX > minX && maxY > minY)
        {
            double bw = maxX - minX;
            double bh = maxY - minY;
            var strokeCyan = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
            var fillCyan = new SolidColorBrush(Color.FromArgb(0x24, 0x38, 0xBD, 0xF8));
            var innerCyan = new SolidColorBrush(Color.FromArgb(0xAA, 0x7D, 0xD3, 0xFC));
            var guideStroke = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69));

            if (_spec.Kind == CatalogKind.Pipe)
            {
                var refRect = new Rectangle
                {
                    Width = bw, Height = bh,
                    Stroke = guideStroke, StrokeThickness = 0.8,
                    StrokeDashArray = new DoubleCollection { 4, 3 }
                };
                Canvas.SetLeft(refRect, minX);
                Canvas.SetTop(refRect, minY);
                PreviewCanvas.Children.Add(refRect);

                var outer = new Ellipse
                {
                    Width = bw, Height = bh,
                    Stroke = strokeCyan, StrokeThickness = 2.2,
                    Fill = fillCyan
                };
                Canvas.SetLeft(outer, minX);
                Canvas.SetTop(outer, minY);
                PreviewCanvas.Children.Add(outer);

                double wall = Math.Max(1.0, (_lastWallThickness ?? Math.Max(Math.Min(_lastWidth, _lastHeight) * 0.08, 1e-6)) * scale);
                if (bw > wall * 2.5 && bh > wall * 2.5)
                {
                    var inner = new Ellipse
                    {
                        Width = bw - wall * 2, Height = bh - wall * 2,
                        Stroke = innerCyan, StrokeThickness = 1.2
                    };
                    Canvas.SetLeft(inner, minX + wall);
                    Canvas.SetTop(inner, minY + wall);
                    PreviewCanvas.Children.Add(inner);
                }

                double cx = minX + bw / 2.0, cy = minY + bh / 2.0;
                PreviewCanvas.Children.Add(new Line
                {
                    X1 = minX - 8, Y1 = cy, X2 = maxX + 8, Y2 = cy,
                    Stroke = guideStroke, StrokeThickness = 0.9,
                    StrokeDashArray = new DoubleCollection { 5, 3 }
                });
                PreviewCanvas.Children.Add(new Line
                {
                    X1 = cx, Y1 = minY - 8, X2 = cx, Y2 = maxY + 8,
                    Stroke = guideStroke, StrokeThickness = 0.9,
                    StrokeDashArray = new DoubleCollection { 5, 3 }
                });
            }
            else if (_spec.Kind == CatalogKind.Culvert)
            {
                var outer = new Rectangle
                {
                    Width = bw, Height = bh,
                    Stroke = strokeCyan, StrokeThickness = 2.2,
                    Fill = fillCyan
                };
                Canvas.SetLeft(outer, minX);
                Canvas.SetTop(outer, minY);
                PreviewCanvas.Children.Add(outer);

                double wall = Math.Max(1.0, (_lastWallThickness ?? Math.Max(Math.Min(_lastWidth, _lastHeight) * 0.12, 1e-6)) * scale);
                if (bw > wall * 2.5 && bh > wall * 2.5)
                {
                    var inner = new Rectangle
                    {
                        Width = bw - wall * 2, Height = bh - wall * 2,
                        Stroke = innerCyan, StrokeThickness = 1.3
                    };
                    Canvas.SetLeft(inner, minX + wall);
                    Canvas.SetTop(inner, minY + wall);
                    PreviewCanvas.Children.Add(inner);
                }
            }
            else
            {
                var chamber = new Rectangle
                {
                    Width = bw, Height = bh,
                    Stroke = strokeCyan, StrokeThickness = 2.2,
                    Fill = fillCyan
                };
                Canvas.SetLeft(chamber, minX);
                Canvas.SetTop(chamber, minY);
                PreviewCanvas.Children.Add(chamber);

                double wall = Math.Max(1.0, (_lastWallThickness ?? Math.Max(Math.Min(_lastWidth, _lastHeight) * 0.12, 1e-6)) * scale);
                if (bw > wall * 2.5 && bh > wall * 2.5)
                {
                    var inner = new Rectangle
                    {
                        Width = bw - wall * 2, Height = bh - wall * 2,
                        Stroke = innerCyan, StrokeThickness = 1.3
                    };
                    Canvas.SetLeft(inner, minX + wall);
                    Canvas.SetTop(inner, minY + wall);
                    PreviewCanvas.Children.Add(inner);
                }

                if (minY > groundY + 4)
                {
                    double neckW = Math.Max(16.0, Math.Min(bw * 0.82, bw * ToUnit(0.648, _lastUnit) / Math.Max(_lastWidth, 1e-6)));
                    double neckX = minX + (bw - neckW) / 2.0;
                    var neck = new Rectangle
                    {
                        Width = neckW, Height = minY - groundY,
                        Stroke = innerCyan, StrokeThickness = 1.5,
                        Fill = fillCyan
                    };
                    Canvas.SetLeft(neck, neckX);
                    Canvas.SetTop(neck, groundY);
                    PreviewCanvas.Children.Add(neck);

                    PreviewCanvas.Children.Add(new Line
                    {
                        X1 = neckX - 4, Y1 = groundY, X2 = neckX + neckW + 4, Y2 = groundY,
                        Stroke = strokeCyan, StrokeThickness = 3.0
                    });
                }
            }

            foreach (var feature in _result.RenderPlan.Where(seg => IsDetailFeature(seg.Label)))
            {
                Brush featureBrush = feature.Label.IndexOf("haunch", StringComparison.OrdinalIgnoreCase) >= 0
                    || feature.Label.IndexOf("bench", StringComparison.OrdinalIgnoreCase) >= 0
                    || feature.Label.IndexOf("inner", StringComparison.OrdinalIgnoreCase) >= 0
                    ? innerCyan : guideStroke;
                PreviewCanvas.Children.Add(new Line
                {
                    X1 = Tx(feature.X1), Y1 = Ty(feature.Y1), X2 = Tx(feature.X2), Y2 = Ty(feature.Y2),
                    Stroke = featureBrush,
                    StrokeThickness = feature.Label.StartsWith("center", StringComparison.OrdinalIgnoreCase) ? 0.9 : 1.3,
                    StrokeDashArray = feature.Label.StartsWith("center", StringComparison.OrdinalIgnoreCase)
                        ? new DoubleCollection { 5, 3 } : null
                });
            }

            string kindName = _spec.Kind switch { CatalogKind.Culvert => "암거", CatalogKind.Manhole => "맨홀", _ => "원형관" };
            var hudText = new TextBlock
            {
                Text = $"{_spec.SpecId} · {kindName} · 참고도(구조승인 아님)",
                Foreground = new SolidColorBrush(Color.FromRgb(0xE6, 0xE8, 0xEB)),
                FontSize = 10.5,
                TextWrapping = TextWrapping.Wrap,
            };
            var hud = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x23, 0x28, 0x30)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x38, 0x3E, 0x46)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(7, 3, 7, 3),
                MaxWidth = Math.Max(1, cw - 16),
                Child = hudText,
            };
            hud.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Rect hudRect = new(8, 8, hud.DesiredSize.Width, hud.DesiredSize.Height);
            Canvas.SetLeft(hud, hudRect.X);
            Canvas.SetTop(hud, hudRect.Y);
            PreviewCanvas.Children.Add(hud);
            occupiedLabelRects.Add(hudRect);

            var dimBrush = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
            foreach (var s in _result.RenderPlan.Where(seg => seg.Label.StartsWith("dim", StringComparison.OrdinalIgnoreCase)))
            {
                double x1 = Tx(s.X1), y1 = Ty(s.Y1), x2 = Tx(s.X2), y2 = Ty(s.Y2);
                PreviewCanvas.Children.Add(new Line
                {
                    X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                    Stroke = dimBrush, StrokeThickness = 1.2
                });

                bool horiz = Math.Abs(y1 - y2) < 1.0;
                if (horiz)
                {
                    PreviewCanvas.Children.Add(new Line { X1 = x1, Y1 = y1 - 4, X2 = x1, Y2 = y1 + 4, Stroke = dimBrush, StrokeThickness = 1.2 });
                    PreviewCanvas.Children.Add(new Line { X1 = x2, Y1 = y2 - 4, X2 = x2, Y2 = y2 + 4, Stroke = dimBrush, StrokeThickness = 1.2 });
                }
                else
                {
                    PreviewCanvas.Children.Add(new Line { X1 = x1 - 4, Y1 = y1, X2 = x1 + 4, Y2 = y1, Stroke = dimBrush, StrokeThickness = 1.2 });
                    PreviewCanvas.Children.Add(new Line { X1 = x2 - 4, Y1 = y2, X2 = x2 + 4, Y2 = y2, Stroke = dimBrush, StrokeThickness = 1.2 });
                }

                double fallbackValue = s.Label.StartsWith("dim-width", StringComparison.OrdinalIgnoreCase)
                    ? _lastWidth
                    : s.Label.StartsWith("dim-height", StringComparison.OrdinalIgnoreCase)
                        ? _lastHeight
                        : s.Label.StartsWith("dim-wall", StringComparison.OrdinalIgnoreCase)
                            ? _lastWallThickness ?? 0.0
                            : _lastDepth;
                int valueSeparator = s.Label.IndexOf('=');
                double dimensionValue = valueSeparator >= 0
                    && double.TryParse(s.Label.Substring(valueSeparator + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out double emittedValue)
                    ? emittedValue
                    : fallbackValue;
                bool minCoverApplied = _result.Warnings.Any(w => w.StartsWith("MINIMUM_COVER_PREVIEW", StringComparison.Ordinal))
                    && s.Label.StartsWith("dim-depth", StringComparison.Ordinal);
                string dimText = CrossSectionPreviewEngine.FormatDimensionLabel(
                    _spec.Kind, s.Label, dimensionValue, _lastUnit, minCoverApplied);

                var tb = new TextBlock
                {
                    Text = dimText,
                    Foreground = dimBrush,
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x1E, 0x24, 0x2B)),
                    Padding = new Thickness(3, 1, 3, 1),
                    TextWrapping = TextWrapping.Wrap,
                };
                tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double labelWidth = tb.DesiredSize.Width;
                double labelHeight = tb.DesiredSize.Height;
                double preferredLeft;
                double preferredTop;
                if (horiz)
                {
                    preferredLeft = (x1 + x2) / 2.0 - labelWidth / 2.0;
                    preferredTop = Math.Min(y1, y2) - labelHeight - 5;
                }
                else if (s.Label.StartsWith("dim-height", StringComparison.OrdinalIgnoreCase))
                {
                    preferredLeft = Math.Max(x1, x2) + 6;
                    preferredTop = (y1 + y2) / 2.0 - labelHeight / 2.0;
                }
                else if (s.Label.StartsWith("dim-wall", StringComparison.OrdinalIgnoreCase))
                {
                    preferredLeft = Math.Max(x1, x2) + 4;
                    preferredTop = Math.Min(y1, y2) - labelHeight - 4;
                }
                else
                {
                    preferredLeft = Math.Min(x1, x2) - labelWidth - 6;
                    preferredTop = (y1 + y2) / 2.0 - labelHeight / 2.0;
                }
                Rect labelRect = FindNonOverlappingLabelRect(tb, preferredLeft, preferredTop, cw, chh, occupiedLabelRects);
                Canvas.SetLeft(tb, labelRect.X);
                Canvas.SetTop(tb, labelRect.Y);
                occupiedLabelRects.Add(labelRect);
                PreviewCanvas.Children.Add(tb);
            }
        }
    }

    private static Rect FindNonOverlappingLabelRect(TextBlock label, double preferredLeft, double preferredTop,
        double canvasWidth, double canvasHeight, IReadOnlyList<Rect> occupied)
    {
        double maxWidth = Math.Max(1, canvasWidth - 8);
        double maxHeight = Math.Max(1, canvasHeight - 8);
        double originalFontSize = label.FontSize;

        for (double fontSize = originalFontSize; fontSize >= 7.0; fontSize -= 0.5)
        {
            label.FontSize = fontSize;
            label.MaxWidth = maxWidth;
            label.MaxHeight = maxHeight;
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double width = label.DesiredSize.Width;
            double height = label.DesiredSize.Height;
            double maxLeft = Math.Max(4, canvasWidth - width - 4);
            double maxTop = Math.Max(4, canvasHeight - height - 4);
            Rect? bestRect = null;
            double bestDistance = double.PositiveInfinity;
            void Consider(Point candidate)
            {
                double left = Math.Min(maxLeft, Math.Max(4, candidate.X));
                double top = Math.Min(maxTop, Math.Max(4, candidate.Y));
                var rect = new Rect(left, top, width, height);
                if (occupied.Any(existing => existing.IntersectsWith(rect))) return;
                double dx = left - preferredLeft, dy = top - preferredTop;
                double distance = dx * dx + dy * dy;
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    bestRect = rect;
                }
            }

            Consider(new Point(preferredLeft, preferredTop));
            if (bestRect.HasValue) return bestRect.Value;
            for (double y = 4; y < maxTop; y += 8)
            {
                for (double x = 4; x < maxLeft; x += 8)
                    Consider(new Point(x, y));
                Consider(new Point(maxLeft, y));
            }
            for (double x = 4; x < maxLeft; x += 8)
                Consider(new Point(x, maxTop));
            Consider(new Point(maxLeft, maxTop));
            if (bestRect.HasValue) return bestRect.Value;
        }

        throw new InvalidOperationException("단면 미리보기 영역이 치수 표기를 배치하기에 너무 작습니다.");
    }

    private static bool IsDetailFeature(string label) =>
        label.StartsWith("pipe-inner-", StringComparison.OrdinalIgnoreCase)
        || label.StartsWith("center-", StringComparison.OrdinalIgnoreCase)
        || label.StartsWith("culvert-inner-", StringComparison.OrdinalIgnoreCase)
        || label.StartsWith("culvert-haunch-", StringComparison.OrdinalIgnoreCase)
        || label.StartsWith("culvert-lean-concrete", StringComparison.OrdinalIgnoreCase)
        || label.StartsWith("manhole-inner-", StringComparison.OrdinalIgnoreCase)
        || label.StartsWith("manhole-base-", StringComparison.OrdinalIgnoreCase)
        || label.StartsWith("manhole-bench-", StringComparison.OrdinalIgnoreCase)
        || label.StartsWith("manhole-cone-", StringComparison.OrdinalIgnoreCase)
        || label.StartsWith("manhole-neck-", StringComparison.OrdinalIgnoreCase)
        || label.StartsWith("manhole-cover", StringComparison.OrdinalIgnoreCase)
        || label.StartsWith("manhole-ladder-", StringComparison.OrdinalIgnoreCase);

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        RunPreview(pushToCad: false);
        if (_spec == null || _result == null || _result.Errors.Count > 0) return;
        try
        {
            CatalogSaveReceipt receipt = _store.SaveEntry(_spec, SpecNameBox.Text, _store.LatestRevision());
            SavedRevision = receipt.Revision;
            SavedSpecSummary = receipt.DisplayName + " (규격 ID " + receipt.SpecId + ")";
            RefreshSavedSpecsList();
            SetInfo((receipt.WasAlreadyLatest ? "변경 없음 · " : "저장 완료 · ") + receipt.DisplayName);
            string head = receipt.WasAlreadyLatest
                ? "같은 규격이 최신 저장본과 같아 새 버전을 만들지 않았습니다."
                : "단면 규격 저장이 완료되었습니다.";
            MessageBox.Show(this,
                head + "\n규격명: " + receipt.DisplayName + "\n규격 ID: " + receipt.SpecId,
                "빠이프", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            SetError("저장 오류: " + ToFriendlyMessage(ex.Message));
        }
    }

    private void InsertToCad_Click(object sender, RoutedEventArgs e)
    {
        RunPreview(pushToCad: false);
        if (_spec == null || _result == null || _result.Errors.Count > 0) return;
        if (RequestInsertToCad == null)
        {
            SetInfo("도면에 참고단면을 삽입하려면 ZWCAD에서 실행하세요.");
            return;
        }
        try
        {
            var metrics = CrossSectionEngineeringMetrics.ComputeEngineeringMetrics(_spec);
            RequestInsertToCad(_spec, _result, metrics, message => Dispatcher.BeginInvoke(new Action(() => SetInfo(message))));
            SetInfo("도면에서 삽입 위치를 지정하세요.");
        }
        catch (Exception ex)
        {
            SetError("도면 삽입을 시작하지 못했습니다: " + ToFriendlyMessage(ex.Message));
        }
    }

    private void SpecNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_writingAutoName) return;
        _specNameEdited = ((TextBox)sender).Text.Trim().Length > 0;
    }

    private void SetSpecNameText(string text, bool userEdited)
    {
        _writingAutoName = true;
        try
        {
            SpecNameBox.Text = text;
        }
        finally
        {
            _writingAutoName = false;
        }
        _specNameEdited = userEdited;
    }

    private void RefreshSavedSpecsList()
    {
        try
        {
            SavedSpecsGrid.ItemsSource = _store.ListEntries().Select(entry => ToListRow(entry)).ToList();
        }
        catch (Exception ex)
        {
            SavedSpecsGrid.ItemsSource = null;
            SetError("저장 목록을 읽지 못했습니다: " + ToFriendlyMessage(ex.Message));
        }
    }

    private void LoadSpecButton_Click(object sender, RoutedEventArgs e) => LoadSelectedSpec();

    private void DeleteSpecButton_Click(object sender, RoutedEventArgs e) => DeleteSelectedSpec();

    private void SavedSpecsGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SavedSpecsGrid.SelectedItem is CrossSpecListRow) LoadSelectedSpec();
    }

    private void LoadSelectedSpec()
    {
        if (SavedSpecsGrid.SelectedItem is not CrossSpecListRow row)
        {
            SetInfo("불러올 규격을 목록에서 먼저 선택해 주세요.");
            return;
        }

        try
        {
            CatalogEntry? entry = _store.FindBySpecId(row.SpecId);
            if (entry == null)
            {
                RefreshSavedSpecsList();
                SetError("선택한 규격이 이미 삭제되었습니다. 목록을 새로고침했습니다.");
                return;
            }

            ApplyEntry(entry);
            RightTabs.SelectedIndex = 0;
            RunPreview(pushToCad: CadOverlayCheck.IsChecked == true);
            if (_result != null && _result.Errors.Count == 0)
                SetInfo("저장된 규격을 불러왔습니다 · " + entry.DisplayName);
        }
        catch (Exception ex)
        {
            SetError("불러오기 오류: " + ToFriendlyMessage(ex.Message));
        }
    }

        private void ApplyEntry(CatalogEntry entry)
    {
        CatalogDimension? w = FindDim(entry.Dimensions, DimensionRole.Width);
        CatalogDimension? h = FindDim(entry.Dimensions, DimensionRole.Height);
        CatalogDimension? d = FindDim(entry.Dimensions, DimensionRole.Depth);
        string unit = (w ?? h ?? d)?.Unit ?? "mm";

        _syncing = true;
        try
        {
            KindBox.SelectedIndex = entry.Kind switch { CatalogKind.Culvert => 1, CatalogKind.Manhole => 2, _ => 0 };
            PresetBox.SelectedIndex = 0;
            SpecIdBox.Text = entry.SpecId;
            DimUnitBox.SelectedIndex = unit switch { "cm" => 1, "m" => 2, _ => 0 };
            if (w != null) DimWidthBox.Text = w.Value.ToString(CultureInfo.InvariantCulture);
            if (h != null) DimHeightBox.Text = h.Value.ToString(CultureInfo.InvariantCulture);
            if (d != null) DimDepthBox.Text = d.Value.ToString(CultureInfo.InvariantCulture);
            CatalogDimension? wall = FindDim(entry.Dimensions, DimensionRole.WallThickness);
            WallThicknessBox.Text = wall?.Value.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        }
        finally
        {
            _syncing = false;
        }
        _kindDefaultKind = entry.Kind;
        _kindDefaultUnit = (DimUnitBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "mm";

        var spec = new CatalogSpec(entry.SpecId, entry.Kind, entry.Dimensions, entry.Revision);
        bool isAuto = string.Equals(entry.DisplayName, CatalogStore.FormatOfficialSpecName(spec), StringComparison.Ordinal);
        SetSpecNameText(entry.DisplayName, userEdited: !isAuto);
        UpdateToggleStyles();
    }

    private void DeleteSelectedSpec()
    {
        if (SavedSpecsGrid.SelectedItem is not CrossSpecListRow row)
        {
            SetInfo("삭제할 규격을 목록에서 먼저 선택해 주세요.");
            return;
        }

        try
        {
            bool removed = _store.Delete(row.SpecId);
            RefreshSavedSpecsList();
            SetInfo(removed
                ? "목록에서 삭제했습니다 · " + row.DisplayName + " (이전 저장 이력은 보존됩니다)"
                : "이미 삭제된 규격입니다 · " + row.DisplayName);
        }
        catch (Exception ex)
        {
            SetError("삭제 오류: " + ToFriendlyMessage(ex.Message));
        }
    }

    private static CatalogDimension? FindDim(IReadOnlyList<CatalogDimension> dims, DimensionRole role)
        => dims.FirstOrDefault(dim => dim.Role == role);

    private static string KindLabel(CatalogKind kind) => kind switch
    {
        CatalogKind.Culvert => "암거",
        CatalogKind.Manhole => "맨홀",
        _ => "원형관",
    };

    private static CrossSpecListRow ToListRow(CatalogEntry entry)
    {
        CatalogDimension? w = FindDim(entry.Dimensions, DimensionRole.Width);
        CatalogDimension? h = FindDim(entry.Dimensions, DimensionRole.Height);
        CatalogDimension? d = FindDim(entry.Dimensions, DimensionRole.Depth);
        CatalogDimension? wall = FindDim(entry.Dimensions, DimensionRole.WallThickness);
        string unit = (w ?? h ?? d)?.Unit ?? "mm";
        string dimensionText = w != null && h != null ? $"{w.Value:0.##}×{h.Value:0.##} {unit}" : "—";
        string depthText = d != null ? $"{d.Value:0.##} {unit}" : "—";
        string savedAtText = entry.SavedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        string wallText = wall != null ? $"{wall.Value:0.##} {unit}" : "—";
        return new CrossSpecListRow(entry.SpecId, entry.DisplayName, KindLabel(entry.Kind), dimensionText, depthText, wallText, savedAtText);
    }

        private static string ToFriendlyWarning(string warning)
    {
        if (warning.StartsWith("MINIMUM_COVER_PREVIEW", StringComparison.Ordinal))
            return "입력 매설깊이의 토피고가 최소 기준(1.20m) 미만이어서 참고도에 최소 토피 1.20m를 적용해 표시했습니다.";
        if (warning.StartsWith("LEGACY_TAGGED", StringComparison.Ordinal))
            return "기존 기준 입력값을 포함해 참고 단면을 표시했습니다.";
        return "참고 사항이 확인되었습니다. 입력 치수를 확인해 주세요.";
    }

    private static string ToFriendlyMessage(string message)
    {
        if (message.IndexOf("STALE_CATALOG", StringComparison.Ordinal) >= 0)
            return "저장 기준이 바뀌었습니다. 목록을 새로고침한 뒤 다시 저장해 주세요.";
        if (message.IndexOf("INVALID_GEOMETRY", StringComparison.Ordinal) >= 0)
            return "단면 제원이 올바르지 않습니다. 치수와 도면 영역을 0보다 큰 값으로 입력해 주세요.";
        if (message.StartsWith("폭 치수", StringComparison.Ordinal)
            || message.StartsWith("높이 치수", StringComparison.Ordinal)
            || message.StartsWith("매설 깊이", StringComparison.Ordinal)
            || message.StartsWith("벽체 두께", StringComparison.Ordinal)
            || message.StartsWith("도면 영역 크기", StringComparison.Ordinal))
            return message;
        System.Diagnostics.Debug.WriteLine("CrossPreviewWindow: " + message);
        return "단면 제원을 처리하는 중 오류가 발생했습니다. 입력 치수와 단위를 확인해 주세요.";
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

    private void SetWarn(string msg)
    {
        ErrorText.Text = msg;
        ErrorText.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
    }
}

internal sealed record CrossSpecListRow(
    string SpecId, string DisplayName, string KindText, string DimensionText, string DepthText, string WallText, string SavedAtText);

internal sealed record PresetOption(string Label, CrossSectionStandardPreset? Preset);
