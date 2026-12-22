using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ppiep.Core;

public sealed record PlanPipeXDataMeta(
    PlanPipeService Service,
    int DiameterMm,
    string PipeMaterial,
    double LengthM,
    int ManholeCount,
    string SourceHandle);

public sealed record PlanPipeManholeSpec(
    int Grade,
    string KoreanName,
    double OuterDiameterM,
    double InnerDiameterM);

public sealed record PlanPipeManholeSummaryRow(
    int Grade,
    string SpecLabel,
    int Count);

public sealed record PlanPipeQuantityRow(
    PlanPipeService Service,
    string ServiceKoreanName,
    string PipeMaterial,
    int DiameterMm,
    int PipeCount,
    double TotalLengthM,
    int ManholeCount,
    string ManholeSpec = "");

public sealed record PlanPipeQuantityTable(
    IReadOnlyList<PlanPipeQuantityRow> Rows,
    int TotalPipeCount,
    double GrandTotalLengthM,
    int GrandTotalManholes,
    IReadOnlyList<string> Headers,
    IReadOnlyList<IReadOnlyList<string>> GridRows,
    IReadOnlyList<PlanPipeManholeSummaryRow>? ManholeSummary = null,
    IReadOnlyList<PlanPipeXDataMeta>? DetailItems = null);

public static class PlanPipeMetadata
{
    public const string XDataAppName = "PPIEP_PLANPIPE";
    public const string RoleCenter = "CENTER";
    public const string RoleWall = "WALL";
    public const string RoleCap = "CAP";
    public const string RoleArrow = "ARROW";
    public const string RoleManhole = "MH";
    public const string RoleLabel = "LABEL";
    public const string QuantityTableLayerName = "PPIEP_PIPE_TABLE";
    public const string DefaultPipeMaterial = "PE 이중벽관";

        public static double[] ComputeQuantityTableColumnWidths(double textHeight) => new[]
    {
        textHeight * 6.5,
        textHeight * 9.5,
        textHeight * 6.0,
        textHeight * 5.5,
        textHeight * 7.5,
        textHeight * 10.5,
    };

