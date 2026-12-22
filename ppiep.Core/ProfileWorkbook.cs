using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;

namespace ppiep.Core;

public static class ProfileWorkbook
{
    private static readonly string[] Fields = { "ground", "node_invert", "incoming_link_invert", "outgoing_link_invert" };

    public static byte[] Write(byte[] profileJson, StationBinding? stations)
    {
        using var doc = JsonDocument.Parse(profileJson);
        var p = doc.RootElement;
        var visits = p.GetProperty("visits").EnumerateArray().ToList();
        var occurrences = p.GetProperty("occurrences").EnumerateArray().ToList();
        if (visits.Count > 100000 || occurrences.Count > 100000)
            throw new ArgumentException("profile exceeds workbook row limit");
        if (stations != null)
        {
            if (stations.Visits.Count != visits.Count)
                throw new ArgumentException("station visits do not match profile visits");
            for (int i = 0; i < visits.Count; i++)
            {
                var v = visits[i]; var s = stations.Visits[i];
                if (s.Index != v.GetProperty("index").GetInt32() || s.NodeId != v.GetProperty("node_id").GetString()
                    || s.Distance != v.GetProperty("distance").GetString())
                    throw new ArgumentException("station visits do not match profile visits");
            }
        }

        using var book = new XLWorkbook();
        var headers = new List<object?> { "visit_index", "node_id", "distance", "other_incident_links" };
        foreach (var f in Fields) { headers.Add(f); headers.Add(f + "_source"); headers.Add(f + "_status"); }
        var vs = Sheet(book, "Visits", headers);
        for (int vi = 0; vi < visits.Count; vi++)
        {
            var v = visits[vi];
            var row = new List<object?> { v.GetProperty("index").GetInt32(), v.GetProperty("node_id").GetString(),
                v.GetProperty("distance").GetString(), CompactStringArray(v.GetProperty("other_incident_links")) };
            foreach (var f in Fields)
            {
                bool applicable = !(f == "incoming_link_invert" && vi == 0 || f == "outgoing_link_invert" && vi == visits.Count - 1);
                row.AddRange(Measurement(v.GetProperty(f), applicable));
            }
            Append(vs, row);
        }
        var ss = Sheet(book, "Segments", new object?[] { "index", "id", "link_id", "direction", "start_node", "end_node",
            "length", "length_source", "start_distance", "end_distance", "start_link_endpoint", "end_link_endpoint",
            "start_link_invert", "start_link_invert_source", "start_link_invert_status",
            "end_link_invert", "end_link_invert_source", "end_link_invert_status" });
        foreach (var o in occurrences)
        {
            var row = new List<object?> { o.GetProperty("index").GetInt32(), o.GetProperty("id").GetString(),
                o.GetProperty("link_id").GetString(), o.GetProperty("direction").GetString(), o.GetProperty("start_node").GetString(),
                o.GetProperty("end_node").GetString(), o.GetProperty("length").GetString(), o.GetProperty("length_source").GetString(),
                o.GetProperty("start_distance").GetString(), o.GetProperty("end_distance").GetString(),
                o.GetProperty("start_link_endpoint").GetString(), o.GetProperty("end_link_endpoint").GetString() };
            foreach (var key in new[] { "start_link_invert", "end_link_invert" })
                row.AddRange(Measurement(o.GetProperty(key), true));
            Append(ss, row);
        }
        var ms = Sheet(book, "Missing", new object?[] { "visit_index", "field" });
        foreach (var m in p.GetProperty("missing").EnumerateArray())
            Append(ms, new object?[] { m.GetProperty("visit_index").GetInt32(), m.GetProperty("field").GetString() });
        var ns = Sheet(book, "NetworkIssues", new object?[] { "link_id", "node_id", "endpoint" });
        foreach (var m in p.GetProperty("network_missing_endpoints").EnumerateArray())
            Append(ns, new object?[] { m.GetProperty("link_id").GetString(), m.GetProperty("node_id").GetString(), m.GetProperty("endpoint").GetString() });
        if (stations != null)
        {
            var st = Sheet(book, "Stations", new object?[] { "visit_index", "node_id", "distance", "station_label", "status" });
            foreach (var s in stations.Visits)
                Append(st, new object?[] { s.Index, s.NodeId, s.Distance, s.Label, s.Label != null ? "PRESENT" : "MISSING" });
        }
        var meta = Sheet(book, "Metadata", new object?[] { "field", "value" });
        foreach (var name in new[] { "network_sha256", "route_sha256", "lengths_sha256", "elevations_sha256", "revision",
            "distance_unit", "vertical_datum", "vertical_unit", "basis", "note" })
            Append(meta, new object?[] { name, p.GetProperty(name).GetString() });
        if (stations != null) Append(meta, new object?[] { "station_sha256", stations.StationSha256 });

        ExcelTableDefaults.ApplyCenterAlignment(book);
        using var outStream = new MemoryStream();
        book.SaveAs(outStream);
        return outStream.ToArray();
    }

    private static IXLWorksheet Sheet(XLWorkbook book, string title, IEnumerable<object?> headers)
    {
        var ws = book.Worksheets.Add(title);
        Append(ws, headers);
        ws.SheetView.FreezeRows(1);
        return ws;
    }

    private static void Append(IXLWorksheet ws, IEnumerable<object?> row)
    {
        int r = ws.LastRowUsed()?.RowNumber() ?? 0;
        int col = 1;
        foreach (var v in row)
        {
            if (v is int i) ws.Cell(r + 1, col).Value = i;
            else if (v is string s) ws.Cell(r + 1, col).Value = s;
            col++;
        }
        if (r == 0) ws.Range(1, 1, 1, col - 1).SetAutoFilter();
    }

    private static object?[] Measurement(JsonElement m, bool applicable)
    {
        if (!applicable) return new object?[] { null, null, "NOT_APPLICABLE" };
        if (m.ValueKind == JsonValueKind.Null) return new object?[] { null, null, "MISSING" };
        return new object?[] { m.GetProperty("value").GetString(), m.GetProperty("source").GetString(), "PRESENT" };
    }

    private static string CompactStringArray(JsonElement arr)
    {
        var items = arr.EnumerateArray().Select(e => JsonString(e.GetString()!));
        return "[" + string.Join(", ", items) + "]";
    }

    private static string JsonString(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (char ch in s)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (ch < 0x20) sb.Append("\\u").Append(((int)ch).ToString("x4"));
                    else sb.Append(ch);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }
}
