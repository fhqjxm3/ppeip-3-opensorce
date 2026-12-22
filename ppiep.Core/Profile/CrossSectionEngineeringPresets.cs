using System;
using System.Collections.Generic;
using System.Linq;

namespace ppiep.Core;

public sealed record CrossSectionEngineeringMetrics(
    double AreaM2,
    double WettedPerimeterM,
    double HydraulicRadiusM,
    double FullFlowM3s,
    double WallAreaM2,
    double CoverDepthM,
    bool MeetsMinimumCover,
    string Note)
{
    public static CrossSectionEngineeringMetrics ComputeEngineeringMetrics(CatalogSpec spec, double minimumCoverM = 1.20) =>
        CrossSectionEngineeringMetricsCalculator.ComputeEngineeringMetrics(spec, minimumCoverM);

    public double A => AreaM2;
    public double P => WettedPerimeterM;
    public double R => HydraulicRadiusM;
    public double QFull => FullFlowM3s;
    public double Q_full => FullFlowM3s;
}

public sealed record CrossSectionStandardPreset(
    string SpecId,
    string DisplayName,
    CatalogKind Kind,
    double Width,
    double Height,
    double Depth,
    double WallThickness,
    string Unit,
    string Description)
{
    public CatalogSpec ToCatalogSpec(string catalogRevision = "ks-presets-v1") => new(
        SpecId,
        Kind,
        new[]
        {
            new CatalogDimension(DimensionRole.Width, Width, Unit, false),
            new CatalogDimension(DimensionRole.Height, Height, Unit, false),
            new CatalogDimension(DimensionRole.Depth, Depth, Unit, false),
            new CatalogDimension(DimensionRole.WallThickness, WallThickness, Unit, false),
        },
        catalogRevision);
}

public static class CrossSectionStandardPresets
{
    private static readonly IReadOnlyList<CrossSectionStandardPreset> Presets = new[]
    {
        new CrossSectionStandardPreset("KS-PE-D300", "KS PE 원형관 D300", CatalogKind.Pipe, 336, 336, 1600, 24, "mm", "PE 이중벽관 참고 치수"),
        new CrossSectionStandardPreset("KS-PE-D500", "KS PE 원형관 D500", CatalogKind.Pipe, 558, 558, 1800, 38, "mm", "PE 이중벽관 참고 치수"),
        new CrossSectionStandardPreset("KS-DCIP-D400", "KS 닥타일주철관 D400", CatalogKind.Pipe, 429, 429, 1600, 9, "mm", "닥타일주철관 참고 치수"),
        new CrossSectionStandardPreset("KS-HP-D600", "KS 흄관 D600", CatalogKind.Pipe, 710, 710, 2000, 55, "mm", "철근콘크리트 흄관 참고 치수"),
        new CrossSectionStandardPreset("KS-HP-D800", "KS 흄관 D800", CatalogKind.Pipe, 950, 950, 2300, 75, "mm", "철근콘크리트 흄관 참고 치수"),
        new CrossSectionStandardPreset("KS-HP-D1000", "KS 흄관 D1000", CatalogKind.Pipe, 1180, 1180, 2600, 90, "mm", "철근콘크리트 흄관 참고 치수"),
        new CrossSectionStandardPreset("KS-BOX-1500", "KS 박스암거 1500×1500", CatalogKind.Culvert, 1500, 1500, 2800, 200, "mm", "단경간 박스암거 참고 치수"),
        new CrossSectionStandardPreset("KS-BOX-2000", "KS 박스암거 2000×2000", CatalogKind.Culvert, 2000, 2000, 3400, 250, "mm", "단경간 박스암거 참고 치수"),
        new CrossSectionStandardPreset("KS-BOX-2500x2000", "KS 박스암거 2500×2000", CatalogKind.Culvert, 2500, 2000, 3400, 250, "mm", "단경간 박스암거 참고 치수"),
        new CrossSectionStandardPreset("KS-BOX-2x2000", "KS 2연 박스암거 2×2000", CatalogKind.Culvert, 4450, 2000, 3400, 250, "mm", "2연 박스암거 전체 폭 참고 치수"),
        new CrossSectionStandardPreset("KS-MH-1", "KS 1호 맨홀 Φ900", CatalogKind.Manhole, 900, 1500, 2100, 150, "mm", "1호 맨홀 참고 치수"),
        new CrossSectionStandardPreset("KS-MH-2", "KS 2호 맨홀 Φ1200", CatalogKind.Manhole, 1200, 1800, 2400, 150, "mm", "2호 맨홀 참고 치수"),
        new CrossSectionStandardPreset("KS-MH-3", "KS 3호 맨홀 Φ1500", CatalogKind.Manhole, 1500, 2000, 2700, 180, "mm", "3호 맨홀 참고 치수"),
        new CrossSectionStandardPreset("KS-MH-4", "KS 4호 맨홀 Φ1800", CatalogKind.Manhole, 1800, 2400, 3100, 200, "mm", "4호 맨홀 참고 치수"),
    };

