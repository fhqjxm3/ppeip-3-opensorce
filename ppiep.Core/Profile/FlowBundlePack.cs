using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ppiep.Core;

public static class FlowBundlePack
{
    public const string ManifestNote =
        "Cached formulas may be stale; no formula calculation, hydraulic analysis or design approval.";
    public const string ManifestFormat = "pipetools.flow-sheet-profile.v1";

    public static (byte[] Zip, byte[] ReceiptJson) Pack(
        byte[] xlsxRaw, string sheet, IReadOnlyDictionary<string, string>? mapping,
        IReadOnlyList<(string LinkId, string Direction)> steps,
        string unit, string start, string datum, byte[]? stationRaw, bool allowCachedFormulas,
        bool columnMode = false, int? firstRow = null, int? lastRow = null)
    {
        string digest = JsonContracts.Sha256Hex(xlsxRaw);
        var parsed = FlowSheetReader.Read(xlsxRaw, sheet, mapping, steps, allowCachedFormulas, columnMode, firstRow, lastRow);
        var parts = FlowBundle.Assemble(digest, parsed.Records, parsed.Locations, steps, sheet, unit, start, datum);
        byte[] profileJson = ProfileBuilder.BuildJson(parts.Network, parts.Route, parts.Lengths, parts.Elevations);

        StationBinding? binding = null;
        if (stationRaw != null)
        {
            using var pdoc = JsonDocument.Parse(profileJson);
            var pv = pdoc.RootElement;
            var spVisits = pv.GetProperty("visits").EnumerateArray()
                .Select(v => new StationProfileVisit(
                    v.GetProperty("index").GetInt32(),
                    v.GetProperty("node_id").GetString()!,
                    v.GetProperty("distance").GetString()!))
                .ToList();
            var sp = new StationProfile(pv.GetProperty("distance_unit").GetString()!, spVisits);
            binding = FlowStations.Bind(stationRaw, digest, steps, sp);
        }

        byte[] workbook = ProfileWorkbook.Write(profileJson, binding);
        byte[] routeReceipt = RouteReceipt.Serialize(parts.RouteInfo);

        var files = new List<(string Name, byte[] Data)>
        {
            (BundleParts.Source, xlsxRaw),
            (BundleParts.Network, parts.Network),
            (BundleParts.Route, parts.Route),
            (BundleParts.Lengths, parts.Lengths),
            (BundleParts.Elevations, parts.Elevations),
            (BundleParts.Review, workbook),
            (BundleParts.RouteReceipt, routeReceipt),
        };
        if (binding != null && stationRaw != null) files.Add((BundleParts.Stations, stationRaw));

        byte[] manifest = BuildManifest(digest, sheet, mapping, parsed, parts, unit, datum,
            binding?.StationSha256, steps, allowCachedFormulas, files);
        files.Add((BundleParts.Manifest, manifest));

        byte[] zip = BuildZip(files);

        int visitCount, missingCount;
        using (var pd = JsonDocument.Parse(profileJson))
        {
            visitCount = pd.RootElement.GetProperty("visits").GetArrayLength();
            missingCount = pd.RootElement.GetProperty("missing").GetArrayLength();
        }
        int cachedCount = allowCachedFormulas ? parsed.CachedFormulas.Count : 0;
        var receipt = new JsonObject
        {
            ["status"] = "NEW_REVIEW_BUNDLE",
            ["source_sha256"] = digest,
            ["output_sha256"] = JsonContracts.Sha256Hex(zip),
            ["visit_count"] = visitCount,
            ["missing_count"] = missingCount,
            ["cached_formula_count"] = cachedCount,
            ["note"] = ManifestNote,
        };
        return (zip, JsonCanonical.Serialize(receipt));
    }

    private static byte[] BuildManifest(
        string digest, string sheet, IReadOnlyDictionary<string, string>? mapping,
        FlowSheetReader.ParsedSheet parsed, FlowBundle.Assembly parts,
        string unit, string datum, string? stationSha256,
        IReadOnlyList<(string LinkId, string Direction)> steps, bool allowCachedFormulas,
        List<(string Name, byte[] Data)> files)
    {
        var m = new JsonObject
        {
            ["format"] = ManifestFormat,
            ["source_sha256"] = digest,
            ["sheet"] = sheet,
        };
        var mapObj = new JsonObject();
        if (mapping != null) foreach (var kv in mapping) mapObj[kv.Key] = kv.Value;
        m["mapping"] = mapObj;
        m["mapping_mode"] = parsed.Mode;
        m["data_rows"] = new JsonArray { parsed.FirstRow, parsed.LastRow };

        var rowCells = new JsonObject();
        foreach (var rec in parsed.Records)
        {
            var loc = parsed.Locations[rec.Id];
            var cellObj = new JsonObject();
            foreach (var key in FlowSheetReader.AllKeys)
                if (loc.TryGetValue(key, out var coord)) cellObj[key] = coord;
            rowCells[rec.Id] = cellObj;
        }
        m["row_cells"] = rowCells;

        var nodeObs = new JsonObject();
        foreach (var node in parts.NodeObservations.Keys.OrderBy(x => x, StringComparer.Ordinal))
        {
            var fields = parts.NodeObservations[node];
            var fo = new JsonObject();
            var g = new JsonArray();
            foreach (var ob in fields.Ground) g.Add(new JsonObject { ["value"] = ob.Value, ["source"] = ob.Source });
            fo["ground"] = g;
            var ni = new JsonArray();
            foreach (var ob in fields.NodeInvert) ni.Add(new JsonObject { ["value"] = ob.Value, ["source"] = ob.Source });
            fo["node_invert"] = ni;
            nodeObs[node] = fo;
        }
        m["node_observations"] = nodeObs;

        var cached = new JsonArray();
        if (allowCachedFormulas)
            foreach (var f in parsed.CachedFormulas)
                cached.Add(new JsonObject { ["cell"] = f.Cell, ["field"] = f.Field, ["formula"] = f.Formula, ["value"] = f.Value });
        m["cached_formulas"] = cached;
        m["allow_cached_formulas"] = allowCachedFormulas;
        m["distance_unit"] = unit;
        m["vertical_unit"] = unit;
        m["vertical_datum"] = datum;
        m["station_sha256"] = stationSha256;

        var stepsArr = new JsonArray();
        foreach (var s in steps)
            stepsArr.Add(new JsonObject { ["link_id"] = s.LinkId, ["direction"] = s.Direction });
        m["steps"] = stepsArr;

        var fileHashes = new JsonObject();
        foreach (var f in files) fileHashes[f.Name] = JsonContracts.Sha256Hex(f.Data);
        m["files"] = fileHashes;
        m["note"] = ManifestNote;
        return JsonCanonical.Serialize(m);
    }

    private static byte[] BuildZip(List<(string Name, byte[] Data)> files)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var f in files)
            {
                var entry = zip.CreateEntry(f.Name, CompressionLevel.NoCompression);
                entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var es = entry.Open();
                es.Write(f.Data, 0, f.Data.Length);
            }
        }
        return ms.ToArray();
    }
}
