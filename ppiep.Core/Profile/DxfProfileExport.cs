using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace ppiep.Core;

public sealed record DxfProfileSummary(int GroundPoints, int InvertPoints, int Stations, int UnitsCode);

public static class DxfProfileExport
{
    public const string Note = "Profile drawing from declared bundle data; no hydraulic analysis or design approval.";
    private const int MaxEntries = 64;
    private const long MaxEntryBytes = 64L * 1024 * 1024;

    public static (byte[] Dxf, DxfProfileSummary Summary) FromBundle(byte[] bundleZip)
    {
        if (bundleZip is null) throw new ArgumentNullException(nameof(bundleZip));
        var entries = ReadEntries(bundleZip, "stations.json", "elevations.json", "lengths.json");

        using var stationsDoc = JsonDocument.Parse(entries["stations.json"]);
        using var elevationsDoc = JsonDocument.Parse(entries["elevations.json"]);
        using var lengthsDoc = JsonDocument.Parse(entries["lengths.json"]);

        string horizontalUnit = lengthsDoc.RootElement.GetProperty("distance_unit").GetString() ?? "";
        string verticalUnit = elevationsDoc.RootElement.GetProperty("vertical_unit").GetString() ?? "";
        if (!string.Equals(horizontalUnit, verticalUnit, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                $"vertical_unit '{verticalUnit}' differs from distance_unit '{horizontalUnit}' (unsupported)");
        if (!DxfRouteImport.UnitCodes.TryGetValue(horizontalUnit, out int unitsCode))
            throw new ArgumentException($"unsupported distance_unit '{horizontalUnit}'");

        var ground = new Dictionary<string, double>(StringComparer.Ordinal);
        var invert = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var n in elevationsDoc.RootElement.GetProperty("nodes").EnumerateArray())
        {
            string id = n.GetProperty("node_id").GetString() ?? "";
            ground[id] = Number(n.GetProperty("ground").GetProperty("value"), $"ground of {id}");
            invert[id] = Number(n.GetProperty("node_invert").GetProperty("value"), $"node_invert of {id}");
        }

        var visits = new List<(double X, string Node, string Label)>();
        foreach (var v in stationsDoc.RootElement.GetProperty("visits").EnumerateArray())
            visits.Add((Number(v.GetProperty("distance"), "station distance"),
                        v.GetProperty("node_id").GetString() ?? "",
                        v.GetProperty("label").GetString() ?? ""));
        if (visits.Count < 2) throw new ArgumentException("stations.json needs at least two visits");
        for (int i = 1; i < visits.Count; i++)
            if (visits[i].X <= visits[i - 1].X)
                throw new ArgumentException("station distances must be strictly increasing");
        foreach (var v in visits)
            if (!ground.ContainsKey(v.Node) || !invert.ContainsKey(v.Node))
                throw new ArgumentException($"elevations.json has no entry for node '{v.Node}'");

        var stationPoints = visits
            .Select(v => new ProfileStationPoint(
                string.IsNullOrEmpty(v.Label) ? v.Node : $"{v.Label} {v.Node}",
                v.X,
                ground[v.Node],
                invert[v.Node]))
            .ToList();
        return EmitStationsDxf(stationPoints, unitsCode);
    }

        public static (byte[] Dxf, DxfProfileSummary Summary) FromSheetData(ProfileSheetData sheet)
    {
        if (sheet is null) throw new ArgumentNullException(nameof(sheet));
        if (!DxfRouteImport.UnitCodes.TryGetValue(sheet.Unit, out int unitsCode))
            throw new ArgumentException($"unsupported unit '{sheet.Unit}'");
        var visits = sheet.Stations.OrderBy(s => s.Distance).ToList();
        if (visits.Count < 2) throw new ArgumentException("ProfileSheetData needs at least two stations");
        for (int i = 1; i < visits.Count; i++)
            if (visits[i].Distance <= visits[i - 1].Distance)
                throw new ArgumentException("station distances must be strictly increasing");
        return EmitStationsDxf(visits, unitsCode);
    }

        public static (byte[] Dxf, DxfProfileSummary Summary) FromProfileRows(
        IReadOnlyList<ProfileRow> rows,
        string unit = "m",
        string sheetName = "종단")
    {
        if (rows is null) throw new ArgumentNullException(nameof(rows));
        var pts = new List<ProfileStationPoint>();
        double lastX = double.NegativeInfinity;
        foreach (ProfileRow row in rows.OrderBy(r => r.Station).ThenBy(r => r.VisitId))
        {
            double x = (double)row.Station;
            if (pts.Count > 0 && Math.Abs(x - lastX) < 1e-9) continue;
            if (!double.TryParse(row.Ground, NumberStyles.Float, CultureInfo.InvariantCulture, out double g))
                throw new ArgumentException($"missing finite ground at station {x} ({row.NodeId})");
            string? invRaw = row.NodeInvert ?? row.EndInvert;
            if (!double.TryParse(invRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out double inv))
                throw new ArgumentException($"missing finite invert at station {x} ({row.NodeId})");
            pts.Add(new ProfileStationPoint(row.NodeId, x, g, inv));
            lastX = x;
        }

        string datum = rows.Count > 0 ? rows[0].Datum : "KVD2002";
        return FromSheetData(new ProfileSheetData("profile", sheetName, "r1", pts, unit, datum));
    }

