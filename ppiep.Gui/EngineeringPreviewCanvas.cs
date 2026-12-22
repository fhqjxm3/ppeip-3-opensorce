using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ppiep.Core;

namespace ppiep.Gui;

public sealed class EngineeringPreviewCanvas : FrameworkElement
{
    private static readonly Dictionary<string, SolidColorBrush> BrushCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Typeface UiTypeface = new("Segoe UI, Malgun Gothic");
    private static readonly Typeface UiBoldTypeface = new(new FontFamily("Segoe UI, Malgun Gothic"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

    private const string CanvasBgHex = "#212830";
    private const string CanvasBorderHex = "#2B2E32";
    private const string MinorGridHex = "#353C44";
    private const string MajorGridHex = "#3E4752";
    private const string CompareDividerHex = "#46566B";

    private EngineeringPreviewScene? _scene;
    private PreviewCompareMode _compareMode = PreviewCompareMode.After;
    private string _emptyMessage = "설계 변수를 확인하면 2D 도면 미리보기가 표시됩니다.";
    private double _lastOffsetX, _lastOffsetY, _lastScale, _lastMinX, _lastMaxY;
    private bool _hasTransform;
    private bool _suppressNextClickUp;

    private const int MaxBrushCacheEntries = 256;

        public event Action<double, double>? WorldPointClicked;

        public event Action<double, double>? WorldPointDoubleClicked;

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.ClickCount == 2 && _hasTransform && _scene != null && _lastScale > 1e-12 && _compareMode == PreviewCompareMode.After)
        {
            _suppressNextClickUp = true;
            Point pt = e.GetPosition(this);
            double wx = _lastMinX + (pt.X - _lastOffsetX) / _lastScale;
            double wy = _lastMaxY - (pt.Y - _lastOffsetY) / _lastScale;
            WorldPointDoubleClicked?.Invoke(wx, wy);
            e.Handled = true;
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_suppressNextClickUp)
        {
            _suppressNextClickUp = false;
            return;
        }
        if (!_hasTransform || _scene == null || _lastScale <= 1e-12 || _compareMode != PreviewCompareMode.After)
            return;
        Point pt = e.GetPosition(this);
        double wx = _lastMinX + (pt.X - _lastOffsetX) / _lastScale;
        double wy = _lastMaxY - (pt.Y - _lastOffsetY) / _lastScale;
        WorldPointClicked?.Invoke(wx, wy);
    }

    public EngineeringPreviewScene? Scene
    {
        get => _scene;
        set
        {
            _scene = value == null ? null : CadDrawingResourceGuard.ClampPreviewScene(value);
            InvalidateVisual();
        }
    }

    public PreviewCompareMode CompareMode
    {
        get => _compareMode;
        set { _compareMode = value; InvalidateVisual(); }
    }

    public string EmptyMessage
    {
        get => _emptyMessage;
        set { _emptyMessage = value ?? string.Empty; InvalidateVisual(); }
    }