        public static double EstimateCadTextWidth(string? text, double fontSize)
    {
        string value = text ?? string.Empty;
        if (value.Length == 0 || double.IsNaN(fontSize) || double.IsInfinity(fontSize) || fontSize <= 0.0)
            return 0.0;

        double emWidth = 0.0;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                emWidth += 1.05;
                i++;
            }
            else if (IsWideCadCharacter(c))
                emWidth += 1.05;
            else if (c <= '\u007F' || char.IsWhiteSpace(c))
                emWidth += 0.60;
            else
                emWidth += 0.75;
        }

        return (emWidth + 0.4) * fontSize;
    }

    private static bool IsWideCadCharacter(char c) =>
        (c >= '\u1100' && c <= '\u11FF') ||
        (c >= '\u2E80' && c <= '\uA4CF') ||
        (c >= '\uA960' && c <= '\uA97F') ||
        (c >= '\uAC00' && c <= '\uD7AF') ||
        (c >= '\uD7B0' && c <= '\uD7FF') ||
        (c >= '\uF900' && c <= '\uFAFF') ||
        (c >= '\uFE30' && c <= '\uFE6F') ||
        (c >= '\uFF01' && c <= '\uFF60') ||
        (c >= '\uFFE0' && c <= '\uFFE6');

    public static PlanPipeManholeSpec ResolveManholeSpec(int diameterMm)
    {
        if (diameterMm <= 400) return new PlanPipeManholeSpec(1, "1호(Φ900)", 0.90, 0.60);
        if (diameterMm <= 600) return new PlanPipeManholeSpec(2, "2호(Φ1200)", 1.20, 0.60);
        if (diameterMm <= 900) return new PlanPipeManholeSpec(3, "3호(Φ1500)", 1.50, 0.60);
        return new PlanPipeManholeSpec(4, "4호(Φ1800)", 1.80, 0.60);
    }

    public static KsPipeMaterial ResolvePipeMaterial(string? materialName)
    {
        if (string.IsNullOrWhiteSpace(materialName)) return KsPipeMaterial.PeDoubleWall;
        string s = materialName!.Trim().ToUpperInvariant();
        if (s.Contains("DCIP") || s.Contains("주철")) return KsPipeMaterial.Dcip;
        if (s.Contains("PCP") || s.Contains("폴리머")) return KsPipeMaterial.Pcp;
        if (s.Contains("HP") || s.Contains("흄관") || s.Contains("콘크리트")) return KsPipeMaterial.HpConcrete;
        return KsPipeMaterial.PeDoubleWall;
    }

    public static string GetMaterialDisplayName(KsPipeMaterial mat) => mat switch
    {
        KsPipeMaterial.Dcip => "DCIP 주철관",
        KsPipeMaterial.Pcp => "PCP 폴리머관",
        KsPipeMaterial.HpConcrete => "HP 흄관",
        _ => DefaultPipeMaterial,
    };

    public static string GetShortMaterialCode(KsPipeMaterial mat) => mat switch
    {
        KsPipeMaterial.Dcip => "DCIP",
        KsPipeMaterial.Pcp => "PCP",
        KsPipeMaterial.HpConcrete => "HP",
        _ => "PE",
    };

    public static KsPipeMaterial GetDefaultMaterialForService(PlanPipeService svc) => svc switch
    {
        PlanPipeService.WaterSupply => KsPipeMaterial.Dcip,
        PlanPipeService.StormSewer => KsPipeMaterial.HpConcrete,
        PlanPipeService.CombinedSewer => KsPipeMaterial.HpConcrete,
        _ => KsPipeMaterial.PeDoubleWall,
    };

    public static double ResolveOuterDiameterM(KsPipeMaterial mat, int diameterMm)
    {
        int dn = diameterMm < 50 ? 50 : (diameterMm > 5000 ? 5000 : diameterMm);
        KsPipeMaterial safeMat = mat == KsPipeMaterial.Unknown ? KsPipeMaterial.PeDoubleWall : mat;
        IReadOnlyList<KsPipeSpec> specs = KoreanPipeDesignCatalog.GetPipeSpecsForMaterial(safeMat);
        foreach (KsPipeSpec spec in specs)
        {
            if (spec.NominalDiameterMm == dn)
                return spec.OuterDiameterM;
        }
        KsPipeSpec nearest = KoreanPipeDesignCatalog.ResolveNearestPipeSpec(safeMat, dn);
        double ratio = nearest.NominalDiameterMm > 0
            ? (double)dn / nearest.NominalDiameterMm
            : 1.0;
        double estWall = Math.Max(0.006, nearest.WallThicknessM * Math.Max(0.5, Math.Min(2.5, ratio)));
        return Math.Round(dn / 1000.0 + 2.0 * estWall, 4);
    }

    public static double ResolveManningN(string? materialName)
    {
        KsPipeMaterial mat = ResolvePipeMaterial(materialName);
        IReadOnlyList<KsPipeSpec> specs = KoreanPipeDesignCatalog.GetPipeSpecsForMaterial(mat);
        return specs.Count > 0 ? specs[0].ManningN : 0.013;
    }

    public static string FormatPayload(PlanPipeXDataMeta meta)
    {
        if (meta == null) throw new ArgumentNullException(nameof(meta));
        string mat = Sanitize(string.IsNullOrWhiteSpace(meta.PipeMaterial) ? DefaultPipeMaterial : meta.PipeMaterial);
        string handle = Sanitize(meta.SourceHandle ?? string.Empty);
        double len = double.IsNaN(meta.LengthM) || double.IsInfinity(meta.LengthM) || meta.LengthM < 0 ? 0.0 : meta.LengthM;
        int mh = Math.Max(0, meta.ManholeCount);
        return string.Format(
            CultureInfo.InvariantCulture,
            "v1|{0}|{1}|{2}|{3:0.###}|{4}|{5}",
            meta.Service,
            meta.DiameterMm,
            mat,
            len,
            mh,
            handle);
    }

    public static bool TryParsePayload(string? raw, out PlanPipeXDataMeta? meta)
    {
        meta = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string[] parts = raw!.Trim().Split('|');
        if (parts.Length < 7 || !string.Equals(parts[0], "v1", StringComparison.Ordinal))
            return false;
        if (!Enum.TryParse<PlanPipeService>(parts[1], ignoreCase: false, out var service))
            return false;
        if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int dn) || dn < 50 || dn > 5000)
            return false;
        string mat = string.IsNullOrWhiteSpace(parts[3]) ? DefaultPipeMaterial : parts[3].Trim();
        if (!double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double len)
            || double.IsNaN(len) || double.IsInfinity(len) || len < 0.0)
            return false;
        if (!int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out int mh) || mh < 0)
            return false;
        string handle = parts[6].Trim();

        meta = new PlanPipeXDataMeta(service, dn, mat, len, mh, handle);
        return true;
    }

    public static int ToPipelineServiceIndex(PlanPipeService service) => service switch
    {
        PlanPipeService.StormSewer => 1,
        PlanPipeService.CombinedSewer => 2,
        PlanPipeService.WaterSupply => 3,
        _ => 0,
    };

    private static string Sanitize(string s) => s.Trim().Replace("|", "/");
}

