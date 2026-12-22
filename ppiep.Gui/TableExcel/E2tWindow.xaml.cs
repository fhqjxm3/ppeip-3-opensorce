using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using ClosedXML.Excel;
using Microsoft.Win32;
using ppiep.Core;

namespace ppiep.Gui;

public partial class E2tWindow : Window
{
    public string Receipt { get; private set; } = "";
    public E2tResult? Plan { get; private set; }
    public bool CreateApproved { get; private set; }
    public double ApprovedFontSize { get; private set; } = 2.5;
    public string ApprovedAlignment { get; private set; } = "center";
    public (double X, double Y)? SelectedInsertPoint { get; private set; }

        public Action<Action<(double X, double Y)?>>? RequestPickInsertPoint { get; set; }

        public Action<E2tResult, double, string, (double X, double Y)?, Action<(bool Cancelled, int Lines, int Circles, int Labels, string? Error)>>? RequestInsertToCad { get; set; }

    private bool _syncing;
    private string _fontPreset = "MEDIUM";

    public E2tWindow()
    {
        InitializeComponent();
        UpdateToggleStyles();
    }

    public void ApplyInsertPoint((double X, double Y)? point)
    {
        SelectedInsertPoint = point;
        InsertPointText.Text = point.HasValue
            ? $"삽입점: ({point.Value.X:0.###}, {point.Value.Y:0.###})"
            : "삽입점: 미지정(삽입 시 클릭)";
    }

    public void ApplyCadInsertResult((bool Cancelled, int Lines, int Circles, int Labels, string? Error) result)
    {
        if (!string.IsNullOrWhiteSpace(result.Error))
        {
            PreviewText.Text = $"표 삽입 오류 — {result.Error}";
            PreviewText.ToolTip = result.Error;
            PreviewText.Cursor = Cursors.Help;
        }
        else if (result.Cancelled)
        {
            PreviewText.Text = "표 삽입이 취소되었습니다.";
            PreviewText.ToolTip = null;
            PreviewText.Cursor = Cursors.Arrow;
        }
        else
        {
            PreviewText.Text = $"도면 삽입 완료 — 선 {result.Lines} · 원 {result.Circles} · 문자 {result.Labels}";
            PreviewText.ToolTip = null;
            PreviewText.Cursor = Cursors.Arrow;
        }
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

        StyleBtn(BtnFontSmall, _fontPreset == "SMALL");
        StyleBtn(BtnFontMedium, _fontPreset == "MEDIUM");
        StyleBtn(BtnFontLarge, _fontPreset == "LARGE");

        int alignIdx = AlignBox?.SelectedIndex ?? 1;
        StyleBtn(BtnAlignLeft, alignIdx == 0);
        StyleBtn(BtnAlignCenter, alignIdx == 1);
        StyleBtn(BtnAlignRight, alignIdx == 2);
    }

    private void OnSelectFontSmall(object sender, RoutedEventArgs e) => SelectFontPreset("SMALL", "2.0");
    private void OnSelectFontMedium(object sender, RoutedEventArgs e) => SelectFontPreset("MEDIUM", "2.5");
    private void OnSelectFontLarge(object sender, RoutedEventArgs e) => SelectFontPreset("LARGE", "3.5");

    private void SelectFontPreset(string preset, string sizeText)
    {
        _fontPreset = preset;
        _syncing = true;
        FontBox.Text = sizeText;
        _syncing = false;
        UpdateToggleStyles();
        if (File.Exists(PathBox.Text.Trim())) RunPlanCore();
    }

    private void OnSelectAlignLeft(object sender, RoutedEventArgs e) => SelectAlignIndex(0);
    private void OnSelectAlignCenter(object sender, RoutedEventArgs e) => SelectAlignIndex(1);
    private void OnSelectAlignRight(object sender, RoutedEventArgs e) => SelectAlignIndex(2);

    private void SelectAlignIndex(int idx)
    {
        _syncing = true;
        AlignBox.SelectedIndex = idx;
        _syncing = false;
        UpdateToggleStyles();
        if (File.Exists(PathBox.Text.Trim())) RunPlanCore();
    }

    private void OnManualFontLostFocus(object sender, RoutedEventArgs e)
    {
        if (_syncing || !IsLoaded) return;
        _fontPreset = "MANUAL";
        UpdateToggleStyles();
        if (File.Exists(PathBox.Text.Trim())) RunPlanCore();
    }

