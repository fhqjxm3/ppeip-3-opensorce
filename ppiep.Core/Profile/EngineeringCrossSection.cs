using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ppiep.Core;

public enum SoilLayerKind
{
    SandySoil,
    CohesiveSoil,
    WeatheredRock,
    SoftRock,
    HardRock
}

public enum ExcavationMethod
{
    Auto,
    OpenCutSlope,
    TimberLagging,
    HPileLagging,
    SheetPile
}

public enum BeddingKind
{
    None,
    SandStandard,
    SandCompacted,
    Concrete180,
    Concrete360
}

public enum VolumeIntegrationMode
{
    AverageEndArea,
    Prismoid
}

public sealed record SoilConversionPreset(
    SoilLayerKind Kind,
    string KoreanName,
    double SwellL,
    double ShrinkC,
    double DefaultSlopeHPerV,
    double DefaultUnsuitableRatio);

public static class KdsPeStandards
{
    public const double MinCoverRoadM = 1.2;
    public const double MinCoverSidewalkM = 1.0;

    public static double LoadFactor(BeddingKind kind) => kind switch
    {
        BeddingKind.SandStandard => 1.5,
        BeddingKind.SandCompacted => 1.9,
        BeddingKind.Concrete180 => 2.2,
        BeddingKind.Concrete360 => 2.8,
        _ => 1.0
    };

    public static SoilConversionPreset Preset(SoilLayerKind kind) => kind switch
    {
        SoilLayerKind.SandySoil => new SoilConversionPreset(SoilLayerKind.SandySoil, "사질토", 1.20, 0.90, 1.00, 0.00),
        SoilLayerKind.CohesiveSoil => new SoilConversionPreset(SoilLayerKind.CohesiveSoil, "점성토", 1.30, 0.90, 0.75, 0.10),
        SoilLayerKind.WeatheredRock => new SoilConversionPreset(SoilLayerKind.WeatheredRock, "풍화암", 1.35, 1.05, 0.50, 0.30),
        SoilLayerKind.SoftRock => new SoilConversionPreset(SoilLayerKind.SoftRock, "연암", 1.40, 1.15, 0.30, 1.00),
        SoilLayerKind.HardRock => new SoilConversionPreset(SoilLayerKind.HardRock, "경암", 1.85, 1.40, 0.10, 1.00),
        _ => new SoilConversionPreset(SoilLayerKind.SandySoil, "사질토", 1.20, 0.90, 1.00, 0.00)
    };
}

public sealed record SoilLayerBand(
    SoilLayerKind Kind,
    double ThicknessM,
    double? SlopeHPerV = null,
    double? SwellL = null,
    double? ShrinkC = null,
    double? UnsuitableRatio = null);

public sealed record PavementLayerSpec(
    double SurfaceThicknessM = 0.05,
    double BaseThicknessM = 0.10,
    double SubbaseThicknessM = 0.15,
    double CutAllowancePerSideM = 0.30)
{
    public double TotalThicknessM => Math.Max(0.0, SurfaceThicknessM) + Math.Max(0.0, BaseThicknessM) + Math.Max(0.0, SubbaseThicknessM);
}

public sealed record BeddingSpec(
    BeddingKind Kind = BeddingKind.SandStandard,
    double ThicknessM = 0.15,
    double SideClearanceM = 0.15)
{
    public double LoadFactor => KdsPeStandards.LoadFactor(Kind);
}

public sealed record CrossSectionStationInput(
    string StationId,
    double ChainageM,
    double GroundElevM,
    double OuterInvertElevM,
    double PipeOdM,
    double PipeWallThicknessM = 0.04,
    double? GroundwaterElevM = null,
    bool IsRoadway = true,
    IReadOnlyList<SoilLayerBand>? SoilLayers = null,
    double? MidSectionExcavationAreaM2 = null);

public sealed record EngineeringCrossSectionRequest(
    string RouteId,
    string Revision,
    IReadOnlyList<CrossSectionStationInput> Stations,
    ExcavationMethod Method = ExcavationMethod.Auto,
    double OpenCutMaxDepthM = 1.5,
    double? WorkingAllowancePerSideM = null,
    double? BottomWidthOverrideM = null,
    double? SideSlopeOverrideHPerV = null,
    BeddingSpec? Bedding = null,
    PavementLayerSpec? Pavement = null,
    VolumeIntegrationMode Integration = VolumeIntegrationMode.AverageEndArea,
    double PipeCushionAboveCrownM = 0.30,
    string Unit = "m",
    string Datum = "KVD2002");

