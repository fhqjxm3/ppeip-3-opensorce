using System;
using System.Collections.Generic;
using System.Globalization;

namespace ppiep.Core;

public static class KoreanPipeDesignCatalog
{
    public const double FrostClearanceBelowLineM = 0.30;

    public static readonly int[] StandardNominalDiametersMm =
    {
        200, 300, 400, 500, 600, 800, 1000
    };

    private static readonly IReadOnlyList<FrostRegionPreset> FrostPresets = new[]
    {
        new FrostRegionPreset(KoreanFrostRegion.SeoulGyeonggi, "서울·경기 (한강유역)", 0.50, 0.60, 0.60, 1.20),
        new FrostRegionPreset(KoreanFrostRegion.GangwonInlandMountain, "강원 내륙·산간 (대관령·철원)", 1.00, 1.20, 1.20, 1.50),
        new FrostRegionPreset(KoreanFrostRegion.GangwonEastCoast, "강원 동해안 (강릉·속초)", 0.40, 0.60, 0.60, 1.20),
        new FrostRegionPreset(KoreanFrostRegion.ChungcheongInland, "충청·경북 내륙", 0.60, 0.80, 0.80, 1.20),
        new FrostRegionPreset(KoreanFrostRegion.SouthernPlainCoast, "남부 평야·해안 (부산·호남·제주)", 0.00, 0.30, 0.30, 1.20),
    };

    private static readonly IReadOnlyDictionary<KsPipeMaterial, KsPipeSpec[]> SpecsByMaterial = BuildCatalog();

    private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

    public static IReadOnlyList<FrostRegionPreset> GetAllFrostPresets() => FrostPresets;

    public static FrostRegionPreset GetFrostPreset(KoreanFrostRegion region)
    {
        foreach (FrostRegionPreset p in FrostPresets)
        {
            if (p.Region == region)
                return p;
        }
        throw new ArgumentException($"UNKNOWN_FROST_REGION: 미정의 동결심도 권역 '{region}'.", nameof(region));
    }

    public static FrostCoverCheckResult VerifyCoverAgainstFrost(
        KoreanFrostRegion region,
        double coverM,
        bool isRoad = true)
    {
        FrostRegionPreset preset = GetFrostPreset(region);
        double structuralMin = isRoad
            ? BuriedPipeStructuralEngine.MinCoverRoadM
            : BuriedPipeStructuralEngine.MinCoverSidewalkM;
        double frostReq = preset.DesignFrostDepthM + FrostClearanceBelowLineM;
        double requiredMin = Math.Max(structuralMin, frostReq);

        if (!IsFinite(coverM) || coverM < 0)
        {
            string err = string.Format(CultureInfo.InvariantCulture,
                "FROST_DEPTH_VIOLATION: {0} 토피고({1})가 유효하지 않습니다(요구 {2:0.00}m).",
                preset.KoreanName, coverM, requiredMin);
            return new FrostCoverCheckResult(false, region, preset.DesignFrostDepthM, coverM, requiredMin, err);
        }

        if (coverM + 1e-9 < requiredMin)
        {
            string msg = string.Format(CultureInfo.InvariantCulture,
                "FROST_DEPTH_VIOLATION: {0} 토피={1:0.##}m < 최소요구 {2:0.##}m (동결심도 {3:0.##}m + 0.30m / 최소토피 {4:0.##}m)",
                preset.KoreanName, coverM, requiredMin, preset.DesignFrostDepthM, structuralMin);
            return new FrostCoverCheckResult(false, region, preset.DesignFrostDepthM, coverM, requiredMin, msg);
        }

        string okMsg = string.Format(CultureInfo.InvariantCulture,
            "{0} 동결심도({1:0.##}m) 대비 토피({2:0.##}m >= {3:0.##}m) 적합",
            preset.KoreanName, preset.DesignFrostDepthM, coverM, requiredMin);
        return new FrostCoverCheckResult(true, region, preset.DesignFrostDepthM, coverM, requiredMin, okMsg);
    }

    public static IReadOnlyList<KsPipeSpec> GetPipeSpecsForMaterial(KsPipeMaterial material)
    {
        if (!SpecsByMaterial.TryGetValue(material, out KsPipeSpec[]? list))
            throw new ArgumentException($"UNKNOWN_PIPE_MATERIAL: 미정의 KS 관종 '{material}'.", nameof(material));
        return list;
    }