public static class PlanPipeQuantityBuilder
{
    public static readonly IReadOnlyList<string> StandardHeaders = new[]
    {
        "용도", "관종", "관경", "노선 수", "연장 (m)", "맨홀 (개소)"
    };

    public static PlanPipeQuantityTable Build(IEnumerable<PlanPipeXDataMeta>? items)
    {
        var list = items?.Where(x => x != null && x.DiameterMm >= 50 && x.DiameterMm <= 5000).ToList()
                   ?? new List<PlanPipeXDataMeta>();
        if (list.Count == 0)
        {
            return new PlanPipeQuantityTable(
                Array.Empty<PlanPipeQuantityRow>(),
                0, 0.0, 0,
                StandardHeaders,
                Array.Empty<IReadOnlyList<string>>(),
                Array.Empty<PlanPipeManholeSummaryRow>(),
                Array.Empty<PlanPipeXDataMeta>());
        }

        var rows = list
            .GroupBy(x => (
                x.Service,
                Material: string.IsNullOrWhiteSpace(x.PipeMaterial) ? PlanPipeMetadata.DefaultPipeMaterial : x.PipeMaterial.Trim(),
                x.DiameterMm))
            .OrderBy(g => (int)g.Key.Service)
            .ThenBy(g => g.Key.DiameterMm)
            .ThenBy(g => g.Key.Material, StringComparer.Ordinal)
            .Select(g =>
            {
                var style = PlanPipeDrawEngine.GetStyle(g.Key.Service);
                double len = Math.Round(g.Sum(x => Math.Max(0.0, x.LengthM)), 1);
                int mh = g.Sum(x => Math.Max(0, x.ManholeCount));
                var mhSpec = PlanPipeMetadata.ResolveManholeSpec(g.Key.DiameterMm);
                return new PlanPipeQuantityRow(
                    g.Key.Service,
                    style.KoreanName,
                    g.Key.Material,
                    g.Key.DiameterMm,
                    g.Count(),
                    len,
                    mh,
                    mhSpec.KoreanName);
            })
            .ToList();

        var mhSummary = rows
            .Where(r => r.ManholeCount > 0)
            .GroupBy(r => PlanPipeMetadata.ResolveManholeSpec(r.DiameterMm))
            .OrderBy(g => g.Key.Grade)
            .Select(g => new PlanPipeManholeSummaryRow(g.Key.Grade, g.Key.KoreanName, g.Sum(x => x.ManholeCount)))
            .ToList();

        var detailItems = list
            .OrderBy(x => (int)x.Service)
            .ThenBy(x => x.DiameterMm)
            .ThenBy(x => x.SourceHandle ?? string.Empty, StringComparer.Ordinal)
            .ToList();

        int totalPipes = rows.Sum(r => r.PipeCount);
        double grandLen = Math.Round(rows.Sum(r => r.TotalLengthM), 1);
        int grandMh = rows.Sum(r => r.ManholeCount);

        var gridRows = new List<IReadOnlyList<string>>(rows.Count + 1);
        foreach (var r in rows)
        {
            gridRows.Add(new[]
            {
                r.ServiceKoreanName,
                r.PipeMaterial,
                $"D{r.DiameterMm}",
                r.PipeCount.ToString(CultureInfo.InvariantCulture),
                r.TotalLengthM.ToString("0.0", CultureInfo.InvariantCulture),
                r.ManholeCount.ToString(CultureInfo.InvariantCulture)
            });
        }

        gridRows.Add(new[]
        {
            "합계",
            "-",
            "-",
            totalPipes.ToString(CultureInfo.InvariantCulture),
            grandLen.ToString("0.0", CultureInfo.InvariantCulture),
            grandMh.ToString(CultureInfo.InvariantCulture)
        });

        return new PlanPipeQuantityTable(rows, totalPipes, grandLen, grandMh, StandardHeaders, gridRows, mhSummary, detailItems);
    }

    public static PlanPipeQuantityTable FromDrawResult(
        PlanPipeDrawResult? result,
        string? pipeMaterial = null)
    {
        if (result == null || result.Pipes.Count == 0)
            return Build(Array.Empty<PlanPipeXDataMeta>());

        string resolvedMat = !string.IsNullOrWhiteSpace(pipeMaterial)
            ? pipeMaterial!.Trim()
            : (!string.IsNullOrWhiteSpace(result.PipeMaterial) ? result.PipeMaterial.Trim() : PlanPipeMetadata.DefaultPipeMaterial);

        var metas = result.Pipes.Select(p => new PlanPipeXDataMeta(
            result.Style.Service,
            result.DiameterMm,
            resolvedMat,
            p.TotalLengthM,
            p.Manholes.Count,
            p.SourceHandle));
        return Build(metas);
    }
}