public sealed record PipeGeometryMetrics(
    double OdM,
    double WallThicknessM,
    double OuterInvertElevM,
    double InnerInvertElevM,
    double CrownElevM,
    double GroundElevM,
    double CoverDepthM,
    double MinRequiredCoverM,
    bool CoverPass);

public sealed record ShoringProfile(
    ExcavationMethod ResolvedMethod,
    double BottomWidthM,
    double TopWidthM,
    double ExcavationDepthM,
    double WorkingAllowancePerSideM,
    IReadOnlyList<double> StrutDepthsM,
    int PanelCount,
    double EndRemainderM,
    string SafetyNotice);

public sealed record LayerAreaBreakdown(
    SoilLayerKind Kind,
    string KoreanName,
    double ThicknessM,
    double BottomWidthM,
    double TopWidthM,
    double AreaM2,
    double SlopeHPerV,
    double SwellL,
    double ShrinkC,
    double UnsuitableRatio);

public sealed record StationQuantityResult(
    string StationId,
    double ChainageM,
    PipeGeometryMetrics Pipe,
    ShoringProfile Shoring,
    double? GroundwaterElevM,
    double PavementThicknessAppliedM,
    double PavementExcavationAreaM2,
    double SoilGrossAreaM2,
    double TotalGrossAreaM2,
    IReadOnlyList<LayerAreaBreakdown> Layers,
    double PipeAreaM2,
    double BeddingAreaM2,
    double BeddingLoadFactor,
    double CushionAreaM2,
    double GeneralBackfillAreaM2,
    double ReusableCompactedAreaM2,
    double BorrowCompactedAreaM2,
    double SpoilBankAreaM2,
    double SpoilLooseAreaM2,
    double PavementRestoreWidthM,
    double PavementRestoreAreaPerM,
    double PavementRestoreVolumePerM);

public sealed record IntervalQuantityResult(
    string FromStationId,
    string ToStationId,
    double LengthM,
    VolumeIntegrationMode IntegrationMode,
    double TotalExcavationM3,
    IReadOnlyDictionary<SoilLayerKind, double> ExcavationBySoilM3,
    double PavementExcavationM3,
    double BeddingM3,
    double CushionBackfillM3,
    double GeneralBackfillM3,
    double BorrowCompactedM3,
    double SpoilBankM3,
    double SpoilLooseM3,
    double PavementRestoreAreaM2,
    double PavementRestoreVolumeM3);

public sealed record EngineeringCrossSectionSummary(
    int StationCount,
    int IntervalCount,
    double TotalLengthM,
    double TotalExcavationM3,
    IReadOnlyDictionary<SoilLayerKind, double> ExcavationBySoilM3,
    double PavementExcavationM3,
    double BeddingM3,
    double CushionBackfillM3,
    double GeneralBackfillM3,
    double BorrowCompactedM3,
    double SpoilBankM3,
    double SpoilLooseM3,
    double PavementRestoreAreaM2,
    double PavementRestoreVolumeM3,
    int CoverFailCount,
    int ShoringStationCount);

public sealed record EngineeringCrossSectionResult(
    string RouteId,
    string Revision,
    string Unit,
    string Datum,
    BeddingSpec Bedding,
    PavementLayerSpec Pavement,
    VolumeIntegrationMode Integration,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Diagnostics,
    IReadOnlyList<StationQuantityResult> Stations,
    IReadOnlyList<IntervalQuantityResult> Intervals,
    EngineeringCrossSectionSummary Summary);

public static class EngineeringCrossSectionEngine
{
    public static double StandardWorkingAllowance(double pipeOdM)
    {
        if (pipeOdM <= 0.30) return 0.30;
        if (pipeOdM <= 0.60) return 0.35;
        if (pipeOdM <= 1.00) return 0.40;
        return 0.50;
    }