    private static SolidColorBrush GetBrush(string hex, byte alpha = 255)
    {
        string key = alpha == 255 ? hex : $"{alpha:X2}:{hex}";
        if (BrushCache.TryGetValue(key, out var cached)) return cached;
        SolidColorBrush b;
        try
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            if (alpha != 255) c = Color.FromArgb(alpha, c.R, c.G, c.B);
            b = new SolidColorBrush(c);
        }
        catch
        {
            b = new SolidColorBrush(Colors.LightSlateGray);
        }
        b.Freeze();
        if (BrushCache.Count >= MaxBrushCacheEntries) BrushCache.Clear();
        BrushCache[key] = b;
        return b;
    }

    private static Pen GetPen(string hex, double thickness, bool dashed)
    {
        var p = new Pen(GetBrush(hex), Math.Max(0.75, thickness));
        if (dashed) p.DashStyle = DashStyles.Dash;
        p.Freeze();
        return p;
    }

        private static string LiftForDarkCanvas(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return "#E6EDF3";
        try
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            double lum = (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
            if (lum >= 0.42) return hex!;

            int max = Math.Max(c.R, Math.Max(c.G, c.B));
            int min = Math.Min(c.R, Math.Min(c.G, c.B));
            if (max - min <= 22)
            {
                return lum < 0.25 ? "#E6EDF3" : "#CBD5E1";
            }

            byte r = (byte)Math.Min(255, c.R + (int)((255 - c.R) * 0.52));
            byte g = (byte)Math.Min(255, c.G + (int)((255 - c.G) * 0.52));
            byte b = (byte)Math.Min(255, c.B + (int)((255 - c.B) * 0.52));
            return $"#{r:X2}{g:X2}{b:X2}";
        }
        catch
        {
            return "#E6EDF3";
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 4 || h <= 4) return;

        try
        {
            dc.DrawRectangle(GetBrush(CanvasBgHex), GetPen(CanvasBorderHex, 1.0, false), new Rect(0, 0, w, h));
            DrawGrid(dc, w, h);

            if (_scene == null)
            {
                DrawCenteredText(dc, _emptyMessage, w, h);
                return;
            }

            if (_compareMode == PreviewCompareMode.Compare)
            {
                double halfW = (w - 8.0) * 0.5;
                var leftRect = new Rect(4, 4, Math.Max(20, halfW), Math.Max(20, h - 8));
                var rightRect = new Rect(halfW + 6, 4, Math.Max(20, halfW), Math.Max(20, h - 8));
                RenderPane(dc, leftRect, _scene, _scene.Before, "적용 전 (BEFORE)", "#D0D7DE", "#313841");
                dc.DrawLine(GetPen(CompareDividerHex, 1.2, false), new Point(w * 0.5, 8), new Point(w * 0.5, h - 8));
                RenderPane(dc, rightRect, _scene, _scene.After, "적용 후 (AFTER)", "#E6E8EB", "#232830");
            }
            else if (_compareMode == PreviewCompareMode.Before)
            {
                RenderPane(dc, new Rect(4, 4, w - 8, h - 8), _scene, _scene.Before, "적용 전 (BEFORE)", "#D0D7DE", "#313841");
            }
            else
            {
                RenderPane(dc, new Rect(4, 4, w - 8, h - 8), _scene, _scene.After, string.Empty, "#E6E8EB", "#232830");
            }

            if (_scene.Truncated)
            {
                DrawPill(dc, Math.Max(8, w - 258), 10,
                    $"화면 성능 보호 요약 ({_scene.RenderedCount:N0}/{_scene.SourceCount:N0}개 도형)",
                    "#E5B567", "#232830");
            }

            if (h >= 72 && _compareMode != PreviewCompareMode.After)
            {
                string subtitle = string.IsNullOrWhiteSpace(_scene.Subtitle) ? _scene.Title : _scene.Subtitle;
                if (subtitle.Length > 42) subtitle = subtitle.Substring(0, 39) + "...";
                string rangeTag = $"{subtitle} · 도형 {_scene.After.ShapeCount:N0}개 · 구간 {_scene.MinX:0.#}~{_scene.MaxX:0.#}";
                DrawPill(dc, 8, h - 28, rangeTag, "#E6EDF3", "#232830");
            }
        }
        catch
        {
        }
    }

    private void DrawGrid(DrawingContext dc, double w, double h)
    {
        Pen minorPen = GetPen(MinorGridHex, 1.0, false);
        Pen majorPen = GetPen(MajorGridHex, 1.0, false);
        const double step = 28.0;
        int col = 1;
        for (double x = step; x < w; x += step, col++)
            dc.DrawLine(col % 5 == 0 ? majorPen : minorPen, new Point(x, 1), new Point(x, h - 1));
        int row = 1;
        for (double y = step; y < h; y += step, row++)
            dc.DrawLine(row % 5 == 0 ? majorPen : minorPen, new Point(1, y), new Point(w - 1, y));
    }

    private void DrawCenteredText(DrawingContext dc, string msg, double w, double h)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var ft = new FormattedText(msg, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            UiTypeface, 12.5, GetBrush("#969FAA"), dpi)
        {
            MaxTextWidth = Math.Max(120, w - 40),
            TextAlignment = TextAlignment.Center
        };
        dc.DrawText(ft, new Point(20, Math.Max(10, (h - ft.Height) * 0.5)));
    }

    private void RenderPane(
        DrawingContext dc,
        Rect pane,
        EngineeringPreviewScene scene,
        PreviewLayerSet layer,
        string pillTitle,
        string pillFg,
        string pillBg)
    {
        dc.PushClip(new RectangleGeometry(pane));
        try
        {
            double padX = 16.0;
            double padTop = string.IsNullOrEmpty(pillTitle) ? (scene.PaperSheetMode ? 24.0 : 16.0) : 34.0;
            double padBot = 16.0;
            double plotW = Math.Max(10.0, pane.Width - padX * 2.0);
            double plotH = Math.Max(10.0, pane.Height - padTop - padBot);

            double worldW = Math.Max(1e-6, scene.MaxX - scene.MinX);
            double worldH = Math.Max(1e-6, scene.MaxY - scene.MinY);
            double scale = Math.Min(plotW / worldW, plotH / worldH);
            double offsetX = pane.X + padX + (plotW - worldW * scale) * 0.5;
            double offsetY = pane.Y + padTop + (plotH - worldH * scale) * 0.5;

            if (_compareMode == PreviewCompareMode.After)
            {
                _lastOffsetX = offsetX;
                _lastOffsetY = offsetY;
                _lastScale = scale;
                _lastMinX = scene.MinX;
                _lastMaxY = scene.MaxY;
                _hasTransform = true;
            }

            Point Map(double wx, double wy)
            {
                double sx = offsetX + (wx - scene.MinX) * scale;
                double sy = offsetY + (scene.MaxY - wy) * scale;
                return new Point(sx, sy);
            }

            foreach (var rect in layer.Rects)
            {
                Point p1 = Map(rect.X, rect.Y + rect.Height);
                Point p2 = Map(rect.X + rect.Width, rect.Y);
                var r = new Rect(Math.Min(p1.X, p2.X), Math.Min(p1.Y, p2.Y),
                    Math.Max(1.0, Math.Abs(p2.X - p1.X)), Math.Max(1.0, Math.Abs(p2.Y - p1.Y)));
                if (rect.DropShadow)
                {
                    var shadowRect = new Rect(r.X + 4.0, r.Y + 4.0, r.Width, r.Height);
                    dc.DrawRectangle(GetBrush("#090D12", 130), null, shadowRect);
                }
                string strokeHex = rect.PreserveColor ? rect.StrokeHex : LiftForDarkCanvas(rect.StrokeHex);
                Brush? fill = string.IsNullOrWhiteSpace(rect.FillHex)
                    ? null
                    : GetBrush(rect.PreserveColor ? rect.FillHex! : LiftForDarkCanvas(rect.FillHex), rect.FillAlpha);
                dc.DrawRectangle(fill, GetPen(strokeHex, rect.Thickness, rect.Dashed), r);
            }

            foreach (var poly in layer.Polygons)
            {
                if (poly.Points.Count < 2) continue;
                var geom = new StreamGeometry();
                using (var ctx = geom.Open())
                {
                    ctx.BeginFigure(Map(poly.Points[0].X, poly.Points[0].Y), !string.IsNullOrWhiteSpace(poly.FillHex), true);
                    for (int i = 1; i < poly.Points.Count; i++)
                        ctx.LineTo(Map(poly.Points[i].X, poly.Points[i].Y), true, false);
                }
                geom.Freeze();
                string strokeHex = LiftForDarkCanvas(poly.StrokeHex);
                Brush? fill = string.IsNullOrWhiteSpace(poly.FillHex) ? null : GetBrush(LiftForDarkCanvas(poly.FillHex), 140);
                dc.DrawGeometry(fill, GetPen(strokeHex, poly.Thickness, false), geom);
            }

            if (scene.PaperSheetMode && layer.Lines.Count > 32)
            {
                var groups = new Dictionary<(string Color, double Thick, bool Dashed), List<PreviewLine>>();
                foreach (var ln in layer.Lines)
                {
                    string colorHex = ln.PreserveColor ? ln.ColorHex : LiftForDarkCanvas(ln.ColorHex);
                    var key = (colorHex, ln.Thickness, ln.Dashed);
                    if (!groups.TryGetValue(key, out var list))
                        groups[key] = list = new List<PreviewLine>();
                    list.Add(ln);
                }
                foreach (var kv in groups)
                {
                    var geom = new StreamGeometry();
                    using (var ctx = geom.Open())
                    {
                        foreach (var ln in kv.Value)
                        {
                            ctx.BeginFigure(Map(ln.X1, ln.Y1), false, false);
                            ctx.LineTo(Map(ln.X2, ln.Y2), true, false);
                        }
                    }
                    geom.Freeze();
                    dc.DrawGeometry(null, GetPen(kv.Key.Color, kv.Key.Thick, kv.Key.Dashed), geom);
                }
            }
            else
            {
                foreach (var ln in layer.Lines)
                {
                    string colorHex = ln.PreserveColor ? ln.ColorHex : LiftForDarkCanvas(ln.ColorHex);
                    dc.DrawLine(GetPen(colorHex, ln.Thickness, ln.Dashed), Map(ln.X1, ln.Y1), Map(ln.X2, ln.Y2));
                }
            }

            foreach (var c in layer.Circles)
            {
                Point ctr = Map(c.Cx, c.Cy);
                double minR = scene.PaperSheetMode ? 0.9 : 2.5;
                double sr = Math.Max(minR, c.Radius * scale);
                string strokeHex = c.PreserveColor ? c.StrokeHex : LiftForDarkCanvas(c.StrokeHex);
                Brush? fill = string.IsNullOrWhiteSpace(c.FillHex)
                    ? null
                    : GetBrush(c.PreserveColor ? c.FillHex! : LiftForDarkCanvas(c.FillHex), 185);
                dc.DrawEllipse(fill, GetPen(strokeHex, c.Thickness, false), ctr, sr, sr);
            }

            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            double minLabelY = string.IsNullOrEmpty(pillTitle) ? pane.Y + 4 : pane.Y + 28;
            foreach (var lb in layer.Labels)
            {
                Point pos = Map(lb.X, lb.Y);
                var tf = lb.Bold ? UiBoldTypeface : UiTypeface;
                var ft = new FormattedText(lb.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    tf, Math.Max(9.5, Math.Min(13.0, lb.FontSize)), GetBrush(LiftForDarkCanvas(lb.ColorHex)), dpi);
                double desiredX = pos.X - (lb.Centered ? ft.Width * 0.5 : 0.0);
                double tx = Math.Max(pane.X + 4, Math.Min(pane.Right - ft.Width - 4, desiredX));
                double ty = Math.Max(minLabelY, Math.Min(pane.Bottom - ft.Height - 4, pos.Y - ft.Height * 0.5));
                dc.DrawText(ft, new Point(tx, ty));
            }

            if (!string.IsNullOrEmpty(pillTitle)) DrawPill(dc, pane.X + 8, pane.Y + 6, pillTitle, pillFg, pillBg);
        }
        finally
        {
            dc.Pop();
        }
    }

    private void DrawPill(DrawingContext dc, double x, double y, string text, string fgHex, string bgHex)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            UiBoldTypeface, 10.5, GetBrush(fgHex), dpi);
        var bgRect = new Rect(x, y, ft.Width + 14, ft.Height + 6);
        dc.DrawRoundedRectangle(GetBrush(bgHex, 200), null, bgRect, 2, 2);
        dc.DrawText(ft, new Point(x + 7, y + 3));
    }

        public static void RenderKpiBadges(WrapPanel panel, IReadOnlyList<PreviewKpiBadge> badges)
    {
        if (panel == null) return;
        panel.Children.Clear();
        if (badges == null || badges.Count == 0) return;

        bool dark = HostTheme.ResolveHostIsDark();
        string labelHex = dark ? "#9AA2AE" : "#5C6470";
        string sepHex = dark ? "#5A636E" : "#9AA2AE";
        string normalValHex = dark ? "#E6E8EB" : "#1A1F26";
        string warnValHex = dark ? "#E5B567" : "#92400E";
        string errValHex = dark ? "#E06C75" : "#B91C1C";

        for (int i = 0; i < badges.Count; i++)
        {
            var b = badges[i];
            string valHex = b.IsError ? errValHex : b.IsWarning ? warnValHex : normalValHex;

            var item = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 3, 0, 5),
                Background = Brushes.Transparent,
            };
            string? tooltip = b.DetailTooltip;
            if (string.IsNullOrWhiteSpace(tooltip) && (b.IsError || b.IsWarning))
            {
                tooltip = EngineeringPreviewBuilder.BuildDiagnosticTooltip(
                    b.Label,
                    $"현재 상태가 '{b.Value}'로 확인되었습니다.",
                    "좌측 입력값과 도면 조건을 확인한 뒤 다시 검토하세요.");
            }
            if (!string.IsNullOrWhiteSpace(tooltip))
            {
                item.ToolTip = tooltip;
                ToolTipService.SetInitialShowDelay(item, 150);
                ToolTipService.SetShowDuration(item, 20000);
                item.Cursor = Cursors.Help;
            }
            if (i > 0)
            {
                item.Children.Add(new TextBlock
                {
                    Text = "  ·  ",
                    FontSize = 11,
                    Foreground = GetBrush(sepHex),
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            item.Children.Add(new TextBlock
            {
                Text = b.Label + " ",
                FontSize = 11,
                Foreground = GetBrush(labelHex),
                VerticalAlignment = VerticalAlignment.Center,
            });
            item.Children.Add(new TextBlock
            {
                Text = b.Value,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = GetBrush(valHex),
                VerticalAlignment = VerticalAlignment.Center,
            });
            panel.Children.Add(item);
        }
    }

        public static void UpdateModeButtons(PreviewCompareMode active, Button? beforeBtn, Button? afterBtn, Button? compareBtn)
    {
        void StyleOne(Button? btn, bool on)
        {
            if (btn == null) return;
            btn.Tag = on ? "ActivePreviewMode" : null;
            btn.SetResourceReference(Control.BackgroundProperty, on ? "Host.Accent" : "Host.Card");
            btn.SetResourceReference(Control.BorderBrushProperty, on ? "Host.Accent" : "Host.Border");
            if (on) btn.Foreground = Brushes.White;
            else btn.SetResourceReference(Control.ForegroundProperty, "Host.Text");
        }
        StyleOne(beforeBtn, active == PreviewCompareMode.Before);
        StyleOne(afterBtn, active == PreviewCompareMode.After);
        StyleOne(compareBtn, active == PreviewCompareMode.Compare);
    }
}
