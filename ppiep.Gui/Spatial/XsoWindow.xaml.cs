using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using ppiep.Core;

namespace ppiep.Gui;

public partial class XsoWindow : Window
{
    public string Receipt { get; private set; } = "";
    public XsoResult? Plan { get; private set; }
    public bool WriteApproved { get; private set; }
    public bool DrawCadApproved { get; private set; }
    public bool ExportReportApproved { get; private set; }
    public string ExportReportPath => DefaultPaths.ResolveOutputPath(ExportPathBox.Text, "xso_structural_report.xlsx");
    public StructuralAndObstacleReportData? StructuralReportData { get; private set; }
    public bool PickFromCadRequested { get; private set; }
    public string StationId => string.IsNullOrWhiteSpace(StationIdBox.Text) ? "STA 0+020" : StationIdBox.Text.Trim();
    public double HalfLengthM => ParsePositiveOrDefault(HalfLenBox.Text, 15.0);

    private readonly XsoRequest _base;

    public XsoWindow(XsoRequest baseReq, string? sourceLabel = null)
    {
        InitializeComponent();
        _base = baseReq;
        if (!string.IsNullOrWhiteSpace(baseReq.StationOccurrence))
            StationIdBox.Text = baseReq.StationOccurrence;
        if (baseReq.Frame != null && baseReq.Frame.HalfLength > 0)
            HalfLenBox.Text = baseReq.Frame.HalfLength.ToString("0.#", CultureInfo.InvariantCulture);
        ModeBox.SelectedIndex = baseReq.Mode == XsoMode.EDIT ? 1 : 0;
        InfoText.Text = !string.IsNullOrWhiteSpace(sourceLabel)
            ? sourceLabel
            : $"측점 '{StationId}' · 폭 ±{HalfLengthM:G4}m · 지장물 {_base.Obstacles?.Count ?? 0}";
        ExportPathBox.Text = DefaultPaths.OutputFile("xso_structural_report.xlsx");
        PreviewCanvas.CompareMode = PreviewCompareMode.After;
        Loaded += (_, _) => RunPreviewOnly();
    }

    private void PickCad_Click(object sender, RoutedEventArgs e)
    {
        PickFromCadRequested = true;
        Close();
    }

    private void OnRefreshPreview(object s, RoutedEventArgs e) => RunPreviewOnly();

    private void OnApply(object s, RoutedEventArgs e)
    {
        if (RunPlanCore(approveApply: true)) Close();
    }

    private void RunPreviewOnly() => RunPlanCore(approveApply: false);

    private bool RunPlanCore(bool approveApply = false)
    {
        try
        {
            var mode = ModeBox.SelectedIndex == 1 ? XsoMode.EDIT : XsoMode.QUERY;
            XsoFrame frame = (_base.Frame ?? new XsoFrame(0, 0, 1, 0, HalfLengthM)) with { HalfLength = HalfLengthM };
            var req = _base with { StationOccurrence = StationId, Frame = frame, Mode = mode, EditConsented = true };
            var res = CrossSectionObstacleEngine.Run(req);
            Plan = res;

            double diam = ParsePositiveOrDefault(DiamBox.Text, 0.50);
            double cover = ParsePositiveOrDefault(CoverBox.Text, 1.60);
            double gwl = ParseNonNegativeOrDefault(GwlBox.Text, 0.80);

            var flexRes = BuriedPipeStructuralEngine.VerifyFlexiblePipeStructure(
                new FlexiblePipeStructureRequest(diam, cover, diam + 0.8, 320.0, 7000.0));
            var buoyRes = BuriedPipeStructuralEngine.VerifyBuoyancy(
                new BuoyancyRequest(diam, cover, gwl, 1.5));

            IReadOnlyList<ObstacleClearanceItem> clrItems = BuriedPipeStructuralEngine.FromCrossSectionResult(req, res);
            ObstacleClearanceSummary clrSummary = BuriedPipeStructuralEngine.VerifyObstacleClearances(clrItems);
            StructuralReportData = new StructuralAndObstacleReportData(
                string.IsNullOrWhiteSpace(_base.StationOccurrence) ? "CROSS_SECTION" : _base.StationOccurrence,
                _base.StationOccurrence,
                flexRes,
                null,
                buoyRes,
                null,
                null,
                clrSummary,
                null);

            EngineeringPreviewScene scene = EngineeringPreviewBuilder.ForCrossSectionObstacle(
                req, res, clrSummary, flexRes, buoyRes, diam, cover, gwl);
            PreviewCanvas.Scene = scene;
            EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, PreviewCanvas.Scene?.Badges ?? scene.Badges);

            Receipt = res.Receipt;
            bool ok = res.Errors.Count == 0;
            WriteApproved = approveApply && ok && mode == XsoMode.EDIT;
            DrawCadApproved = approveApply && DrawCadBox.IsChecked == true && ok && res.Candidates.Count > 0;
            ExportReportApproved = approveApply && ExportReportBox.IsChecked == true && ok;
            if (!ok)
            {
                PreviewText.Text = "검증 오류: " + res.Errors[0];
                return false;
            }
            PreviewText.Text = approveApply
                ? $"작도 적용됨 · 교차 {res.Candidates.Count}건"
                : $"미리보기 준비됨 · 교차 {res.Candidates.Count}건";
            return true;
        }
        catch (Exception ex)
        {
            WriteApproved = false;
            DrawCadApproved = false;
            ExportReportApproved = false;
            PreviewText.Text = "계산 오류: " + ex.Message;
            return false;
        }
    }

    private static double ParsePositiveOrDefault(string? raw, double fallback) =>
        double.TryParse((raw ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v > 0
            ? v : fallback;

    private static double ParseNonNegativeOrDefault(string? raw, double fallback) =>
        double.TryParse((raw ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v >= 0
            ? v : fallback;

    private void OnClose(object s, RoutedEventArgs e)
    {
        WriteApproved = false;
        DrawCadApproved = false;
        ExportReportApproved = false;
        Close();
    }

    private void Browse_Click(object s, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "횡단지장물·구조 보고서 저장 경로",
            Filter = "Excel 파일 (*.xlsx)|*.xlsx",
            FileName = "xso_structural_report.xlsx",
        };
        if (dlg.ShowDialog() == true)
        {
            ExportPathBox.Text = dlg.FileName;
            ExportReportBox.IsChecked = true;
        }
    }
}