    private void OnAlignComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !IsLoaded) return;
        UpdateToggleStyles();
        if (File.Exists(PathBox.Text.Trim())) RunPlanCore();
    }

    private void OnAdvancedComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !IsLoaded) return;
        if (File.Exists(PathBox.Text.Trim())) RunPlanCore();
    }

    private void OnAdvancedTextLostFocus(object sender, RoutedEventArgs e)
    {
        if (_syncing || !IsLoaded) return;
        if (File.Exists(PathBox.Text.Trim())) RunPlanCore();
    }

    private void OnBrowseFile(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Excel 파일 선택",
            Filter = "Excel 파일 (*.xlsx)|*.xlsx|모든 파일 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) != true) return;
        LoadExcelFile(dlg.FileName);
    }

        public void LoadExcelFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        try
        {
            _syncing = true;
            PathBox.Text = filePath;
            SheetBox.Items.Clear();

            string selectedSheet = "";
            string detectedRange = "A1:F20";
            using (var wb = new XLWorkbook(filePath))
            {
                IXLWorksheet? firstNonEmpty = null;
                foreach (var ws in wb.Worksheets)
                {
                    SheetBox.Items.Add(ws.Name);
                    if (firstNonEmpty == null && ws.RangeUsed() != null)
                        firstNonEmpty = ws;
                }
                var targetWs = firstNonEmpty ?? wb.Worksheets.FirstOrDefault();
                if (targetWs != null)
                {
                    selectedSheet = targetWs.Name;
                    int idx = SheetBox.Items.IndexOf(selectedSheet);
                    if (idx >= 0) SheetBox.SelectedIndex = idx;
                    var used = targetWs.RangeUsed();
                    if (used != null)
                    {
                        detectedRange = EngineeringPreviewBuilder.FormatExcelRangeAddress(
                            used.RangeAddress.FirstAddress.RowNumber,
                            used.RangeAddress.FirstAddress.ColumnNumber,
                            used.RangeAddress.LastAddress.RowNumber,
                            used.RangeAddress.LastAddress.ColumnNumber);
                    }
                }
            }
            RangeBox.Text = detectedRange;
            SheetSelectRow.Visibility = SheetBox.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            InfoText.Text = $"{Path.GetFileName(filePath)} · {selectedSheet}";
            _syncing = false;

            RunPlanCore();
        }
        catch (Exception ex)
        {
            _syncing = false;
            ShowError("엑셀 열기 오류", ex.Message, "손상되지 않은 .xlsx 파일인지 확인한 뒤 다시 선택하세요.");
        }
    }

    private void OnSheetSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || !IsLoaded) return;
        string path = PathBox.Text.Trim();
        string? sheetName = SheetBox.SelectedItem?.ToString();
        if (!File.Exists(path) || string.IsNullOrWhiteSpace(sheetName)) return;
        try
        {
            using var wb = new XLWorkbook(path);
            var ws = wb.Worksheet(sheetName);
            var used = ws.RangeUsed();
            if (used != null)
            {
                RangeBox.Text = EngineeringPreviewBuilder.FormatExcelRangeAddress(
                    used.RangeAddress.FirstAddress.RowNumber,
                    used.RangeAddress.FirstAddress.ColumnNumber,
                    used.RangeAddress.LastAddress.RowNumber,
                    used.RangeAddress.LastAddress.ColumnNumber);
            }
            InfoText.Text = $"{Path.GetFileName(path)} · {sheetName}";
            RunPlanCore();
        }
        catch (Exception ex)
        {
            ShowError("시트 읽기 오류", ex.Message, "다른 시트를 선택하거나 [고급 설정 → 셀 범위]를 확인하세요.");
        }
    }

    private void OnPickInsertPoint(object sender, RoutedEventArgs e)
    {
        if (RequestPickInsertPoint == null)
        {
            PreviewText.Text = "도면 삽입점 선택은 CAD 실행 환경에서 동작합니다.";
            return;
        }
        RequestPickInsertPoint(pt => Dispatcher.BeginInvoke(new Action(() => ApplyInsertPoint(pt))));
    }

    private void OnInsertToCad(object sender, RoutedEventArgs e)
    {
        if (Plan == null || Plan.Errors.Count > 0 || Plan.Grid.Count == 0)
        {
            PreviewText.Text = "먼저 엑셀 파일을 선택해 표 미리보기를 확인하세요.";
            return;
        }
        if (ApproveBox.IsChecked != true)
        {
            PreviewText.Text = "[고급 설정 → 새 표 생성 동의]를 확인한 뒤 삽입하세요.";
            return;
        }
        CreateApproved = true;
        if (RequestInsertToCad != null)
        {
            RequestInsertToCad(Plan, ApprovedFontSize, ApprovedAlignment, SelectedInsertPoint, result =>
                Dispatcher.BeginInvoke(new Action(() => ApplyCadInsertResult(result))));
            PreviewText.Text = "도면에서 표를 넣을 위치를 클릭하세요.";
        }
        else
        {
            Close();
        }
    }

    private static string FileHash(string path)
    {
        using var h = SHA256.Create();
        return BitConverter.ToString(h.ComputeHash(File.ReadAllBytes(path))).Replace("-", "").ToLowerInvariant();
    }

    private static bool TryParseRef(string s, out int row, out int col)
    {
        row = 0; col = 0;
        int i = 0;
        while (i < s.Length && char.IsLetter(s[i])) { col = col * 26 + (char.ToUpperInvariant(s[i]) - 'A' + 1); i++; }
        if (i == 0 || i >= s.Length || !int.TryParse(s.Substring(i), NumberStyles.Integer, CultureInfo.InvariantCulture, out row)) return false;
        return col > 0 && row > 0;
    }

    private void ShowError(string location, string cause, string solution)
    {
        Receipt = "";
        Plan = null;
        CreateApproved = false;
        InsertButton.IsEnabled = false;
        GuidePanel.Visibility = Visibility.Visible;
        TablePreviewContainer.Visibility = Visibility.Collapsed;
        PreviewText.Text = $"오류 — {cause} (마우스를 올려 해결 방법 확인)";
        PreviewText.ToolTip = EngineeringPreviewBuilder.BuildDiagnosticTooltip(location, cause, solution);
        ToolTipService.SetInitialShowDelay(PreviewText, 150);
        ToolTipService.SetShowDuration(PreviewText, 20000);
        PreviewText.Cursor = Cursors.Help;
        EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, new[]
        {
            new PreviewKpiBadge("경고/오류", "1건", IsError: true,
                DetailTooltip: EngineeringPreviewBuilder.BuildDiagnosticTooltip(location, cause, solution))
        });
    }

    private void RunPlanCore()
    {
        try
        {
            string path = PathBox.Text.Trim();
            if (!File.Exists(path))
            {
                ShowError("엑셀 파일 경로", "선택한 엑셀 파일을 찾을 수 없습니다.", "좌측 [엑셀 파일 선택]으로 존재하는 .xlsx 파일을 다시 선택하세요.");
                return;
            }

            var ranges = new List<E2tRange>();
            int ri = 0;
            foreach (var line in RangeBox.Text.Split('\n'))
            {
                var t = line.Trim();
                if (t.Length == 0) continue;
                var p = t.Split(':');
                if (p.Length != 2 || !TryParseRef(p[0], out int r1, out int c1) || !TryParseRef(p[1], out int r2, out int c2))
                {
                    ShowError("셀 범위 형식", $"범위 형식이 올바르지 않습니다: '{t}'", "[고급 설정 → 셀 범위]를 'A1:F20' 형식으로 입력하거나 파일을 다시 선택하세요.");
                    return;
                }
                ranges.Add(new E2tRange($"range{++ri}", Math.Min(r1, r2), Math.Min(c1, c2), Math.Max(r1, r2), Math.Max(c1, c2)));
            }
            if (ranges.Count == 0)
            {
                ShowError("셀 범위 확인", "읽을 셀 범위가 비어 있습니다.", "데이터가 있는 시트를 선택하거나 [고급 설정 → 셀 범위]를 입력하세요.");
                return;
            }

            string preHash = FileHash(path);
            var cells = new List<E2tCell>();
            string sheetName = SheetBox.SelectedItem?.ToString() ?? "";
            using (var wb = new XLWorkbook(path))
            {
                var ws = !string.IsNullOrWhiteSpace(sheetName) && wb.Worksheets.Contains(sheetName)
                    ? wb.Worksheet(sheetName)
                    : wb.Worksheets.First();
                sheetName = ws.Name;
                int minR = ranges.Min(r => r.MinRow), maxR = ranges.Max(r => r.MaxRow);
                int minC = ranges.Min(r => r.MinCol), maxC = ranges.Max(r => r.MaxCol);
                for (int row = minR; row <= maxR; row++)
                {
                    for (int col = minC; col <= maxC; col++)
                    {
                        var cell = ws.Cell(row, col);
                        string kind = cell.DataType switch
                        {
                            XLDataType.DateTime => "date",
                            XLDataType.Boolean => "bool",
                            XLDataType.Error => "error",
                            XLDataType.Blank => "blank",
                            XLDataType.Number => "number",
                            _ => "string",
                        };
                        string formula = cell.HasFormula ? cell.FormulaA1 : "";
                        bool hasCache = cell.HasFormula && cell.CachedValue.Type != XLDataType.Blank;
                        string cache = hasCache ? cell.CachedValue.ToString() : "";
                        bool anchor = false;
                        string span = "";
                        if (cell.IsMerged())
                        {
                            var mr = cell.MergedRange();
                            anchor = mr.FirstCell().Address.RowNumber == row && mr.FirstCell().Address.ColumnNumber == col;
                            span = mr.RangeAddress.ToString() ?? "";
                        }
                        cells.Add(new E2tCell(row, col, ExcelNumberFinder.CellRawValue(cell), kind,
                            formula, hasCache, cache, cell.Style.NumberFormat.Format, cell.GetFormattedString(),
                            anchor, span, ""));
                    }
                }
            }

            string postHash = FileHash(path);
            if (!double.TryParse(FontBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double font) || font <= 0)
                font = 2.5;
            string align = AlignBox.SelectedIndex == 0 ? "left" : AlignBox.SelectedIndex == 2 ? "right" : "center";
            var style = new E2tStyleOptions(font, align, BgBox.IsChecked == true, BorderBox.IsChecked == true);
            ApprovedAlignment = style.Alignment;
            ApprovedFontSize = font;

            var req = new E2tRequest(preHash, postHash, true, ranges, cells,
                (E2tMergePolicy)Math.Max(0, MergeBox.SelectedIndex),
                (E2tFormulaPolicy)Math.Max(0, FormulaBox.SelectedIndex),
                (E2tRangePolicy)Math.Max(0, RangePolBox.SelectedIndex),
                (E2tDatePolicy)Math.Max(0, DateBox.SelectedIndex),
                style);
            var res = E2TableEngine.Run(req);
            Plan = res;

            if (res.Errors.Count > 0)
            {
                ShowError("엑셀 표 변환 검토", res.Errors[0], "엑셀 시트 내용이나 [고급 설정]의 병합/수식 옵션을 확인하세요.");
                return;
            }

            res = E2TableEngine.NormalizeDisplayHeader(res);
            Plan = res;
            RenderTablePreview(res, font, align);

            int totalRows = res.Grid.Count + (res.GridHeader.Count > 0 ? 1 : 0);
            int totalCols = Math.Max(res.GridHeader.Count, res.Grid.Count > 0 ? res.Grid[0].Count : 0);
            string alignKo = align == "left" ? "왼쪽" : align == "right" ? "오른쪽" : "가운데";

            GuidePanel.Visibility = Visibility.Collapsed;
            TablePreviewContainer.Visibility = Visibility.Visible;
            Receipt = res.Receipt;
            CreateApproved = ApproveBox.IsChecked == true;
            InsertButton.IsEnabled = res.Grid.Count > 0 || res.GridHeader.Count > 0;
            InsertButtonText.Text = $"도면에 표 넣기 ({totalRows}행×{totalCols}열)";
            SourceSummaryText.Text = $"시트 '{sheetName}' · 범위 {RangeBox.Text.Trim()} · {totalRows}행 × {totalCols}열 자동 인식";
            PreviewHintText.Text = $"CAD 표 미리보기 ({totalRows}행 × {totalCols}열 · {alignKo} 정렬) · 확인 후 [도면에 표 넣기] 클릭";
            PreviewText.Text = $"준비 완료 — {totalRows}행 × {totalCols}열 · 글자 {font:0.#}mm · {alignKo} 정렬";
            PreviewText.ToolTip = null;
            PreviewText.Cursor = Cursors.Arrow;

            var badges = new List<PreviewKpiBadge>
            {
                new("표 크기", $"{totalRows}행 × {totalCols}열"),
                new("글자 크기", $"{font:0.#}mm"),
                new("정렬", alignKo),
            };
            if (res.Losses.Count > 0)
            {
                string detail = string.Join("\n", res.Losses.Take(5).Select(l => $"• {l.CellRef}: {l.Detail}"));
                badges.Add(new PreviewKpiBadge("참고/주의", $"{res.Losses.Count}건", IsWarning: true,
                    DetailTooltip: EngineeringPreviewBuilder.BuildDiagnosticTooltip(
                        "엑셀 서식 변환 참고",
                        detail,
                        "데이터 값 자체는 정상 변환됩니다. 필요 시 [고급 설정]의 병합·수식 옵션을 조정하세요.")));
            }
            EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, badges);
        }
        catch (Exception ex)
        {
            ShowError("엑셀 표 변환 오류", ex.Message, "엑셀 파일이 다른 프로그램에 잠겨 있지 않은지 확인한 뒤 다시 선택하세요.");
        }
    }

    private void RenderTablePreview(E2tResult res, double fontSizeMm, string align)
    {
        var paperWhite = Brushes.White;
        var paperAlt = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC));
        var gridLine = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1));
        var inkDark = new SolidColorBrush(Color.FromRgb(0x11, 0x18, 0x27));
        TablePreviewPaperBorder.Background = paperWhite;
        TablePreviewPaperBorder.BorderBrush = gridLine;
        TablePreviewGrid.Background = paperWhite;
        TablePreviewGrid.RowBackground = paperWhite;
        TablePreviewGrid.AlternatingRowBackground = paperAlt;
        TablePreviewGrid.Foreground = inkDark;
        TablePreviewGrid.HorizontalGridLinesBrush = gridLine;
        TablePreviewGrid.VerticalGridLinesBrush = gridLine;

        TablePreviewGrid.Columns.Clear();
        int colCount = Math.Max(res.GridHeader.Count, res.Grid.Count > 0 ? res.Grid.Max(r => r.Count) : 0);
        if (colCount == 0)
        {
            TablePreviewGrid.ItemsSource = null;
            return;
        }

        double previewPx = Math.Max(10.5, Math.Min(15.0, 9.5 + fontSizeMm * 1.1));
        TablePreviewGrid.FontSize = previewPx;

        TextAlignment textAlign = align switch
        {
            "left" => TextAlignment.Left,
            "right" => TextAlignment.Right,
            _ => TextAlignment.Center
        };
        var elemStyle = new Style(typeof(TextBlock));
        elemStyle.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, textAlign));
        elemStyle.Setters.Add(new Setter(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center));
        elemStyle.Setters.Add(new Setter(TextBlock.PaddingProperty, new Thickness(6, 3, 6, 3)));
        elemStyle.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap));
        elemStyle.Setters.Add(new Setter(TextBlock.ForegroundProperty, new SolidColorBrush(Color.FromRgb(0x11, 0x18, 0x27))));

        var dt = new DataTable();
        for (int c = 0; c < colCount; c++)
        {
            string colKey = $"C{c}";
            dt.Columns.Add(colKey, typeof(string));
            string headerText = c < res.GridHeader.Count && !string.IsNullOrWhiteSpace(res.GridHeader[c])
                ? res.GridHeader[c]
                : $"열 {c + 1}";
            double contentWeight = headerText.Sum(ch => ch >= '\u1100' ? 1.85 : 1.0);
            foreach (var row in res.Grid.Take(100))
            {
                if (c < row.Count)
                {
                    string cellText = row[c] ?? string.Empty;
                    double cellWeight = cellText.Sum(ch => ch >= '\u1100' ? 1.85 : 1.0);
                    contentWeight = Math.Max(contentWeight, cellWeight);
                }
            }
            double colWeight = Math.Min(26.0, Math.Max(4.5, contentWeight + 2.0));
            var column = new DataGridTextColumn
            {
                Header = headerText,
                Binding = new Binding(colKey),
                ElementStyle = elemStyle
            };
            if (colCount <= 8)
            {
                column.Width = new DataGridLength(colWeight, DataGridLengthUnitType.Star);
                column.MinWidth = 46;
            }
            else
            {
                column.Width = DataGridLength.Auto;
                column.MinWidth = 76;
            }
            TablePreviewGrid.Columns.Add(column);
        }

        foreach (var row in res.Grid)
        {
            var dr = dt.NewRow();
            for (int c = 0; c < colCount; c++)
                dr[c] = c < row.Count ? (row[c] ?? string.Empty) : string.Empty;
            dt.Rows.Add(dr);
        }

        TablePreviewGrid.ItemsSource = dt.DefaultView;
    }

    private void OnClose(object s, RoutedEventArgs e) => Close();
}