    public static (int PanelCount, double EndRemainderM, IReadOnlyList<double> BoundariesM) ComputeWallPanels(
        double wallLengthM, double panelStepM = 3.0)
    {
        if (!IsFinitePositive(wallLengthM) || !IsFinitePositive(panelStepM))
            return (0, 0.0, Array.Empty<double>());

        var bounds = new List<double> { 0.0 };
        int fullPanels = (int)Math.Floor(wallLengthM / panelStepM + 1e-9);
        for (int i = 1; i <= fullPanels; i++)
        {
            double pos = Math.Round(i * panelStepM, 9);
            if (pos <= wallLengthM + 1e-9)
                bounds.Add(Math.Min(pos, wallLengthM));
        }

        double covered = fullPanels * panelStepM;
        double rem = Math.Max(0.0, wallLengthM - covered);
        if (rem > 1e-6)
        {
            bounds.Add(Math.Round(wallLengthM, 9));
            return (fullPanels + 1, Math.Round(rem, 9), bounds);
        }

        return (fullPanels, 0.0, bounds);
    }

        public static ShoringProfile ResolveExcavationProfile(
        CrossSectionStationInput st,
        EngineeringCrossSectionRequest req,
        double beddingThicknessM,
        double topWidthM,
        double spanLengthM = 10.0)
    {
        double allowance = req.WorkingAllowancePerSideM.HasValue
            ? req.WorkingAllowancePerSideM.Value
            : StandardWorkingAllowance(st.PipeOdM);
        double bottomW = req.BottomWidthOverrideM.HasValue
            ? req.BottomWidthOverrideM.Value
            : st.PipeOdM + 2.0 * allowance;

        double excBottomElev = st.OuterInvertElevM - beddingThicknessM;
        double excDepth = Math.Max(0.0, st.GroundElevM - excBottomElev);

        ExcavationMethod resolved = req.Method;
        if (resolved == ExcavationMethod.Auto)
        {
            bool highGroundwater = st.GroundwaterElevM.HasValue && st.GroundwaterElevM.Value > excBottomElev + 1e-6;
            if (excDepth <= req.OpenCutMaxDepthM && !highGroundwater)
                resolved = ExcavationMethod.OpenCutSlope;
            else if (highGroundwater || excDepth > 5.0)
                resolved = ExcavationMethod.SheetPile;
            else if (excDepth > 3.0)
                resolved = ExcavationMethod.HPileLagging;
            else
                resolved = ExcavationMethod.TimberLagging;
        }

        var struts = new List<double>();
        if (resolved != ExcavationMethod.OpenCutSlope && excDepth > 1.8)
        {
            for (double d = 1.5; d <= excDepth - 0.5 + 1e-9; d += 2.0)
                struts.Add(Math.Round(d, 4));
        }

        var (panels, rem, _) = resolved == ExcavationMethod.OpenCutSlope
            ? (0, 0.0, (IReadOnlyList<double>)Array.Empty<double>())
            : ComputeWallPanels(spanLengthM, 3.0);

        string notice = resolved == ExcavationMethod.OpenCutSlope
            ? "사면 굴착(지반조건 현장 확인)"
            : "가시설 설계 후보 분류(구조안전 인증 아님 — 전문 구조검토 별도 필수)";

        return new ShoringProfile(
            resolved,
            Math.Round(bottomW, 9),
            Math.Round(topWidthM > 0 ? topWidthM : bottomW, 9),
            Math.Round(excDepth, 9),
            Math.Round(allowance, 9),
            struts,
            panels,
            rem,
            notice);
    }

