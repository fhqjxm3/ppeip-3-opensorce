using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using ppiep.Core;

namespace ppiep.Gui;

public partial class CrossFileWindow : Window
{
    public sealed record SectionRowView(
        string SectionId, string StationId, string Chainage,
        int OffsetCount, string CenterZ, string CenterProvenance);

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

    private string _sourcePath = "";
    private string _targetPath = "";
    private string _sourceRevision = "";
    private bool _syncing;

        public int? SectionCount { get; private set; }

    public CrossFileWindow(string sourcePath = "", string targetPath = "")
    {
        _targetPath = targetPath ?? "";
        InitializeComponent();
        UpdateToggleStyles();
        if (!string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath))
        {
            LoadSourceFile(sourcePath);
        }
        else
        {
            ReportText.Text = "원본 종단양식(.xlsx)을 좌측 [종단 엑셀 선택…]에서 선택하세요.";
        }
    }

    private void LoadSourceFile(string path)
    {
        _sourcePath = path;
        _sourceRevision = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(path));
        string fileName = Path.GetFileName(path);
        SourcePathBox.Text = path;
        SourcePathBox.ToolTip = path;
        InfoText.Text = $"{fileName} (rev {_sourceRevision.Substring(0, 8)})";
        SourceDescText.Text = $"원본 준비됨: {fileName} · 해시 {_sourceRevision.Substring(0, 12)}…";
        ReportText.Text = "원본: " + path
            + "\n대상: " + (string.IsNullOrWhiteSpace(_targetPath) ? "(생성 시 지정)" : _targetPath)
            + "\nrevision: " + _sourceRevision.Substring(0, 16) + "…\n폭·간격·부호 규약을 확인하고 [횡단 파일 생성]을 누르세요.";
        SetInfo($"원본 선택됨: {fileName} — 폭·간격을 확인하고 [횡단 파일 생성]을 누르세요.");
    }

    private void BrowseSource_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "원본 종단양식 Excel 선택(읽기 전용)",
            Filter = "Excel 파일 (*.xlsx)|*.xlsx|모든 파일 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            LoadSourceFile(dlg.FileName);
        }
        catch (Exception ex)
        {
            SetError("원본 파일 읽기 실패: " + ex.Message);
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

        int idx = ConventionBox?.SelectedIndex ?? 0;
        StyleBtn(BtnConvSigned, idx == 0);
        StyleBtn(BtnConvAbs, idx == 1);
    }

    private void OnSelectConvSigned(object sender, RoutedEventArgs e) => SetConvention(0);
    private void OnSelectConvAbs(object sender, RoutedEventArgs e) => SetConvention(1);

    private void SetConvention(int idx)
    {
        _syncing = true;
        ConventionBox.SelectedIndex = idx;
        _syncing = false;
        UpdateToggleStyles();
    }

    private void OnConventionComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _syncing) return;
        UpdateToggleStyles();
    }

    private static double Num(TextBox box, string name)
    {
        if (!double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
            throw new InvalidOperationException(name + " 숫자 명시 필수.");
        return v;
    }

    private void Generate_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_sourcePath) || !File.Exists(_sourcePath))
        {
            SetError("먼저 1단계에서 원본 종단양식 엑셀(.xlsx) 파일을 선택하세요.");
            return;
        }
        if (!EnsureTargetPath())
        {
            SetInfo("대상 파일 지정이 취소되었습니다 (원본 불변).");
            return;
        }
        try
        {
            if (!int.TryParse(StartRowBox.Text, out int sr) || !int.TryParse(EndRowBox.Text, out int er) || sr > er)
                throw new InvalidOperationException("행 범위 정수 명시 필수.");
            var mapping = new CrossSourceMapping(
                SheetBox.Text.Trim(),
                IdColBox.Text.Trim().ToUpperInvariant(),
                ChColBox.Text.Trim().ToUpperInvariant(),
                ZColBox.Text.Trim().ToUpperInvariant(),
                sr, er);
            var convention = ConventionBox.SelectedIndex == 1
                ? OffsetConvention.AbsoluteDistance
                : OffsetConvention.LeftNegativeRightPositive;
            var basis = BasisBox.SelectedIndex == 1
                ? OffsetBasis.LeftEdge
                : OffsetBasis.Centerline;
            TargetConflictPolicy? policy = ConflictBox.SelectedIndex switch
            {
                1 => TargetConflictPolicy.SeparateName,
                2 => TargetConflictPolicy.Replace,
                _ => null,
            };
            double leftW = Num(LeftBox, "좌폭");
            double rightW = Num(RightBox, "우폭");
            double step = Num(StepBox, "간격(Step)");
            double shift = Num(ShiftBox, "이동(Shift)");

            var req = new CrossSectionRequest(
                RouteBox.Text.Trim(), mapping,
                leftW, rightW, step, shift,
                convention, basis,
                UnitBox.Text.Trim(), DatumBox.Text.Trim(), _sourceRevision,
                _targetPath, policy);
            var result = CrossSectionGenerator.Generate(
                _sourcePath, req,
                RoleCenterCheck.IsChecked == true, SourceDatumBox.Text.Trim());

            var lines = new List<string>();
            if (result.Errors.Count > 0)
            {
                lines.Add("오류(생성 거절·원본 불변):");
                lines.AddRange(result.Errors.Select(x => "  ✗ " + x));
                ReportText.Text = string.Join("\n", lines);
                LogExpander.Visibility = Visibility.Visible;
                LogExpander.IsExpanded = true;
                SetError("생성 거절: " + result.Errors[0]);
                return;
            }

            var gridRows = result.Sections.Select(s => new SectionRowView(
                s.SectionId,
                s.StationId,
                s.Chainage.ToString("0.###", CultureInfo.InvariantCulture),
                s.Offsets.Count,
                s.CenterZ.HasValue ? s.CenterZ.Value.ToString("0.###", CultureInfo.InvariantCulture) : "NULL",
                s.CenterProvenance)).ToList();
            SectionsGrid.ItemsSource = gridRows;
            GuidePanel.Visibility = Visibility.Collapsed;
            TablePreviewContainer.Visibility = Visibility.Visible;

            lines.Add("section " + result.Sections.Count + "건:");
            foreach (var s in result.Sections)
            {
                lines.Add($"  {s.SectionId} station={s.StationId} chainage={s.Chainage} offsets={s.Offsets.Count}");
                lines.Add("    " + s.CenterProvenance);
            }
            lines.Add("대상: " + result.TargetPath);
            lines.Add("manifest: " + result.ManifestPath);
            lines.Add(result.Receipt);
            ReportText.Text = string.Join("\n", lines);
            LogExpander.Visibility = Visibility.Visible;

            SectionCount = result.Sections.Count;
            CountText.Text = $"단면 {result.Sections.Count}건 생성 완료";
            SetInfo($"횡단 템플릿 생성 완료 — {result.TargetPath}");

            EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, new[]
            {
                new PreviewKpiBadge("생성 단면", $"{result.Sections.Count}건"),
                new PreviewKpiBadge("좌/우 폭", $"{leftW:0.##} / {rightW:0.##} {UnitBox.Text.Trim()}"),
                new PreviewKpiBadge("간격(Step)", $"{step:0.##} {UnitBox.Text.Trim()}"),
                new PreviewKpiBadge("부호 규약", convention == OffsetConvention.AbsoluteDistance ? "절대거리" : "좌−/우+"),
            });

            MessageBox.Show(this,
                $"횡단 template 생성 완료 {result.Sections.Count}건 (미표본 NULL·원본 불변·manifest 기록).\n{result.TargetPath}",
                "빠이프", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            LogExpander.Visibility = Visibility.Visible;
            SetError("생성 실패(원본 불변): " + ex.Message);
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
