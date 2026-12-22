using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using ppiep.Core;

namespace ppiep.Gui;

public partial class NextPipeWindow : Window
{
    private readonly Action<IReadOnlyList<string>>? _highlightHandler;
    private readonly Func<string, SwmmNetworkSnapshot, SwmmNetworkSnapshot>? _projectDrawing;
    private NextPipeResult? _lastResult;
    private SwmmNetworkSnapshot? _snapshot;
    private bool _syncing;

        public void ApplyBinding(string linkId, string? inpPath)
    {
        LinkIdBox.Text = linkId;
        if (inpPath != null && File.Exists(inpPath))
        {
            InpPath.Text = inpPath;
            InpPath.ToolTip = inpPath;
            InfoText.Text = $"{Path.GetFileName(inpPath)} · {linkId}";
        }
        else
        {
            InfoText.Text = $"바인딩 관로 {linkId}";
        }
    }

    public NextPipeWindow(Action<IReadOnlyList<string>>? highlightHandler = null,
        Func<string, SwmmNetworkSnapshot, SwmmNetworkSnapshot>? projectDrawing = null)
    {
        _highlightHandler = highlightHandler;
        _projectDrawing = projectDrawing;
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
        int idx = DirectionBox?.SelectedIndex ?? 0;
        StyleToggleButton(BtnDirModel, idx == 0);
        StyleToggleButton(BtnDirActual, idx == 1);
    }

    private void OnSelectDirModel(object sender, RoutedEventArgs e) => SetDirection(0);
    private void OnSelectDirActual(object sender, RoutedEventArgs e) => SetDirection(1);

    private void SetDirection(int idx)
    {
        _syncing = true;
        DirectionBox.SelectedIndex = idx;
        _syncing = false;
        UpdateToggleStyles();
        if (idx == 1 && string.IsNullOrWhiteSpace(RunPath.Text))
            AdvancedExpander.IsExpanded = true;
    }

