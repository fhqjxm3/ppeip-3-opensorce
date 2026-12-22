using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ppiep.Core;

public enum PipelineServiceType
{
    SanitarySewer,
    StormSewer,
    CombinedSewer,
    WaterPressure
}

public enum PipeJointAlignment
{
    Crown,
    WaterSurface,
    Invert
}

public sealed record CrossingUtilityInput(
    string Name,
    double ChainageM,
    double CenterElevM,
    double OuterDiameterM,
    bool IsTransmissionMain = false);

public sealed record AutoDesignStationInput(
    string StationId,
    double ChainageM,
    double GroundElevM,
    double DesignFlowM3s,
    bool IsRoadway = true,
    double? FixedInvertElevM = null,
    double? PipeDiameterMmOverride = null,
    string PavementType = "ASP",
    string SoilType = "사질토",
    double MinorLossK = 0.15);

public sealed record LongitudinalAutoDesignRequest(
    string RouteId,
    string Revision,
    PipelineServiceType ServiceType,
    IReadOnlyList<AutoDesignStationInput> Stations,
    PipeJointAlignment JointAlignment = PipeJointAlignment.Crown,
    double ManningN = 0.013,
    double HazenWilliamsC = 130.0,
    double FrostDepthM = 0.60,
    double? DownstreamBoundaryHglM = null,
    double? UpstreamSupplyHeadM = null,
    IReadOnlyList<CrossingUtilityInput>? Crossings = null,
    string PipeMaterial = "PE",
    string Unit = "m",
    string Datum = "KVD2002");

public sealed record ManningHydraulicsResult(
    double DiameterM,
    double Slope,
    double ManningN,
    double FlowM3s,
    double FullFlowM3s,
    double PeakFlowM3s,
    double FillingRatio,
    double? UpperDualRootRatio,
    bool HasDualRoots,
    bool IsSurcharged,
    double DepthM,
    double VelocityMps,
    double FroudeNumber,
    bool IsTransitionalFlow,
    double ShearStressPa,
    bool IsSedimentRisk);

public sealed record DesignedPipeSegment(
    int SegmentIndex,
    string FromStationId,
    string ToStationId,
    double LengthM,
    double DiameterMm,
    double Slope,
    double SlopePct,
    double UpstreamInvertM,
    double DownstreamInvertM,
    double DesignFlowM3s,
    double VelocityMps,
    double FillingRatio,
    double HeadLossM,
    double LocalLossM,
    double FroudeNumber,
    double ShearStressPa,
    bool HasDualRoots,
    bool IsSurcharged,
    double MaxManholeSpacingM,
    bool SpacingExceeded,
    bool VelocityPass,
    string Note);

public sealed record DesignedStationNode(
    int Index,
    string StationId,
    double ChainageM,
    double GroundElevM,
    double IncomingInvertM,
    double OutgoingInvertM,
    double CrownElevM,
    double DiameterMm,
    double DropHeightM,
    bool DropManholeRequired,
    bool DropExceedsSingleLimit,
    double CoverDepthM,
    double MinRequiredCoverM,
    bool CoverPass,
    double ExcavationDepthM,
    double HglElevM,
    double EglElevM,
    double? PressureKpa,
    bool IsFlooded,
    bool IsSurcharged,
    bool IsFixedInvertPreserved,
    string PavementType,
    string SoilType,
    string UtilityNote);

public sealed record AuxiliaryManholeCandidate(
    string SegmentName,
    double ChainageM,
    double InterpolatedGroundM,
    double InterpolatedInvertM,
    string Reason);

public sealed record AppurtenanceCandidate(
    string Kind,
    string StationId,
    double ChainageM,
    double ElevM,
    string Reason);

public sealed record LongitudinalAutoDesignResult(
    string RouteId,
    string Revision,
    PipelineServiceType ServiceType,
    PipeJointAlignment JointAlignment,
    string PipeMaterial,
    string Unit,
    string Datum,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Diagnostics,
    IReadOnlyList<DesignedStationNode> Nodes,
    IReadOnlyList<DesignedPipeSegment> Segments,
    IReadOnlyList<AuxiliaryManholeCandidate> AuxiliaryManholes,
    IReadOnlyList<AppurtenanceCandidate> Appurtenances,
    double TotalLengthM,
    int CoverFailCount,
    int VelocityFailCount,
    int DropManholeCount,
    int FloodedNodeCount);

public static class LongitudinalAutoDesignSolver
{
    public static readonly double[] StandardDiametersMm =
    {
        200, 250, 300, 350, 400, 450, 500, 600, 700, 800, 900, 1000, 1200, 1500
    };

