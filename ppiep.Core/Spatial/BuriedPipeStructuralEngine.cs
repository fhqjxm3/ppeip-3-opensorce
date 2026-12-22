using System;
using System.Collections.Generic;
using System.Globalization;

namespace ppiep.Core;

public static class BuriedPipeStructuralEngine
{
    public const double GravityMps2 = 9.80665;
    public const double WaterUnitWeightKnM3 = 9.80665;
    public const double ConcreteSubmergedUnitWeightKnM3 = 13.7;
    public const double FlexibleDeflectionLimitPct = 5.0;
    public const double MinCoverRoadM = 1.2;
    public const double MinCoverSidewalkM = 1.0;
    public const double MaxStaticPressureKpa = 700.0;
    public const double MinClearanceTransmissionM = 0.50;
    public const double MinClearanceDistributionM = 0.30;
    public const double MinBuoyancySafetyFactor = 1.2;

    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    public static double GetSoilReactionModulusKpa(BackfillCompactionPreset preset) => preset switch
    {
        BackfillCompactionPreset.DumpedSoft => 1400.0,
        BackfillCompactionPreset.Moderate85 => 3500.0,
        BackfillCompactionPreset.Compacted90 => 7000.0,
        BackfillCompactionPreset.High95 => 14000.0,
        _ => 7000.0,
    };

    public static bool TryGetRigidLoadFactor(RigidBeddingType beddingType, out double loadFactor)
    {
        switch (beddingType)
        {
            case RigidBeddingType.SandStandard:
                loadFactor = 1.5;
                return true;
            case RigidBeddingType.SandCompacted:
                loadFactor = 1.9;
                return true;
            case RigidBeddingType.Concrete180Unreinforced:
                loadFactor = 2.2;
                return true;
            case RigidBeddingType.Concrete360Arch:
                loadFactor = 2.8;
                return true;
            default:
                loadFactor = 0.0;
                return false;
        }
    }

    public static FlexiblePipeStructureResult VerifyFlexiblePipeStructure(FlexiblePipeStructureRequest req)
    {
        if (req == null)
        {
            return new FlexiblePipeStructureResult(
                false, 0, 0, 0, 0, FlexibleDeflectionLimitPct, MinCoverRoadM,
                new[] { "INVALID_STRUCTURE_INPUT: 요청 객체가 비어 있습니다." },
                new[] { "INVALID_STRUCTURE_INPUT: 요청 객체가 비어 있습니다." });
        }

        if (!IsFinite(req.DiameterM) || req.DiameterM <= 0 ||
            !IsFinite(req.CoverM) || req.CoverM <= 0 ||
            !IsFinite(req.TrenchWidthM) || req.TrenchWidthM <= 0 ||
            !IsFinite(req.PipeStiffnessKpa) || req.PipeStiffnessKpa <= 0 ||
            !IsFinite(req.SoilReactionModulusKpa) || req.SoilReactionModulusKpa <= 0 ||
            !IsFinite(req.GammaKnM3) || req.GammaKnM3 <= 0 ||
            !IsFinite(req.KMuPrime) || req.KMuPrime <= 0 ||
            !IsFinite(req.DeflectionLagFactor) || req.DeflectionLagFactor <= 0 ||
            !IsFinite(req.BeddingConstant) || req.BeddingConstant <= 0)
        {
            string msg = "INVALID_STRUCTURE_INPUT: 관경·토피·터파기폭·관강성·토질반력계수는 모두 0보다 큰 유한 실수여야 합니다.";
            return new FlexiblePipeStructureResult(
                false, 0, 0, 0, 0, FlexibleDeflectionLimitPct, req.IsRoad ? MinCoverRoadM : MinCoverSidewalkM,
                new[] { msg }, new[] { msg });
        }

        double minCover = req.IsRoad ? MinCoverRoadM : MinCoverSidewalkM;
        double ratioHb = req.CoverM / Math.Max(req.TrenchWidthM, 1e-6);
        double cd = (1.0 - Math.Exp(-2.0 * req.KMuPrime * ratioHb)) / (2.0 * req.KMuPrime);
        double wcKnPerM = cd * req.GammaKnM3 * req.TrenchWidthM * req.TrenchWidthM;
        double wcPressureKpa = wcKnPerM / req.DiameterM;
        double deflectionPct = 100.0 * (req.DeflectionLagFactor * req.BeddingConstant * wcPressureKpa)
            / (0.149 * req.PipeStiffnessKpa + 0.061 * req.SoilReactionModulusKpa);

        var violations = new List<string>();
        if (req.CoverM < minCover)
        {
            violations.Add(string.Format(CultureInfo.InvariantCulture,
                "KDS61_MIN_COVER: cover={0:0.###}m < {1:0.###}m", req.CoverM, minCover));
        }
        if (deflectionPct > FlexibleDeflectionLimitPct)
        {
            violations.Add(string.Format(CultureInfo.InvariantCulture,
                "SPANGLER_IOWA_EXCEEDED: deflection={0:0.##}% > {1:0.#}% (E'={2:0.#} kPa insufficient)",
                deflectionPct, FlexibleDeflectionLimitPct, req.SoilReactionModulusKpa));
        }

        return new FlexiblePipeStructureResult(
            violations.Count == 0,
            Math.Round(cd, 6),
            Math.Round(wcKnPerM, 6),
            Math.Round(wcPressureKpa, 6),
            Math.Round(deflectionPct, 6),
            FlexibleDeflectionLimitPct,
            minCover,
            Array.Empty<string>(),
            violations);
    }