        public static (IReadOnlyList<LayerAreaBreakdown> Layers, double PaveAppliedM, double PaveAreaM2, double SoilGrossAreaM2, double TotalGrossAreaM2, double TopWidthM)
        ComputeLayerAreas(
            double bottomWidthM,
            double excDepthM,
            ExcavationMethod resolvedMethod,
            PavementLayerSpec pavement,
            IReadOnlyList<SoilLayerBand>? inputLayers,
            double? sideSlopeOverrideHPerV)
    {
        double paveApplied = Math.Min(excDepthM, pavement.TotalThicknessM);
        double soilDepth = Math.Max(0.0, excDepthM - paveApplied);

        var sourceBands = (inputLayers != null && inputLayers.Count > 0)
            ? inputLayers
            : new[] { new SoilLayerBand(SoilLayerKind.SandySoil, Math.Max(soilDepth, 1.0)) };

        var assignedTopDown = new List<(SoilLayerBand Band, double DepthM)>();
        double remaining = soilDepth;
        for (int i = 0; i < sourceBands.Count && remaining > 1e-12; i++)
        {
            SoilLayerBand b = sourceBands[i];
            bool isLast = i == sourceBands.Count - 1;
            double take = isLast ? remaining : Math.Min(remaining, Math.Max(0.0, b.ThicknessM));
            if (take > 1e-12)
            {
                assignedTopDown.Add((b, take));
                remaining -= take;
            }
        }

        var bottomUp = new List<LayerAreaBreakdown>(assignedTopDown.Count);
        double curW = bottomWidthM;
        double soilGross = 0.0;

        for (int i = assignedTopDown.Count - 1; i >= 0; i--)
        {
            var (band, h) = assignedTopDown[i];
            SoilConversionPreset preset = KdsPeStandards.Preset(band.Kind);
            double slope = resolvedMethod == ExcavationMethod.OpenCutSlope
                ? (sideSlopeOverrideHPerV ?? band.SlopeHPerV ?? preset.DefaultSlopeHPerV)
                : 0.0;
            double nextW = curW + 2.0 * slope * h;
            double area = (curW + nextW) * 0.5 * h;
            double l = band.SwellL ?? preset.SwellL;
            double c = band.ShrinkC ?? preset.ShrinkC;
            double uns = band.UnsuitableRatio ?? preset.DefaultUnsuitableRatio;

            bottomUp.Add(new LayerAreaBreakdown(
                band.Kind,
                preset.KoreanName,
                h,
                curW,
                nextW,
                area,
                slope,
                l,
                c,
                uns));
            soilGross += area;
            curW = nextW;
        }

        bottomUp.Reverse();
        double topWidth = curW;
        double paveArea = topWidth * paveApplied;
        double totalGross = soilGross + paveArea;
        return (bottomUp, paveApplied, paveArea, soilGross, totalGross, topWidth);
    }

