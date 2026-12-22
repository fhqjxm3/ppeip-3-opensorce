using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using ppiep.Core;

namespace ppiep.Gui;

public partial class NetinpMakerWindow : Window
{
    private List<NetinpNode>? _nodes;
    private List<NetinpLink>? _links;
    private string _drawingUuid = "";
    private bool _syncing;

    public Func<string, string, string, (List<NetinpNode> Nodes, List<NetinpLink> Links, string DrawingUuid)?>? SelectGraph { get; set; }
    public Action<string, string, string, Action<(List<NetinpNode> Nodes, List<NetinpLink> Links, string DrawingUuid)?>>? RequestSelectGraph { get; set; }
    public Action<string>? PublishSucceeded { get; set; }
    public Action<string, bool, string>? RequestOpenHydraulicAnalysis { get; set; }
    public string InpReceipt { get; private set; } = "";
    public string KmlReceipt { get; private set; } = "";

    public NetinpMakerWindow()
    {
        InitializeComponent();
        HLenBox.Text = NetinpMakerDefaults.HydraulicLength;
        RoughBox.Text = NetinpMakerDefaults.Roughness;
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
        int idx = ModeBox?.SelectedIndex ?? 1;
        StyleToggleButton(BtnIdHandle, idx == 1);
        StyleToggleButton(BtnIdXdata, idx == 2);
    }

    private void OnSelectIdHandle(object sender, RoutedEventArgs e) => SetIdMode(1);
    private void OnSelectIdXdata(object sender, RoutedEventArgs e) => SetIdMode(2);

    private void SetIdMode(int idx)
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

