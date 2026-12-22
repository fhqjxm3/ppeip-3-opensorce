using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using ppiep.Core;

namespace ppiep.Gui;

public partial class Table2ExcelWindow : Window
{
    public Func<string?>? PickTargetPath { get; set; }

    private bool EnsureTargetPath()
    {
        if (!string.IsNullOrWhiteSpace(_targetPath)) return true;
        if (PickTargetPath == null) return false;
        var picked = PickTargetPath();
        if (string.IsNullOrWhiteSpace(picked)) return false;
        _targetPath = picked!;
        return true;
    }

    private string _targetPath;
    private readonly string _sourceRevision;
    private TableSnapshot? _snapshot;
    private bool _syncing;

    public Func<TableSnapshot?>? SelectTable { get; set; }
    public Action<Action<TableSnapshot?, string?>>? RequestSelectTable { get; set; }
    public int? LossCount { get; private set; }

    public Table2ExcelWindow(string targetPath, string sourceRevision)
    {
        _targetPath = targetPath;
        _sourceRevision = sourceRevision;
        InitializeComponent();
        UpdateToggleStyles();
        ReportText.Text = string.IsNullOrWhiteSpace(targetPath)
            ? "대상: (저장 시 선택)\n도면에서 CAD TABLE을 선택한 뒤 [엑셀로 저장]을 누르세요."
            : "대상: " + targetPath;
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

        int vIdx = ValuePolicyBox?.SelectedIndex ?? 0;
        StyleBtn(BtnValDisplay, vIdx != 2);
        StyleBtn(BtnValFormula, vIdx == 2);

        int mIdx = MergePolicyBox?.SelectedIndex ?? 0;
        StyleBtn(BtnMergeKeep, mIdx == 0);
        StyleBtn(BtnMergeFlat, mIdx == 1);
    }

    private void OnSelectValDisplay(object sender, RoutedEventArgs e) => SetValuePolicy(0);
    private void OnSelectValFormula(object sender, RoutedEventArgs e) => SetValuePolicy(2);

    private void SetValuePolicy(int idx)
    {
        _syncing = true;
        ValuePolicyBox.SelectedIndex = idx;
        _syncing = false;
        UpdateToggleStyles();
        if (_snapshot != null) RenderSnapshotPreview(_snapshot);
    }

    private void OnSelectMergeKeep(object sender, RoutedEventArgs e) => SetMergePolicy(0);
    private void OnSelectMergeFlat(object sender, RoutedEventArgs e) => SetMergePolicy(1);

    private void SetMergePolicy(int idx)
    {
        _syncing = true;
        MergePolicyBox.SelectedIndex = idx;
        _syncing = false;
        UpdateToggleStyles();
    }