    public static RigidPipeBearingResult VerifyRigidPipe3EdgeBearing(RigidPipeBearingRequest req)
    {
        if (req == null)
        {
            return new RigidPipeBearingResult(
                false, RigidBeddingType.SandStandard, 0, 0, 0,
                new[] { "INVALID_STRUCTURE_INPUT: 강성관 요청 객체가 비어 있습니다." },
                new[] { "INVALID_STRUCTURE_INPUT: 강성관 요청 객체가 비어 있습니다." });
        }

        if (!TryGetRigidLoadFactor(req.BeddingType, out double lf))
        {
            string msg = $"UNKNOWN_BEDDING_TYPE: 미정의 강성관 기초형식 '{req.BeddingType}'.";
            return new RigidPipeBearingResult(
                false, req.BeddingType, 0, 0, 0, new[] { msg }, new[] { msg });
        }

        if (!IsFinite(req.EarthLoadKnPerM) || req.EarthLoadKnPerM < 0 ||
            !IsFinite(req.LiveLoadKnPerM) || req.LiveLoadKnPerM < 0 ||
            !IsFinite(req.CrackStrengthKnPerM) || req.CrackStrengthKnPerM <= 0 ||
            !IsFinite(req.SafetyFactor) || req.SafetyFactor <= 0)
        {
            string msg = "INVALID_STRUCTURE_INPUT: 강성관 토압·활하중·균열강도·안전율은 유효한 양수여야 합니다.";
            return new RigidPipeBearingResult(
                false, req.BeddingType, lf, 0, 0, new[] { msg }, new[] { msg });
        }

        double reqStrength = (req.EarthLoadKnPerM + req.LiveLoadKnPerM) * req.SafetyFactor;
        double allowable = req.CrackStrengthKnPerM * lf;
        var violations = new List<string>();
        if (reqStrength > allowable)
        {
            violations.Add(string.Format(CultureInfo.InvariantCulture,
                "RIGID_3EDGE_EXCEEDED: required={0:0.###} kN/m > allowable={1:0.###} kN/m (Bf={2:0.#})",
                reqStrength, allowable, lf));
        }

        return new RigidPipeBearingResult(
            violations.Count == 0,
            req.BeddingType,
            lf,
            Math.Round(reqStrength, 6),
            Math.Round(allowable, 6),
            Array.Empty<string>(),
            violations);
    }

