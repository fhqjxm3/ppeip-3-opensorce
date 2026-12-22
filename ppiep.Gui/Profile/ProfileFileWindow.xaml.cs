using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using ppiep.Core;

namespace ppiep.Gui;

public partial class ProfileFileWindow : Window
{
    private ProfileFileResult? _result;

        public string? SavedXlsxPath { get; private set; }

        public string? SavedReceiptPath { get; private set; }

        public string? SavedDxfPath { get; private set; }

    private string _lastUnit = "m";
    private string _lastSheet = "종단";

    public ProfileFileWindow()
    {
        InitializeComponent();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "수리계산 XLSX 선택",
            Filter = "Excel 파일 (*.xlsx)|*.xlsx|모든 파일 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) == true)
        {
            XlsxPath.Text = dlg.FileName;
            XlsxPath.ToolTip = dlg.FileName;
            InfoText.Text = Path.GetFileName(dlg.FileName);
            FileStatusText.Text = "선택됨 · [종단 측점표 생성]을 누르세요.";
            SetInfo($"파일 선택됨: {Path.GetFileName(dlg.FileName)} — [종단 측점표 생성]을 클릭하세요.");
        }
    }

    private Dictionary<string, string> BuildMapping()
    {
        var map = new Dictionary<string, string>();
        void Add(string key, string? val)
        {
            string s = (val ?? string.Empty).Trim();
            if (s.Length > 0) map[key] = s;
        }
        Add("link_id", MapLinkIdBox.Text);
        Add("from", MapFromBox.Text);
        Add("to", MapToBox.Text);
        Add("length", MapLengthBox.Text);
        Add("from_invert", MapFromInvBox.Text);
        Add("to_invert", MapToInvBox.Text);
        Add("from_ground", MapFromGrdBox.Text);
        Add("to_ground", MapToGrdBox.Text);
        Add("from_node_invert", MapFromNodeInvBox.Text);
        Add("to_node_invert", MapToNodeInvBox.Text);
        return map;
    }