        public static (double PipeArea, double BeddingArea, double CushionArea, double GeneralBackfillArea,
        double ReusableCompacted, double BorrowCompacted, double SpoilBank, double SpoilLoose,
        double PaveRestoreWidth, double PaveRestoreAreaPerM, double PaveRestoreVolPerM)
        ComputeBackfillAndSpoil(
            double bottomWidthM,
            double topWidthM,
            double pipeOdM,
            double soilGrossAreaM2,
            BeddingSpec bedding,
            PavementLayerSpec pavement,
            double cushionAboveCrownM,
            IReadOnlyList<LayerAreaBreakdown> layers)
    {
        double pipeArea = Math.PI * Math.Pow(pipeOdM * 0.5, 2.0);
        double pipeOccupied = Math.Min(pipeArea, soilGrossAreaM2);

        double rawBedding = bedding.Kind switch
        {
            BeddingKind.None => 0.0,
            BeddingKind.SandStandard => bottomWidthM * bedding.ThicknessM,
            BeddingKind.SandCompacted => bottomWidthM * bedding.ThicknessM +
                Math.Max(0.0, bottomWidthM * (pipeOdM * 0.25) - pipeOccupied * 0.25),
            BeddingKind.Concrete180 => Math.Max(0.0,
                Math.Min(bottomWidthM, pipeOdM + 2.0 * bedding.SideClearanceM) * (bedding.ThicknessM + pipeOdM * 0.5) - pipeOccupied * 0.5),
            BeddingKind.Concrete360 => Math.Max(0.0,
                Math.Min(bottomWidthM, pipeOdM + 2.0 * bedding.SideClearanceM) * (bedding.ThicknessM + pipeOdM + 0.15) - pipeOccupied),
            _ => 0.0
        };
        double beddingArea = Math.Max(0.0, Math.Min(Math.Max(0.0, soilGrossAreaM2 - pipeOccupied), rawBedding));

        double remPipeInCushion = bedding.Kind switch
        {
            BeddingKind.Concrete360 => 0.0,
            BeddingKind.Concrete180 => pipeOccupied * 0.5,
            BeddingKind.SandCompacted => pipeOccupied * 0.75,
            _ => pipeOccupied
        };
        double cushionZoneTotal = Math.Max(0.0, bottomWidthM * (pipeOdM + Math.Max(0.0, cushionAboveCrownM)) -
            (bedding.Kind == BeddingKind.Concrete180 ? bottomWidthM * (pipeOdM * 0.5) : 0.0));
        double rawCushion = Math.Max(0.0, cushionZoneTotal - remPipeInCushion);
        double maxRemAfterBeddingPipe = Math.Max(0.0, soilGrossAreaM2 - pipeOccupied - beddingArea);
        double cushionArea = Math.Min(maxRemAfterBeddingPipe, rawCushion);

        double generalBackfill = Math.Max(0.0, soilGrossAreaM2 - pipeOccupied - beddingArea - cushionArea);

        double totalReusableCompacted = 0.0;
        var layerStats = new List<(double Bank, double UnsuitableBank, double UsableBank, double UsableCompacted, double SwellL)>(layers.Count);

        foreach (LayerAreaBreakdown lyr in layers)
        {
            double bank = lyr.AreaM2;
            double unsRatio = Math.Max(0.0, Math.Min(1.0, lyr.UnsuitableRatio));
            double unsBank = bank * unsRatio;
            double usableBank = bank - unsBank;
            double usableCompacted = usableBank * lyr.ShrinkC;
            totalReusableCompacted += usableCompacted;
            layerStats.Add((bank, unsBank, usableBank, usableCompacted, lyr.SwellL));
        }

        double borrowCompacted = Math.Max(0.0, generalBackfill - totalReusableCompacted);
        double usedRatio = totalReusableCompacted > 1e-12
            ? Math.Min(1.0, generalBackfill / totalReusableCompacted)
            : 0.0;

        double spoilBank = 0.0;
        double spoilLoose = 0.0;
        foreach (var ls in layerStats)
        {
            double unusedUsableBank = ls.UsableBank * (1.0 - usedRatio);
            double layerSpoilBank = ls.UnsuitableBank + unusedUsableBank;
            spoilBank += layerSpoilBank;
            spoilLoose += layerSpoilBank * ls.SwellL;
        }

        double paveRestoreW = topWidthM + 2.0 * Math.Max(0.0, pavement.CutAllowancePerSideM);
        double paveRestoreAreaPerM = pavement.TotalThicknessM > 0.0 ? paveRestoreW : 0.0;
        double paveRestoreVolPerM = paveRestoreW * pavement.TotalThicknessM;

        return (pipeOccupied, beddingArea, cushionArea, generalBackfill,
            totalReusableCompacted, borrowCompacted, spoilBank, spoilLoose,
            paveRestoreW, paveRestoreAreaPerM, paveRestoreVolPerM);
    }