    private void OnPolicyComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _syncing) return;
        UpdateToggleStyles();
        if (_snapshot != null) RenderSnapshotPreview(_snapshot);
    }

    public void ApplySelectedTable(TableSnapshot? snap, string? errorMessage = null)
    {
        if (!string.IsNullOrEmpty(errorMessage))
        {
            SetError("표 읽기 실패: " + errorMessage);
            return;
        }
        if (snap == null)
        {
            SetInfo("표 선택이 취소되었습니다.");
            return;
        }

        _snapshot = snap;
        InfoText.Text = $"TABLE {snap.NumRows}×{snap.NumColumns} · 셀 {snap.Cells.Count}건";
        CollectText.Text = $"선택 완료 · {snap.NumRows}행 × {snap.NumColumns}열 (총 {snap.Cells.Count}셀)";
        ExportButtonText.Text = $"엑셀로 저장 ({snap.NumRows}×{snap.NumColumns})…";
        RenderSnapshotPreview(snap);
        SetInfo($"미리보기 준비 완료 — {snap.NumRows}행 × {snap.NumColumns}열 · [엑셀로 저장]을 누르세요.");

        ReportText.Text = string.Join("\n", new[] { $"수집 스냅샷 ({snap.NumRows}×{snap.NumColumns}):" }
            .Concat(snap.Cells.Take(30).Select(c =>
                $"  ({c.Row},{c.Col}) display=\"{c.DisplayText}\" formula={(c.HasFormula ? c.FormulaText : "-")} cache={c.CachedValue ?? "-"} type={c.TypeName}{(c.IsMerged ? " MERGED" : "")}")));
    }

    private void RenderSnapshotPreview(TableSnapshot snap)
    {
        bool useFormula = ValuePolicyBox.SelectedIndex == 2;
        bool useCached = ValuePolicyBox.SelectedIndex == 1;

        var matrix = new string[snap.NumRows, snap.NumColumns];
        int formulaCount = 0;
        int mergedCount = 0;
        foreach (var c in snap.Cells)
        {
            if (c.HasFormula) formulaCount++;
            if (c.IsMerged) mergedCount++;
            if (c.Row < 0 || c.Row >= snap.NumRows || c.Col < 0 || c.Col >= snap.NumColumns) continue;
            matrix[c.Row, c.Col] = useFormula && c.HasFormula
                ? (c.FormulaText ?? c.DisplayText)
                : (useCached && !string.IsNullOrEmpty(c.CachedValue) ? c.CachedValue! : c.DisplayText);
        }

        TablePreviewGrid.Columns.Clear();
        int dataStartRow = snap.NumRows > 1 ? 1 : 0;
        for (int col = 0; col < snap.NumColumns; col++)
        {
            string header = dataStartRow == 1 && !string.IsNullOrWhiteSpace(matrix[0, col])
                ? matrix[0, col]
                : $"열 {col + 1}";
            TablePreviewGrid.Columns.Add(new DataGridTextColumn
            {
                Header = header,
                Binding = new Binding($"[{col}]"),
                Width = new DataGridLength(1, DataGridLengthUnitType.Auto)
            });
        }

        var rows = new List<string[]>(Math.Max(0, snap.NumRows - dataStartRow));
        for (int r = dataStartRow; r < snap.NumRows; r++)
        {
            var arr = new string[snap.NumColumns];
            for (int col = 0; col < snap.NumColumns; col++)
                arr[col] = matrix[r, col] ?? string.Empty;
            rows.Add(arr);
        }
        TablePreviewGrid.ItemsSource = rows;

        GuidePanel.Visibility = Visibility.Collapsed;
        TablePreviewContainer.Visibility = Visibility.Visible;
        LogExpander.Visibility = Visibility.Visible;

        var badges = new List<PreviewKpiBadge>
        {
            new("표 크기", $"{snap.NumRows}행 × {snap.NumColumns}열"),
            new("셀 수", $"{snap.Cells.Count}개"),
            new("병합/수식", $"{mergedCount} / {formulaCount}")
        };
        EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, badges);
    }

    private void Select_Click(object sender, RoutedEventArgs e)
    {
        _snapshot = null;
        CountText.Text = "";
        if (RequestSelectTable != null)
        {
            RequestSelectTable((snap, err) => Dispatcher.BeginInvoke(new Action(() => ApplySelectedTable(snap, err))));
            return;
        }
        try
        {
            ApplySelectedTable(SelectTable?.Invoke());
        }
        catch (Exception ex)
        {
            ApplySelectedTable(null, ex.Message);
        }
    }

    private void Run_Click(object sender, RoutedEventArgs e)
    {
        if (_snapshot == null)
        {
            SetError("먼저 좌측 [도면에서 표 선택…]으로 변환할 CAD 표를 선택하세요.");
            return;
        }
        if (!EnsureTargetPath())
        {
            SetInfo("저장이 취소되었습니다 (원본 도면 변경 없음).");
            return;
        }
        try
        {
            var policy = ValuePolicyBox.SelectedIndex switch { 1 => TableCellValuePolicy.CachedValue, 2 => TableCellValuePolicy.FormulaText, _ => TableCellValuePolicy.Display };
            var merge = MergePolicyBox.SelectedIndex == 1 ? TableMergePolicy.FlattenLedger : TableMergePolicy.PreserveMerge;
            var targetMode = TargetModeBox.SelectedIndex == 1 ? TextTargetMode.ExistingRange : TextTargetMode.NewWorkbook;
            TargetConflictPolicy? conflict = ConflictBox.SelectedIndex switch { 1 => TargetConflictPolicy.SeparateName, 2 => TargetConflictPolicy.Replace, _ => null };
            int startRow = int.TryParse((StartRowBox.Text ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int sr) ? sr : 0;
            var req = new Table2ExcelRequest(_snapshot, policy, merge, targetMode, SheetBox.Text.Trim(), startRow,
                _sourceRevision, _targetPath, conflict);
            var result = Table2ExcelEngine.Run(req);
            var lines = new List<string>();
            if (result.Errors.Count > 0)
            {
                lines.Add("오류(기존 도면 유지):");
                lines.AddRange(result.Errors.Select(x => "  ✗ " + x));
                SetError("저장 실패: " + result.Errors[0]);
            }
            lines.Add("손실 기록 " + result.Losses.Count + "건:");
            lines.AddRange(result.Losses.Take(50).Select(l => $"  ({l.Row},{l.Col}) {l.Kind}: {l.Detail}"));
            if (result.Errors.Count == 0)
            {
                lines.Add("저장 경로: " + result.TargetPath);
                lines.Add(result.Receipt);
                LossCount = result.Losses.Count;
                CountText.Text = $"저장 완료 (손실 {result.Losses.Count}건)";
                SetInfo($"엑셀 저장 완료 — {result.TargetPath}");
            }
            ReportText.Text = string.Join("\n", lines);
            LogExpander.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            SetError("저장 실패(도면 변경 없음): " + ex.Message);
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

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