    private void Generate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(XlsxPath.Text))
                throw new ArgumentException("수리계산 엑셀(.xlsx) 파일을 먼저 선택하세요.");
            byte[] raw = File.ReadAllBytes(XlsxPath.Text);
            string sheet = SheetBox.Text.Trim();
            string unit = UnitBox.SelectedIndex switch
            {
                0 => "m", 1 => "mm", 2 => "cm", 3 => "ft", 4 => "in", _ => "",
            };
            var mapping = BuildMapping();
            var steps = new List<(string, string)>();
            foreach (var line in StepsBox.Text.Split('\n'))
            {
                var t = line.Trim();
                if (t.Length == 0) continue;
                var parts = t.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 2) throw new ArgumentException("노선 순서 형식 오류(예: L-01 FORWARD): " + t);
                steps.Add((parts[0], parts[1]));
            }
            var parsed = FlowSheetReader.Read(raw, sheet, mapping, steps, allowCachedFormulas: false);
            _result = ProfileFileGenerator.Generate(parsed, steps, sheet, unit, StartBox.Text.Trim(), DatumBox.Text.Trim());
            _lastUnit = unit;
            _lastSheet = sheet;

            var rows = new List<ProfileRowView>();
            foreach (var r in _result.Rows)
                rows.Add(new ProfileRowView
                {
                    VisitId = r.VisitId, OccurrenceIndex = r.OccurrenceIndex, LinkId = r.LinkId,
                    Direction = r.Direction, Station = r.Station.ToString("0.######"),
                    NodeId = r.NodeId, NodeInvert = r.NodeInvert ?? "", EndInvert = r.EndInvert ?? "",
                    Ground = r.Ground ?? "", Datum = r.Datum,
                });
            RowsGrid.ItemsSource = rows;
            GuidePanel.Visibility = Visibility.Collapsed;
            TablePreviewContainer.Visibility = Visibility.Visible;
            SaveButton.IsEnabled = true;
            SaveDxfButton.IsEnabled = true;

            int linkCount = _result.Rows.Select(r => r.LinkId).Distinct(StringComparer.Ordinal).Count();
            string datum = DatumBox.Text.Trim();
            InfoText.Text = $"{Path.GetFileName(XlsxPath.Text)} · {_result.Rows.Count}측점";
            SummaryText.Text = $"측점 {_result.Rows.Count}행 준비됨";
            SetInfo($"측점 {_result.Rows.Count}행 생성 완료 — [새 종단파일 저장] 또는 [DXF 종단 저장]을 선택하세요.");

            EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, new[]
            {
                new PreviewKpiBadge("측점 수", $"{_result.Rows.Count}행"),
                new PreviewKpiBadge("고유 관로", $"{linkCount}구간"),
                new PreviewKpiBadge("단위", string.IsNullOrEmpty(unit) ? "-" : unit),
                new PreviewKpiBadge("기준면", string.IsNullOrEmpty(datum) ? "-" : datum),
            });
        }
        catch (Exception ex)
        {
            _result = null;
            SaveButton.IsEnabled = false;
            SaveDxfButton.IsEnabled = false;
            SummaryText.Text = "";
            RowsGrid.ItemsSource = null;
            GuidePanel.Visibility = Visibility.Visible;
            TablePreviewContainer.Visibility = Visibility.Collapsed;
            KpiPanel.Children.Clear();
            SetError("생성 오류: " + ex.Message);
        }
    }

    private void SaveDxf_Click(object sender, RoutedEventArgs e)
    {
        if (_result == null) return;
        var dlg = new SaveFileDialog
        {
            Title = "종단면도 DXF 저장",
            Filter = "DXF 도면 (*.dxf)|*.dxf",
            FileName = "profile-" + _result.RouteRevision.Substring(0, 8) + ".dxf",
            OverwritePrompt = false,
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            if (File.Exists(dlg.FileName))
                throw new IOException("같은 이름의 파일이 이미 있습니다. 새 파일 이름을 지정하세요.");
            var (dxf, summary) = DxfProfileExport.FromProfileRows(_result.Rows, _lastUnit, _lastSheet);
            AtomicWrite(dlg.FileName, dxf);
            SavedDxfPath = dlg.FileName;
            SetInfo($"DXF 저장 완료 — {dlg.FileName}");
            MessageBox.Show(this,
                $"종단 DXF 저장 완료 (측점 {summary.Stations}개).\n{dlg.FileName}",
                "빠이프", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            SetError("DXF 저장 오류: " + ex.Message);
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_result == null) return;
        var dlg = new SaveFileDialog
        {
            Title = "새 종단파일 저장",
            Filter = "Excel 파일 (*.xlsx)|*.xlsx",
            FileName = "profile-" + _result.RouteRevision.Substring(0, 8) + ".xlsx",
            OverwritePrompt = false,
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            if (File.Exists(dlg.FileName))
                throw new IOException("같은 이름의 파일이 이미 있습니다. 새 파일 이름을 지정하세요.");
            string receiptPath = Path.ChangeExtension(dlg.FileName, ".receipt.json");
            if (File.Exists(receiptPath))
                throw new IOException("같은 이름의 기록 파일이 이미 있습니다. 새 파일 이름을 지정하세요.");
            AtomicWrite(dlg.FileName, _result.Xlsx);
            AtomicWrite(receiptPath, System.Text.Encoding.UTF8.GetBytes(_result.ReceiptJson));
            SavedXlsxPath = dlg.FileName;
            SavedReceiptPath = receiptPath;
            SetInfo($"새 종단파일 저장 완료 — {dlg.FileName}");
            MessageBox.Show(this, "새 종단파일 저장 완료.\n" + dlg.FileName,
                "빠이프", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            SetError("저장 오류: " + ex.Message);
        }
    }

    private static void AtomicWrite(string path, byte[] bytes)
    {
        string expected = SwmmSnapshotParser.Sha256Hex(bytes);
        string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path);
        string actual = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(path));
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            throw new IOException("파일 검증 해시 불일치 — 저장 취소: " + path);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _result = null;
        Close();
    }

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

public sealed class ProfileRowView
{
    public int VisitId { get; set; }
    public int OccurrenceIndex { get; set; }
    public string LinkId { get; set; } = "";
    public string Direction { get; set; } = "";
    public string Station { get; set; } = "";
    public string NodeId { get; set; } = "";
    public string NodeInvert { get; set; } = "";
    public string EndInvert { get; set; } = "";
    public string Ground { get; set; } = "";
    public string Datum { get; set; } = "";
}
