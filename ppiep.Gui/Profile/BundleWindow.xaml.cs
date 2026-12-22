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

public partial class BundleWindow : Window
{
    public BundleWindow()
    {
        InitializeComponent();
        NoteText.Text = FlowBundlePack.ManifestNote;
    }

    private void BrowseSource_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "수리계산 시트 선택",
            Filter = "Excel 파일 (*.xlsx)|*.xlsx|모든 파일 (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog() != true) return;
        SourcePath.Text = dlg.FileName;
        string name = Path.GetFileName(dlg.FileName);
        InfoText.Text = $"선택됨: {name}";
        SourceSummaryText.Text = $"선택 완료 · {name} · 시트 '{SheetName.Text.Trim()}'";
        SetStatus($"준비 완료 — {name} · [번들 ZIP 생성]을 누르세요.", isError: false);
    }

    private void BrowseMapping_Click(object sender, RoutedEventArgs e) =>
        Pick(MappingPath, "JSON 파일 (*.json)|*.json|모든 파일 (*.*)|*.*", "열 매핑 JSON 선택");

    private void BrowseStation_Click(object sender, RoutedEventArgs e) =>
        Pick(StationPath, "JSON 파일 (*.json)|*.json|모든 파일 (*.*)|*.*", "측점 JSON 선택");

    private static void Pick(TextBox target, string filter, string title)
    {
        var dlg = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true };
        if (dlg.ShowDialog() == true) target.Text = dlg.FileName;
    }

    private void Run_Click(object sender, RoutedEventArgs e)
    {
        ClearResult();
        SetStatus("번들 생성 준비 중...", isError: false);
        try
        {
            if (string.IsNullOrWhiteSpace(SourcePath.Text))
                throw new ArgumentException("먼저 좌측 [엑셀 파일 선택…]으로 수리계산 .xlsx 파일을 선택하세요.");

            byte[] xlsx = ReadRequired(SourcePath.Text, "수리계산 시트", InputGuards.MaxXlsxBytes);
            string sheet = string.IsNullOrWhiteSpace(SheetName.Text) ? "수리" : SheetName.Text.Trim();
            var mapping = ReadMapping(MappingPath.Text);
            var steps = ParseSteps(StepsText.Text);
            byte[]? stationRaw = string.IsNullOrWhiteSpace(StationPath.Text)
                ? null : ReadRequired(StationPath.Text, "측점 JSON", InputGuards.MaxStationJsonBytes);
            string unit = UnitBox.Text.Trim();
            string start = StartBox.Text.Trim();
            string datum = DatumBox.Text.Trim();
            bool allowCached = AllowCachedBox.IsChecked == true;
            bool columnMode = ColumnModeBox.IsChecked == true;
            int? firstRow = null, lastRow = null;
            if (columnMode)
            {
                firstRow = ParseRow(FirstRowBox.Text, "시작 데이터 행");
                lastRow = ParseRow(LastRowBox.Text, "끝 데이터 행");
            }

            var dlg = new SaveFileDialog
            {
                Title = "검토 번들 ZIP 저장",
                Filter = "ZIP 번들 (*.zip)|*.zip",
                FileName = "review_bundle.zip",
                OverwritePrompt = false
            };
            if (dlg.ShowDialog() != true)
            {
                SetStatus("번들 저장이 취소되었습니다.", isError: false);
                return;
            }

            var (zip, receiptJson) = FlowBundlePack.Pack(
                xlsx, sheet, mapping, steps, unit, start, datum, stationRaw, allowCached,
                columnMode, firstRow, lastRow);

            string receiptPath = ReviewOutput.SaveNew(dlg.FileName, zip, receiptJson);

            FillReceipt(receiptJson, dlg.FileName, receiptPath);
            NoteText.Text = FlowBundlePack.ManifestNote;
            SetStatus($"번들 생성 완료 — {dlg.FileName}", isError: false);
            MessageBox.Show(this,
                "종단 검토 패키지(ZIP) 생성이 완료되었습니다.\n저장 위치: " + dlg.FileName + "\n상세 내역 파일: " + receiptPath,
                "빠이프", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ClearResult();
            SetStatus("번들 생성 실패: " + ex.Message, isError: true);
            MessageBox.Show(this, ex.Message, "빠이프 — 입력 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static byte[] ReadRequired(string path, string label, long maxBytes)
        => InputGuards.ReadFileBounded(path, maxBytes, label);

    private static int ParseRow(string text, string label)
    {
        if (!int.TryParse(text.Trim(), out int n))
            throw new ArgumentException($"{label}은(는) 정수여야 합니다.");
        return n;
    }

    private static IReadOnlyDictionary<string, string>? ReadMapping(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        return BundleInputs.ParseMapping(
            InputGuards.ReadFileBounded(path, InputGuards.MaxMappingJsonBytes, "열 매핑"));
    }

    private static IReadOnlyList<(string LinkId, string Direction)> ParseSteps(string text) =>
        BundleInputs.ParseSteps(text);

    private void FillReceipt(byte[] receiptJson, string zipPath, string receiptPath)
    {
        using var doc = JsonDocument.Parse(receiptJson);
        var r = doc.RootElement;
        string status = r.GetProperty("status").GetString() ?? "";
        int visits = r.GetProperty("visit_count").GetInt32();
        int missing = r.GetProperty("missing_count").GetInt32();
        int cached = r.GetProperty("cached_formula_count").GetInt32();
        SumStatus.Text = status == "NEW_REVIEW_BUNDLE" ? "상태: 정상 생성 완료" : "상태: " + status;
        SumStatus.Foreground = status == "NEW_REVIEW_BUNDLE"
            ? new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80))
            : new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
        SumVisits.Text = "측점·절점 수: " + visits;
        SumMissing.Text = "누락: " + missing;
        SumCached.Text = "캐시수식: " + cached;
        SumOutput.Text = "저장 파일: " + zipPath;
        ReceiptText.Text = string.Join(Environment.NewLine, new[]
        {
            $"처리 상태: {(status == "NEW_REVIEW_BUNDLE" ? "정상 생성 완료" : status)}",
            $"측점·절점 수: {visits}개소 · 누락: {missing}건 · 캐시 수식: {cached}건",
            $"저장 파일: {zipPath}",
            $"상세 내역: {receiptPath}",
        });
        GuidePanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Visible;
    }

    private void ClearResult()
    {
        SumStatus.Text = SumVisits.Text = SumMissing.Text = SumCached.Text = SumOutput.Text = "";
        ReceiptText.Text = "";
        GuidePanel.Visibility = Visibility.Visible;
        ResultPanel.Visibility = Visibility.Collapsed;
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        SourcePath.Text = MappingPath.Text = StationPath.Text = "";
        SheetName.Text = "수리";
        StepsText.Text = "P FORWARD\nQ FORWARD";
        UnitBox.Text = "m"; StartBox.Text = "0"; DatumBox.Text = "DATUM";
        AllowCachedBox.IsChecked = false;
        ColumnModeBox.IsChecked = false;
        FirstRowBox.Text = "2"; LastRowBox.Text = "4";
        InfoText.Text = "수리계산 엑셀 선택 대기";
        SourceSummaryText.Text = "수리계산 .xlsx 파일을 선택하면 관망 진단(PPDIAG)용 검토 번들(ZIP)을 생성합니다.";
        ClearResult();
        SetStatus("초기화됨 — 수리계산 엑셀을 선택하세요.", isError: false);
        NoteText.Text = FlowBundlePack.ManifestNote;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void SetStatus(string msg, bool isError)
    {
        ErrorText.Text = msg;
        if (isError)
            ErrorText.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
        else
            ErrorText.SetResourceReference(TextBlock.ForegroundProperty, "Host.SubText");
    }
}