    public static BuoyancyResult VerifyBuoyancy(BuoyancyRequest req)
    {
        if (req == null ||
            !IsFinite(req.OuterDiameterM) || req.OuterDiameterM <= 0 ||
            !IsFinite(req.CoverM) || req.CoverM < 0 ||
            !IsFinite(req.GroundwaterDepthFromGroundM) || req.GroundwaterDepthFromGroundM < 0 ||
            !IsFinite(req.PipeDeadWeightKnPerM) || req.PipeDeadWeightKnPerM < 0 ||
            !IsFinite(req.DrySoilUnitWeightKnM3) || req.DrySoilUnitWeightKnM3 <= 0 ||
            !IsFinite(req.SubmergedSoilUnitWeightKnM3) || req.SubmergedSoilUnitWeightKnM3 <= 0 ||
            !IsFinite(req.MinSafetyFactor) || req.MinSafetyFactor <= 0 ||
            !IsFinite(req.ConcreteSubmergedUnitWeightKnM3) || req.ConcreteSubmergedUnitWeightKnM3 <= 0)
        {
            string msg = "INVALID_BUOYANCY_INPUT: 관외경·토피·지하수위·관자중·토질단위중량·안전율 입력이 유효하지 않습니다.";
            return new BuoyancyResult(
                false, false, 0, 0, 0, 0, 0, req?.MinSafetyFactor ?? MinBuoyancySafetyFactor, 0, 0,
                new[] { msg }, new[] { msg });
        }

        double d = req.OuterDiameterM;
        double cover = req.CoverM;
        double gwl = req.GroundwaterDepthFromGroundM;
        double pipeBottomDepth = cover + d;

        if (gwl >= pipeBottomDepth)
        {
            double drySoilWeight = cover * req.DrySoilUnitWeightKnM3 * d;
            double dryResisting = req.PipeDeadWeightKnPerM + drySoilWeight;
            return new BuoyancyResult(
                true, false, 0.0,
                Math.Round(drySoilWeight, 6),
                Math.Round(dryResisting, 6),
                99.0, 99.0, req.MinSafetyFactor, 0.0, 0.0,
                Array.Empty<string>(), Array.Empty<string>());
        }

        double r = d * 0.5;
        double fullArea = Math.PI * r * r;
        double submergedArea;
        double soilWeightKnPerM;

        if (gwl <= cover)
        {
            submergedArea = fullArea;
            double dryThickness = Math.Max(0.0, gwl);
            double subThickness = Math.Max(0.0, cover - dryThickness);
            soilWeightKnPerM = (dryThickness * req.DrySoilUnitWeightKnM3 + subThickness * req.SubmergedSoilUnitWeightKnM3) * d;
        }
        else
        {
            double h = Math.Min(d, Math.Max(0.0, pipeBottomDepth - gwl));
            double cosAlpha = Math.Max(-1.0, Math.Min(1.0, (r - h) / r));
            double alpha = Math.Acos(cosAlpha);
            submergedArea = r * r * (alpha - Math.Sin(alpha) * Math.Cos(alpha));
            soilWeightKnPerM = cover * req.DrySoilUnitWeightKnM3 * d;
        }

        double buoyantKnPerM = WaterUnitWeightKnM3 * submergedArea;
        double resistingKnPerM = req.PipeDeadWeightKnPerM + soilWeightKnPerM;
        double sf = buoyantKnPerM > 1e-9 ? resistingKnPerM / buoyantKnPerM : 99.0;
        double reqBallastKnPerM = sf < req.MinSafetyFactor
            ? Math.Max(0.0, req.MinSafetyFactor * buoyantKnPerM - resistingKnPerM)
            : 0.0;
        double reqConcreteM3PerM = reqBallastKnPerM / req.ConcreteSubmergedUnitWeightKnM3;

        var violations = new List<string>();
        if (sf < req.MinSafetyFactor)
        {
            violations.Add(string.Format(CultureInfo.InvariantCulture,
                "BUOYANCY_SAFETY_FAILED: FS={0:0.###} < {1:0.##} (필요 밸러스트 {2:0.###} kN/m · 콘크리트 {3:0.###} m³/m)",
                sf, req.MinSafetyFactor, reqBallastKnPerM, reqConcreteM3PerM));
        }

        return new BuoyancyResult(
            violations.Count == 0,
            true,
            Math.Round(buoyantKnPerM, 6),
            Math.Round(soilWeightKnPerM, 6),
            Math.Round(resistingKnPerM, 6),
            Math.Round(submergedArea, 6),
            Math.Round(sf, 6),
            req.MinSafetyFactor,
            Math.Round(reqBallastKnPerM, 6),
            Math.Round(reqConcreteM3PerM, 6),
            Array.Empty<string>(),
            violations);
    }