    public static IReadOnlyList<CrossSectionStandardPreset> All => Presets;
}

public static class CrossSectionEngineeringMetricsCalculator
{
    public static CrossSectionEngineeringMetrics ComputeEngineeringMetrics(CatalogSpec spec, double minimumCoverM = 1.20)
    {
        if (spec == null) throw new ArgumentNullException(nameof(spec));
        CatalogDimension? widthDim = Find(spec.Dimensions, DimensionRole.Width);
        CatalogDimension? heightDim = Find(spec.Dimensions, DimensionRole.Height);
        CatalogDimension? depthDim = Find(spec.Dimensions, DimensionRole.Depth);
        CatalogDimension? wallDim = Find(spec.Dimensions, DimensionRole.WallThickness);
        if (widthDim == null || heightDim == null)
            throw new ArgumentException("폭과 높이 치수가 필요합니다.", nameof(spec));

        double width = ToMeters(widthDim.Value, widthDim.Unit);
        double height = ToMeters(heightDim.Value, heightDim.Unit);
        double depth = depthDim == null ? 0 : ToMeters(depthDim.Value, depthDim.Unit);
        double wall = wallDim == null
            ? spec.Kind switch
            {
                CatalogKind.Pipe => Math.Max(Math.Min(width, height) * 0.08, 1e-6),
                CatalogKind.Culvert => Math.Max(Math.Min(width, height) * 0.133, 0.20),
                _ => Math.Max(Math.Min(width, height) * 0.12, 1e-6),
            }
            : ToMeters(wallDim.Value, wallDim.Unit);
        if (width <= 0 || height <= 0 || wall <= 0
            || (spec.Kind == CatalogKind.Pipe && wall * 2 >= Math.Min(width, height)))
            throw new ArgumentException("단면 치수 또는 벽체 두께가 유효하지 않습니다.", nameof(spec));

        double area, perimeter, wallArea;
        if (spec.Kind == CatalogKind.Pipe)
        {
            double outerDiameter = Math.Min(width, height);
            double innerDiameter = Math.Max(0, outerDiameter - 2 * wall);
            area = Math.PI * innerDiameter * innerDiameter / 4.0;
            perimeter = Math.PI * innerDiameter;
            wallArea = Math.PI * (outerDiameter * outerDiameter - innerDiameter * innerDiameter) / 4.0;
        }
        else if (spec.Kind == CatalogKind.Culvert)
        {
            double outerWidth = width + 2 * wall;
            double outerHeight = height + 2 * wall;
            area = width * height;
            perimeter = 2 * (width + height);
            wallArea = outerWidth * outerHeight - area;
        }
        else
        {
            double innerDiameter = width;
            double outerDiameter = innerDiameter + 2 * wall;
            area = Math.PI * innerDiameter * innerDiameter / 4.0;
            perimeter = Math.PI * innerDiameter;
            wallArea = Math.PI * (outerDiameter * outerDiameter - innerDiameter * innerDiameter) / 4.0;
        }

        double hydraulicRadius = perimeter > 0 ? area / perimeter : 0;
        const double manningN = 0.013;
        const double referenceSlope = 0.01;
        double fullFlow = hydraulicRadius > 0
            ? (1.0 / manningN) * area * Math.Pow(hydraulicRadius, 2.0 / 3.0) * Math.Sqrt(referenceSlope)
            : 0;
        double structuralHeight = spec.Kind == CatalogKind.Pipe ? Math.Min(width, height) : height + 2 * wall;
        double cover = Math.Max(0, depth - structuralHeight);
        return new CrossSectionEngineeringMetrics(area, perimeter, hydraulicRadius, fullFlow,
            wallArea, cover, cover >= minimumCoverM,
            wallDim == null
                ? "참고값: 벽체 두께 미입력 시 기본 비율 적용; 원형·박스 단면 만관, Manning n=0.013, S=1.0%; 구조 안전성 검토 아님."
                : "참고값: 원형·박스 단면 만관, Manning n=0.013, S=1.0%; 구조 안전성 검토 아님.");
    }

    private static CatalogDimension? Find(IReadOnlyList<CatalogDimension> dimensions, DimensionRole role) =>
        dimensions.FirstOrDefault(d => d.Role == role);

    private static double ToMeters(double value, string unit) => unit.Trim().ToLowerInvariant() switch
    {
        "mm" => value * 0.001,
        "cm" => value * 0.01,
        "m" => value,
        "ft" => value * 0.3048,
        "in" => value * 0.0254,
        _ => throw new ArgumentException("지원하지 않는 치수 단위입니다: " + unit),
    };
}