        public static EngineeringCrossSectionResult Run(EngineeringCrossSectionRequest req)
    {
        if (req == null) throw new ArgumentNullException(nameof(req));

        var errors = new List<string>();
        var diagnostics = new List<string>();
        BeddingSpec bedding = req.Bedding ?? new BeddingSpec();
        PavementLayerSpec pavement = req.Pavement ?? new PavementLayerSpec();

        if (string.IsNullOrWhiteSpace(req.RouteId)) errors.Add("ROUTE_REQUIRED: 노선 ID를 지정하세요.");
        if (string.IsNullOrWhiteSpace(req.Unit)) errors.Add("UNIT_UNKNOWN: 단위를 명시하세요.");
        if (string.IsNullOrWhiteSpace(req.Datum)) errors.Add("DATUM_UNKNOWN: 표고 기준면을 명시하세요.");
        if (req.Stations == null || req.Stations.Count == 0) errors.Add("MISSING_STATIONS: 측점 데이터가 없습니다.");
        if (req.BottomWidthOverrideM.HasValue && (!IsFinitePositive(req.BottomWidthOverrideM.Value)))
            errors.Add("INVALID_WIDTH: 굴착 저폭은 유한한 양수여야 합니다.");
        if (req.WorkingAllowancePerSideM.HasValue && (!IsFinite(req.WorkingAllowancePerSideM.Value) || req.WorkingAllowancePerSideM.Value < 0))
            errors.Add("INVALID_ALLOWANCE: 작업여유폭은 0 이상이어야 합니다.");
        if (req.SideSlopeOverrideHPerV.HasValue && (!IsFinite(req.SideSlopeOverrideHPerV.Value) || req.SideSlopeOverrideHPerV.Value < 0))
            errors.Add("INVALID_SLOPE: 사면 구배(H:V)는 0 이상이어야 합니다.");

        if (errors.Count > 0)
            return EmptyResult(req, bedding, pavement, errors, diagnostics);

        var ordered = req.Stations!.OrderBy(s => s.ChainageM).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            CrossSectionStationInput st = ordered[i];
            if (!IsFinite(st.ChainageM) || !IsFinite(st.GroundElevM) || !IsFinite(st.OuterInvertElevM) ||
                !IsFinitePositive(st.PipeOdM) || !IsFinite(st.PipeWallThicknessM) || st.PipeWallThicknessM < 0)
            {
                errors.Add($"INVALID_STATION: 측점 '{st.StationId}'에 비유한/음수 치수가 있습니다.");
                continue;
            }

            if (st.PipeWallThicknessM * 2.0 >= st.PipeOdM)
                errors.Add($"INVALID_PIPE_THICKNESS: 측점 '{st.StationId}' 관두께(2t={st.PipeWallThicknessM * 2.0:0.###}) >= 외경({st.PipeOdM:0.###}).");

            if (req.Integration == VolumeIntegrationMode.Prismoid && i > 0 && !st.MidSectionExcavationAreaM2.HasValue)
                errors.Add($"MISSING_MID_SECTION: 각주공식 선택 시 구간 '{ordered[i - 1].StationId}~{st.StationId}' 중간단면 면적이 필수입니다.");
        }

        if (errors.Count > 0)
            return EmptyResult(req, bedding, pavement, errors, diagnostics);

        var stationResults = new List<StationQuantityResult>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            CrossSectionStationInput st = ordered[i];
            double spanLen = i + 1 < ordered.Count
                ? Math.Max(1.0, ordered[i + 1].ChainageM - st.ChainageM)
                : (i > 0 ? Math.Max(1.0, st.ChainageM - ordered[i - 1].ChainageM) : 10.0);

            double beddingThick = bedding.Kind == BeddingKind.None ? 0.0 : Math.Max(0.0, bedding.ThicknessM);
            ShoringProfile initialProfile = ResolveExcavationProfile(st, req, beddingThick, 0.0, spanLen);
            var (layers, paveApplied, paveArea, soilGross, totalGross, topW) = ComputeLayerAreas(
                initialProfile.BottomWidthM,
                initialProfile.ExcavationDepthM,
                initialProfile.ResolvedMethod,
                pavement,
                st.SoilLayers,
                req.SideSlopeOverrideHPerV);

            ShoringProfile finalProfile = initialProfile with { TopWidthM = Math.Round(topW, 9) };

            double innerInv = st.OuterInvertElevM + st.PipeWallThicknessM;
            double crown = st.OuterInvertElevM + st.PipeOdM;
            double cover = st.GroundElevM - crown;
            double minReqCover = st.IsRoadway ? KdsPeStandards.MinCoverRoadM : KdsPeStandards.MinCoverSidewalkM;
            bool coverPass = cover >= minReqCover - 1e-9;
            var pipeGeom = new PipeGeometryMetrics(
                st.PipeOdM, st.PipeWallThicknessM, st.OuterInvertElevM, innerInv,
                crown, st.GroundElevM, cover, minReqCover, coverPass);

            if (!coverPass)
                diagnostics.Add($"[KDS 61] 측점 {st.StationId}: 토피고 {cover:0.00}m < 기준 {minReqCover:0.00}m");

            var qty = ComputeBackfillAndSpoil(
                finalProfile.BottomWidthM,
                topW,
                st.PipeOdM,
                soilGross,
                bedding,
                pavement,
                req.PipeCushionAboveCrownM,
                layers);

