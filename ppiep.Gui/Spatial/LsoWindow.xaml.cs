using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using ppiep.Core;

namespace ppiep.Gui;

public partial class LsoWindow : Window
{
    public string Receipt { get; private set; } = "";
    public LsoResult? Plan { get; private set; }
    public bool WriteApproved { get; private set; }
    public bool DrawCadApproved { get; private set; }
    public bool ExportReportApproved { get; private set; }
    public string ExportReportPath => DefaultPaths.ResolveOutputPath(ExportPathBox.Text, "lso_structural_report.xlsx");
    public StructuralAndObstacleReportData? StructuralReportData { get; private set; }
    public bool PickFromCadRequested { get; private set; }
    public string RouteId => string.IsNullOrWhiteSpace(RouteIdBox.Text) ? "R1" : RouteIdBox.Text.Trim();

    private readonly LsoRequest _base;

    public LsoWindow(LsoRequest baseReq, string? sourceLabel = null)
    {
        InitializeComponent();
        _base = baseReq;
        if (!string.IsNullOrWhiteSpace(baseReq.RouteOccurrence))
            RouteIdBox.Text = baseReq.RouteOccurrence;
        ModeBox.SelectedIndex = baseReq.Mode == LsoMode.EDIT ? 1 : 0;
        InfoText.Text = !string.IsNullOrWhiteSpace(sourceLabel)
            ? sourceLabel
            : $"노선 '{RouteId}' · 구간 {_base.Segments?.Count ?? 0} · 지장물 {_base.Obstacles?.Count ?? 0}";
        ExportPathBox.Text = DefaultPaths.OutputFile("lso_structural_report.xlsx");
        PreviewCanvas.CompareMode = PreviewCompareMode.After;
        Loaded += (_, _) => RunPreviewOnly();
    }

    private void PickCad_Click(object sender, RoutedEventArgs e)
    {
        PickFromCadRequested = true;
        Close();
    }

