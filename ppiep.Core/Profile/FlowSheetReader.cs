using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Xml.Linq;
using ClosedXML.Excel;

namespace ppiep.Core;

public static class FlowSheetReader
{
    private static readonly string[] Required = { "link_id", "from", "to", "length" };
    private static readonly string[] Optional =
        { "from_invert", "to_invert", "from_ground", "to_ground", "from_node_invert", "to_node_invert" };
    public static readonly string[] AllKeys = Required.Concat(Optional).ToArray();

        public sealed class CachedFormula
    {
        public CachedFormula(string cell, string field, string formula, string value)
        { Cell = cell; Field = field; Formula = formula; Value = value; }
        public string Cell { get; }
        public string Field { get; }
        public string Formula { get; }
        public string Value { get; }
    }

    public sealed record ParsedSheet(
        IReadOnlyList<FlowLink> Records,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Locations,
        IReadOnlyList<CachedFormula> CachedFormulas,
        string Mode, int FirstRow, int LastRow);

    public static ParsedSheet Read(
        byte[] raw, string sheet, IReadOnlyDictionary<string, string>? mapping,
        IReadOnlyList<(string LinkId, string Direction)> steps, bool allowCachedFormulas,
        bool columnMode = false, int? firstRow = null, int? lastRow = null)
    {
        if (raw.Length < 2 || raw[0] != (byte)'P' || raw[1] != (byte)'K')
            throw new ArgumentException("expected xlsx bytes");
        if (steps.Count == 0)
            throw new ArgumentException("route steps must not be empty");
        foreach (var s in steps)
            if (s.Direction != "FORWARD" && s.Direction != "REVERSE")
                throw new ArgumentException($"invalid route direction: {s.Direction}");

        if (mapping is null)
            throw new ArgumentException("mapping must specify link_id, from, to, length and supported optional elevations");
        foreach (var k in Required)
            if (!mapping.ContainsKey(k)) throw new ArgumentException($"mapping missing required field: {k}");
        foreach (var k in mapping.Keys)
            if (Array.IndexOf(AllKeys, k) < 0) throw new ArgumentException($"unknown mapping field: {k}");
        var vals = mapping.Values.ToList();
        foreach (var v in vals)
            if (string.IsNullOrEmpty(v)) throw new ArgumentException("mapping values must be non-empty strings");
        if (vals.Distinct(StringComparer.Ordinal).Count() != vals.Count)
            throw new ArgumentException("mapping values must be unique");

        if (columnMode)
        {
            if (firstRow is null || lastRow is null || firstRow < 1 || lastRow < firstRow || lastRow > 100001)
                throw new ArgumentException("explicit columns require a valid first and last data row");
        }
        else if (firstRow is not null || lastRow is not null)
            throw new ArgumentException("row range requires explicit column mode");

        XLWorkbook wb;
        try { wb = new XLWorkbook(new MemoryStream(raw)); }
        catch (Exception e) { throw new ArgumentException("cannot read xlsx workbook", e); }
        using (wb)
        {
            if (!wb.Worksheets.TryGetWorksheet(sheet, out var ws))
                throw new ArgumentException($"sheet not found: {sheet}");
            int maxRow = ws.LastRowUsed()?.RowNumber() ?? 1;
            int maxCol = ws.LastColumnUsed()?.ColumnNumber() ?? 1;
            if (maxRow > 100001 || maxCol > 4096)
                throw new ArgumentException("worksheet dimensions exceed supported limits");

            string mode = columnMode ? "COLUMNS" : "HEADERS";
            var columns = new Dictionary<string, int>(StringComparer.Ordinal);
            if (columnMode)
            {
                if (lastRow!.Value > maxRow)
                    throw new ArgumentException("last data row exceeds worksheet extent");
                foreach (var kv in mapping)
                {
                    string name = kv.Value;
                    if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z]{1,3}$"))
                        throw new ArgumentException($"invalid column letter: {name}");
                    int number = ColumnLetterToNumber(name.ToUpperInvariant());
                    if (number > 4096) throw new ArgumentException("column exceeds supported limit");
                    columns[kv.Key] = number;
                }
                if (columns.Values.Distinct().Count() != columns.Count)
                    throw new ArgumentException("mapped columns must be distinct");
            }
            else
            {
                var headers = new List<string?>();
                for (int c = 1; c <= maxCol; c++) headers.Add(ws.Cell(1, c).Value.ToString());
                foreach (var kv in mapping)
                {
                    int count = headers.Count(h => h == kv.Value);
                    if (count != 1) throw new ArgumentException($"header must occur exactly once: {kv.Value}");
                    columns[kv.Key] = headers.IndexOf(kv.Value) + 1;
                }
            }

            var merged = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var rng in ws.MergedRanges)
            {
                string anchor = rng.FirstCell().Address.ToStringRelative();
                for (int r = rng.FirstRow().RowNumber(); r <= rng.LastRow().RowNumber(); r++)
                    for (int c = rng.FirstColumn().ColumnNumber(); c <= rng.LastColumn().ColumnNumber(); c++)
                        merged[ws.Cell(r, c).Address.ToStringRelative()] = anchor;
            }