    public static KsPipeSpec GetPipeSpec(KsPipeMaterial material, int nominalDiameterMm)
    {
        if (!SpecsByMaterial.TryGetValue(material, out KsPipeSpec[]? list))
            throw new ArgumentException($"UNKNOWN_PIPE_MATERIAL: 미정의 KS 관종 '{material}'.", nameof(material));

        foreach (KsPipeSpec spec in list)
        {
            if (spec.NominalDiameterMm == nominalDiameterMm)
                return spec;
        }
        throw new ArgumentException(
            $"UNSUPPORTED_NOMINAL_DIAMETER: 관종 '{material}'에서 호칭경 D{nominalDiameterMm}는 표준 규격에 없습니다.",
            nameof(nominalDiameterMm));
    }

    public static KsPipeSpec ResolveNearestPipeSpec(KsPipeMaterial material, double targetDiameterMm)
    {
        IReadOnlyList<KsPipeSpec> list = GetPipeSpecsForMaterial(material);
        KsPipeSpec best = list[0];
        double bestDiff = Math.Abs(list[0].NominalDiameterMm - targetDiameterMm);
        for (int i = 1; i < list.Count; i++)
        {
            double diff = Math.Abs(list[i].NominalDiameterMm - targetDiameterMm);
            if (diff < bestDiff)
            {
                best = list[i];
                bestDiff = diff;
            }
        }
        return best;
    }

