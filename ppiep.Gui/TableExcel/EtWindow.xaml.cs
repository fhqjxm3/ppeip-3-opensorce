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

public partial class EtWindow : Window
{
    public sealed record GridRowView(string RowKey, string DistanceText, string QuantityText, string Unit, string Category);

    private EtRequest _request;
    public string? SavedPath { get; private set; }
    public bool DrawCadTableRequested { get; private set; }
    public EtResult? ApprovedPlan { get; private set; }

    public EtWindow(EtRequest request, string? sourceLabel = null)
    {
        _request = request;
        InitializeComponent();
        string label = !string.IsNullOrWhiteSpace(sourceLabel)
            ? sourceLabel!
            : $"입력 {request.Rows.Count}행 · 수량 단위 {FormatDisplayUnit(request.Unit)}";
        InfoText.Text = label;
        SourceDescText.Text = label;
        RouteIdBox.Text = string.IsNullOrWhiteSpace(request.Route) ? "RT1" : request.Route;
        UnitDisplayBox.Text = FormatDisplayUnit(request.Unit);
        UpdateOutputToggleStyles();
        Loaded += (_, _) => RefreshTable();
    }

    private void StyleToggleButton(Button btn, bool active)
    {
        btn.Tag = active ? "ActivePreviewMode" : null;
        btn.SetResourceReference(Control.BackgroundProperty, active ? "Host.Accent" : "Host.Bg");
        btn.SetResourceReference(Control.BorderBrushProperty, active ? "Host.Accent" : "Host.Border");
        if (active) btn.Foreground = Brushes.White;
        else btn.SetResourceReference(Control.ForegroundProperty, "Host.Text");
    }

    private static string FormatDisplayUnit(string unit) => unit
        .Replace("m" + '3', "m³")
        .Replace("m" + '2', "m²");

    private void UpdateOutputToggleStyles()
    {
        bool wantCad = DrawCadTableBox.IsChecked == true;
        bool wantXlsx = ApproveBox.IsChecked == true;
        StyleToggleButton(BtnOutCad, wantCad);
        StyleToggleButton(BtnOutExcel, wantXlsx);

        ApplyButtonText.Text = (wantCad, wantXlsx) switch
        {
            (true, true) => "저장 및 표 작도",
            (true, false) => "도면 표 작도",
            (false, true) => "Excel 저장…",
            _ => "출력 방식 선택"
        };
    }

    private void OnToggleOutCad(object sender, RoutedEventArgs e)
    {
        DrawCadTableBox.IsChecked = !(DrawCadTableBox.IsChecked == true);
        UpdateOutputToggleStyles();
    }

    private void OnToggleOutExcel(object sender, RoutedEventArgs e)
    {
        ApproveBox.IsChecked = !(ApproveBox.IsChecked == true);
        UpdateOutputToggleStyles();
    }

    private void OnOutputCheckChanged(object sender, RoutedEventArgs e)
    {
        UpdateOutputToggleStyles();
    }

    private void LoadCsv_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "토적표 CSV 선택 (RowKey,ParentKey,Distance,Quantity,Unit)",
            Filter = "CSV 파일 (*.csv)|*.csv|모든 파일 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            IReadOnlyList<EtRow> rows = RecentSourceStore.ParseEarthworkCsv(dlg.FileName);
            RecentSourceStore.RecordEarthworkCsv(dlg.FileName);