    public static WaterHammerThrustResult VerifyWaterHammerAndThrust(WaterHammerThrustRequest req)
    {
        if (req == null ||
            !IsFinite(req.DiameterM) || req.DiameterM <= 0 ||
            !IsFinite(req.StaticHeadM) || req.StaticHeadM < 0 ||
            !IsFinite(req.VelocityMps) || req.VelocityMps < 0 ||
            !IsFinite(req.WaveSpeedMps) || req.WaveSpeedMps <= 0 ||
            !IsFinite(req.BendAngleDeg) || req.BendAngleDeg <= 0 || req.BendAngleDeg > 180.0 ||
            !IsFinite(req.SoilFrictionAngleDeg) || req.SoilFrictionAngleDeg <= 0 || req.SoilFrictionAngleDeg >= 60.0 ||
            !IsFinite(req.GammaKnM3) || req.GammaKnM3 <= 0 ||
            !IsFinite(req.CoverM) || req.CoverM < 0 ||
            !IsFinite(req.SafetyFactor) || req.SafetyFactor <= 0)
        {
            string msg = "INVALID_THRUST_INPUT: 관경·수압·유속·압력파속도·곡각·내부마찰각·안전율 입력을 확인하세요.";
            return new WaterHammerThrustResult(
                false, false, 0, 0, 0, 0, 0, 0, 0, new[] { msg }, new[] { msg });
        }

        double deltaHM = (req.WaveSpeedMps * req.VelocityMps) / GravityMps2;
        double totalHeadM = req.StaticHeadM + deltaHM;
        double staticKpa = GravityMps2 * req.StaticHeadM;
        double designKpa = GravityMps2 * totalHeadM;
        double areaM2 = Math.PI * Math.Pow(req.DiameterM * 0.5, 2);
        double thrustKn = 2.0 * designKpa * areaM2 * Math.Sin((req.BendAngleDeg * 0.5) * Math.PI / 180.0);

        double kp = Math.Pow(Math.Tan((45.0 + req.SoilFrictionAngleDeg * 0.5) * Math.PI / 180.0), 2);
        double passiveKpa = kp * req.GammaKnM3 * (req.CoverM + req.DiameterM * 0.5);
        double reqBlockAreaM2 = (thrustKn * req.SafetyFactor) / Math.Max(passiveKpa, 1e-6);

        bool staticWithinKds57 = staticKpa <= MaxStaticPressureKpa;
        var violations = new List<string>();
        if (!staticWithinKds57)
        {
            violations.Add(string.Format(CultureInfo.InvariantCulture,
                "KDS57_MAX_STATIC_PRESSURE: static={0:0.##} kPa > {1:0.#} kPa",
                staticKpa, MaxStaticPressureKpa));
        }

        return new WaterHammerThrustResult(
            violations.Count == 0,
            staticWithinKds57,
            Math.Round(staticKpa, 6),
            Math.Round(deltaHM, 6),
            Math.Round(designKpa, 6),
            Math.Round(thrustKn, 6),
            Math.Round(kp, 6),
            Math.Round(passiveKpa, 6),
            Math.Round(reqBlockAreaM2, 6),
            Array.Empty<string>(),
            violations);
    }

