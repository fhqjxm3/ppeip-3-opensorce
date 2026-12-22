using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ppiep.Core;

namespace ppiep.Gui;

public partial class SwmmRunWindow
{
    private SwmmDiameterStudyResult? _diameterStudy;

    public sealed class DiameterEditRow
    {
        public string Id { get; }
        public double Current { get; }
        public string Proposed { get; set; } = "";

        public DiameterEditRow(SwmmCircularConduit conduit)
        {
            Id = conduit.Id;
            Current = conduit.Diameter;
        }
    }

    private void ResetDiameterStudy()
    {
        DiameterTab.IsEnabled = false;
        RunStudyButton.IsEnabled = false;
        DiameterGrid.ItemsSource = null;
        ClearDiameterStudy("기준 해석을 실행하세요.");
    }

    private void ConfigureDiameterStudy(SwmmPipelineResult baseline)
    {
        if (baseline.VerifiedEvidence == null || baseline.VerifiedInputText == null) return;
        DiameterTab.IsEnabled = true;
        if (baseline.ParsedReport?.HasCompleteFloodingSummary != true)
        {
            ClearDiameterStudy("기준 RPT의 범람 요약이 없어 대안을 비교할 수 없습니다.");
            return;
        }

        try
        {
            var rows = SwmmDiameterStudy.ListCircularConduits(baseline.VerifiedInputText)
                .Select(conduit => new DiameterEditRow(conduit)).ToArray();
            string unit = baseline.ParsedReport.FlowUnits is "CFS" or "GPM" or "MGD" ? "ft" : "m";
            ExistingDiameterColumn.Header = $"기준 관경 ({unit})";
            ProposedDiameterColumn.Header = $"대안 관경 ({unit})";
            StudyInstructions.Text = $"변경할 관로에만 대안 관경({unit})을 입력하세요. 기준 INP의 강우·유입·해석 설정을 사용합니다.";
            DiameterGrid.ItemsSource = rows;
            RunStudyButton.IsEnabled = rows.Length != 0;
            ClearDiameterStudy(rows.Length == 0 ? "비교에 사용할 원형 관로가 없습니다." : "대안을 해석하면 범람 이동과 방류구 유량 변화를 확인할 수 있습니다.");
        }
        catch (Exception ex)
        {
            ClearDiameterStudy("기준 관경을 읽을 수 없습니다. " + ex.Message);
        }
    }

    private void OnDiameterEdit(object sender, DataGridBeginningEditEventArgs e) =>
        ClearDiameterStudy("관경 변경을 적용한 뒤 대안을 해석하세요.");

    private void ClearDiameterStudy(string message)
    {
        _diameterStudy = null;
        SaveStudyButton.IsEnabled = false;
        SaveHandoffButton.IsEnabled = false;
        StudySummary.Text = message;
    }

    private async void OnRunDiameterStudy(object sender, RoutedEventArgs e)
    {
        var baseline = PipelineResult;
        if (baseline?.VerifiedEvidence == null || DiameterGrid.ItemsSource is not IEnumerable<DiameterEditRow> rows) return;
        ClearDiameterStudy("");
        if (!DiameterGrid.CommitEdit(DataGridEditingUnit.Cell, true) ||
            !DiameterGrid.CommitEdit(DataGridEditingUnit.Row, true))
        {
            StudySummary.Text = "관경 입력을 확인하세요.";
            return;
        }
        if (!double.TryParse(TimeoutBox.Text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out double timeout))
        {
            StudySummary.Text = "제한시간을 숫자로 입력하세요.";
            return;
        }

        var requested = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var row in rows.Where(row => !string.IsNullOrWhiteSpace(row.Proposed)))
        {
            if (!double.TryParse(row.Proposed, NumberStyles.Float, CultureInfo.CurrentCulture, out double number) ||
                !(number > 0) || double.IsInfinity(number))
            {
                StudySummary.Text = $"{row.Id}의 대안 관경은 양수로 입력하세요.";
                return;
            }
            requested.Add(row.Id, number);
        }

        using var token = new CancellationTokenSource();
        _cts = token;
        SetBusyState(true);
        StudySummary.Text = "기준과 같은 조건에서 대안을 해석하고 있습니다.";
        try
        {
            var result = await PpapSwmmPipeline.RunDiameterStudyAsync(baseline, requested, timeout, token.Token);
            if (result.Comparison == null)
            {
                StudySummary.Text = "대안 비교 중단" + Environment.NewLine + result.Alternative.RunResult.Receipt;
                return;
            }
            _diameterStudy = result;
            StudySummary.Text = FormatStudy(result);
            SaveStudyButton.IsEnabled = true;
            SaveHandoffButton.IsEnabled = true;
        }
        catch (OperationCanceledException)
        {
            StudySummary.Text = "대안 해석을 취소했습니다.";
        }
        catch (Exception ex)
        {
            StudySummary.Text = "대안 비교를 만들 수 없습니다. " + ex.Message;
        }
        finally
        {
            _cts = null;
            SetBusyState(false);
        }
    }

    private static string FormatStudy(SwmmDiameterStudyResult study)
    {
        var result = study.Comparison!;
        string changed = $"{study.Plan.Changes.Count}개 관로 변경 · 유량 {result.FlowUnits}";
        string continuity = $"연속성 한도 ±{Number(study.Baseline.VerifiedEvidence!.ContinuityLimit)}%";
        string flood = $"범람 체적 {Number(result.BaselineFloodVolume)} → {Number(result.AlternativeFloodVolume)} {result.VolumeUnit} (RPT 합계)";
        string ShowIds(IReadOnlyList<string> ids) => ids.Count == 0 ? "없음" :
            string.Join(", ", ids.Take(6)) + (ids.Count > 6 ? $" 외 {ids.Count - 6}개" : "");
        string resolved = $"범람 해소 {ShowIds(result.ResolvedFlooded)}";
        string created = $"신규 범람 {ShowIds(result.NewFlooded)}";
        var outfalls = result.Outfalls.OrderByDescending(row => Math.Abs(row.PeakDelta)).Take(5)
            .Select(row => $"{row.Id}  {Number(row.BaselinePeak)} → {Number(row.AlternativePeak)} {result.FlowUnits}"
                + $"  ({row.PeakDelta.ToString("+0.###;-0.###;0", CultureInfo.InvariantCulture)})");
        var lines = new[] { changed, continuity, "", flood, created, resolved, "", "방류구 첨두유량 (대안 − 기준)" }
            .Concat(outfalls)
            .Concat(new[] { "", "전체 수치와 실행 기록은 비교표에서 확인할 수 있습니다." });
        return string.Join(Environment.NewLine, lines);
    }

    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private void OnExportDiameterStudy(object sender, RoutedEventArgs e)
    {
        var study = _diameterStudy;
        if (study?.Comparison == null) return;
        var dialog = new SaveFileDialog
        {
            Filter = "Excel 통합 문서 (*.xlsx)|*.xlsx",
            FileName = $"ppiep_관경대안_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx",
            DefaultExt = ".xlsx",
            InitialDirectory = study.Alternative.RunResult.RunDir,
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            SwmmDiameterStudyExporter.ExportXlsx(dialog.FileName, study);
            PreviewText.Text = "관경 대안 비교표를 저장했습니다.";
        }
        catch (Exception ex)
        {
            StudySummary.Text = "비교표를 저장할 수 없습니다. " + ex.Message;
        }
    }
}