            _request = _request with { Rows = rows, Parents = Array.Empty<EtParent>(), Unit = rows[0].Unit };
            string label = $"[CSV 로드] {Path.GetFileName(dlg.FileName)} · {rows.Count}행 · 단위 {FormatDisplayUnit(rows[0].Unit)}";
            InfoText.Text = label;
            SourceDescText.Text = label;
            UnitDisplayBox.Text = FormatDisplayUnit(rows[0].Unit);
            RefreshTable();
        }
        catch (Exception ex)
        {
            SetError("CSV 불러오기 오류: " + ex.Message);
        }
    }

    private static string MapCategoryLabel(string? parentKey)
    {
        if (string.IsNullOrWhiteSpace(parentKey)) return "토공량";
        string key = parentKey!.Trim();
        return key.ToUpperInvariant() switch
        {
            "CUT" => "절토",
            "FILL" => "성토",
            "BACKFILL" => "되메우기",
            "EXCAVATION" => "터파기",
            "EARTHWORK" => "토공량",
            _ => key,
        };
    }

    private EtResult? RefreshTable()
    {
        EtResult plan = EarthworkTableEngine.Run(_request);
        if (plan.Errors.Count != 0)
        {
            RowsGrid.ItemsSource = null;
            GuidePanel.Visibility = Visibility.Visible;
            TablePreviewContainer.Visibility = Visibility.Collapsed;
            CountText.Text = "";
            EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, new[]
            {
                new PreviewKpiBadge("입력 확인", plan.Errors[0], IsError: true),
            });
            SetError("입력 데이터 확인 필요: " + string.Join("; ", plan.Errors));
            return null;
        }

        ApprovedPlan = plan;
        double sumQty = plan.ExportRows.Sum(r => r.Quantity);
        var categoryByKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var srcRow in _request.Rows)
        {
            if (!string.IsNullOrWhiteSpace(srcRow.RowKey) && !categoryByKey.ContainsKey(srcRow.RowKey))
                categoryByKey[srcRow.RowKey] = MapCategoryLabel(srcRow.ParentKey);
        }

        var views = plan.ExportRows
            .Select(r => new GridRowView(
                r.RowKey,
                r.Distance.ToString("0.##", CultureInfo.InvariantCulture),
                r.Quantity.ToString("0.###", CultureInfo.InvariantCulture),
                FormatDisplayUnit(r.Unit),
                categoryByKey.TryGetValue(r.RowKey, out string? cat) ? cat : "토공량"))
            .ToList();
        RowsGrid.ItemsSource = views;
        string displayUnit = FormatDisplayUnit(_request.Unit);
        UnitDisplayBox.Text = displayUnit;

        bool hasRows = views.Count > 0;
        GuidePanel.Visibility = hasRows ? Visibility.Collapsed : Visibility.Visible;
        TablePreviewContainer.Visibility = hasRows ? Visibility.Visible : Visibility.Collapsed;
        CountText.Text = hasRows ? $"{plan.ExportRows.Count}측점 · 총 {sumQty:0.##} {displayUnit}" : "";
        if (!hasRows)
        {
            SetInfo("내보낼 토공 수량 행이 없습니다. CSV 파일을 불러오세요.");
        }
        else if (plan.LossManifest.Count > 0)
        {
            SetInfo($"토적표 준비 완료 — {plan.ExportRows.Count}측점 · 총 토공량 {sumQty:0.##} {displayUnit} (제외/누락 {plan.LossManifest.Count}건 확인)");
        }
        else
        {
            SetInfo($"토적표 준비 완료 — {plan.ExportRows.Count}측점 · 총 토공량 {sumQty:0.##} {displayUnit}");
        }

        var badges = new List<PreviewKpiBadge>
        {
            new("측점 수", $"{plan.ExportRows.Count}측점"),
            new("총 토공량", $"{sumQty:0.##} {displayUnit}"),
        };
        if (plan.LossManifest.Count > 0)
            badges.Add(new PreviewKpiBadge("제외/누락", $"{plan.LossManifest.Count}건", IsWarning: true));
        EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, badges);
        return plan;
    }

    private void OnPlan(object sender, RoutedEventArgs e)
    {
        string routeId = (RouteIdBox.Text ?? string.Empty).Trim();
        if (routeId.Length > 0 && !string.Equals(routeId, _request.Route, StringComparison.Ordinal))
            _request = _request with { Route = routeId };

        EtResult? plan = RefreshTable();
        if (plan == null) return;
        if (plan.ExportRows.Count == 0)
        {
            SetError("내보낼 수량 행이 없습니다.");
            return;
        }

        bool wantXlsx = ApproveBox.IsChecked == true;
        bool wantCad = DrawCadTableBox.IsChecked == true;
        DrawCadTableRequested = wantCad;

        if (!wantXlsx && !wantCad)
        {
            SetError("출력 방식을 하나 이상 선택하세요 ([도면 표 작도] 또는 [Excel 저장]).");
            return;
        }

        if (wantXlsx)
        {
            var dialog = new SaveFileDialog
            {
                Title = "토적표 Excel 저장",
                Filter = "Excel 통합 문서 (*.xlsx)|*.xlsx",
                FileName = "earthwork.xlsx",
                DefaultExt = ".xlsx",
                OverwritePrompt = false
            };
            if (dialog.ShowDialog(this) != true)
            {
                if (!wantCad) return;
            }
            else
            {
                try
                {
                    EarthworkTableEngine.SaveWorkbook(dialog.FileName, plan);
                    SavedPath = dialog.FileName;
                }
                catch (Exception ex)
                {
                    SetError("저장 실패: " + ex.Message);
                    if (!wantCad) return;
                }
            }
        }

        Close();
    }

    private void OnClose(object sender, RoutedEventArgs e)
    {
        DrawCadTableRequested = false;
        ApprovedPlan = null;
        SavedPath = null;
        Close();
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
}