        public static (string Velocity, string Filling, string ShearPa) FormatSegmentHydraulicCells(
        PipelineServiceType serviceType,
        DesignedPipeSegment? seg)
    {
        bool isGravityInvalid = serviceType != PipelineServiceType.WaterPressure && seg != null && seg.Slope <= 0.0;
        if (isGravityInvalid)
            return ("산정 불가", "산정 불가", "산정 불가");
        if (seg == null)
            return ("—", "—", "—");

        return (
            seg.VelocityMps.ToString("0.00", CultureInfo.InvariantCulture),
            (seg.FillingRatio * 100.0).ToString("0", CultureInfo.InvariantCulture),
            seg.ShearStressPa.ToString("0.0", CultureInfo.InvariantCulture));
    }

    public static double MaxManholeSpacing(double diameterMm)
    {
        if (diameterMm <= 600.0) return 75.0;
        if (diameterMm <= 1000.0) return 100.0;
        if (diameterMm <= 1500.0) return 150.0;
        return 200.0;
    }

    public static (double MinV, double MaxV, double MaxFill) ServiceLimits(PipelineServiceType svc) => svc switch
    {
        PipelineServiceType.SanitarySewer => (0.60, 3.00, 0.75),
        PipelineServiceType.StormSewer => (0.80, 3.00, 0.85),
        PipelineServiceType.CombinedSewer => (0.80, 3.00, 0.85),
        PipelineServiceType.WaterPressure => (0.30, 3.00, 1.00),
        _ => (0.60, 3.00, 0.75)
    };