    private void OnPipePresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DiamBox == null || PipeMatBox == null || PipeDnBox == null) return;
        KsPipeSpec spec = SelectedPipeSpec();
        DiamBox.Text = spec.OuterDiameterM.ToString("0.000", CultureInfo.InvariantCulture);
        if (IsLoaded) RunPreviewOnly();
    }

    private KoreanFrostRegion SelectedFrostRegion() => RegionBox?.SelectedIndex switch
    {
        1 => KoreanFrostRegion.GangwonInlandMountain,
        2 => KoreanFrostRegion.GangwonEastCoast,
        3 => KoreanFrostRegion.ChungcheongInland,
        4 => KoreanFrostRegion.SouthernPlainCoast,
        _ => KoreanFrostRegion.SeoulGyeonggi
    };

    private KsPipeSpec SelectedPipeSpec()
    {
        KsPipeMaterial mat = PipeMatBox?.SelectedIndex switch
        {
            1 => KsPipeMaterial.Dcip,
            2 => KsPipeMaterial.Pcp,
            3 => KsPipeMaterial.HpConcrete,
            _ => KsPipeMaterial.PeDoubleWall
        };
        int[] dns = KoreanPipeDesignCatalog.StandardNominalDiametersMm;
        int idx = PipeDnBox != null && PipeDnBox.SelectedIndex >= 0 && PipeDnBox.SelectedIndex < dns.Length
            ? PipeDnBox.SelectedIndex : 4;
        return KoreanPipeDesignCatalog.GetPipeSpec(mat, dns[idx]);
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
            var mode = ModeBox.SelectedIndex == 1 ? LsoMode.EDIT : LsoMode.QUERY;
            var req = _base with { RouteOccurrence = RouteId, Mode = mode, EditConsented = true };
            var res = LongitudinalObstacleEngine.Run(req);
            Plan = res;

            KsPipeSpec pipeSpec = SelectedPipeSpec();
            double diam = ParsePositiveOrDefault(DiamBox.Text, pipeSpec.OuterDiameterM);
            double cover = ParsePositiveOrDefault(CoverBox.Text, 1.80);
            double gwl = ParseNonNegativeOrDefault(GwlBox.Text, 0.50);
            BackfillCompactionPreset preset = BackfillBox.SelectedIndex switch
            {
                0 => BackfillCompactionPreset.DumpedSoft,
                1 => BackfillCompactionPreset.Moderate85,
                3 => BackfillCompactionPreset.High95,
                _ => BackfillCompactionPreset.Compacted90,
            };
            double ePrime = BuriedPipeStructuralEngine.GetSoilReactionModulusKpa(preset);

            FrostCoverCheckResult frostCheck = KoreanPipeDesignCatalog.VerifyCoverAgainstFrost(SelectedFrostRegion(), cover);
            var flexRes = BuriedPipeStructuralEngine.VerifyFlexiblePipeStructure(
                new FlexiblePipeStructureRequest(diam, cover, diam + 0.8, pipeSpec.PipeStiffnessKpa, ePrime));
            var rigidRes = BuriedPipeStructuralEngine.VerifyRigidPipe3EdgeBearing(
                new RigidPipeBearingRequest(flexRes.EarthLoadKnPerM, 18.0, pipeSpec.CrackStrengthKnPerM, RigidBeddingType.Concrete180Unreinforced));
            var buoyRes = BuriedPipeStructuralEngine.VerifyBuoyancy(
                new BuoyancyRequest(diam, cover, gwl, pipeSpec.DeadWeightKnPerM));
            var thrustRes = BuriedPipeStructuralEngine.VerifyWaterHammerAndThrust(
                new WaterHammerThrustRequest(diam, 45.0, 1.8, pipeSpec.WaveSpeedMps, 45.0, CoverM: cover));

            IReadOnlyList<ObstacleClearanceItem> clrItems = BuriedPipeStructuralEngine.FromLongitudinalResult(req, res);
            ObstacleClearanceSummary clrSummary = BuriedPipeStructuralEngine.VerifyObstacleClearances(clrItems);
            StructuralReportData = new StructuralAndObstacleReportData(
                string.IsNullOrWhiteSpace(_base.RouteOccurrence) ? "LONGITUDINAL_ROUTE" : _base.RouteOccurrence,
                _base.RouteOccurrence,
                flexRes,
                rigidRes,
                buoyRes,
                thrustRes,
                null,
                clrSummary,
                null);

            EngineeringPreviewScene scene = EngineeringPreviewBuilder.ForLongitudinalObstacle(
                req, res, clrSummary, flexRes, buoyRes, thrustRes, frostCheck, pipeSpec);
            PreviewCanvas.Scene = scene;
            EngineeringPreviewCanvas.RenderKpiBadges(KpiPanel, PreviewCanvas.Scene?.Badges ?? scene.Badges);

            Receipt = res.Receipt;
            bool ok = res.Errors.Count == 0;
            WriteApproved = approveApply && ok && mode == LsoMode.EDIT;
            DrawCadApproved = approveApply && DrawCadBox.IsChecked == true && ok && res.Candidates.Count > 0;
            ExportReportApproved = approveApply && ExportReportBox.IsChecked == true && ok;
            if (!ok)
            {
                PreviewText.Text = "검증 오류: " + res.Errors[0];
                return false;
            }
            PreviewText.Text = approveApply
                ? $"작도 적용됨 · {pipeSpec.KoreanName} D{pipeSpec.NominalDiameterMm} · 교차 {res.Candidates.Count}건"
                : $"미리보기 준비됨 · {pipeSpec.KoreanName} D{pipeSpec.NominalDiameterMm} · 교차 {res.Candidates.Count}건";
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
            Title = "종단지장물·구조 보고서 저장 경로",
            Filter = "Excel 파일 (*.xlsx)|*.xlsx",
            FileName = "lso_structural_report.xlsx",
        };
        if (dlg.ShowDialog() == true)
        {
            ExportPathBox.Text = dlg.FileName;
            ExportReportBox.IsChecked = true;
        }
    }
}
