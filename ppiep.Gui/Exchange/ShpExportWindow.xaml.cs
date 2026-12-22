using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using ppiep.Core;

namespace ppiep.Gui;

public partial class ShpExportWindow : Window
{
    private List<ShpExportEntity>? _entities;
    private bool _syncing;

    public Func<List<ShpExportEntity>?>? SelectEntities { get; set; }
    public Action<Action<List<ShpExportEntity>?>>? RequestSelectEntities { get; set; }
    public Action<Action<List<ShpExportEntity>?>>? RequestLoadAllEntities { get; set; }
    public string CommitReceipt { get; private set; } = "";
    public string ManifestPath { get; private set; } = "";

    public ShpExportWindow()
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
        int cIdx = ClosedBox?.SelectedIndex ?? 1;
        StyleToggleButton(BtnClosedLine, cIdx == 1);
        StyleToggleButton(BtnClosedPoly, cIdx == 2);

        int mIdx = ModeBox?.SelectedIndex ?? 1;
        StyleToggleButton(BtnModePlan, mIdx == 1);
        StyleToggleButton(BtnModeExport, mIdx == 2);
    }

    private void OnSelectClosedLine(object sender, RoutedEventArgs e) => SetClosed(1);
    private void OnSelectClosedPoly(object sender, RoutedEventArgs e) => SetClosed(2);
    private void OnSelectModePlan(object sender, RoutedEventArgs e) => SetMode(1);
    private void OnSelectModeExport(object sender, RoutedEventArgs e) => SetMode(2);

    private void SetClosed(int idx)
    {
        _syncing = true;
        ClosedBox.SelectedIndex = idx;
        _syncing = false;
        UpdateToggleStyles();
        RefreshMinimap();
    }

    private void SetMode(int idx)
    {
        _syncing = true;
        ModeBox.SelectedIndex = idx;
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
        if (_entities == null || _entities.Count == 0) return;
        var policy = ClosedBox.SelectedIndex == 2 ? ShpClosedPolicy.AsPolygon : ShpClosedPolicy.AsPolyLine;
        MinimapCanvas.Scene = SpatialMinimapSceneBuilder.BuildShpExport(_entities, policy, CrsBox.Text.Trim());
    }

    public void ApplySelectedEntities(List<ShpExportEntity>? ents)
    {
        if (ents == null || ents.Count == 0)
        {
            SelText.Text = "선택 없음";
            SetInfo("도면에서 SHP 대상 객체(점·선·폴리선)를 찾지 못했습니다.");
            return;
        }
        _entities = ents;
        SelText.Text = $"{ents.Count}개 객체 선택됨";
        InfoText.Text = $"객체 {ents.Count}개 선택됨";
        CountText.Text = $"{ents.Count}개 선택";
        SetInfo($"{ents.Count}개 객체 선택 완료 — 2D SHP 미니맵 확인 후 [SHP 실행]을 누르세요.");
        RefreshMinimap();
        PreviewTabs.SelectedIndex = 0;
        GuidePanel.Visibility = Visibility.Collapsed;
        PreviewTabs.Visibility = Visibility.Visible;
        EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, new[]
        {
            new PreviewKpiBadge("선택 객체", $"{ents.Count}개"),
            new PreviewKpiBadge("닫힌 선", ClosedBox.SelectedIndex == 2 ? "면 변환" : "선 유지"),
            new PreviewKpiBadge("인코딩", CodecBox.SelectedIndex == 3 ? "CP949" : CodecBox.SelectedIndex == 1 ? "ASCII" : "UTF-8"),
        });
    }

    private void OnBrowse(object s, RoutedEventArgs e)
    {
        var d = new SaveFileDialog { Title = "대상 디렉터리 내 파일명 지정", Filter = "모든 파일 (*.*)|*.*", FileName = "export.shp" };
        if (d.ShowDialog(this) == true)
        {
            TargetDirBox.Text = Path.GetDirectoryName(d.FileName) ?? "";
            TargetDirBox.ToolTip = TargetDirBox.Text;
        }
    }

    private void OnSelect(object s, RoutedEventArgs e)
    {
        if (RequestSelectEntities != null)
        {
            RequestSelectEntities(ents => Dispatcher.BeginInvoke(new Action(() => ApplySelectedEntities(ents))));
            return;
        }
        ApplySelectedEntities(SelectEntities?.Invoke());
    }

    private void OnLoadAll(object s, RoutedEventArgs e)
    {
        if (RequestLoadAllEntities == null)
        {
            SetInfo("CAD 도면이 연결되지 않았습니다.");
            return;
        }
        SetInfo("현재 CAD 도면의 점·선·폴리선을 불러오는 중…");
        RequestLoadAllEntities(ents => Dispatcher.BeginInvoke(new Action(() => ApplySelectedEntities(ents))));
    }

    private void OnRun(object s, RoutedEventArgs e)
    {
        try
        {
            if (_entities == null || _entities.Count == 0)
            {
                ShowResult("객체 선택 필수 — 먼저 1단계에서 도면 객체를 선택하세요.", true);
                return;
            }
            int ci = CodecBox.SelectedIndex, cli = ClosedBox.SelectedIndex, mi = ModeBox.SelectedIndex;
            if (ci < 1 || cli < 1 || mi < 1)
            {
                ShowResult("codec/닫힌 선 정책/모드 명시 선택 필수(기본값 금지).", true);
                return;
            }
            TargetConflictPolicy? conflict = ConflictBox.SelectedIndex switch
            {
                1 => TargetConflictPolicy.SeparateName,
                2 => TargetConflictPolicy.Replace,
                _ => (TargetConflictPolicy?)null,
            };
            var req = new ShpExportRequest(_entities, RevisionBox.Text.Trim(), CrsBox.Text.Trim(),
                (DbfCodec)(ci - 1), (ShpClosedPolicy)(cli - 1), (ShpExportMode)(mi - 1),
                TargetDirBox.Text.Trim(), BaseNameBox.Text.Trim(), conflict);
            var r = ShpExportEngine.Run(req);
            CommitReceipt = r.CommitReceipt;
            ManifestPath = r.ManifestPath;
            var sb = new StringBuilder();
            if (r.Errors.Count > 0)
            {
                sb.AppendLine("미적용:");
                foreach (string err in r.Errors) sb.AppendLine(" · " + err);
            }
            else
            {
                sb.AppendLine(r.Preview);
                if (r.CommitReceipt != "") sb.AppendLine(r.CommitReceipt);
            }
            if (r.Losses.Count > 0)
            {
                sb.AppendLine("손실/정규화 원장:");
                foreach (var l in r.Losses) sb.AppendLine($" [{l.Kind}] {l.Detail}");
            }
            ShowResult(sb.ToString(), r.Errors.Count > 0);
            EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, new[]
            {
                new PreviewKpiBadge("선택 객체", $"{_entities.Count}개"),
                new PreviewKpiBadge("오류", $"{r.Errors.Count}건", IsError: r.Errors.Count > 0),
                new PreviewKpiBadge("손실/정규화", $"{r.Losses.Count}건", IsWarning: r.Losses.Count > 0),
                new PreviewKpiBadge("모드", mi == 2 ? "SHP 게시" : "미리보기"),
            });
        }
        catch (Exception ex) { ShowResult("오류: " + ex.Message, true); }
    }

    private void ShowResult(string text, bool isError)
    {
        ResultBox.Text = text;
        RefreshMinimap();
        GuidePanel.Visibility = Visibility.Collapsed;
        PreviewTabs.Visibility = Visibility.Visible;
        if (isError)
        {
            PreviewTabs.SelectedIndex = 1;
            SetError("실행 오류 — 보고서 탭을 확인하세요.");
        }
        else
        {
            SetInfo("SHP 처리 완료 (기존 도면 유지)");
        }
    }

    private void SetInfo(string msg)
    {
        StatusText.Text = msg;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, "Host.SubText");
    }

    private void SetError(string msg)
    {
        StatusText.Text = msg;
        StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
    }

    private void OnClose(object s, RoutedEventArgs e) => Close();
}
