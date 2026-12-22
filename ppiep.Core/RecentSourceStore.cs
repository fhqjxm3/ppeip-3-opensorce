using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace ppiep.Core;

public static class RecentSourceStore
{
    public const int MaxExtractedStations = 500;
    private const string ProfileKey = "PROFILE_XLSX";
    private const string EarthworkKey = "EARTHWORK_CSV";

    private static string DefaultStorePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ppiep", "recent_sources.txt");

    public static void RecordProfileExcel(string path, string? storePath = null) =>
        RecordPath(ProfileKey, path, storePath ?? DefaultStorePath);

    public static void RecordEarthworkCsv(string path, string? storePath = null) =>
        RecordPath(EarthworkKey, path, storePath ?? DefaultStorePath);

    public static string? TryGetRecentProfileExcel(string? drawingDir, string? storePath = null) =>
        TryResolveRecentFile(ProfileKey, drawingDir, "*.xlsx", storePath ?? DefaultStorePath);

    public static string? TryGetRecentEarthworkCsv(string? drawingDir, string? storePath = null) =>
        TryResolveRecentFile(EarthworkKey, drawingDir, "*.csv", storePath ?? DefaultStorePath);

    public static ProfileSheetData? BuildProfileFromPolylineVertices(
        string sourceLabel,
        IReadOnlyList<(double X, double Y, double Z)> vertices,
        double defaultDiameterMm = 500.0,
        PlanPipeService? linkedPipeService = null,
        int? linkedDiameterMm = null,
        string? linkedPipeMaterial = null,
        string? linkedSourceHandle = null)
    {
        if (vertices == null || vertices.Count < 2) return null;

        double effectiveDn = linkedDiameterMm is >= 50 and <= 5000 ? linkedDiameterMm.Value : defaultDiameterMm;

        var deduped = new List<(double X, double Y, double Z, double CumDist)>();
        double cum = 0.0;
        foreach (var v in vertices)
        {
            if (deduped.Count >= MaxExtractedStations) break;
            if (deduped.Count == 0)
            {
                deduped.Add((v.X, v.Y, v.Z, 0.0));
                continue;
            }
            var prev = deduped[deduped.Count - 1];
            double seg = Math.Sqrt((v.X - prev.X) * (v.X - prev.X) + (v.Y - prev.Y) * (v.Y - prev.Y));
            if (seg < 1e-6) continue;
            cum += seg;
            deduped.Add((v.X, v.Y, v.Z, cum));
        }

        if (deduped.Count < 2 || cum < 0.5) return null;

        bool hasElevationZ = deduped.Any(p => Math.Abs(p.Z) > 1e-4);
        var stations = new List<ProfileStationPoint>(deduped.Count);
        for (int i = 0; i < deduped.Count; i++)
        {
            var pt = deduped[i];
            double ground = hasElevationZ ? Math.Round(pt.Z, 3) : Math.Round(100.0 - 0.005 * pt.CumDist, 3);
            double invert = Math.Round(ground - 2.0, 3);
            stations.Add(new ProfileStationPoint(
                $"St.{i + 1}",
                Math.Round(pt.CumDist, 3),
                ground,
                invert,
                effectiveDn));
        }

        string label = string.IsNullOrWhiteSpace(sourceLabel) ? "도면 실객체 추출" : sourceLabel.Trim();
        int? resolvedLinkedDn = linkedDiameterMm ?? (linkedPipeService.HasValue ? (int)Math.Round(effectiveDn) : null);
        return new ProfileSheetData(
            label, "도면추출노선", "r1", stations,
            IsAssumedElevation: !hasElevationZ,
            LinkedPipeService: linkedPipeService,
            LinkedDiameterMm: resolvedLinkedDn,
            LinkedPipeMaterial: linkedPipeMaterial,
            LinkedSourceHandle: linkedSourceHandle);
    }

        public static double ResolveStandardTrenchAreaPerM(int effectiveDiameterMm = 300)
    {
        int dn = effectiveDiameterMm is >= 50 and <= 5000 ? effectiveDiameterMm : 300;
        KsPipeMaterial material = PlanPipeMetadata.ResolvePipeMaterial(PlanPipeMetadata.DefaultPipeMaterial);
        double od = PlanPipeMetadata.ResolveOuterDiameterM(material, dn);
        double workingAllowance = EngineeringCrossSectionEngine.StandardWorkingAllowance(od);
        double width = od + 2.0 * workingAllowance;
        double depth = KdsPeStandards.MinCoverRoadM + od + 0.15;
        return Math.Round(width * depth, 6);
    }