    private void OnDirectionComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _syncing) return;
        UpdateToggleStyles();
    }

    private void BrowseInp_Click(object sender, RoutedEventArgs e)
    {
        Pick(InpPath, "SWMM INP 파일 (*.inp)|*.inp|모든 파일 (*.*)|*.*");
        if (!string.IsNullOrWhiteSpace(InpPath.Text))
            InfoText.Text = Path.GetFileName(InpPath.Text);
    }

    private void BrowseRun_Click(object sender, RoutedEventArgs e) => Pick(RunPath, "해석 유량 JSON (*.json)|*.json");
    private void BrowseReceipt_Click(object sender, RoutedEventArgs e) => Pick(ReceiptPath, "새 INP 저장 기록 파일|*.receipt.json");

    private void Pick(TextBox target, string filter)
    {
        var dlg = new OpenFileDialog { Title = "입력 파일 선택", Filter = filter, CheckFileExists = true };
        if (dlg.ShowDialog(this) == true)
        {
            target.Text = dlg.FileName;
            target.ToolTip = dlg.FileName;
        }
    }

    private void Run_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = "";
        try
        {
            if (string.IsNullOrWhiteSpace(InpPath.Text)) throw new ArgumentException("SWMM INP 파일을 선택하세요.");
            if (!File.Exists(InpPath.Text)) throw new FileNotFoundException("INP 파일을 찾을 수 없습니다: " + InpPath.Text);
            if (string.IsNullOrWhiteSpace(LinkIdBox.Text)) throw new ArgumentException("관로 ID를 입력하세요(XData 바인딩 또는 수동).");
            byte[] raw = File.ReadAllBytes(InpPath.Text);
            string uuid = "swmm:" + SwmmSnapshotParser.Sha256Hex(raw).Substring(0, 16);
            var source = SwmmSnapshotParser.Parse(raw, uuid);
            _snapshot = _projectDrawing?.Invoke(InpPath.Text, source) ?? source;

            var policy = DirectionBox.SelectedIndex == 1 ? DirectionPolicy.ActualFlow : DirectionPolicy.ModelDirection;
            RunSnapshot? run = null;
            if (policy == DirectionPolicy.ActualFlow)
            {
                if (string.IsNullOrWhiteSpace(RunPath.Text))
                    throw new ArgumentException("실제 유량으로 조회하려면 고급 설정에서 해석 유량 JSON을 선택하세요.");
                byte[] runJson = File.ReadAllBytes(RunPath.Text);
                const string suffix = ".receipt.json";
                string receipt = ReceiptPath.Text;
                if (receipt.Length == 0)
                    run = SwmmRunInput.Read(runJson, _snapshot);
                else
                {
                    if (!receipt.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("새 INP 저장 시 함께 생성된 기록 파일을 선택하세요.");
                    string published = receipt.Substring(0, receipt.Length - suffix.Length) + ".inp";
                    run = SwmmRunInput.Read(runJson, _snapshot, File.ReadAllBytes(receipt), File.ReadAllBytes(published), raw);
                }
            }
            var zeroFlow = ZeroFlowBox.SelectedIndex == 1 ? ZeroFlowPolicy.Unresolved : ZeroFlowPolicy.NoSuccessor;
            TraversalOptions? traversal = null;
            if (!string.IsNullOrWhiteSpace(HopLimitBox.Text))
            {
                if (!int.TryParse(HopLimitBox.Text.Trim(), out int hops) || hops < 1)
                    throw new ArgumentException("탐색 hop 제한은 1 이상의 정수여야 합니다.");
                traversal = new TraversalOptions(hops);
            }

            var binding = new LinkBinding(LinkIdBox.Text.Trim(), uuid, _snapshot.Revision, SwmmNextPipeQuery.TypedNamespace);
            var result = SwmmNextPipeQuery.Query(_snapshot, binding, policy, run, zeroFlow, traversal);
            _lastResult = result;

            var rows = new List<SuccessorRow>();
            for (int i = 0; i < result.Successors.Count; i++)
            {
                var s = result.Successors[i];
                rows.Add(new SuccessorRow { Order = i + 1, LinkId = s.LinkId, ViaNode = s.ViaNode, Section = s.Section, SourceLine = s.SourceLine });
            }
            SuccessorsGrid.ItemsSource = rows;
            GuidePanel.Visibility = Visibility.Collapsed;
            TablePreviewContainer.Visibility = Visibility.Visible;

            bool ok = result.Status == NextPipeStatus.Ok || result.Status == NextPipeStatus.EmptyValid;
            StatusText.Text = "상태: " + result.Status + (result.Diagnostic != null ? " — " + result.Diagnostic : "");
            StatusText.Foreground = ok
                ? new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80))
                : new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
            BranchText.Text = result.BranchMultiple ? $"분기 {result.Successors.Count}개 (전부 표시)" : "";
            VisitedText.Text = result.VisitedLinkIds.Count > 1 ? "방문: " + string.Join(" → ", result.VisitedLinkIds) : "";
            OthersText.Text = result.OtherOutgoingLinkIds.Count > 0
                ? "비관로 후속 링크: " + string.Join(", ", result.OtherOutgoingLinkIds) : "";
            HighlightButton.IsEnabled = _highlightHandler != null && result.Successors.Count > 0;
            InfoText.Text = $"{LinkIdBox.Text.Trim()} · 후속 {result.Successors.Count}건";

            EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, new[]
            {
                new PreviewKpiBadge("조회 상태", result.Status.ToString(), IsError: !ok),
                new PreviewKpiBadge("후속 관로", $"{result.Successors.Count}건"),
                new PreviewKpiBadge("방문 구간", $"{result.VisitedLinkIds.Count}건"),
                new PreviewKpiBadge("비관로", $"{result.OtherOutgoingLinkIds.Count}건", IsWarning: result.OtherOutgoingLinkIds.Count > 0),
            });
        }
        catch (Exception ex)
        {
            _lastResult = null;
            _snapshot = null;
            SuccessorsGrid.ItemsSource = null;
            GuidePanel.Visibility = Visibility.Visible;
            TablePreviewContainer.Visibility = Visibility.Collapsed;
            KpiPanel.Children.Clear();
            HighlightButton.IsEnabled = false;
            StatusText.Text = "";
            BranchText.Text = VisitedText.Text = OthersText.Text = "";
            ErrorText.Text = "조회 실패: " + ex.Message;
            MessageBox.Show(this, ex.Message, "빠이프 — 입력 오류", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Highlight_Click(object sender, RoutedEventArgs e)
    {
        if (_lastResult == null || _highlightHandler == null) return;
        var ids = new List<string>();
        foreach (var s in _lastResult.Successors) ids.Add(s.LinkId);
        try
        {
            _highlightHandler(ids);
            ErrorText.Text = "";
        }
        catch (Exception ex)
        {
            ErrorText.Text = "하이라이트 실패(조회 결과에는 영향 없음): " + ex.Message;
        }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        InpPath.Text = RunPath.Text = ReceiptPath.Text = LinkIdBox.Text = HopLimitBox.Text = "";
        SuccessorsGrid.ItemsSource = null;
        GuidePanel.Visibility = Visibility.Visible;
        TablePreviewContainer.Visibility = Visibility.Collapsed;
        KpiPanel.Children.Clear();
        StatusText.Text = BranchText.Text = VisitedText.Text = OthersText.Text = ErrorText.Text = "";
        InfoText.Text = "SWMM INP 선택 대기";
        HighlightButton.IsEnabled = false;
        _lastResult = null;
        _snapshot = null;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}

public sealed class SuccessorRow
{
    public int Order { get; set; }
    public string LinkId { get; set; } = "";
    public string ViaNode { get; set; } = "";
    public string Section { get; set; } = "";
    public int SourceLine { get; set; }
}