    public static EarthworkLcResult VerifyEarthworkLc(EarthworkLcRequest req)
    {
        if (req == null || !IsFinite(req.BankCutM3) || req.BankCutM3 <= 0 ||
            !IsFinite(req.ReportedLooseM3) || req.ReportedLooseM3 < 0 ||
            !IsFinite(req.ReportedCompactedM3) || req.ReportedCompactedM3 < 0)
        {
            string msg = "INVALID_STRUCTURE_INPUT: 토량환산 원지반(C_0)·흐트러진 토량·다짐 토량은 양의 유한 실수여야 합니다.";
            return new EarthworkLcResult(false, EarthworkSoilType.SandySoil, 0, 0, 0, 0, 0, 0,
                new[] { msg }, new[] { msg });
        }

        (double LLo, double LHi, double CLo, double CHi)? bounds = req.SoilType switch
        {
            EarthworkSoilType.SandySoil => (1.10, 1.30, 0.85, 0.95),
            EarthworkSoilType.CohesiveSoil => (1.20, 1.45, 0.85, 0.95),
            EarthworkSoilType.SoftRock => (1.30, 1.50, 1.00, 1.30),
            EarthworkSoilType.HardRock => (1.70, 2.00, 1.30, 1.50),
            _ => null,
        };

        if (bounds == null)
        {
            string msg = $"UNKNOWN_SOIL_TYPE: 미정의 토질 분류 '{req.SoilType}'.";
            return new EarthworkLcResult(false, req.SoilType, 0, 0, 0, 0, 0, 0, new[] { msg }, new[] { msg });
        }

        var b = bounds.Value;
        double actualL = req.ReportedLooseM3 / Math.Max(req.BankCutM3, 1e-9);
        double actualC = req.ReportedCompactedM3 / Math.Max(req.BankCutM3, 1e-9);
        bool passed = (actualL >= b.LLo && actualL <= b.LHi) && (actualC >= b.CLo && actualC <= b.CHi);

        var violations = new List<string>();
        if (!passed)
        {
            violations.Add(string.Format(CultureInfo.InvariantCulture,
                "EARTHWORK_LC_OUT_OF_RANGE: actual L={0:0.###} [{1:0.##}..{2:0.##}], C={3:0.###} [{4:0.##}..{5:0.##}]",
                actualL, b.LLo, b.LHi, actualC, b.CLo, b.CHi));
        }

        return new EarthworkLcResult(
            passed, req.SoilType,
            Math.Round(actualL, 6), Math.Round(actualC, 6),
            b.LLo, b.LHi, b.CLo, b.CHi,
            Array.Empty<string>(), violations);
    }

