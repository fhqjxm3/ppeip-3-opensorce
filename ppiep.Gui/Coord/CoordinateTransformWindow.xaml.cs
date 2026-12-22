using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using ppiep.Core;

namespace ppiep.Gui;

public partial class CoordinateTransformWindow : Window
{
    public sealed record CoordRowView(int Row, string RawX, string RawY, string OutX, string OutY, string Status);

    public string Receipt { get; private set; } = "";
    public string OutputPath { get; private set; } = "";
    private bool _syncing;

    public CoordinateTransformWindow()
    {
        InitializeComponent();
        UpdateToggleStyles();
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
        int mIdx = ModeBox?.SelectedIndex ?? 1;
        StyleToggleButton(BtnModePlan, mIdx == 1);
        StyleToggleButton(BtnModeEdit, mIdx == 2);

        bool p5186To4326 = string.Equals(SrcCrsBox?.Text.Trim(), "EPSG:5186", StringComparison.OrdinalIgnoreCase)
            && string.Equals(TgtCrsBox?.Text.Trim(), "EPSG:4326", StringComparison.OrdinalIgnoreCase);
        bool p4326To5186 = string.Equals(SrcCrsBox?.Text.Trim(), "EPSG:4326", StringComparison.OrdinalIgnoreCase)
            && string.Equals(TgtCrsBox?.Text.Trim(), "EPSG:5186", StringComparison.OrdinalIgnoreCase);
        StyleToggleButton(BtnPreset5186To4326, p5186To4326);
        StyleToggleButton(BtnPreset4326To5186, p4326To5186);
    }

    private void OnPreset5186To4326(object sender, RoutedEventArgs e)
    {
        SrcCrsBox.Text = "EPSG:5186";
        TgtCrsBox.Text = "EPSG:4326";
        SrcAxisBox.Text = "EN";
        TgtAxisBox.Text = "LonLat";
        SrcUnitBox.Text = "metre";
        TgtUnitBox.Text = "degree";
        OperationBox.Text = "korea-geodetic";
        DigitsBox.Text = "6";
        UpdateToggleStyles();
        SetInfo("프리셋 적용: 중부원점(EPSG:5186, m) → WGS84(EPSG:4326, deg)");
    }

    private void OnPreset4326To5186(object sender, RoutedEventArgs e)
    {
        SrcCrsBox.Text = "EPSG:4326";
        TgtCrsBox.Text = "EPSG:5186";
        SrcAxisBox.Text = "LonLat";
        TgtAxisBox.Text = "EN";
        SrcUnitBox.Text = "degree";
        TgtUnitBox.Text = "metre";
        OperationBox.Text = "korea-geodetic";
        DigitsBox.Text = "3";
        AoiBox.Text = "";
        UpdateToggleStyles();
        SetInfo("프리셋 적용: WGS84(EPSG:4326, deg) → 중부원점(EPSG:5186, m)");
    }

    private void OnSelectModePlan(object sender, RoutedEventArgs e) => SetMode(1);
    private void OnSelectModeEdit(object sender, RoutedEventArgs e) => SetMode(2);

    private void SetMode(int idx)
    {
        _syncing = true;
        ModeBox.SelectedIndex = idx;
        _syncing = false;
        UpdateToggleStyles();
    }