    private static IReadOnlyDictionary<KsPipeMaterial, KsPipeSpec[]> BuildCatalog()
    {
        var map = new Dictionary<KsPipeMaterial, KsPipeSpec[]>
        {
            [KsPipeMaterial.PeDoubleWall] = new[]
            {
                new KsPipeSpec(KsPipeMaterial.PeDoubleWall, "PE 이중벽관", 200, 0.228, 0.014, true, 320.0, 22.0, 0.06, 0.010, 140.0, 350.0),
                new KsPipeSpec(KsPipeMaterial.PeDoubleWall, "PE 이중벽관", 300, 0.340, 0.020, true, 320.0, 28.0, 0.11, 0.010, 140.0, 350.0),
                new KsPipeSpec(KsPipeMaterial.PeDoubleWall, "PE 이중벽관", 400, 0.452, 0.026, true, 320.0, 34.0, 0.19, 0.010, 140.0, 350.0),
                new KsPipeSpec(KsPipeMaterial.PeDoubleWall, "PE 이중벽관", 500, 0.564, 0.032, true, 320.0, 40.0, 0.29, 0.010, 140.0, 350.0),
                new KsPipeSpec(KsPipeMaterial.PeDoubleWall, "PE 이중벽관", 600, 0.676, 0.038, true, 320.0, 46.0, 0.42, 0.010, 140.0, 350.0),
                new KsPipeSpec(KsPipeMaterial.PeDoubleWall, "PE 이중벽관", 800, 0.902, 0.051, true, 320.0, 56.0, 0.74, 0.010, 140.0, 350.0),
                new KsPipeSpec(KsPipeMaterial.PeDoubleWall, "PE 이중벽관", 1000, 1.126, 0.063, true, 320.0, 68.0, 1.15, 0.010, 140.0, 350.0),
            },
            [KsPipeMaterial.Dcip] = new[]
            {
                new KsPipeSpec(KsPipeMaterial.Dcip, "DCIP 주철관", 200, 0.222, 0.008, true, 2400.0, 55.0, 0.41, 0.012, 130.0, 1150.0),
                new KsPipeSpec(KsPipeMaterial.Dcip, "DCIP 주철관", 300, 0.326, 0.009, true, 2100.0, 68.0, 0.69, 0.012, 130.0, 1150.0),
                new KsPipeSpec(KsPipeMaterial.Dcip, "DCIP 주철관", 400, 0.429, 0.010, true, 1900.0, 80.0, 1.02, 0.012, 130.0, 1150.0),
                new KsPipeSpec(KsPipeMaterial.Dcip, "DCIP 주철관", 500, 0.532, 0.011, true, 1800.0, 92.0, 1.40, 0.012, 130.0, 1150.0),
                new KsPipeSpec(KsPipeMaterial.Dcip, "DCIP 주철관", 600, 0.635, 0.012, true, 1700.0, 104.0, 1.84, 0.012, 130.0, 1150.0),
                new KsPipeSpec(KsPipeMaterial.Dcip, "DCIP 주철관", 800, 0.842, 0.014, true, 1500.0, 128.0, 2.89, 0.012, 130.0, 1150.0),
                new KsPipeSpec(KsPipeMaterial.Dcip, "DCIP 주철관", 1000, 1.048, 0.016, true, 1400.0, 150.0, 4.10, 0.012, 130.0, 1150.0),
            },
            [KsPipeMaterial.Pcp] = new[]
            {
                new KsPipeSpec(KsPipeMaterial.Pcp, "PCP 폴리머관", 200, 0.250, 0.025, false, 3600.0, 32.0, 0.45, 0.012, 125.0, 1050.0),
                new KsPipeSpec(KsPipeMaterial.Pcp, "PCP 폴리머관", 300, 0.360, 0.030, false, 3500.0, 40.0, 0.78, 0.012, 125.0, 1050.0),
                new KsPipeSpec(KsPipeMaterial.Pcp, "PCP 폴리머관", 400, 0.470, 0.035, false, 3400.0, 48.0, 1.20, 0.012, 125.0, 1050.0),
                new KsPipeSpec(KsPipeMaterial.Pcp, "PCP 폴리머관", 500, 0.580, 0.040, false, 3300.0, 58.0, 1.72, 0.012, 125.0, 1050.0),
                new KsPipeSpec(KsPipeMaterial.Pcp, "PCP 폴리머관", 600, 0.690, 0.045, false, 3200.0, 68.0, 2.31, 0.012, 125.0, 1050.0),
                new KsPipeSpec(KsPipeMaterial.Pcp, "PCP 폴리머관", 800, 0.910, 0.055, false, 3000.0, 88.0, 3.74, 0.012, 125.0, 1050.0),
                new KsPipeSpec(KsPipeMaterial.Pcp, "PCP 폴리머관", 1000, 1.130, 0.065, false, 2800.0, 110.0, 5.51, 0.012, 125.0, 1050.0),
            },
            [KsPipeMaterial.HpConcrete] = new[]
            {
                new KsPipeSpec(KsPipeMaterial.HpConcrete, "HP 흄관", 200, 0.256, 0.028, false, 4000.0, 28.0, 0.50, 0.013, 120.0, 1050.0),
                new KsPipeSpec(KsPipeMaterial.HpConcrete, "HP 흄관", 300, 0.370, 0.035, false, 3900.0, 36.0, 0.92, 0.013, 120.0, 1050.0),
                new KsPipeSpec(KsPipeMaterial.HpConcrete, "HP 흄관", 400, 0.484, 0.042, false, 3800.0, 44.0, 1.46, 0.013, 120.0, 1050.0),
                new KsPipeSpec(KsPipeMaterial.HpConcrete, "HP 흄관", 500, 0.596, 0.048, false, 3600.0, 52.0, 2.09, 0.013, 120.0, 1050.0),
                new KsPipeSpec(KsPipeMaterial.HpConcrete, "HP 흄관", 600, 0.708, 0.054, false, 3500.0, 62.0, 2.83, 0.013, 120.0, 1050.0),
                new KsPipeSpec(KsPipeMaterial.HpConcrete, "HP 흄관", 800, 0.940, 0.070, false, 3300.0, 82.0, 4.78, 0.013, 120.0, 1050.0),
                new KsPipeSpec(KsPipeMaterial.HpConcrete, "HP 흄관", 1000, 1.170, 0.085, false, 3100.0, 104.0, 7.21, 0.013, 120.0, 1050.0),
            },
        };
        return map;
    }
}

public enum KoreanFrostRegion
{
    SeoulGyeonggi,
    GangwonInlandMountain,
    GangwonEastCoast,
    ChungcheongInland,
    SouthernPlainCoast,
    Unknown
}

public enum KsPipeMaterial
{
    PeDoubleWall,
    Dcip,
    Pcp,
    HpConcrete,
    Unknown
}

public sealed record FrostRegionPreset(
    KoreanFrostRegion Region,
    string KoreanName,
    double MinFrostDepthM,
    double MaxFrostDepthM,
    double DesignFrostDepthM,
    double RecommendedRoadCoverM);

public sealed record FrostCoverCheckResult(
    bool Passed,
    KoreanFrostRegion Region,
    double DesignFrostDepthM,
    double ActualCoverM,
    double RequiredMinCoverM,
    string Message);

public sealed record KsPipeSpec(
    KsPipeMaterial Material,
    string KoreanName,
    int NominalDiameterMm,
    double OuterDiameterM,
    double WallThicknessM,
    bool IsFlexible,
    double PipeStiffnessKpa,
    double CrackStrengthKnPerM,
    double DeadWeightKnPerM,
    double ManningN,
    double HazenWilliamsC,
    double WaveSpeedMps);