    public static ObstacleClearanceSummary VerifyObstacleClearances(IReadOnlyList<ObstacleClearanceItem> items)
    {
        if (items == null)
        {
            string msg = "INVALID_CLEARANCE_INPUT: 지장물 목록이 null입니다.";
            return new ObstacleClearanceSummary(false, Array.Empty<ObstacleClearanceVerdict>(),
                new[] { msg }, new[] { msg });
        }

        var verdicts = new List<ObstacleClearanceVerdict>(items.Count);
        var errors = new List<string>();
        var violations = new List<string>();

        foreach (ObstacleClearanceItem item in items)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.EntityKey))
            {
                errors.Add("INVALID_CLEARANCE_INPUT: 지장물 식별자(EntityKey)가 비어 있습니다.");
                continue;
            }
            if (item.ClearanceM.HasValue && (!IsFinite(item.ClearanceM.Value) || item.ClearanceM.Value < 0))
            {
                errors.Add($"INVALID_CLEARANCE_INPUT: 지장물 '{item.EntityKey}'의 이격거리({item.ClearanceM})가 음수/비유한값입니다.");
                continue;
            }

            double minReq = item.IsTransmissionMain ? MinClearanceTransmissionM : MinClearanceDistributionM;
            if (!item.HasZ || !item.ClearanceM.HasValue)
            {
                string detail = $"UNKNOWN_CLEARANCE: {item.EntityKey} Z/기준면 미확인 — 3D 이격 미확정(기준 {minReq:0.00}m)";
                violations.Add(detail);
                verdicts.Add(new ObstacleClearanceVerdict(
                    item.EntityKey, item.SourceKind, item.StationOrOffset, item.Classification,
                    false, item.ClearanceM, minReq, "PLANAR_ONLY", detail));
                continue;
            }

            double clr = item.ClearanceM.Value;
            if (clr < minReq)
            {
                string detail = string.Format(CultureInfo.InvariantCulture,
                    "KDS57_CROSSING_CLEARANCE: {0} ({1}) clearance={2:0.###}m < {3:0.##}m",
                    item.EntityKey, item.IsTransmissionMain ? "transmission" : "distribution", clr, minReq);
                violations.Add(detail);
                verdicts.Add(new ObstacleClearanceVerdict(
                    item.EntityKey, item.SourceKind, item.StationOrOffset, item.Classification,
                    true, clr, minReq, "FAIL", detail));
            }
            else
            {
                string detail = string.Format(CultureInfo.InvariantCulture,
                    "KDS 57 3D 이격 적합 ({0:0.###}m >= {1:0.##}m)", clr, minReq);
                verdicts.Add(new ObstacleClearanceVerdict(
                    item.EntityKey, item.SourceKind, item.StationOrOffset, item.Classification,
                    true, clr, minReq, "PASS", detail));
            }
        }

        if (errors.Count > 0)
            return new ObstacleClearanceSummary(false, verdicts, errors, violations);

        return new ObstacleClearanceSummary(violations.Count == 0, verdicts, Array.Empty<string>(), violations);
    }

    public static IReadOnlyList<ObstacleClearanceItem> FromLongitudinalResult(LsoRequest req, LsoResult result, bool isTransmissionMain = false)
    {
        if (result == null) return Array.Empty<ObstacleClearanceItem>();
        var obMap = new Dictionary<string, LsoObstacle>(StringComparer.Ordinal);
        if (req?.Obstacles != null)
        {
            foreach (LsoObstacle ob in req.Obstacles)
            {
                if (ob != null && !string.IsNullOrEmpty(ob.EntityKey))
                    obMap[ob.EntityKey] = ob;
            }
        }

        var items = new List<ObstacleClearanceItem>(result.Candidates.Count);
        foreach (LsoCandidate c in result.Candidates)
        {
            obMap.TryGetValue(c.EntityKey, out LsoObstacle? src);
            bool hasZ = src != null && src.HasZ;
            double? clr = src?.Clearance;
            items.Add(new ObstacleClearanceItem(
                c.EntityKey, "Longitudinal", c.StationStart, c.Classification,
                hasZ, clr, isTransmissionMain));
        }
        return items;
    }

    public static IReadOnlyList<ObstacleClearanceItem> FromCrossSectionResult(XsoRequest req, XsoResult result, bool isTransmissionMain = false)
    {
        if (result == null) return Array.Empty<ObstacleClearanceItem>();
        var obMap = new Dictionary<string, XsoObstacle>(StringComparer.Ordinal);
        if (req?.Obstacles != null)
        {
            foreach (XsoObstacle ob in req.Obstacles)
            {
                if (ob != null && !string.IsNullOrEmpty(ob.EntityKey))
                    obMap[ob.EntityKey] = ob;
            }
        }

        var items = new List<ObstacleClearanceItem>(result.Candidates.Count);
        foreach (XsoCandidate c in result.Candidates)
        {
            obMap.TryGetValue(c.EntityKey, out XsoObstacle? src);
            bool hasZ = src != null && src.HasZ;
            double? clr = src?.Clearance;
            items.Add(new ObstacleClearanceItem(
                c.EntityKey, "CrossSection", c.IntervalStart, c.Kind,
                hasZ, clr, isTransmissionMain));
        }
        return items;
    }
}

public enum BackfillCompactionPreset
{
    DumpedSoft,
    Moderate85,
    Compacted90,
    High95
}

public enum RigidBeddingType
{
    SandStandard,
    SandCompacted,
    Concrete180Unreinforced,
    Concrete360Arch,
    Unknown
}