    private void OnModeComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _syncing) return;
        UpdateToggleStyles();
    }

    private void OnBrowseSrc(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Title = "원본 xlsx(읽기 전용)", Filter = "Excel (*.xlsx)|*.xlsx|모든 파일 (*.*)|*.*" };
        if (d.ShowDialog(this) == true)
        {
            SrcBox.Text = d.FileName;
            SrcBox.ToolTip = d.FileName;
            InfoText.Text = Path.GetFileName(d.FileName);
            SetInfo($"원본 선택됨: {Path.GetFileName(d.FileName)}");
        }
    }

    private void OnLoadSample(object s, RoutedEventArgs e)
    {
        try
        {
            string sampleDir = Path.Combine(DefaultPaths.OutputDirectory, "samples");
            string path = SpatialMinimapSceneBuilder.SaveSampleSurveyWorkbook(sampleDir, forTransform: true);
            SrcBox.Text = path;
            SrcBox.ToolTip = path;
            SheetBox.Text = "Sheet1";
            XColBox.Text = "B";
            YColBox.Text = "C";
            StartRowBox.Text = "2";
            EndRowBox.Text = "7";
            SetMode(1);
            OnPreset5186To4326(s, e);
            InfoText.Text = Path.GetFileName(path);
            OnRun(s, e);
        }
        catch (Exception ex)
        {
            ShowError("기준 좌표 생성 오류: " + ex.Message);
        }
    }

    private void OnBrowseOut(object s, RoutedEventArgs e)
    {
        var d = new SaveFileDialog { Title = "출력 새 파일", Filter = "Excel (*.xlsx)|*.xlsx", OverwritePrompt = false };
        if (d.ShowDialog(this) == true)
        {
            OutPathBox.Text = d.FileName;
            OutPathBox.ToolTip = d.FileName;
        }
    }

    private void OnRun(object s, RoutedEventArgs e)
    {
        try
        {
            int si = StageBox.SelectedIndex, wi = WriteBox.SelectedIndex, ci = CommitBox.SelectedIndex, mi = ModeBox.SelectedIndex;
            if (si < 1 || wi < 1 || ci < 1 || mi < 1) { ShowError("단계/쓰기 대상/commit/모드 명시 선택 필수(기본값 금지)."); return; }
            if (!int.TryParse(StartRowBox.Text, out int sr) || !int.TryParse(EndRowBox.Text, out int er) ||
                !int.TryParse(DigitsBox.Text, out int digits))
            { ShowError("시작행/끝행/표시 자릿수 정수 필수."); return; }
            if (!double.TryParse(OffXBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double ox) ||
                !double.TryParse(OffYBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double oy))
            { ShowError("offset X/Y 수치 필수(0=무offset)."); return; }
            double? aminx = null, aminy = null, amaxx = null, amaxy = null;
            if (!string.IsNullOrWhiteSpace(AoiBox.Text))
            {
                var ap = AoiBox.Text.Split(',');
                if (ap.Length != 4 || !double.TryParse(ap[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double m1) ||
                    !double.TryParse(ap[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double m2) ||
                    !double.TryParse(ap[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double m3) ||
                    !double.TryParse(ap[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double m4))
                { ShowError("AOI는 minx,miny,maxx,maxy 4수치."); return; }
                aminx = m1; aminy = m2; amaxx = m3; amaxy = m4;
            }
            var req = new CoordTransformRequest(SrcBox.Text.Trim(), SheetBox.Text.Trim(), sr, er,
                XColBox.Text.Trim(), YColBox.Text.Trim(), SrcCrsBox.Text.Trim(), TgtCrsBox.Text.Trim(),
                SrcAxisBox.Text.Trim(), TgtAxisBox.Text.Trim(), SrcUnitBox.Text.Trim(), TgtUnitBox.Text.Trim(),
                EpochBox.Text.Trim(), OperationBox.Text.Trim(), "", aminx, aminy, amaxx, amaxy,
                ox, oy, OffUnitBox.Text.Trim(), (CoordOffsetStage)(si - 1),
                OutXBox.Text.Trim(), OutYBox.Text.Trim(), (CoordWriteTarget)(wi - 1),
                (CoordCommitPolicy)(ci - 1), digits, LocaleBox.Text.Trim(), RevisionBox.Text.Trim(),
                (CoordMode)(mi - 1), OutPathBox.Text.Trim());
            var r = CoordinateTransformEngine.Run(req);
            Receipt = r.Receipt;
            OutputPath = r.OutputPath;
            var sb = new StringBuilder();
            if (r.Errors.Count > 0)
            {
                sb.AppendLine("미적용:");
                foreach (string err in r.Errors) sb.AppendLine(" · " + err);
            }
            else
            {
                sb.AppendLine(r.Preview);
                sb.AppendLine("단계:");
                foreach (string st in r.Steps) sb.AppendLine(" · " + st);
                sb.AppendLine("offset trace: " + r.OffsetTrace);
                foreach (var row in r.Rows)
                    sb.AppendLine($" 행{row.Row}: ({row.RawX},{row.RawY})→({Math.Round(row.OutX, digits)},{Math.Round(row.OutY, digits)}) [표시] {row.HStatus}/{row.VStatus}");
                if (r.Receipt != "") sb.AppendLine(r.Receipt);
            }
            if (r.Losses.Count > 0)
            {
                sb.AppendLine("원장:");
                foreach (var l in r.Losses) sb.AppendLine($" [{l.Kind}] {l.Detail}");
            }
            ResultBox.Text = sb.ToString();
            LogExpander.Visibility = Visibility.Visible;

            if (r.Errors.Count == 0)
            {
                ResultRowsGrid.ItemsSource = r.Rows.Select(row => new CoordRowView(
                    row.Row,
                    Convert.ToString(row.RawX, CultureInfo.InvariantCulture) ?? "",
                    Convert.ToString(row.RawY, CultureInfo.InvariantCulture) ?? "",
                    Math.Round(row.OutX, digits).ToString(CultureInfo.InvariantCulture),
                    Math.Round(row.OutY, digits).ToString(CultureInfo.InvariantCulture),
                    $"{row.HStatus}/{row.VStatus}")).ToList();
                (double, double, double, double)? aoiBounds = aminx.HasValue && aminy.HasValue && amaxx.HasValue && amaxy.HasValue
                    ? (aminx.Value, aminy.Value, amaxx.Value, amaxy.Value)
                    : ((double, double, double, double)?)null;
                MinimapCanvas.Scene = SpatialMinimapSceneBuilder.BuildCoordinateTransform(
                    r, SrcCrsBox.Text.Trim(), TgtCrsBox.Text.Trim(), digits, aoiBounds);
                TableTab.Header = $"변환 결과표 ({r.Rows.Count})";
                PreviewTabs.SelectedIndex = 0;
                GuidePanel.Visibility = Visibility.Collapsed;
                PreviewTabs.Visibility = Visibility.Visible;
                CountText.Text = $"{r.Rows.Count}행 변환";
                SetInfo("변환 완료 — 전체 정밀도 유지 · 새 파일 저장 준비");
                int issueCount = r.Losses.Count(l => !string.Equals(l.Kind, "AXIS_STEP_RECORDED", StringComparison.Ordinal));
                EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, new[]
                {
                    new PreviewKpiBadge("변환 행", $"{r.Rows.Count}행"),
                    new PreviewKpiBadge("좌표계", $"{SrcCrsBox.Text.Trim()} → {TgtCrsBox.Text.Trim()}"),
                    new PreviewKpiBadge("제외/확인", $"{issueCount}건", IsWarning: issueCount > 0),
                });
            }
            else
            {
                LogExpander.IsExpanded = true;
                SetError("미적용 — " + r.Errors[0]);
            }
        }
        catch (Exception ex) { ShowError("오류: " + ex.Message); }
    }

    private void ShowError(string msg)
    {
        ResultBox.Text = msg;
        LogExpander.Visibility = Visibility.Visible;
        LogExpander.IsExpanded = true;
        SetError(msg);
    }

    private void SetInfo(string msg)
    {
        PreviewText.Text = msg;
        PreviewText.SetResourceReference(TextBlock.ForegroundProperty, "Host.SubText");
    }

    private void SetError(string msg)
    {
        PreviewText.Text = msg;
        PreviewText.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
    }

    private void OnClose(object s, RoutedEventArgs e) => Close();
}