    public static LongitudinalAutoDesignResult Solve(LongitudinalAutoDesignRequest req)
    {
        if (req == null) throw new ArgumentNullException(nameof(req));

        var errors = new List<string>();
        var diagnostics = new List<string>();

        if (string.IsNullOrWhiteSpace(req.RouteId))
            errors.Add("ROUTE_REQUIRED: 노선 ID를 지정하세요.");
        if (req.Stations == null || req.Stations.Count < 2)
            errors.Add("MISSING_STATIONS: 종단 자동설계에는 최소 2개 이상의 측점이 필요합니다.");
        if (!IsFinitePositive(req.ManningN) || !IsFinitePositive(req.HazenWilliamsC))
            errors.Add("INVALID_HYDRAULIC_PARAM: Manning n 및 Hazen-Williams C는 양수여야 합니다.");
        if (!IsFinite(req.FrostDepthM) || req.FrostDepthM < 0.0)
            errors.Add("INVALID_FROST_DEPTH: 동결심도는 0 이상이어야 합니다.");

        if (errors.Count > 0)
            return Empty(req, errors, diagnostics);

        var stList = req.Stations!.ToList();
        for (int i = 0; i < stList.Count; i++)
        {
            AutoDesignStationInput st = stList[i];
            if (!IsFinite(st.ChainageM) || !IsFinite(st.GroundElevM) || !IsFinitePositive(st.DesignFlowM3s))
            {
                errors.Add($"INVALID_FLOW: 측점 '{st.StationId}'의 거리·지반고·설계유량(>0)을 확인하세요.");
                break;
            }
            if (i > 0 && st.ChainageM <= stList[i - 1].ChainageM + 1e-9)
            {
                errors.Add($"NON_MONOTONIC_CHAINAGE: 측점 '{st.StationId}' 누가거리({st.ChainageM})가 이전 측점({stList[i - 1].ChainageM})보다 작거나 같습니다.");
                break;
            }
        }

        if (errors.Count > 0)
            return Empty(req, errors, diagnostics);

        int n = stList.Count;
        int segCount = n - 1;
        var (vMin, vMax, maxFill) = ServiceLimits(req.ServiceType);
        bool isPressure = req.ServiceType == PipelineServiceType.WaterPressure;

        var segDiamMm = new double[segCount];
        var segSlope = new double[segCount];
        var inInv = new double[n];
        var outInv = new double[n];
        var minReqCover = new double[n];
        var fixedPreserved = new bool[n];

        for (int i = 0; i < n; i++)
        {
            double baseCover = stList[i].IsRoadway ? KdsPeStandards.MinCoverRoadM : KdsPeStandards.MinCoverSidewalkM;
            minReqCover[i] = Math.Max(baseCover, req.FrostDepthM);
        }

        for (int i = 0; i < segCount; i++)
        {
            double q = stList[i].DesignFlowM3s;
            if (stList[i].PipeDiameterMmOverride.HasValue && stList[i].PipeDiameterMmOverride!.Value > 0)
            {
                segDiamMm[i] = stList[i].PipeDiameterMmOverride!.Value;
                continue;
            }

            double len = stList[i + 1].ChainageM - stList[i].ChainageM;
            double terrainSlope = Math.Max(0.001, (stList[i].GroundElevM - stList[i + 1].GroundElevM) / len);

            double chosen = StandardDiametersMm[StandardDiametersMm.Length - 1];
            foreach (double candMm in StandardDiametersMm)
            {
                double d = candMm / 1000.0;
                if (isPressure)
                {
                    double area = Math.PI * d * d * 0.25;
                    double v = q / area;
                    if (v <= vMax)
                    {
                        chosen = candMm;
                        break;
                    }
                }
                else
                {
                    double sTry = Math.Max(0.002, Math.Min(terrainSlope, 0.05));
                    ManningHydraulicsResult mh = CircularManningHydraulics.SolvePartialFlow(d, sTry, req.ManningN, q);
                    if (!mh.IsSurcharged && mh.FillingRatio <= maxFill + 1e-6 && mh.VelocityMps <= vMax + 1e-6)
                    {
                        chosen = candMm;
                        break;
                    }
                }
            }
            segDiamMm[i] = chosen;
        }

        double firstOd = segDiamMm[0] / 1000.0;
        if (stList[0].FixedInvertElevM.HasValue)
        {
            outInv[0] = stList[0].FixedInvertElevM!.Value;
            fixedPreserved[0] = true;
        }
        else
        {
            outInv[0] = stList[0].GroundElevM - minReqCover[0] - firstOd;
        }
        inInv[0] = outInv[0];

        var dropFlags = new bool[n];
        var dropLimitFlags = new bool[n];
        var utilNotes = new string[n];
        for (int i = 0; i < n; i++) utilNotes[i] = string.Empty;

        for (int i = 0; i < segCount; i++)
        {
            double len = stList[i + 1].ChainageM - stList[i].ChainageM;
            double dM = segDiamMm[i] / 1000.0;
            double q = stList[i].DesignFlowM3s;
            double nextTargetInv = stList[i + 1].FixedInvertElevM
                ?? (stList[i + 1].GroundElevM - minReqCover[i + 1] - dM);

            if (isPressure)
            {
                if (stList[i + 1].FixedInvertElevM.HasValue)
                {
                    nextTargetInv = stList[i + 1].FixedInvertElevM!.Value;
                    fixedPreserved[i + 1] = true;
                }
                nextTargetInv = AdjustForCrossings(
                    req.Crossings, stList[i].ChainageM, stList[i + 1].ChainageM,
                    outInv[i], nextTargetInv, dM, fixedPreserved[i + 1], out string cNote);
                if (!string.IsNullOrEmpty(cNote)) utilNotes[i + 1] = cNote;

                inInv[i + 1] = nextTargetInv;
                outInv[i + 1] = nextTargetInv;
                segSlope[i] = (outInv[i] - inInv[i + 1]) / len;
                continue;
            }

            double sMin = FindMinGravitySlope(dM, req.ManningN, q, vMin, maxFill);
            double sMax = FindMaxGravitySlope(dM, req.ManningN, q, vMax);
            if (sMax < sMin) sMax = sMin;

            double sNatural = (outInv[i] - nextTargetInv) / len;
            double chosenSlope;
            if (stList[i + 1].FixedInvertElevM.HasValue)
            {
                fixedPreserved[i + 1] = true;
                if (sNatural < sMin)
                {
                    string slopeCondition = sNatural < -1e-9
                        ? "역구배"
                        : Math.Abs(sNatural) <= 1e-9
                            ? "수평"
                            : "완구배(최소구배 미달)";
                    diagnostics.Add(
                        $"[KDS] 구간 {stList[i].StationId}→{stList[i + 1].StationId}: 고정 관저고 기준 자연구배 {sNatural * 100.0:0.000}% ({slopeCondition}, 최소구배 {sMin * 100.0:0.000}%) — 입력 관저고를 유입·유출 양쪽에 유지했으니 관저고 또는 구배를 재확인하세요.");
                    chosenSlope = sNatural;
                }
                else
                {
                    chosenSlope = Math.Min(sNatural, sMax);
                }
            }
            else if (sNatural < sMin)
            {
                chosenSlope = sMin;
            }
            else if (sNatural <= sMax)
            {
                chosenSlope = sNatural;
            }
            else
            {
                chosenSlope = sMax;
            }

            double arrivedInv = fixedPreserved[i + 1] && sNatural < sMin
                ? nextTargetInv
                : outInv[i] - chosenSlope * len;
            double adjustedArrived = AdjustForCrossings(
                req.Crossings, stList[i].ChainageM, stList[i + 1].ChainageM,
                outInv[i], arrivedInv, dM, fixedPreserved[i + 1], out string crossNote);
            if (adjustedArrived < arrivedInv - 1e-6 && !fixedPreserved[i + 1])
            {
                chosenSlope = (outInv[i] - adjustedArrived) / len;
                arrivedInv = adjustedArrived;
            }
            if (!string.IsNullOrEmpty(crossNote)) utilNotes[i + 1] = crossNote;

            segSlope[i] = chosenSlope;
            inInv[i + 1] = arrivedInv;

            if (stList[i + 1].FixedInvertElevM.HasValue)
            {
                outInv[i + 1] = stList[i + 1].FixedInvertElevM!.Value;
            }
            else if (i + 1 < segCount)
            {
                double nextDM = segDiamMm[i + 1] / 1000.0;
                double baseNextOut = stList[i + 1].GroundElevM - minReqCover[i + 1] - nextDM;
                double jointOut = inInv[i + 1];
                if (nextDM > dM && req.JointAlignment == PipeJointAlignment.Crown)
                    jointOut = inInv[i + 1] + dM - nextDM;
                else if (nextDM > dM && req.JointAlignment == PipeJointAlignment.WaterSurface)
                {
                    var mUp = CircularManningHydraulics.SolvePartialFlow(dM, chosenSlope, req.ManningN, q);
                    var mDn = CircularManningHydraulics.SolvePartialFlow(nextDM, chosenSlope, req.ManningN, stList[i + 1].DesignFlowM3s);
                    jointOut = inInv[i + 1] + mUp.DepthM - mDn.DepthM;
                }

                outInv[i + 1] = Math.Min(jointOut, baseNextOut);
            }
            else
            {
                outInv[i + 1] = inInv[i + 1];
            }

            double drop = inInv[i + 1] - outInv[i + 1];
            if (drop < -1e-3)
            {
                diagnostics.Add(
                    $"[KDS] 측점 {stList[i + 1].StationId}: 맨홀 역낙차 {drop * 1000.0:0}mm (유입관저 EL.{inInv[i + 1]:0.00} < 유출관저 EL.{outInv[i + 1]:0.00}) — 고정 관저고 또는 상류 구배 재확인 필요");
            }
            if (drop >= 0.60 - 1e-6)
            {
                dropFlags[i + 1] = true;
                if (drop > 1.50 + 1e-6)
                {
                    dropLimitFlags[i + 1] = true;
                    diagnostics.Add($"[KDS 61] 측점 {stList[i + 1].StationId}: 맨홀 낙차 {drop:0.00}m > 1.50m (다단 부관/계단접합 <=0.3m/단 검토)");
                }
            }
        }

        var hydraulics = new ManningHydraulicsResult[segCount];
        var auxManholes = new List<AuxiliaryManholeCandidate>();
        var appurtenances = new List<AppurtenanceCandidate>();

        for (int i = 0; i < segCount; i++)
        {
            double len = stList[i + 1].ChainageM - stList[i].ChainageM;
            double dM = segDiamMm[i] / 1000.0;
            double q = stList[i].DesignFlowM3s;

            if (isPressure)
            {
                double area = Math.PI * dM * dM * 0.25;
                double v = q / area;
                double hf = CircularManningHydraulics.HazenWilliamsHeadLoss(len, dM, q, req.HazenWilliamsC);
                double sf = hf / len;
                hydraulics[i] = new ManningHydraulicsResult(
                    dM, sf, req.ManningN, q, q, q, 1.0, null, false, false, dM, v, 0.0, false, 0.0, false);
            }
            else
            {
                hydraulics[i] = CircularManningHydraulics.SolvePartialFlow(dM, segSlope[i], req.ManningN, q);
            }

            double maxSpace = MaxManholeSpacing(segDiamMm[i]);
            if (len > maxSpace + 1e-6)
            {
                int spans = (int)Math.Ceiling(len / maxSpace);
                for (int k = 1; k < spans; k++)
                {
                    double frac = (double)k / spans;
                    double ch = stList[i].ChainageM + len * frac;
                    double gInterp = stList[i].GroundElevM + (stList[i + 1].GroundElevM - stList[i].GroundElevM) * frac;
                    double invInterp = outInv[i] - segSlope[i] * (len * frac);
                    auxManholes.Add(new AuxiliaryManholeCandidate(
                        $"{stList[i].StationId}~{stList[i + 1].StationId}",
                        Math.Round(ch, 3),
                        Math.Round(gInterp, 3),
                        Math.Round(invInterp, 3),
                        $"KDS 61 최대간격 {maxSpace:0}m 초과(L={len:0.#}m)"));
                }
            }
        }

        if (isPressure && n >= 3)
        {
            for (int i = 1; i < n - 1; i++)
            {
                if (outInv[i] > outInv[i - 1] + 0.05 && outInv[i] > outInv[i + 1] + 0.05)
                    appurtenances.Add(new AppurtenanceCandidate("공기변(Air Valve)", stList[i].StationId, stList[i].ChainageM, outInv[i], "상수도 종단 국부 고점"));
                else if (outInv[i] < outInv[i - 1] - 0.05 && outInv[i] < outInv[i + 1] - 0.05)
                    appurtenances.Add(new AppurtenanceCandidate("이토변(Washout)", stList[i].StationId, stList[i].ChainageM, outInv[i], "상수도 종단 국부 저점"));
            }
        }

        var hgl = new double[n];
        var egl = new double[n];
        var segHeadLoss = new double[segCount];
        var segLocalLoss = new double[segCount];
        const double gAcc = 9.80665;

        if (isPressure)
        {
            hgl[0] = req.UpstreamSupplyHeadM ?? (stList[0].GroundElevM + 35.0);
            double v0 = hydraulics[0].VelocityMps;
            egl[0] = hgl[0] + v0 * v0 / (2.0 * gAcc);

            for (int i = 0; i < segCount; i++)
            {
                double len = stList[i + 1].ChainageM - stList[i].ChainageM;
                double dM = segDiamMm[i] / 1000.0;
                double q = stList[i].DesignFlowM3s;
                double v = hydraulics[i].VelocityMps;
                double hf = CircularManningHydraulics.HazenWilliamsHeadLoss(len, dM, q, req.HazenWilliamsC);
                double hl = Math.Max(0.0, stList[i + 1].MinorLossK) * v * v / (2.0 * gAcc);
                segHeadLoss[i] = hf;
                segLocalLoss[i] = hl;
                hgl[i + 1] = hgl[i] - hf - hl;
                egl[i + 1] = hgl[i + 1] + v * v / (2.0 * gAcc);
            }
        }
        else
        {
            hgl[n - 1] = req.DownstreamBoundaryHglM ?? (inInv[n - 1] + hydraulics[segCount - 1].DepthM);
            double vLast = hydraulics[segCount - 1].VelocityMps;
            egl[n - 1] = hgl[n - 1] + vLast * vLast / (2.0 * gAcc);

            for (int i = segCount - 1; i >= 0; i--)
            {
                double len = stList[i + 1].ChainageM - stList[i].ChainageM;
                double dM = segDiamMm[i] / 1000.0;
                double v = hydraulics[i].VelocityMps;
                double sf = hydraulics[i].IsSurcharged
                    ? SurchargedFrictionSlope(dM, req.ManningN, stList[i].DesignFlowM3s)
                    : segSlope[i];
                double hf = sf * len;
                double hl = Math.Max(0.0, stList[i + 1].MinorLossK) * v * v / (2.0 * gAcc);
                segHeadLoss[i] = hf;
                segLocalLoss[i] = hl;

                double normalHglUp = outInv[i] + hydraulics[i].DepthM;
                hgl[i] = Math.Max(normalHglUp, hgl[i + 1] + hf + hl);
                egl[i] = hgl[i] + v * v / (2.0 * gAcc);
            }
        }

        var nodes = new List<DesignedStationNode>(n);
        for (int i = 0; i < n; i++)
        {
            double diamMm = i < segCount ? segDiamMm[i] : segDiamMm[segCount - 1];
            double dM = diamMm / 1000.0;
            double crown = outInv[i] + dM;
            double cover = stList[i].GroundElevM - crown;
            bool coverPass = cover >= minReqCover[i] - 1e-9;
            double excDepth = Math.Max(0.0, stList[i].GroundElevM - (outInv[i] - 0.15));
            double drop = Math.Max(0.0, inInv[i] - outInv[i]);
            double? pressureKpa = isPressure
                ? CircularManningHydraulics.HeadToPressureKpa(hgl[i], outInv[i] + dM * 0.5)
                : (double?)null;
            bool flooded = hgl[i] > stList[i].GroundElevM + 1e-6;
            bool surcharged = !isPressure && hgl[i] > crown + 1e-6;

            if (!coverPass)
                diagnostics.Add($"[KDS] 측점 {stList[i].StationId}: 토피 {cover:0.00}m < 최소기준 {minReqCover[i]:0.00}m");
            if (flooded)
                diagnostics.Add($"[수리] 측점 {stList[i].StationId}: HGL {hgl[i]:0.00}m > 지반고 {stList[i].GroundElevM:0.00}m (맨홀 월류 위험)");
            if (pressureKpa.HasValue && (pressureKpa.Value < 150.0 || pressureKpa.Value > 700.0))
                diagnostics.Add($"[KDS 57] 측점 {stList[i].StationId}: 수압 {pressureKpa.Value:0.1} kPa (허용 150~700 kPa 범위 이탈)");

            nodes.Add(new DesignedStationNode(
                i,
                stList[i].StationId,
                stList[i].ChainageM,
                stList[i].GroundElevM,
                inInv[i],
                outInv[i],
                crown,
                diamMm,
                drop,
                dropFlags[i],
                dropLimitFlags[i],
                cover,
                minReqCover[i],
                coverPass,
                excDepth,
                hgl[i],
                egl[i],
                pressureKpa,
                flooded,
                surcharged,
                fixedPreserved[i],
                stList[i].PavementType,
                stList[i].SoilType,
                utilNotes[i]));
        }

        var segments = new List<DesignedPipeSegment>(segCount);
        for (int i = 0; i < segCount; i++)
        {
            double len = stList[i + 1].ChainageM - stList[i].ChainageM;
            ManningHydraulicsResult mh = hydraulics[i];
            double maxSp = MaxManholeSpacing(segDiamMm[i]);
            bool spacingExceeded = len > maxSp + 1e-6;
            bool gravitySlopeInvalid = !isPressure && segSlope[i] <= 0.0;
            bool velPass = gravitySlopeInvalid
                ? false
                : isPressure
                ? mh.VelocityMps <= vMax + 1e-9
                : (mh.VelocityMps >= vMin - 1e-9 && mh.VelocityMps <= vMax + 1e-9);

            var notes = new List<string>();
            if (gravitySlopeInvalid)
            {
                string cond = segSlope[i] < -1e-9 ? "역구배" : "수평";
                notes.Add($"자연유하 불가({cond}) · 수리 산정 불가");
            }
            else if (!velPass)
            {
                notes.Add($"유속 {mh.VelocityMps:0.2f}m/s 범위({vMin:0.1}~{vMax:0.1}) 이탈");
            }
            if (mh.HasDualRoots) notes.Add("이중근(y/D>0.938)");
            if (mh.IsTransitionalFlow) notes.Add($"천이류(Fr={mh.FroudeNumber:0.2f})");
            if (!gravitySlopeInvalid && !isPressure && mh.IsSedimentRisk)
                notes.Add($"소류력부족({mh.ShearStressPa:0.2f}Pa<1.0)");
            if (spacingExceeded) notes.Add($"맨홀간격초과({len:0.#}>{maxSp:0}m)");

            segments.Add(new DesignedPipeSegment(
                i,
                stList[i].StationId,
                stList[i + 1].StationId,
                len,
                segDiamMm[i],
                segSlope[i],
                segSlope[i] * 100.0,
                outInv[i],
                inInv[i + 1],
                stList[i].DesignFlowM3s,
                mh.VelocityMps,
                mh.FillingRatio,
                segHeadLoss[i],
                segLocalLoss[i],
                mh.FroudeNumber,
                mh.ShearStressPa,
                mh.HasDualRoots,
                mh.IsSurcharged,
                maxSp,
                spacingExceeded,
                velPass,
                notes.Count == 0 ? "적정" : string.Join(" · ", notes)));
        }

        double totalLen = stList[n - 1].ChainageM - stList[0].ChainageM;
        return new LongitudinalAutoDesignResult(
            req.RouteId, req.Revision, req.ServiceType, req.JointAlignment,
            req.PipeMaterial, req.Unit, req.Datum,
            errors, diagnostics, nodes, segments, auxManholes, appurtenances,
            totalLen,
            nodes.Count(nd => !nd.CoverPass),
            segments.Count(sg => !sg.VelocityPass),
            nodes.Count(nd => nd.DropManholeRequired),
            nodes.Count(nd => nd.IsFlooded));
    }