    private static (byte[] Dxf, DxfProfileSummary Summary) EmitStationsDxf(
        IReadOnlyList<ProfileStationPoint> visits,
        int unitsCode)
    {
        double minY = visits.Min(v => Math.Min(v.Ground, v.Invert));
        double maxY = visits.Max(v => Math.Max(v.Ground, v.Invert));
        double height = Math.Max(0.5, (maxY - minY) / 40.0);

        var sb = new StringBuilder(1024 + visits.Count * 260);
        var w = new DxfEmit(sb);
        w.Section("HEADER");
        w.Pair(9, "$ACADVER"); w.Pair(1, "AC1009");
        w.Pair(9, "$INSUNITS"); w.Pair(70, unitsCode.ToString(CultureInfo.InvariantCulture));
        w.EndSection();
        w.Section("TABLES");
        w.Pair(0, "TABLE"); w.Pair(2, "LAYER"); w.Pair(70, "4");
        foreach (var (name, color) in new[] { ("PT_GROUND", 3), ("PT_INVERT", 1), ("PT_TICK", 8), ("PT_TEXT", 7) })
        {
            w.Pair(0, "LAYER"); w.Pair(2, name); w.Pair(70, "0"); w.Pair(62, color.ToString(CultureInfo.InvariantCulture));
            w.Pair(6, "CONTINUOUS");
        }
        w.Pair(0, "ENDTAB");
        w.Pair(0, "TABLE"); w.Pair(2, "STYLE"); w.Pair(70, "1");
        w.Pair(0, "STYLE"); w.Pair(2, "STANDARD"); w.Pair(70, "0"); w.Pair(40, "0.0"); w.Pair(41, "1.0");
        w.Pair(50, "0.0"); w.Pair(71, "0"); w.Pair(42, "2.5"); w.Pair(3, "txt"); w.Pair(4, "");
        w.Pair(0, "ENDTAB");
        w.EndSection();

        w.Section("ENTITIES");
        w.Polyline("PT_GROUND", visits.Select(v => (v.Distance, v.Ground)).ToList());
        w.Polyline("PT_INVERT", visits.Select(v => (v.Distance, v.Invert)).ToList());
        foreach (var v in visits)
        {
            w.Line("PT_TICK", v.Distance, v.Invert, v.Distance, v.Ground);
            w.Text("PT_TEXT", v.Distance + height * 0.4, v.Ground + height * 0.3, height, v.Name);
        }
        w.EndSection();
        w.Pair(0, "EOF");

        byte[] dxf = new UTF8Encoding(false).GetBytes(sb.ToString());
        return (dxf, new DxfProfileSummary(visits.Count, visits.Count, visits.Count, unitsCode));
    }

    private static double Number(JsonElement element, string what)
    {
        string raw = element.ValueKind == JsonValueKind.String ? element.GetString() ?? "" : element.GetRawText();
        if (!decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal d))
            throw new ArgumentException($"{what} is not a number: '{raw}'");
        return (double)d;
    }

    private static Dictionary<string, byte[]> ReadEntries(byte[] zip, params string[] required)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        try
        {
            using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
            if (archive.Entries.Count > MaxEntries)
                throw new ArgumentException($"bundle has too many entries ({archive.Entries.Count})");
            foreach (var entry in archive.Entries)
            {
                if (entry.Length > MaxEntryBytes)
                    throw new ArgumentException($"bundle entry too large: {entry.FullName}");
                if (entry.Name.Contains('/') || entry.Name.Contains('\\'))
                    continue;
                if (!required.Contains(entry.FullName, StringComparer.Ordinal)) continue;
                using var stream = entry.Open();
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                result[entry.FullName] = ms.ToArray();
            }
        }
        catch (InvalidDataException ex)
        {
            throw new ArgumentException("bundle is not a readable ZIP", ex);
        }
        foreach (var name in required)
            if (!result.ContainsKey(name))
                throw new ArgumentException($"bundle is missing {name}");
        return result;
    }

        private sealed class DxfEmit
    {
        private readonly StringBuilder _sb;
        private int _handle = 0x30;
        public DxfEmit(StringBuilder sb) => _sb = sb;

        public void Pair(int code, string value) =>
            _sb.Append(code.ToString(CultureInfo.InvariantCulture)).Append('\n').Append(value).Append('\n');

        public void Section(string name) { Pair(0, "SECTION"); Pair(2, name); }
        public void EndSection() => Pair(0, "ENDSEC");
        private static string Num(double v) => v.ToString("0.############", CultureInfo.InvariantCulture);

        public void Polyline(string layer, IReadOnlyList<(double X, double Y)> points)
        {
            Pair(0, "POLYLINE"); Pair(5, Handle()); Pair(8, layer); Pair(66, "1"); Pair(70, "0");
            Pair(10, "0"); Pair(20, "0"); Pair(30, "0");
            foreach (var (x, y) in points)
            {
                Pair(0, "VERTEX"); Pair(5, Handle()); Pair(8, layer);
                Pair(10, Num(x)); Pair(20, Num(y)); Pair(30, "0");
            }
            Pair(0, "SEQEND"); Pair(5, Handle());
        }

        public void Line(string layer, double x1, double y1, double x2, double y2)
        {
            Pair(0, "LINE"); Pair(5, Handle()); Pair(8, layer);
            Pair(10, Num(x1)); Pair(20, Num(y1)); Pair(30, "0");
            Pair(11, Num(x2)); Pair(21, Num(y2)); Pair(31, "0");
        }

        public void Text(string layer, double x, double y, double height, string content)
        {
            Pair(0, "TEXT"); Pair(5, Handle()); Pair(8, layer);
            Pair(10, Num(x)); Pair(20, Num(y)); Pair(30, "0");
            Pair(40, Num(height)); Pair(1, Sanitize(content)); Pair(50, "0"); Pair(7, "STANDARD");
        }

        private static string Sanitize(string text) =>
            (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ");

        private string Handle() => (_handle++).ToString("X", CultureInfo.InvariantCulture);
    }
}