            stationResults.Add(new StationQuantityResult(
                st.StationId,
                st.ChainageM,
                pipeGeom,
                finalProfile,
                st.GroundwaterElevM,
                paveApplied,
                paveArea,
                soilGross,
                totalGross,
                layers,
                qty.PipeArea,
                qty.BeddingArea,
                bedding.LoadFactor,
                qty.CushionArea,
                qty.GeneralBackfillArea,
                qty.ReusableCompacted,
                qty.BorrowCompacted,
                qty.SpoilBank,
                qty.SpoilLoose,
                qty.PaveRestoreWidth,
                qty.PaveRestoreAreaPerM,
                qty.PaveRestoreVolPerM));
        }

        var intervals = new List<IntervalQuantityResult>(Math.Max(0, stationResults.Count - 1));
        var totalBySoil = new Dictionary<SoilLayerKind, double>();
        foreach (SoilLayerKind k in Enum.GetValues(typeof(SoilLayerKind)))
            totalBySoil[k] = 0.0;

        double totalLen = 0.0, totalExc = 0.0, totalPaveExc = 0.0, totalBed = 0.0, totalCushion = 0.0;
        double totalGenBf = 0.0, totalBorrow = 0.0, totalSpoilB = 0.0, totalSpoilL = 0.0;
        double totalPaveRestA = 0.0, totalPaveRestV = 0.0;

        for (int i = 0; i + 1 < stationResults.Count; i++)
        {
            StationQuantityResult a = stationResults[i];
            StationQuantityResult b = stationResults[i + 1];
            double len = b.ChainageM - a.ChainageM;
            if (len <= 1e-9)
            {
                diagnostics.Add($"SKIP_NONPOSITIVE_SPAN: {a.StationId}~{b.StationId} 연장 {len:0.###}m <= 0");
                continue;
            }

            double Integrate(double a1, double a2, double? am = null)
            {
                if (req.Integration == VolumeIntegrationMode.Prismoid && am.HasValue)
                    return len / 6.0 * (a1 + 4.0 * am.Value + a2);
                return (a1 + a2) * 0.5 * len;
            }

            double? midExc = ordered[i + 1].MidSectionExcavationAreaM2;
            double vExc = Integrate(a.TotalGrossAreaM2, b.TotalGrossAreaM2, midExc);
            double vPaveExc = Integrate(a.PavementExcavationAreaM2, b.PavementExcavationAreaM2);
            double vBed = Integrate(a.BeddingAreaM2, b.BeddingAreaM2);
            double vCush = Integrate(a.CushionAreaM2, b.CushionAreaM2);
            double vGenBf = Integrate(a.GeneralBackfillAreaM2, b.GeneralBackfillAreaM2);
            double vBorrow = Integrate(a.BorrowCompactedAreaM2, b.BorrowCompactedAreaM2);
            double vSpoilB = Integrate(a.SpoilBankAreaM2, b.SpoilBankAreaM2);
            double vSpoilL = Integrate(a.SpoilLooseAreaM2, b.SpoilLooseAreaM2);
            double aPaveRest = Integrate(a.PavementRestoreAreaPerM, b.PavementRestoreAreaPerM);
            double vPaveRest = Integrate(a.PavementRestoreVolumePerM, b.PavementRestoreVolumePerM);

            var bySoil = new Dictionary<SoilLayerKind, double>();
            foreach (SoilLayerKind kind in Enum.GetValues(typeof(SoilLayerKind)))
            {
                double sa = a.Layers.Where(l => l.Kind == kind).Sum(l => l.AreaM2);
                double sb = b.Layers.Where(l => l.Kind == kind).Sum(l => l.AreaM2);
                double sv = Integrate(sa, sb);
                if (sv > 0.0)
                {
                    bySoil[kind] = sv;
                    totalBySoil[kind] += sv;
                }
            }

            intervals.Add(new IntervalQuantityResult(
                a.StationId, b.StationId, len, req.Integration,
                vExc, bySoil, vPaveExc, vBed, vCush, vGenBf, vBorrow, vSpoilB, vSpoilL, aPaveRest, vPaveRest));

            totalLen += len;
            totalExc += vExc;
            totalPaveExc += vPaveExc;
            totalBed += vBed;
            totalCushion += vCush;
            totalGenBf += vGenBf;
            totalBorrow += vBorrow;
            totalSpoilB += vSpoilB;
            totalSpoilL += vSpoilL;
            totalPaveRestA += aPaveRest;
            totalPaveRestV += vPaveRest;
        }

        var summary = new EngineeringCrossSectionSummary(
            stationResults.Count,
            intervals.Count,
            totalLen,
            totalExc,
            totalBySoil,
            totalPaveExc,
            totalBed,
            totalCushion,
            totalGenBf,
            totalBorrow,
            totalSpoilB,
            totalSpoilL,
            totalPaveRestA,
            totalPaveRestV,
            stationResults.Count(s => !s.Pipe.CoverPass),
            stationResults.Count(s => s.Shoring.ResolvedMethod != ExcavationMethod.OpenCutSlope));

        return new EngineeringCrossSectionResult(
            req.RouteId, req.Revision, req.Unit, req.Datum, bedding, pavement, req.Integration,
            errors, diagnostics, stationResults, intervals, summary);
    }

    public static EngineeringCrossSectionRequest FromProfileSheet(
        ProfileSheetData sheet,
        string routeId = "R1",
        double? pipeOdOverrideM = null,
        ExcavationMethod method = ExcavationMethod.Auto,
        BeddingKind beddingKind = BeddingKind.SandStandard,
        double paveThicknessM = 0.20,
        double? sideSlopeHPerV = null,
        SoilLayerKind defaultSoil = SoilLayerKind.SandySoil,
        double? groundwaterDepthBelowGlM = null,
        double? lowerLayerDepthBelowGlM = null,
        SoilLayerKind? lowerSoilKind = null,
        bool isRoadway = true)
    {
        if (sheet == null) throw new ArgumentNullException(nameof(sheet));

        IReadOnlyList<SoilLayerBand> layers =
            lowerLayerDepthBelowGlM is double ld && ld > 0.05 && lowerSoilKind is SoilLayerKind lk && lk != defaultSoil
                ? new[] { new SoilLayerBand(defaultSoil, ld), new SoilLayerBand(lk, 12.0) }
                : new[] { new SoilLayerBand(defaultSoil, 12.0) };

        var stations = new List<CrossSectionStationInput>(sheet.Stations.Count);
        foreach (ProfileStationPoint pt in sheet.Stations)
        {
            double od = pipeOdOverrideM.HasValue && pipeOdOverrideM.Value > 0
                ? pipeOdOverrideM.Value
                : Math.Max(0.15, pt.DiameterMm / 1000.0);
            double? gwElev = groundwaterDepthBelowGlM is double gwd && gwd >= 0.0
                ? pt.Ground - gwd
                : (double?)null;
            stations.Add(new CrossSectionStationInput(
                pt.Name,
                pt.Distance,
                pt.Ground,
                pt.Invert,
                od,
                PipeWallThicknessM: Math.Max(0.02, Math.Round(od * 0.08, 4)),
                GroundwaterElevM: gwElev,
                IsRoadway: isRoadway,
                SoilLayers: layers));
        }

        double surface = Math.Min(0.05, paveThicknessM);
        double baseT = Math.Min(0.10, Math.Max(0.0, paveThicknessM - surface));
        double subbase = Math.Max(0.0, paveThicknessM - surface - baseT);

        return new EngineeringCrossSectionRequest(
            string.IsNullOrWhiteSpace(routeId) ? sheet.SheetName : routeId,
            sheet.Revision,
            stations,
            Method: method,
            SideSlopeOverrideHPerV: sideSlopeHPerV,
            Bedding: new BeddingSpec(beddingKind),
            Pavement: new PavementLayerSpec(surface, baseT, subbase, 0.30),
            Unit: sheet.Unit,
            Datum: sheet.Datum);
    }

    private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
    private static bool IsFinitePositive(double v) => IsFinite(v) && v > 0.0;

    private static EngineeringCrossSectionResult EmptyResult(
        EngineeringCrossSectionRequest req,
        BeddingSpec bedding,
        PavementLayerSpec pavement,
        IReadOnlyList<string> errors,
        IReadOnlyList<string> diagnostics) =>
        new(req.RouteId ?? "", req.Revision ?? "", req.Unit ?? "", req.Datum ?? "",
            bedding, pavement, req.Integration, errors, diagnostics,
            Array.Empty<StationQuantityResult>(), Array.Empty<IntervalQuantityResult>(),
            new EngineeringCrossSectionSummary(0, 0, 0, 0, new Dictionary<SoilLayerKind, double>(),
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0));
}