            var rawCells = RawCellValues(raw, sheet);
            var records = new List<FlowLink>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var locations = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
            var cached = new List<CachedFormula>();

            int startRow = columnMode ? firstRow!.Value : 2;
            int endRow = columnMode ? lastRow!.Value : maxRow;
            for (int row = startRow; row <= endRow; row++)
            {
                var cells = new Dictionary<string, IXLCell>(StringComparer.Ordinal);
                foreach (var kv in columns) cells[kv.Key] = ws.Cell(row, kv.Value);
                foreach (var kv in cells)
                {
                    string coord = kv.Value.Address.ToStringRelative();
                    if (merged.TryGetValue(coord, out var anchor) && anchor != coord)
                        throw new ArgumentException($"mapped cell is merged: {coord}");
                }
                bool allBlank = cells.Values.All(c => c.DataType == XLDataType.Blank);
                if (allBlank) continue;

                var values = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var kv in cells)
                {
                    string key = kv.Key; var c = kv.Value;
                    string coord = c.Address.ToStringRelative();
                    if (c.DataType == XLDataType.Error)
                        throw new ArgumentException($"{coord}: error cell unsupported");
                    if (c.HasFormula)
                    {
                        bool eligible = key == "length" || Array.IndexOf(Optional, key) >= 0;
                        if (!allowCachedFormulas || !eligible)
                            throw new ArgumentException($"{coord}: formula unsupported for this field or without explicit cache option");
                        if (!rawCells.TryGetValue(coord, out var lit) || lit.Length == 0)
                            throw new ArgumentException($"{coord}: numeric cached formula value unavailable");
                        string numText = RenderNumber(rawCells, coord, 0);
                        try { BigDecimal.Parse(numText); }
                        catch { throw new ArgumentException($"{coord}: numeric cached formula value unavailable"); }
                        string ft = c.FormulaA1;
                        if (string.IsNullOrWhiteSpace(ft))
                            throw new ArgumentException($"{coord}: unsupported formula representation");
                        cached.Add(new CachedFormula(coord, key, "=" + ft, numText));
                        values[key] = numText;
                    }
                    else if (c.DataType == XLDataType.Blank) values[key] = null;
                    else if (c.DataType == XLDataType.Number) values[key] = RenderNumber(rawCells, coord, c.Value.GetNumber());
                    else if (c.DataType == XLDataType.Text) values[key] = c.Value.GetText();
                    else values[key] = c.Value.ToString();
                }

                string LinkStr(string key)
                {
                    var c = cells[key];
                    if (c.DataType != XLDataType.Text)
                        throw new ArgumentException($"{c.Address.ToStringRelative()}: text ID required");
                    return c.Value.GetText();
                }
                string link = LinkStr("link_id"), from = LinkStr("from"), to = LinkStr("to");
                if (!seen.Add(link)) throw new ArgumentException($"duplicate link id: {link}");