        public static IReadOnlyList<CrossingUtilityInput> ParseCrossings(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<CrossingUtilityInput>();
        var list = new List<CrossingUtilityInput>();
        foreach (string item in raw!.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string entry = item.Trim();
            if (entry.Length == 0) continue;

            var dMatch = System.Text.RegularExpressions.Regex.Match(entry, @"[DdΦφ]\s*(\d+(?:\.\d+)?)");
            var chMatch = System.Text.RegularExpressions.Regex.Match(entry, @"@\s*(-?\d+(?:\.\d+)?)");
            var elMatch = System.Text.RegularExpressions.Regex.Match(entry, @"(?:EL|el|El)\s*[:=]?\s*(-?\d+(?:\.\d+)?)");
            if (!chMatch.Success || !elMatch.Success) continue;

            double ch = double.Parse(chMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            double el = double.Parse(elMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            double dMm = dMatch.Success ? double.Parse(dMatch.Groups[1].Value, CultureInfo.InvariantCulture) : 300.0;
            double odM = Math.Max(0.05, Math.Min(3.0, dMm >= 20.0 ? dMm / 1000.0 : dMm));

            string name = entry;
            int cut = entry.IndexOfAny(new[] { '@', ' ' });
            if (cut > 0) name = entry.Substring(0, cut).Trim();
            if (string.IsNullOrWhiteSpace(name)) name = "지장물";

            list.Add(new CrossingUtilityInput(name, ch, el, odM));
        }
        return list;
    }

    public static LongitudinalAutoDesignRequest FromProfileSheet(
        ProfileSheetData sheet,
        PipelineServiceType serviceType = PipelineServiceType.SanitarySewer,
        double designFlowM3s = 0.08,
        double frostDepthM = 0.60,
        bool fixImportedInverts = false)
    {
        if (sheet == null) throw new ArgumentNullException(nameof(sheet));
        var stations = sheet.Stations
            .Select(pt => new AutoDesignStationInput(
                pt.Name,
                pt.Distance,
                pt.Ground,
                designFlowM3s,
                IsRoadway: true,
                FixedInvertElevM: fixImportedInverts && !double.IsNaN(pt.Invert) && !double.IsInfinity(pt.Invert)
                    ? pt.Invert
                    : (double?)null,
                PipeDiameterMmOverride: pt.DiameterMm > 0 ? pt.DiameterMm : (double?)null))
            .ToList();

        return new LongitudinalAutoDesignRequest(
            sheet.SheetName,
            sheet.Revision,
            serviceType,
            stations,
            FrostDepthM: frostDepthM,
            Unit: sheet.Unit,
            Datum: sheet.Datum);
    }

    private static double FindMinGravitySlope(double dM, double n, double q, double vMin, double maxFill)
    {
        double lo = 0.0005, hi = 0.20;
        for (int iter = 0; iter < 40; iter++)
        {
            double mid = 0.5 * (lo + hi);
            var mh = CircularManningHydraulics.SolvePartialFlow(dM, mid, n, q);
            if (!mh.IsSurcharged && mh.FillingRatio <= maxFill && mh.VelocityMps >= vMin)
                hi = mid;
            else
                lo = mid;
        }
        return hi;
    }

    private static double FindMaxGravitySlope(double dM, double n, double q, double vMax)
    {
        double lo = 0.0005, hi = 0.30;
        for (int iter = 0; iter < 40; iter++)
        {
            double mid = 0.5 * (lo + hi);
            var mh = CircularManningHydraulics.SolvePartialFlow(dM, mid, n, q);
            if (mh.VelocityMps <= vMax)
                lo = mid;
            else
                hi = mid;
        }
        return lo;
    }

    private static double SurchargedFrictionSlope(double dM, double n, double q)
    {
        double area = Math.PI * dM * dM * 0.25;
        double r = dM * 0.25;
        double k = area * Math.Pow(r, 2.0 / 3.0) / n;
        if (k <= 1e-12) return 0.01;
        double ratio = q / k;
        return ratio * ratio;
    }

    private static double AdjustForCrossings(
        IReadOnlyList<CrossingUtilityInput>? crossings,
        double ch0,
        double ch1,
        double inv0,
        double inv1,
        double pipeOdM,
        bool isFixedDownstream,
        out string note)
    {
        note = string.Empty;
        if (crossings == null || crossings.Count == 0 || ch1 <= ch0) return inv1;

        double result = inv1;
        var msgs = new List<string>();
        foreach (CrossingUtilityInput cr in crossings)
        {
            if (cr.ChainageM < ch0 - 1e-6 || cr.ChainageM > ch1 + 1e-6) continue;
            double frac = Math.Max(0.0, Math.Min(1.0, (cr.ChainageM - ch0) / (ch1 - ch0)));
            double pipeInvAt = inv0 + (result - inv0) * frac;
            double pipeCrownAt = pipeInvAt + pipeOdM;
            double crBottom = cr.CenterElevM - cr.OuterDiameterM * 0.5;
            double crTop = cr.CenterElevM + cr.OuterDiameterM * 0.5;
            double reqClear = cr.IsTransmissionMain ? 0.50 : 0.30;

            bool overlap = pipeCrownAt > crBottom - reqClear + 1e-6 && pipeInvAt < crTop + reqClear - 1e-6;
            if (overlap)
            {
                if (!isFixedDownstream && frac > 0.05)
                {
                    double neededCrown = crBottom - reqClear;
                    double neededInvAt = neededCrown - pipeOdM;
                    double neededInv1 = inv0 + (neededInvAt - inv0) / frac;
                    if (neededInv1 < result)
                        result = neededInv1;
                    msgs.Add($"[{cr.Name} 하부회피 이격>={reqClear:0.2f}m]");
                }
                else
                {
                    msgs.Add($"[{cr.Name} 이격<{reqClear:0.2f}m 경고]");
                }
            }
        }

        if (msgs.Count > 0) note = string.Join(" ", msgs);
        return result;
    }

    private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
    private static bool IsFinitePositive(double v) => IsFinite(v) && v > 0.0;

    private static LongitudinalAutoDesignResult Empty(
        LongitudinalAutoDesignRequest req, IReadOnlyList<string> errors, IReadOnlyList<string> diagnostics) =>
        new(req.RouteId ?? "", req.Revision ?? "", req.ServiceType, req.JointAlignment,
            req.PipeMaterial ?? "", req.Unit ?? "", req.Datum ?? "",
            errors, diagnostics, Array.Empty<DesignedStationNode>(), Array.Empty<DesignedPipeSegment>(),
            Array.Empty<AuxiliaryManholeCandidate>(), Array.Empty<AppurtenanceCandidate>(),
            0.0, 0, 0, 0, 0);
}

public static class CircularManningHydraulics
{
    private const double Gravity = 9.80665;
    private const double PeakFillingRatio = 0.93818;

    public static (double Q, double V, double R, double Froude, double ShearPa, double Depth) ComputeAtRatio(
        double diameterM, double slope, double manningN, double ratioYOverD)
    {
        if (diameterM <= 0 || slope <= 0 || manningN <= 0 || ratioYOverD <= 0)
            return (0.0, 0.0, 0.0, 0.0, 0.0, 0.0);

        double u = Math.Min(1.0, Math.Max(1e-6, ratioYOverD));
        double theta = u >= 1.0 - 1e-12 ? 2.0 * Math.PI : 2.0 * Math.Acos(Math.Max(-1.0, Math.Min(1.0, 1.0 - 2.0 * u)));
        double area = (diameterM * diameterM / 8.0) * (theta - Math.Sin(theta));
        double wetP = (diameterM * 0.5) * theta;
        double r = wetP > 1e-12 ? area / wetP : 0.0;
        double q = (1.0 / manningN) * area * Math.Pow(r, 2.0 / 3.0) * Math.Sqrt(slope);
        double v = area > 1e-12 ? q / area : 0.0;
        double topWidth = diameterM * Math.Sin(theta * 0.5);
        double dh = topWidth > 1e-9 ? area / topWidth : diameterM;
        double fr = dh > 1e-9 ? v / Math.Sqrt(Gravity * dh) : 0.0;
        double tau = 1000.0 * Gravity * r * slope;
        return (q, v, r, fr, tau, u * diameterM);
    }

    public static ManningHydraulicsResult SolvePartialFlow(
        double diameterM, double slope, double manningN, double flowM3s)
    {
        if (diameterM <= 0 || slope <= 0 || manningN <= 0 || flowM3s <= 0)
        {
            return new ManningHydraulicsResult(
                diameterM, slope, manningN, flowM3s, 0, 0, 0, null, false, false, 0, 0, 0, false, 0, false);
        }

        var full = ComputeAtRatio(diameterM, slope, manningN, 1.0);
        var peak = ComputeAtRatio(diameterM, slope, manningN, PeakFillingRatio);

        if (flowM3s > peak.Q + 1e-12)
        {
            double fullArea = Math.PI * diameterM * diameterM * 0.25;
            double vSur = flowM3s / fullArea;
            return new ManningHydraulicsResult(
                diameterM, slope, manningN, flowM3s, full.Q, peak.Q, 1.0, null, false, true,
                diameterM, vSur, full.Froude, false, full.ShearPa, full.ShearPa < 1.0);
        }

        double uLower = BisectIncreasing(diameterM, slope, manningN, flowM3s, 1e-6, PeakFillingRatio);
        double? uUpper = null;
        bool hasDual = flowM3s > full.Q + 1e-12;
        if (hasDual)
            uUpper = BisectDecreasing(diameterM, slope, manningN, flowM3s, PeakFillingRatio, 1.0);

        var atRoot = ComputeAtRatio(diameterM, slope, manningN, uLower);
        return new ManningHydraulicsResult(
            diameterM, slope, manningN, flowM3s, full.Q, peak.Q, uLower, uUpper, hasDual, false,
            atRoot.Depth, atRoot.V, atRoot.Froude,
            atRoot.Froude >= 0.85 && atRoot.Froude <= 1.15,
            atRoot.ShearPa,
            atRoot.ShearPa < 1.0);
    }

        public static double HazenWilliamsHeadLoss(double lengthM, double innerDiameterM, double flowM3s, double c)
    {
        if (lengthM <= 0 || innerDiameterM <= 0 || flowM3s <= 0 || c <= 0) return 0.0;
        return 10.67 * lengthM * Math.Pow(flowM3s, 1.852) /
               (Math.Pow(c, 1.852) * Math.Pow(innerDiameterM, 4.8704));
    }

        public static double HeadToPressureKpa(double headM, double elevM) => (headM - elevM) * Gravity;

    private static double BisectIncreasing(double d, double s, double n, double targetQ, double lo, double hi)
    {
        for (int i = 0; i < 60; i++)
        {
            double mid = 0.5 * (lo + hi);
            if (ComputeAtRatio(d, s, n, mid).Q < targetQ) lo = mid;
            else hi = mid;
        }
        return 0.5 * (lo + hi);
    }

    private static double BisectDecreasing(double d, double s, double n, double targetQ, double lo, double hi)
    {
        for (int i = 0; i < 60; i++)
        {
            double mid = 0.5 * (lo + hi);
            if (ComputeAtRatio(d, s, n, mid).Q > targetQ) lo = mid;
            else hi = mid;
        }
        return 0.5 * (lo + hi);
    }
}