public enum EarthworkSoilType
{
    SandySoil,
    CohesiveSoil,
    SoftRock,
    HardRock,
    Unknown
}

public sealed record FlexiblePipeStructureRequest(
    double DiameterM,
    double CoverM,
    double TrenchWidthM,
    double PipeStiffnessKpa,
    double SoilReactionModulusKpa,
    double GammaKnM3 = 19.0,
    double KMuPrime = 0.13,
    double DeflectionLagFactor = 1.25,
    double BeddingConstant = 0.10,
    bool IsRoad = true);

public sealed record FlexiblePipeStructureResult(
    bool Passed,
    double MarstonCd,
    double EarthLoadKnPerM,
    double EarthPressureKpa,
    double DeflectionPct,
    double LimitPct,
    double MinCoverRequiredM,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Violations);

public sealed record RigidPipeBearingRequest(
    double EarthLoadKnPerM,
    double LiveLoadKnPerM,
    double CrackStrengthKnPerM,
    RigidBeddingType BeddingType,
    double SafetyFactor = 1.5);

public sealed record RigidPipeBearingResult(
    bool Passed,
    RigidBeddingType BeddingType,
    double LoadFactor,
    double RequiredKnPerM,
    double AllowableKnPerM,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Violations);

public sealed record BuoyancyRequest(
    double OuterDiameterM,
    double CoverM,
    double GroundwaterDepthFromGroundM,
    double PipeDeadWeightKnPerM,
    double DrySoilUnitWeightKnM3 = 19.0,
    double SubmergedSoilUnitWeightKnM3 = 9.5,
    double MinSafetyFactor = BuriedPipeStructuralEngine.MinBuoyancySafetyFactor,
    double ConcreteSubmergedUnitWeightKnM3 = BuriedPipeStructuralEngine.ConcreteSubmergedUnitWeightKnM3);

public sealed record BuoyancyResult(
    bool Passed,
    bool IsSubmerged,
    double BuoyantForceKnPerM,
    double SoilOverburdenKnPerM,
    double ResistingWeightKnPerM,
    double SubmergedAreaM2,
    double SafetyFactor,
    double MinSafetyFactorRequired,
    double RequiredBallastKnPerM,
    double RequiredConcreteVolumeM3PerM,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Violations);

public sealed record WaterHammerThrustRequest(
    double DiameterM,
    double StaticHeadM,
    double VelocityMps,
    double WaveSpeedMps,
    double BendAngleDeg,
    double SoilFrictionAngleDeg = 30.0,
    double GammaKnM3 = 19.0,
    double CoverM = 1.5,
    double SafetyFactor = 1.5);

public sealed record WaterHammerThrustResult(
    bool Passed,
    bool StaticWithinKds57,
    double StaticPressureKpa,
    double JoukowskySurgeHeadM,
    double DesignPressureKpa,
    double BendThrustKn,
    double RankineKp,
    double PassivePressureKpa,
    double RequiredThrustBlockAreaM2,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Violations);

public sealed record EarthworkLcRequest(
    double BankCutM3,
    EarthworkSoilType SoilType,
    double ReportedLooseM3,
    double ReportedCompactedM3);

public sealed record EarthworkLcResult(
    bool Passed,
    EarthworkSoilType SoilType,
    double ActualL,
    double ActualC,
    double MinL,
    double MaxL,
    double MinC,
    double MaxC,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Violations);

public sealed record ObstacleClearanceItem(
    string EntityKey,
    string SourceKind,
    double StationOrOffset,
    string Classification,
    bool HasZ,
    double? ClearanceM,
    bool IsTransmissionMain = false);

public sealed record ObstacleClearanceVerdict(
    string EntityKey,
    string SourceKind,
    double StationOrOffset,
    string Classification,
    bool HasZ,
    double? ClearanceM,
    double MinRequiredM,
    string Status,
    string Detail);

public sealed record ObstacleClearanceSummary(
    bool Passed,
    IReadOnlyList<ObstacleClearanceVerdict> Verdicts,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Violations);