                string Number(string key, bool allowMissing = false)
                {
                    values.TryGetValue(key, out string? v);
                    if (v is null)
                    {
                        if (allowMissing) return null!;
                        throw new ArgumentException($"{key}: numeric value required");
                    }
                    try { BigDecimal.Parse(v); }
                    catch { throw new ArgumentException($"{key}: numeric value required"); }
                    return v;
                }

                string length = Number("length");
                if (BigDecimal.Parse(length).Sign <= 0)
                    throw new ArgumentException("length must be positive");
                string?[] opt = Optional.Select(k => Number(k, allowMissing: true)).ToArray();
                records.Add(new FlowLink(link, from, to, length, opt[0], opt[1], opt[2], opt[3], opt[4], opt[5]));
                var loc = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var kv in cells) loc[kv.Key] = kv.Value.Address.ToStringRelative();
                locations[link] = loc;
            }

            var selected = new HashSet<string>(steps.Select(s => s.LinkId), StringComparer.Ordinal);
            var unknown = selected.Except(seen, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
            if (unknown.Count > 0)
                throw new ArgumentException($"route references unknown link ids: [{string.Join(", ", unknown.Select(u => $"'{u}'"))}]");

            return new ParsedSheet(records, locations, cached, mode, startRow, endRow);
        }
    }

    private static int ColumnLetterToNumber(string letters)
    {
        int n = 0;
        foreach (char ch in letters) n = n * 26 + (ch - 'A' + 1);
        return n;
    }

    private static string RenderNumber(IReadOnlyDictionary<string, string> rawCells, string coord, double fallback)
    {
        if (rawCells.TryGetValue(coord, out var lit) && lit.Length > 0)
        {
            bool isInt = lit.IndexOf('.') < 0 && lit.IndexOf('e') < 0 && lit.IndexOf('E') < 0;
            if (isInt && BigInteger.TryParse(lit, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bi))
                return bi.ToString(CultureInfo.InvariantCulture);
            if (double.TryParse(lit, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                return d.ToString("R", CultureInfo.InvariantCulture);
        }
        if (fallback == Math.Truncate(fallback) && Math.Abs(fallback) < 1e15)
            return ((long)fallback).ToString(CultureInfo.InvariantCulture);
        return fallback.ToString("R", CultureInfo.InvariantCulture);
    }

    private static Dictionary<string, string> RawCellValues(byte[] raw, string sheetName)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var zip = new ZipArchive(new MemoryStream(raw), ZipArchiveMode.Read);
        string? sheetPath = FindSheetPath(zip, sheetName);
        if (sheetPath is null) return result;
        var entry = zip.GetEntry(sheetPath);
        if (entry is null) return result;
        XDocument doc;
        using (var s = entry.Open()) doc = XDocument.Load(s);
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        foreach (var c in doc.Descendants(ns + "c"))
        {
            string? r = c.Attribute("r")?.Value;
            string t = c.Attribute("t")?.Value ?? "n";
            if (r is null || t != "n") continue;
            var v = c.Element(ns + "v")?.Value;
            if (v is not null) result[r] = v;
        }
        return result;
    }

    private static string? FindSheetPath(ZipArchive zip, string sheetName)
    {
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        XNamespace rns = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        XNamespace relns = "http://schemas.openxmlformats.org/package/2006/relationships";
        var wbEntry = zip.GetEntry("xl/workbook.xml");
        var relEntry = zip.GetEntry("xl/_rels/workbook.xml.rels");
        if (wbEntry is null || relEntry is null) return null;
        XDocument wbDoc, relDoc;
        using (var s = wbEntry.Open()) wbDoc = XDocument.Load(s);
        using (var s = relEntry.Open()) relDoc = XDocument.Load(s);
        string? rid = wbDoc.Descendants(ns + "sheet")
            .FirstOrDefault(s => s.Attribute("name")?.Value == sheetName)?.Attribute(rns + "id")?.Value;
        if (rid is null) return null;
        string? target = relDoc.Descendants(relns + "Relationship")
            .FirstOrDefault(r => r.Attribute("Id")?.Value == rid)?.Attribute("Target")?.Value;
        if (target is null) return null;
        target = target.Replace("\\", "/");
        if (target.StartsWith("/")) return target.TrimStart('/');
        return "xl/" + target;
    }
}