    public static IReadOnlyList<EtRow> BuildEarthworkRowsFromPolylineLengths(
        IReadOnlyList<double> segmentLengths,
        double trenchAreaPerM = 0.75)
    {
        if (segmentLengths == null || segmentLengths.Count == 0) return Array.Empty<EtRow>();
        if (double.IsNaN(trenchAreaPerM) || double.IsInfinity(trenchAreaPerM) || trenchAreaPerM <= 0.0)
            trenchAreaPerM = 0.75;

        var rows = new List<EtRow>();
        double cum = 0.0;
        double pendingLength = 0.0;
        double lastRowLength = 0.0;
        string? lastStation = null;
        int limit = Math.Min(segmentLengths.Count, MaxExtractedStations);
        for (int i = 0; i < limit; i++)
        {
            double rawLength = segmentLengths[i];
            double len = double.IsNaN(rawLength) || double.IsInfinity(rawLength) ? 0.0 : Math.Max(0.0, rawLength);
            if (len <= 1e-6)
            {
                pendingLength += len;
                continue;
            }

            pendingLength += len;
            double endCum = cum + pendingLength;
            double qty = Math.Round(pendingLength * trenchAreaPerM, 2, MidpointRounding.AwayFromZero);
            string station = FormatStation(endCum);
            if (station == "STA 0+000" || station == lastStation || qty <= 0.0)
                continue;

            rows.Add(new EtRow(station, "CUT",
                Math.Round(endCum, 2, MidpointRounding.AwayFromZero), qty, "m³"));
            cum = endCum;
            lastRowLength = pendingLength;
            lastStation = station;
            pendingLength = 0.0;
        }

        double finalCum = cum + pendingLength;
        if (pendingLength > 1e-6 && rows.Count > 0 && FormatStation(finalCum) == lastStation)
        {
            EtRow last = rows[rows.Count - 1];
            rows[rows.Count - 1] = last with
            {
                Distance = Math.Round(finalCum, 2, MidpointRounding.AwayFromZero),
                Quantity = Math.Round((lastRowLength + pendingLength) * trenchAreaPerM,
                    2, MidpointRounding.AwayFromZero),
            };
        }
        return rows;
    }

    public static string FormatStation(double distM)
    {
        if (double.IsNaN(distM) || double.IsInfinity(distM) || distM < 0) distM = 0;
        int m = (int)Math.Round(distM, 0, MidpointRounding.AwayFromZero);
        return $"STA {m / 1000}+{m % 1000:000}";
    }

    public static IReadOnlyList<EtRow> ParseEarthworkCsv(string csvPath)
    {
        if (string.IsNullOrWhiteSpace(csvPath) || !File.Exists(csvPath))
            throw new FileNotFoundException("CSV 파일을 찾을 수 없습니다.", csvPath);

        var rows = new List<EtRow>();
        static double? D(string s) =>
            double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : null;

        int lineNo = 0;
        foreach (string line in File.ReadAllLines(csvPath))
        {
            lineNo++;
            if (string.IsNullOrWhiteSpace(line) || line.Trim().StartsWith("RowKey,", StringComparison.OrdinalIgnoreCase))
                continue;
            string[] fields = line.Split(',');
            if (fields.Length != 5 || D(fields[2]) is not double distance || D(fields[3]) is not double quantity)
                throw new ArgumentException($"CSV {lineNo}행 형식 오류 (항목,상위구분,거리,수량,단위)");
            rows.Add(new EtRow(fields[0].Trim(), fields[1].Trim(), distance, quantity, fields[4].Trim()));
        }

        if (rows.Count == 0)
            throw new ArgumentException("CSV에 유효한 데이터 행이 없습니다.");

        return rows;
    }

    private static void RecordPath(string key, string path, string storePath)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            string full = Path.GetFullPath(path.Trim().Trim('"'));
            if (!File.Exists(full)) return;
            string? dir = Path.GetDirectoryName(storePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var map = ReadMap(storePath);
            map[key] = full;
            var lines = map.Select(kv => $"{kv.Key}={kv.Value}");
            File.WriteAllLines(storePath, lines);
        }
        catch
        {
        }
    }

    private static string? TryResolveRecentFile(string key, string? drawingDir, string pattern, string storePath)
    {
        try
        {
            var map = ReadMap(storePath);
            if (map.TryGetValue(key, out string? saved) && !string.IsNullOrWhiteSpace(saved) && File.Exists(saved))
                return saved;

            if (!string.IsNullOrWhiteSpace(drawingDir) && Directory.Exists(drawingDir))
            {
                string? newest = Directory.EnumerateFiles(drawingDir, pattern, SearchOption.TopDirectoryOnly)
                    .Where(f => !Path.GetFileName(f).StartsWith("~$", StringComparison.Ordinal))
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(newest)) return newest;
            }
        }
        catch
        {
        }
        return null;
    }

    private static Dictionary<string, string> ReadMap(string storePath)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(storePath)) return map;
        foreach (string line in File.ReadAllLines(storePath))
        {
            int idx = line.IndexOf('=');
            if (idx <= 0) continue;
            string k = line.Substring(0, idx).Trim();
            string v = line.Substring(idx + 1).Trim();
            if (!string.IsNullOrEmpty(k) && !string.IsNullOrEmpty(v))
                map[k] = v;
        }
        return map;
    }
}
