using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ClosedXML.Excel;

namespace ppiep.Core;

public enum BlockExportDirection { RowPerOccurrence, ColumnPerOccurrence }

public enum BlockValueMode { String, Typed }

public sealed record BlockAttribute(string Tag, string RawValue, bool Invisible);

public sealed record BlockOccurrence(string Id, string BlockName, double X, double Y, IReadOnlyList<BlockAttribute> Attributes);

public sealed record Block2ExcelRequest(
    IReadOnlyList<BlockOccurrence> Occurrences, BlockExportDirection Direction,
    BlockValueMode ValueMode, IReadOnlyDictionary<string, string>? TagTypeMap,
    bool? IncludeInvisible, TextTargetMode TargetMode, string? ExistingSheet, int ExistingStartRow,
    string SourceRevision, string TargetPath, TargetConflictPolicy? ConflictPolicy);

public sealed record BlockCell(int Row, int Col, string Value, bool MissingAttr);

public sealed record Block2ExcelResult(
    IReadOnlyList<BlockCell> Cells, IReadOnlyList<string> Errors,
    string TargetPath, string Receipt);

public static class Block2ExcelEngine
{
        public static Block2ExcelResult Run(Block2ExcelRequest req)
    {
        req = req with { Occurrences = req.Occurrences ?? Array.Empty<BlockOccurrence>() };
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("STALE: source revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.TargetPath)) errors.Add("UNKNOWN_EFFECT: 대상 경로 명시 필수.");
        if (req.Occurrences.Count == 0) errors.Add("UNKNOWN_EFFECT: 선택 블록 0건.");
        if (req.IncludeInvisible == null) errors.Add("UNSUPPORTED: IncludeInvisible 명시 필수(기본값 금지).");
        if (req.ValueMode == BlockValueMode.Typed)
        {
            if (req.TagTypeMap == null || req.TagTypeMap.Count == 0)
                errors.Add("UNSUPPORTED: Typed는 태그별 타입 맵(string/number/bool) 명시 필수.");
            else
            {
                foreach (var kv in req.TagTypeMap)
                    if (kv.Value != "string" && kv.Value != "number" && kv.Value != "bool")
                        errors.Add($"UNSUPPORTED: 태그 '{kv.Key}' 타입 '{kv.Value}' 미지원(string/number/bool만).");
                var allTags = req.Occurrences.SelectMany(o => o.Attributes)
                    .Where(a => req.IncludeInvisible == true || !a.Invisible)
                    .Select(a => a.Tag).Distinct().ToList();
                foreach (var tag in allTags)
                    if (!req.TagTypeMap.ContainsKey(tag))
                        errors.Add($"UNSUPPORTED: 태그 '{tag}' 타입 미선언 — 추론 금지·거절.");
            }
        }
        if (req.TargetMode == TextTargetMode.ExistingRange &&
            (string.IsNullOrWhiteSpace(req.ExistingSheet) || req.ExistingStartRow < 1))
            errors.Add("STALE: 기존 범위는 시트명·시작 행 명시 필수.");
        if (errors.Count > 0)
            return new Block2ExcelResult(Array.Empty<BlockCell>(), errors, "", "");

        bool inclInvis = req.IncludeInvisible == true;
        var tags = new List<string>();
        foreach (var o in req.Occurrences)
            foreach (var a in o.Attributes)
                if ((inclInvis || !a.Invisible) && !tags.Contains(a.Tag)) tags.Add(a.Tag);
        var fields = new List<string> { "BlockName", "X", "Y" };
        fields.AddRange(tags);
        var converted = new Dictionary<(string occ, string tag), object>();
        if (req.ValueMode == BlockValueMode.Typed)
        {
            foreach (var o in req.Occurrences)
                foreach (var a in o.Attributes)
                {
                    if (!inclInvis && a.Invisible) continue;
                    string type = req.TagTypeMap![a.Tag];
                    if (type == "number")
                    {
                        if (!double.TryParse(a.RawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
                        { errors.Add($"UNSUPPORTED: {o.Id}/{a.Tag} number 변환 실패('{a.RawValue}') — 전체 거절."); continue; }
                        converted[(o.Id, a.Tag)] = num;
                    }
                    else if (type == "bool")
                    {
                        if (!bool.TryParse(a.RawValue, out bool b))
                        { errors.Add($"UNSUPPORTED: {o.Id}/{a.Tag} bool 변환 실패('{a.RawValue}') — 전체 거절."); continue; }
                        converted[(o.Id, a.Tag)] = b;
                    }
                    else converted[(o.Id, a.Tag)] = a.RawValue;
                }
            if (errors.Count > 0)
                return new Block2ExcelResult(Array.Empty<BlockCell>(), errors, "", "");
        }

        var cells = new List<BlockCell>();
        bool rowMode = req.Direction == BlockExportDirection.RowPerOccurrence;
        for (int f = 0; f < fields.Count; f++)
            cells.Add(rowMode ? new BlockCell(1, f + 1, fields[f], false) : new BlockCell(f + 1, 1, fields[f], false));
        for (int i = 0; i < req.Occurrences.Count; i++)
        {
            var o = req.Occurrences[i];
            var byTag = o.Attributes.Where(a => inclInvis || !a.Invisible).ToDictionary(a => a.Tag, a => a);
            for (int f = 0; f < fields.Count; f++)
            {
                int rr = rowMode ? i + 2 : f + 1;
                int cc = rowMode ? f + 1 : i + 2;
                string field = fields[f];
                if (field == "BlockName") { cells.Add(new BlockCell(rr, cc, o.BlockName, false)); continue; }
                if (field == "X") { cells.Add(new BlockCell(rr, cc, o.X.ToString("R", CultureInfo.InvariantCulture), false)); continue; }
                if (field == "Y") { cells.Add(new BlockCell(rr, cc, o.Y.ToString("R", CultureInfo.InvariantCulture), false)); continue; }
                if (!byTag.TryGetValue(field, out var attr))
                { cells.Add(new BlockCell(rr, cc, "", true)); continue; }
                if (req.ValueMode == BlockValueMode.Typed)
                {
                    object v = converted[(o.Id, field)];
                    cells.Add(new BlockCell(rr, cc, v is double d ? d.ToString("R", CultureInfo.InvariantCulture) : v is bool bb ? (bb ? "TRUE" : "FALSE") : (string)v, false));
                }
                else cells.Add(new BlockCell(rr, cc, attr.RawValue, false));
            }
        }

        string target = req.TargetPath;
        if (req.TargetMode == TextTargetMode.NewWorkbook && File.Exists(target))
        {
            if (req.ConflictPolicy == null)
            {
                errors.Add("STALE: 기존 대상 존재 — SeparateName/Replace 명시 선택 필수(자동 overwrite 금지).");
                return new Block2ExcelResult(cells, errors, "", "");
            }
            if (req.ConflictPolicy == TargetConflictPolicy.SeparateName)
            {
                string dir = Path.GetDirectoryName(target) ?? ".";
                string name = Path.GetFileNameWithoutExtension(target);
                int n = 1;
                do { target = Path.Combine(dir, $"{name}-{n}.xlsx"); n++; } while (File.Exists(target));
            }
        }
        if (req.TargetMode == TextTargetMode.ExistingRange && !File.Exists(target))
        {
            errors.Add("STALE: 기존 범위 대상 워크북 부재.");
            return new Block2ExcelResult(cells, errors, "", "");
        }
        int baseRow = req.TargetMode == TextTargetMode.ExistingRange ? req.ExistingStartRow : 1;
        int baseCol = req.TargetMode == TextTargetMode.ExistingRange ? 1 : 1;
        string staging = target + ".staging-" + Guid.NewGuid().ToString("N") + ".xlsx";
        if (req.TargetMode == TextTargetMode.NewWorkbook)
        {
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet("Block2Excel");
            foreach (var c in cells) WriteCell(ws, c, req);
            AddMapping(wb, req);
            ExcelTableDefaults.ApplyCenterAlignment(wb);
            wb.SaveAs(staging);
        }
        else
        {
            File.Copy(target, staging);
            string? rangeError = null;
            using (var wb = new XLWorkbook(staging))
            {
                var ws = wb.Worksheets.FirstOrDefault(w => w.Name == req.ExistingSheet);
                if (ws == null) rangeError = $"STALE: 시트 '{req.ExistingSheet}' 부재.";
                else
                {
                    foreach (var c in cells.Where(c => c.Value.Length > 0))
                    {
                        if (!ws.Cell(c.Row + baseRow - 1, c.Col).IsEmpty())
                        { rangeError = $"STALE: 행 {c.Row + baseRow - 1} 열 {c.Col} 기존 값 존재 — 빈 셀만 가능(overwrite 금지)."; break; }
                    }
                    if (rangeError == null)
                    {
                        foreach (var c in cells.Where(c => c.Value.Length > 0))
                            WriteCellAt(ws, c.Row + baseRow - 1, c.Col, c, req);
                        wb.Save();
                    }
                }
            }
            if (rangeError != null)
            {
                File.Delete(staging);
                errors.Add(rangeError);
                return new Block2ExcelResult(cells, errors, "", "");
            }
        }
        bool ok = true;
        using (var wb = new XLWorkbook(staging))
        {
            var ws = req.TargetMode == TextTargetMode.NewWorkbook ? wb.Worksheet("Block2Excel") : wb.Worksheets.First(w => w.Name == req.ExistingSheet);
            foreach (var c in cells.Where(c => c.Value.Length > 0))
            {
                int rr = req.TargetMode == TextTargetMode.NewWorkbook ? c.Row : c.Row + baseRow - 1;
                var xc = ws.Cell(rr, c.Col);
                if (xc.HasFormula) { ok = false; break; }
                if (req.ValueMode == BlockValueMode.String && xc.GetString() != c.Value) { ok = false; break; }
            }
        }
        if (!ok)
        {
            File.Delete(staging);
            errors.Add("UNKNOWN_EFFECT: 재읽기 대조 실패 — staging 폐기, 대상 무변경.");
            return new Block2ExcelResult(cells, errors, "", "");
        }
        if (File.Exists(target)) File.Replace(staging, target, null);
        else File.Move(staging, target);
        string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(target));
        int missing = cells.Count(c => c.MissingAttr);
        string receipt = $"EXPORT|direction={req.Direction}|mode={req.ValueMode}|occurrences={req.Occurrences.Count}|누락속성={missing}|수식승격금지|대응표|역방향부재|CAD불변|sha256={hash.Substring(0, 16)}";
        return new Block2ExcelResult(cells, errors, target, receipt);
    }

    private static void WriteCell(IXLWorksheet ws, BlockCell c, Block2ExcelRequest req) => WriteCellAt(ws, c.Row, c.Col, c, req);

    private static void WriteCellAt(IXLWorksheet ws, int row, int col, BlockCell c, Block2ExcelRequest req)
    {
        if (c.Value.Length == 0) return;
        if (req.ValueMode == BlockValueMode.Typed && double.TryParse(c.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
            && c.Value != "TRUE" && c.Value != "FALSE")
            ws.Cell(row, col).Value = d;
        else if (c.Value == "TRUE" || c.Value == "FALSE")
            ws.Cell(row, col).Value = c.Value == "TRUE";
        else ws.Cell(row, col).SetValue(c.Value);
    }

    private static void AddMapping(XLWorkbook wb, Block2ExcelRequest req)
    {
        var map = wb.AddWorksheet("대응표");
        bool rowMode = req.Direction == BlockExportDirection.RowPerOccurrence;
        map.Cell(1, 1).Value = rowMode ? "Row" : "Col";
        map.Cell(1, 2).Value = "OccurrenceId"; map.Cell(1, 3).Value = "BlockName";
        for (int i = 0; i < req.Occurrences.Count; i++)
        {
            map.Cell(i + 2, 1).Value = i + 2;
            map.Cell(i + 2, 2).SetValue(req.Occurrences[i].Id);
            map.Cell(i + 2, 3).SetValue(req.Occurrences[i].BlockName);
        }
    }
}