    private void OnBrowseInp(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "EPANET INP 저장 경로",
            Filter = "EPANET INP (*.inp)|*.inp|모든 파일 (*.*)|*.*",
            FileName = "network.inp",
            OverwritePrompt = false,
        };
        if (dlg.ShowDialog(this) == true)
            InpPathBox.Text = dlg.FileName;
    }

    public void ApplySelectedGraph((List<NetinpNode> Nodes, List<NetinpLink> Links, string DrawingUuid)? g)
    {
        if (g == null)
        {
            SelText.Text = "선택 없음";
            OpenHydraulicButton.IsEnabled = false;
            return;
        }
        _nodes = g.Value.Nodes;
        _links = g.Value.Links;
        _drawingUuid = g.Value.DrawingUuid;
        OpenHydraulicButton.IsEnabled = _nodes.Count >= 2 && _links.Count >= 1;
        SelText.Text = $"노드 {_nodes.Count} · 링크 {_links.Count} 선택됨";
        InfoText.Text = $"노드 {_nodes.Count} · 링크 {_links.Count}";
        CountText.Text = $"노드 {_nodes.Count} / 링크 {_links.Count}";
        EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, new[]
        {
            new PreviewKpiBadge("선택 노드", $"{_nodes.Count}개"),
            new PreviewKpiBadge("선택 링크", $"{_links.Count}개"),
            new PreviewKpiBadge("엔진", EngineBox.SelectedIndex == 1 ? "EPANET 2.2" : "기타"),
            new PreviewKpiBadge("관경/조도", $"D{DiamBox.Text}/{RoughBox.Text}"),
        });
    }

    private void OnSelect(object s, RoutedEventArgs e)
    {
        if (RequestSelectGraph != null)
        {
            RequestSelectGraph(
                XappBox.Text.Trim(),
                XgroupBox.Text.Trim(),
                RevisionBox.Text.Trim(),
                g => Dispatcher.BeginInvoke(new Action(() => ApplySelectedGraph(g))));
            return;
        }
        ApplySelectedGraph(SelectGraph?.Invoke(XappBox.Text.Trim(), XgroupBox.Text.Trim(), RevisionBox.Text.Trim()));
    }

    private void OnRun(object s, RoutedEventArgs e)
    {
        try
        {
            if (_nodes == null || _nodes.Count == 0)
            {
                ShowResult("객체 선택 필수(도면에서 POINT 노드 1개 이상 선택하세요).", true);
                return;
            }
            int mi = ModeBox.SelectedIndex, ei = EngineBox.SelectedIndex, ui = UnitsBox.SelectedIndex,
                li = LawBox.SelectedIndex, ki = KindBox.SelectedIndex, bi = BoundaryBox.SelectedIndex;
            if (mi < 1 || ei < 1 || ui < 1 || li < 1 || ki < 1 || bi < 1)
            {
                ShowResult("모드/engine/단위/법칙/종류/경계 명시 선택 필수(기본값 금지).", true);
                return;
            }
            if (!double.TryParse(ElevBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double elev) ||
                !double.TryParse(DemandBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double demand) ||
                !double.TryParse(HeadBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double head) ||
                !double.TryParse(HLenBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double hlen) ||
                !double.TryParse(DiamBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double diam) ||
                !double.TryParse(RoughBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double rough))
            {
                ShowResult("표고/수요/수두/수리 길이/직경/조도 수치 명시 필수.", true);
                return;
            }

            var nodes = new List<NetinpNode>();
            foreach (var n in _nodes)
                nodes.Add(n with { Kind = (NetinpNodeKind)(ki - 1), Elevation = elev, Demand = demand, Head = head });
            var links = new List<NetinpLink>();
            foreach (var l in _links!)
                links.Add(l with { HydraulicLength = NetinpMakerDefaults.ResolveHydraulicLength(hlen, l.GeometricLength), Diameter = diam, Roughness = rough });
            var req = new NetinpMakerRequest(nodes, links, (NetinpIdMode)(mi - 1),
                XappBox.Text.Trim(), XgroupBox.Text.Trim(), _drawingUuid, RevisionBox.Text.Trim(),
                ei == 1 ? "epanet-2.2" : "epanet-2.0", (HydraulicUnits)(ui - 1), (RoughnessLaw)(li - 1),
                CrsBox.Text.Trim(), (NetinpBoundaryPolicy)(bi - 1),
                Array.Empty<PatternDef>(), Array.Empty<CurveDef>(), false,
                InpPathBox.Text.Trim(), KmlCheck.IsChecked == true, KmlPathBox.Text.Trim(), RevisionBox.Text.Trim());
            var r = NetinpMakerEngine.Run(req);
            InpReceipt = r.InpReceipt;
            KmlReceipt = r.KmlReceipt;
            var sb = new StringBuilder();
            if (r.Errors.Count > 0)
            {
                sb.AppendLine("미적용/부분(일부 미적용):");
                foreach (string err in r.Errors) sb.AppendLine(" · " + err);
                if (r.InpReceipt != "") sb.AppendLine("INP 보존: " + r.InpReceipt);
            }
            else
            {
                sb.AppendLine(r.Preview);
                sb.AppendLine(r.InpReceipt);
                sb.AppendLine(r.KmlReceipt);
            }
            if (r.Losses.Count > 0)
            {
                sb.AppendLine("손실/계보 원장:");
                foreach (var l in r.Losses) sb.AppendLine($" [{l.Kind}] {l.Detail}");
            }
            sb.AppendLine("한계: 전역 명시 값 적용(개별 속성 아님)·XData schema 미확정(명시 입력)·2.0 문법 미지원.");
            ShowResult(sb.ToString(), r.Errors.Count > 0);
            PreviewText.Text = r.Errors.Count == 0 ? "INP 내보내기 완료 (도면·XData 보존)" : "일부 미적용 — 결과 창 오류 확인";
            if (r.Errors.Count == 0 && !string.IsNullOrEmpty(r.InpReceipt))
                PublishSucceeded?.Invoke(r.InpReceipt);
        }
        catch (Exception ex)
        {
            ShowResult("오류: " + ex.Message, true);
        }
    }

    private void ShowResult(string text, bool isError)
    {
        ResultBox.Text = text;
        GuidePanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Visible;
        if (isError)
        {
            PreviewText.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
        }
        else
        {
            PreviewText.SetResourceReference(TextBlock.ForegroundProperty, "Host.SubText");
        }
    }

    private void OnOpenHydraulicAnalysis(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_nodes == null || _nodes.Count < 2 || _links == null || _links.Count == 0)
            {
                ShowResult("수리해석 바로 실행을 위해 도면에서 노드 2개 이상과 관로 1개 이상을 먼저 선택하세요.", true);
                return;
            }
            double diamMm = double.TryParse(DiamBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && d > 0 ? d : 400.0;
            double elevM = double.TryParse(ElevBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double ev) ? ev : 20.0;

            var conv = CadToSwmmInpBuilder.BuildFromNetinpGraph(_nodes, _links, diamMm, elevM);
            if (!conv.Success)
            {
                ShowResult("수리해석 변환 실패: " + (conv.ErrorMessage ?? "관망 구성을 확인하세요."), true);
                return;
            }

            string targetDir = System.IO.Path.Combine(DefaultPaths.OutputDirectory, "hydraulic");
            string savedPath = CadToSwmmInpBuilder.SaveInpFile(conv.InpText, targetDir, "netinp_hydraulic");
            PreviewText.Text = $"수리해석 연동 완료 — {conv.Summary}";
            ShowResult($"수리해석 입력(.inp) 생성 완료:\n{savedPath}\n\n{conv.Summary}" +
                (conv.Warnings.Count > 0 ? "\n참고: " + string.Join(" · ", conv.Warnings) : ""), false);

            RequestOpenHydraulicAnalysis?.Invoke(savedPath, true, $"EPANET INP 연동 · {conv.Summary}");
        }
        catch (Exception ex)
        {
            ShowResult("수리해석 연동 오류: " + ex.Message, true);
        }
    }

    private void OnClose(object s, RoutedEventArgs e) => Close();
}
