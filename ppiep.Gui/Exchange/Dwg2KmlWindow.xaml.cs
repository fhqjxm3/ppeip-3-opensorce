using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ppiep.Core;

namespace ppiep.Gui;

public partial class Dwg2KmlWindow : Window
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
    private List<DwgKmlEntity> _entities = new();
    private bool _syncing;

    public Func<List<DwgKmlEntity>?>? SelectEntities { get; set; }
    public Action<Action<List<DwgKmlEntity>?>>? RequestSelectEntities { get; set; }
    public Action<Action<List<DwgKmlEntity>?>>? RequestLoadAllEntities { get; set; }
    public Action<string>? ViewerLauncher { get; set; }
    public string? MainReceipt { get; private set; }

    public Dwg2KmlWindow(string targetPath)
    {
        _targetPath = targetPath;
        InitializeComponent();
        UpdateToggleStyles();
        ReportText.Text = "KML 대상: " + (string.IsNullOrWhiteSpace(targetPath) ? "(내보내기 시 지정)" : targetPath);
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
        int pIdx = PolygonBox?.SelectedIndex ?? 0;
        StyleToggleButton(BtnPolyLine, pIdx == 0);
        StyleToggleButton(BtnPolyArea, pIdx == 1);

        int aIdx = AltBox?.SelectedIndex ?? 0;
        StyleToggleButton(BtnAlt2D, aIdx == 0);
        StyleToggleButton(BtnAltClamp, aIdx == 1);
        StyleToggleButton(BtnAltAbs, aIdx == 2);
    }

    private void OnSelectPolyLine(object sender, RoutedEventArgs e) => SetPoly(0);
    private void OnSelectPolyArea(object sender, RoutedEventArgs e) => SetPoly(1);
    private void OnSelectAlt2D(object sender, RoutedEventArgs e) => SetAlt(0);
    private void OnSelectAltClamp(object sender, RoutedEventArgs e) => SetAlt(1);
    private void OnSelectAltAbs(object sender, RoutedEventArgs e) => SetAlt(2);

    private void SetPoly(int idx)
    {
        _syncing = true;
        PolygonBox.SelectedIndex = idx;
        _syncing = false;
        UpdateToggleStyles();
        RefreshMinimap();
    }

    private void SetAlt(int idx)
    {
        _syncing = true;
        AltBox.SelectedIndex = idx;
        _syncing = false;
        UpdateToggleStyles();
    }

    private void OnOptionComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _syncing) return;
        UpdateToggleStyles();
        RefreshMinimap();
    }

    private void RefreshMinimap()
    {
        if (_entities.Count == 0) return;
        var polyMode = PolygonBox.SelectedIndex == 1 ? PolygonOption.AsPolygon : PolygonOption.AsLine;
        MinimapCanvas.Scene = SpatialMinimapSceneBuilder.BuildDwg2Kml(_entities, polyMode, CrsBox.Text.Trim());
    }

    public void ApplySelectedEntities(List<DwgKmlEntity>? ents)
    {
        if (ents == null || ents.Count == 0)
        {
            SetInfo(ents == null ? "선택 취소(도면 변경 없음)." : "도면에서 변환 가능한 객체(점·폴리선·호·원)를 찾지 못했습니다.");
            return;
        }
        _entities = ents;
        CollectText.Text = $"객체 {_entities.Count}건 선택됨";
        InfoText.Text = $"객체 {_entities.Count}건 선택됨";
        CountText.Text = $"{_entities.Count}건";
        SetInfo($"객체 {_entities.Count}건 선택 완료 — 2D 미니맵 확인 후 [사전 검토] 또는 [KML 내보내기]를 누르세요.");
        RefreshMinimap();
        PreviewTabs.SelectedIndex = 0;
        GuidePanel.Visibility = Visibility.Collapsed;
        PreviewTabs.Visibility = Visibility.Visible;
        EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, new[]
        {
            new PreviewKpiBadge("선택 객체", $"{_entities.Count}건"),
            new PreviewKpiBadge("CRS", CrsBox.Text.Trim()),
            new PreviewKpiBadge("도형", PolygonBox.SelectedIndex == 1 ? "면 변환" : "선 유지"),
        });
    }

    private void LoadEntities_Click(object sender, RoutedEventArgs e)
    {
        if (RequestSelectEntities != null)
        {
            RequestSelectEntities(ents => Dispatcher.BeginInvoke(new Action(() => ApplySelectedEntities(ents))));
            return;
        }
        if (SelectEntities == null) return;
        ApplySelectedEntities(SelectEntities());
    }

    private void LoadAllEntities_Click(object sender, RoutedEventArgs e)
    {
        if (RequestLoadAllEntities == null)
        {
            SetInfo("CAD 도면이 연결되지 않았습니다.");
            return;
        }
        SetInfo("현재 CAD 도면의 점·폴리선·호·원을 불러오는 중…");
        RequestLoadAllEntities(ents => Dispatcher.BeginInvoke(new Action(() => ApplySelectedEntities(ents))));
    }

    private Dwg2KmlRequest BuildRequest()
    {
        var outerIds = OuterIdsBox.Text.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToHashSet();
        var holeIds = HoleIdsBox.Text.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).ToHashSet();
        var ents = _entities.Select(en => en with
        {
            Role = holeIds.Contains(en.Id) ? RingRole.Hole : outerIds.Contains(en.Id) ? RingRole.Outer : RingRole.None,
        }).ToList();
        TargetConflictPolicy? conflict = ConflictBox.SelectedIndex switch { 1 => TargetConflictPolicy.SeparateName, 2 => TargetConflictPolicy.Replace, _ => null };
        return new Dwg2KmlRequest(ents, CrsBox.Text.Trim(),
            AxisBox.SelectedIndex == 1 ? GeodeticAxisOrder.LatLon : GeodeticAxisOrder.LonLat,
            UnitBox.Text.Trim(),
            PolygonBox.SelectedIndex == 1 ? PolygonOption.AsPolygon : PolygonOption.AsLine,
            double.Parse(ChordBox.Text), int.Parse(MaxSegBox.Text), int.Parse(DigitsBox.Text),
            AltBox.SelectedIndex switch { 1 => DwgKmlAltitudeMode.ClampToGround, 2 => DwgKmlAltitudeMode.Absolute, _ => DwgKmlAltitudeMode.TwoD },
            DatumBox.Text.Trim(), RevisionBox.Text.Trim(), _targetPath, conflict,
            ViewerBox.SelectedIndex == 1 ? ViewerPolicy.LaunchAfterVerify : ViewerPolicy.None,
            UrlBox.Text.Trim());
    }

    private void Show(Dwg2KmlResult r, bool executed)
    {
        var lines = new List<string>();
        if (r.Errors.Count > 0)
        {
            lines.Add("오류(무쓰기·DWG 불변):");
            lines.AddRange(r.Errors.Select(x => "  ✗ " + x));
        }
        lines.Add("손실/고지 원장 " + r.Losses.Count + "건:");
        lines.AddRange(r.Losses.Select(l => $"  {l.Kind}: {l.Detail}"));
        if (executed && r.Errors.Count == 0)
        {
            lines.Add("KML: " + r.MainPath);
            lines.Add(r.MainReceipt);
            lines.Add("manifest: " + r.ManifestPath);
            lines.Add(r.ManifestReceipt);
            lines.Add("viewer(별도): " + r.ViewerReceipt);
            MainReceipt = r.MainReceipt;
            CountText.Text = "EXPORT 완료";
            SetInfo($"KML 내보내기 완료 — {r.MainPath}");
        }
        else
        {
            if (r.Preview.Length > 0) { lines.Add("미리보기:"); lines.Add(r.Preview); }
            CountText.Text = r.Errors.Count == 0 ? "사전 검토 통과" : "검토 거절";
            if (r.Errors.Count > 0) SetError("검토 오류: " + r.Errors[0]);
            else SetInfo("사전 검토 통과 — [KML 내보내기]로 저장할 수 있습니다.");
        }
        ReportText.Text = string.Join("\n", lines);
        RefreshMinimap();
        GuidePanel.Visibility = Visibility.Collapsed;
        PreviewTabs.Visibility = Visibility.Visible;
        if (r.Errors.Count > 0 || executed)
            PreviewTabs.SelectedIndex = 1;

        EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, new[]
        {
            new PreviewKpiBadge("선택 객체", $"{_entities.Count}건"),
            new PreviewKpiBadge("오류", $"{r.Errors.Count}건", IsError: r.Errors.Count > 0),
            new PreviewKpiBadge("손실/고지", $"{r.Losses.Count}건", IsWarning: r.Losses.Count > 0),
        });
    }

    private void Plan_Click(object sender, RoutedEventArgs e)
    {
        try { Show(Dwg2KmlEngine.Plan(BuildRequest()), false); }
        catch (Exception ex) { SetError("사전 검토 실패(미적용): " + ex.Message); }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureTargetPath())
        {
            SetInfo("대상 경로 지정이 취소되었습니다(미적용).");
            return;
        }
        try { Show(Dwg2KmlEngine.Export(BuildRequest(), ViewerLauncher), true); }
        catch (Exception ex) { SetError("내보내기 실패(도면 변경 없음): " + ex.Message); }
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
