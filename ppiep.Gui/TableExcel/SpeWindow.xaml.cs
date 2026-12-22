using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using Microsoft.Win32;
using ppiep.Core;

namespace ppiep.Gui;

public partial class SpeWindow : Window
{
    private readonly IReadOnlyList<SpeOccurrence> _occurrences;
    private readonly Action _checkDrawing;
    private readonly Func<string, string, IReadOnlyList<ConduitHydraulicData>>? _readNetworkEdits;
    private (string Path, string Revision, IReadOnlyList<ConduitHydraulicData> Changes)? _drawingView;
    private SwmmPipeWorkbook? _preview;
    private SwmmDrawingInp? _inpPreview;
    public string? SavedPath { get; private set; }

    public SpeWindow(IReadOnlyList<SpeOccurrence> occurrences, Action checkDrawing,
        Func<string, string, IReadOnlyList<ConduitHydraulicData>>? readNetworkEdits = null)
    {
        _occurrences = occurrences;
        _checkDrawing = checkDrawing;
        _readNetworkEdits = readNetworkEdits;
        InitializeComponent();
        Heading.Text = $"엑셀은 선택한 관로 {occurrences.Count}개, 새 INP는 현재 도면 공간의 연결된 변경값을 저장합니다.";
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "SWMM 입력 파일 (*.inp)|*.inp", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true) SourceBox.Text = dialog.FileName;
    }

    private void OnSettingsChanged(object sender, RoutedEventArgs e)
    {
        _preview = null;
        _inpPreview = null;
        if (SaveButton == null || SaveInpButton == null) return;
        SaveButton.IsEnabled = SaveInpButton.IsEnabled = false;
        ResultBox.Clear();
        StatusText.Text = "현재 설정으로 미리 보기를 다시 확인하세요.";
    }

    private void OnPlan(object sender, RoutedEventArgs e)
    {
        _preview = null;
        _inpPreview = null;
        _drawingView = null;
        SaveButton.IsEnabled = SaveInpButton.IsEnabled = false;
        ResultBox.Clear();

        try
        {
            string input = SourceBox.Text.Trim();
            string? path = input.Length == 0 ? null : input;
            if (path != null && !string.Equals(Path.GetExtension(path), ".inp", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("SWMM .inp 파일을 지정하세요.");
            var grain = GrainBox.SelectedIndex == 0 ? SpeGrain.Occurrence : SpeGrain.Link;
            byte[]? bytes = path == null ? null : File.ReadAllBytes(path);
            IReadOnlyList<ConduitHydraulicData>? edits = null;
            if (path != null && bytes != null && _readNetworkEdits != null)
            {
                string revision = SwmmSnapshotParser.Sha256Hex(bytes);
                edits = _readNetworkEdits(path, revision);
                _drawingView = (path, revision, edits);
            }
            var text = new StringBuilder();
            if (GrainBox.SelectedIndex >= 0)
            {
                _preview = SwmmPipeWorkbook.Preview(_occurrences, grain, path, bytes,
                    BindBox.IsChecked == true, drawingOverrides: edits);
                var plan = _preview.Plan;
                foreach (var error in plan.Errors) text.AppendLine(error);
                foreach (var row in plan.Rows)
                    text.AppendLine($"{row.BindingId} · {row.IdText} · 수리 길이 " +
                        (row.HydraulicLength?.ToString("G", CultureInfo.CurrentCulture) ?? "미확인"));
                foreach (var issue in plan.UnmappedDiagnostics)
                    text.AppendLine(issue.Replace("DUPLICATE_LINK_ROW_REJECTED:", "중복 관로 ID")
                        .Replace("UNMAPPED_FIELD_DIAGNOSTIC:", "XData 원본 시트에 보존"));
                SaveButton.IsEnabled = plan.Errors.Count == 0 && plan.Rows.Count != 0;
            }
            if (bytes != null && edits != null && edits.Count > 0)
            {
                try
                {
                    _inpPreview = SwmmDrawingInp.Build(bytes, edits);
                    SaveInpButton.IsEnabled = true;
                    text.AppendLine($"새 INP에 저장할 도면 변경값 · 관로 {_inpPreview.ChangedConduits}개");
                }
                catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is InvalidDataException)
                {
                    text.AppendLine("새 INP를 만들 수 없습니다. " + ex.Message);
                }
            }
            ResultBox.Text = text.ToString();
            StatusText.Text = SaveButton.IsEnabled || SaveInpButton.IsEnabled
                ? "저장할 파일 형식을 선택하세요." : "INP 또는 엑셀 행 기준을 확인하세요.";
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (_preview == null || !SaveButton.IsEnabled) return;
        try
        {
            var dialog = new SaveFileDialog { Filter = "Excel 통합 문서 (*.xlsx)|*.xlsx", OverwritePrompt = false };
            if (dialog.ShowDialog(this) != true) return;
            RequireCurrentDrawing();
            string receipt = _preview.SaveNew(dialog.FileName);
            SavedPath = dialog.FileName;
            StatusText.Text = "엑셀 파일을 저장했습니다.";
            ResultBox.AppendText(Environment.NewLine + "엑셀 " + SavedPath + Environment.NewLine + "저장 기록 " + receipt);
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void OnSaveInp(object sender, RoutedEventArgs e)
    {
        if (_inpPreview == null || !SaveInpButton.IsEnabled || _drawingView is not { } view) return;
        try
        {
            var dialog = new SaveFileDialog
            {
                Filter = "SWMM 입력 (*.inp)|*.inp", OverwritePrompt = false,
                InitialDirectory = Path.GetDirectoryName(Path.GetFullPath(view.Path)),
                FileName = Path.GetFileNameWithoutExtension(view.Path) + "-ppiep.inp",
            };
            if (dialog.ShowDialog(this) != true) return;
            RequireCurrentDrawing();
            string receipt = _inpPreview.SaveNew(view.Path, dialog.FileName);
            SavedPath = dialog.FileName;
            StatusText.Text = "새 INP를 저장했습니다.";
            ResultBox.AppendText(Environment.NewLine + "INP " + SavedPath + Environment.NewLine + "저장 기록 " + receipt);
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }

    private void RequireCurrentDrawing()
    {
        _checkDrawing();
        if (_drawingView is { } view && !_readNetworkEdits!(view.Path, view.Revision).SequenceEqual(view.Changes))
            throw new InvalidOperationException("미리 보기 이후 도면의 관로 연결값이 바뀌었습니다.");
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
