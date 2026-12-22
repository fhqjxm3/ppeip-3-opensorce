using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ClosedXML.Excel;

namespace ppiep.Core;

public enum TableSourceMode { TextGrid, PointList }

public enum MultiCandidatePolicy { PreserveAll, Reject }

public sealed record CadTextItem(string Id, double X, double Y, string? RawText);

public sealed record TextGridParams(
    double ThetaDegrees, double OriginX, double OriginY,
    double RowTolerance, double ColTolerance,
    IReadOnlyList<int>? UserColumnOrder, bool Transpose);

public sealed record CadTableRequest(
    IReadOnlyList<CadTextItem> Items, TableSourceMode Mode, TextGridParams? Grid,
    MultiCandidatePolicy? MultiPolicy, string MultiSeparator,
    TextTargetMode TargetMode, string? ExistingSheet, int ExistingStartRow,
    string SourceRevision, string TargetPath, TargetConflictPolicy? ConflictPolicy);

public sealed record TableCell(int Row, int Col, IReadOnlyList<string> CandidateIds, string Value, bool IsEmpty, bool MissingSource);

public sealed record CadTableResult(
    IReadOnlyList<TableCell> Cells, int RowCount, int ColCount,
    IReadOnlyList<string> Errors, string TargetPath, string Receipt);

public static class CadTable2ExcelEngine
{
        private static List<List<int>> ClusterAxis(double[] values, double tol, string axisName, List<string> errors)
    {
        var order = Enumerable.Range(0, values.Length).OrderBy(i => values[i]).ToList();
        var groups = new List<List<int>>();
        var current = new List<int> { order[0] };
        double min = values[order[0]];
        for (int k = 1; k < order.Count; k++)
        {
            int idx = order[k];
            if (values[idx] - min <= tol) current.Add(idx);
            else { groups.Add(current); current = new List<int> { idx }; min = values[idx]; }
        }
        groups.Add(current);
        for (int g = 0; g + 1 < groups.Count; g++)
        {
            double lastOfPrev = values[groups[g][groups[g].Count - 1]];
            double nextMax = values[groups[g + 1][groups[g + 1].Count - 1]];
            if (nextMax - lastOfPrev <= tol)
                errors.Add($"AMBIGUOUS_CLUSTER: {axisName} 축 경계 원소({lastOfPrev.ToString("R", CultureInfo.InvariantCulture)})가 인접 군집에도 적합 — 여러 유효 배정, 임의 분할 금지·전체 거절.");
        }
        return groups;
    }

    private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        public static CadTableResult Run(CadTableRequest req)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("STALE: source revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.TargetPath)) errors.Add("UNKNOWN_EFFECT: 대상 경로 명시 필수.");
        if (req.Items.Count == 0) errors.Add("UNKNOWN_EFFECT: 선택 TEXT 0건.");
        if (req.Items.Any(item => !Finite(item.X) || !Finite(item.Y)))
            errors.Add("CAD 문자의 좌표를 확인하세요.");
        if (req.Mode == TableSourceMode.TextGrid)
        {
            if (req.Grid == null) errors.Add("UNSUPPORTED: TEXT_GRID 파라미터(θ·origin·tol) 명시 필수.");
            else
            {
                if (!(req.Grid.RowTolerance > 0) || !Finite(req.Grid.RowTolerance) ||
                    !(req.Grid.ColTolerance > 0) || !Finite(req.Grid.ColTolerance) ||
                    !Finite(req.Grid.ThetaDegrees) || !Finite(req.Grid.OriginX) || !Finite(req.Grid.OriginY))
                    errors.Add("회전각, 원점과 0보다 큰 행·열 공차를 입력하세요.");
                if (req.MultiPolicy == null) errors.Add("UNSUPPORTED: 다중 후보 정책(PreserveAll/Reject) 명시 필수.");
                if (req.MultiPolicy == MultiCandidatePolicy.PreserveAll && string.IsNullOrEmpty(req.MultiSeparator))
                    errors.Add("UNSUPPORTED: PreserveAll은 구분자 명시 필수.");
            }
        }
        if (req.TargetMode == TextTargetMode.ExistingRange &&
            (string.IsNullOrWhiteSpace(req.ExistingSheet) || req.ExistingStartRow < 1))
            errors.Add("STALE: 기존 범위는 시트명·시작 행 명시 필수.");
        if (errors.Count > 0)
            return new CadTableResult(Array.Empty<TableCell>(), 0, 0, errors, "", "");

        var cells = new List<TableCell>();
        int rowCount, colCount;
        if (req.Mode == TableSourceMode.PointList)
        {
            rowCount = req.Items.Count; colCount = 4;
            for (int i = 0; i < req.Items.Count; i++)
            {
                var it = req.Items[i];
                bool missing = string.IsNullOrEmpty(it.RawText);
                cells.Add(new TableCell(i + 2, 4, new[] { it.Id }, it.RawText ?? "", false, missing));
            }
        }
        else
        {
            var g = req.Grid!;
            double theta = g.ThetaDegrees * Math.PI / 180.0;
            double cos = Math.Cos(theta), sin = Math.Sin(theta);
            var xl = new double[req.Items.Count];
            var yl = new double[req.Items.Count];
            for (int i = 0; i < req.Items.Count; i++)
            {
                double dx = req.Items[i].X - g.OriginX, dy = req.Items[i].Y - g.OriginY;
                xl[i] = cos * dx + sin * dy;
                yl[i] = -sin * dx + cos * dy;
            }
            var rowGroups = ClusterAxis(yl, g.RowTolerance, "y(행)", errors);
            var colGroups = ClusterAxis(xl, g.ColTolerance, "x(열)", errors);
            if (errors.Count > 0)
                return new CadTableResult(Array.Empty<TableCell>(), 0, 0, errors, "", "");
            rowGroups = rowGroups.OrderByDescending(gr => gr.Average(i => yl[i])).ToList();
            if (g.UserColumnOrder != null)
            {
                var perm = g.UserColumnOrder;
                if (perm.Count != colGroups.Count || perm.OrderBy(v => v).SequenceEqual(Enumerable.Range(0, colGroups.Count)) == false)
                {
                    errors.Add("UNSUPPORTED: 사용자 열 순열은 0..열수-1의 순열이어야 합니다.");
                    return new CadTableResult(Array.Empty<TableCell>(), 0, 0, errors, "", "");
                }
                colGroups = perm.Select(ci => colGroups[ci]).ToList();
            }
            rowCount = rowGroups.Count; colCount = colGroups.Count;
            var grid = new List<string>[rowCount, colCount];
            var ids = new List<string>[rowCount, colCount];
            var missing = new bool[rowCount, colCount];
            for (int r = 0; r < rowCount; r++)
                for (int c = 0; c < colCount; c++)
                { grid[r, c] = new List<string>(); ids[r, c] = new List<string>(); }
            for (int i = 0; i < req.Items.Count; i++)
            {
                int r = rowGroups.FindIndex(gr => gr.Contains(i));
                int c = colGroups.FindIndex(gr => gr.Contains(i));
                ids[r, c].Add(req.Items[i].Id);
                if (string.IsNullOrEmpty(req.Items[i].RawText)) missing[r, c] = true;
                else grid[r, c].Add(req.Items[i].RawText!);
            }
            for (int r = 0; r < rowCount; r++)
                for (int c = 0; c < colCount; c++)
                {
                    int outR = r + 1, outC = c + 1;
                    if (g.Transpose) { outR = c + 1; outC = r + 1; }
                    bool empty = ids[r, c].Count == 0;
                    if (ids[r, c].Count > 1 && req.MultiPolicy == MultiCandidatePolicy.Reject)
                    {
                        errors.Add($"UNSUPPORTED: 셀({r + 1},{c + 1}) 다중 후보 {ids[r, c].Count}건 — Reject 정책 거절.");
                        continue;
                    }
                    string value = grid[r, c].Count == 0 ? "" : string.Join(req.MultiSeparator, grid[r, c]);
                    cells.Add(new TableCell(outR, outC, ids[r, c], value, empty, missing[r, c]));
                }
            if (g.Transpose) { int t = rowCount; rowCount = colCount; colCount = t; }
            if (errors.Count > 0)
                return new CadTableResult(cells, rowCount, colCount, errors, "", "");
        }

        string target = req.TargetPath;
        bool existing = req.TargetMode == TextTargetMode.ExistingRange;
        bool targetExisted = File.Exists(target);
        if (!existing && targetExisted)
        {
            if (req.ConflictPolicy == null)
            {
                errors.Add("STALE: 기존 대상 존재 — SeparateName/Replace 명시 선택 필수(자동 overwrite 금지).");
                return new CadTableResult(cells, rowCount, colCount, errors, "", "");
            }
            if (req.ConflictPolicy == TargetConflictPolicy.SeparateName)
            {
                string dir = Path.GetDirectoryName(target) ?? ".";
                string name = Path.GetFileNameWithoutExtension(target);
                int n = 1;
                do { target = Path.Combine(dir, $"{name}-{n}.xlsx"); n++; } while (File.Exists(target));
            }
        }
        if (existing && !targetExisted)
        {
            errors.Add("STALE: 기존 범위 대상 워크북 부재.");
            return new CadTableResult(cells, rowCount, colCount, errors, "", "");
        }
        int baseRow = existing ? req.ExistingStartRow : 1;
        bool pointList = req.Mode == TableSourceMode.PointList;
        int totalRows = pointList ? rowCount + 1 : rowCount;
        if ((long)baseRow + totalRows - 1 > XLHelper.MaxRowNumber || colCount > XLHelper.MaxColumnNumber)
        {
            errors.Add("Excel 시트의 최대 행 또는 열을 초과했습니다.");
            return new CadTableResult(cells, rowCount, colCount, errors, "", "");
        }

        var values = new List<(int Row, int Col, XLCellValue Value)>();
        if (pointList)
        {
            values.AddRange(new (int, int, XLCellValue)[]
            {
                (1, 1, "Occurrence"), (1, 2, "X"), (1, 3, "Y"), (1, 4, "Text"),
            });
            for (int i = 0; i < req.Items.Count; i++)
            {
                values.Add((i + 2, 1, i));
                values.Add((i + 2, 2, req.Items[i].X));
                values.Add((i + 2, 3, req.Items[i].Y));
            }
        }
        values.AddRange(cells.Where(cell => !cell.IsEmpty && cell.Value.Length > 0)
            .Select(cell => (cell.Row, cell.Col, (XLCellValue)cell.Value)));

        string sheetName = existing ? req.ExistingSheet! : "CadTable";
        bool replace = existing || (targetExisted && req.ConflictPolicy == TargetConflictPolicy.Replace);
        string staging = target + ".staging-" + Guid.NewGuid().ToString("N") + ".xlsx";
        try
        {
            string? originalHash = null;
            if (existing)
            {
                File.Copy(target, staging);
                originalHash = Table2ExcelEngine.WorkbookHash(staging);
            }

            using (var workbook = existing ? new XLWorkbook(staging) : new XLWorkbook())
            {
                if (existing && !workbook.TryGetWorksheet(sheetName, out _))
                {
                    errors.Add($"STALE: 시트 '{sheetName}' 부재.");
                    return new CadTableResult(cells, rowCount, colCount, errors, "", "");
                }
                var sheet = existing ? workbook.Worksheet(sheetName) : workbook.AddWorksheet(sheetName);
                if (existing)
                {
                    var range = sheet.Range(baseRow, 1, baseRow + totalRows - 1, colCount);
                    if (range.CellsUsed(XLCellsUsedOptions.Contents).Any() || sheet.MergedRanges.Any(merge => merge.Intersects(range)))
                    {
                        errors.Add("STALE: 대상 범위에 기존 값·수식 또는 병합이 있습니다. 빈 범위를 지정하세요.");
                        return new CadTableResult(cells, rowCount, colCount, errors, "", "");
                    }
                }
                foreach (var value in values)
                    sheet.Cell(baseRow + value.Row - 1, value.Col).Value = value.Value;
                if (existing)
                    workbook.Save();
                else
                {
                    AddMapping(workbook, cells, req);
                    ExcelTableDefaults.ApplyCenterAlignment(workbook);
                    workbook.SaveAs(staging);
                }
            }

            using (var workbook = new XLWorkbook(staging))
            {
                var sheet = workbook.Worksheet(sheetName);
                foreach (var value in values)
                {
                    var cell = sheet.Cell(baseRow + value.Row - 1, value.Col);
                    if (cell.HasFormula || !SameWorkbookValue(cell.Value, value.Value))
                    {
                        errors.Add($"UNKNOWN_EFFECT: 재읽기 대조 실패 — 셀({value.Row},{value.Col}).");
                        return new CadTableResult(cells, rowCount, colCount, errors, "", "");
                    }
                }
            }

            if (originalHash != null && Table2ExcelEngine.WorkbookHash(target) != originalHash)
            {
                errors.Add("STALE: 검증 중 기존 통합문서가 변경되었습니다. 다시 선택하세요.");
                return new CadTableResult(cells, rowCount, colCount, errors, "", "");
            }
            string hash = Table2ExcelEngine.WorkbookHash(staging);
            if (replace) File.Replace(staging, target, null);
            else File.Move(staging, target);
            int emptyCount = cells.Count(cell => cell.IsEmpty), missCount = cells.Count(cell => cell.MissingSource);
            string receipt = $"EXPORT|mode={req.Mode}|cells={cells.Count}|empty={emptyCount}|missingSource={missCount}|다중후보보존|수식승격금지|대응표|CAD불변|sha256={hash.Substring(0, 16)}";
            return new CadTableResult(cells, rowCount, colCount, errors, target, receipt);
        }
        finally
        {
            if (File.Exists(staging)) File.Delete(staging);
        }
    }

    private static bool SameWorkbookValue(XLCellValue actual, XLCellValue expected)
    {
        if (actual.Equals(expected)) return true;
        if (!actual.IsNumber || !expected.IsNumber) return false;
        double a = actual.GetNumber();
        double b = expected.GetNumber();
        return Math.Abs(a - b) <= Math.Max(Math.Abs(a), Math.Abs(b)) * 1e-14;
    }

    private static void AddMapping(XLWorkbook wb, IReadOnlyList<TableCell> cells, CadTableRequest req)
    {
        var map = wb.AddWorksheet("대응표");
        map.Cell(1, 1).Value = "Row"; map.Cell(1, 2).Value = "Col";
        map.Cell(1, 3).Value = "CandidateIds"; map.Cell(1, 4).Value = "Empty"; map.Cell(1, 5).Value = "MissingSource";
        int mr = 2;
        foreach (var c in cells)
        {
            map.Cell(mr, 1).Value = c.Row;
            map.Cell(mr, 2).Value = c.Col;
            map.Cell(mr, 3).SetValue(string.Join(",", c.CandidateIds));
            map.Cell(mr, 4).Value = c.IsEmpty ? "EMPTY_CELL" : "";
            map.Cell(mr, 5).Value = c.MissingSource ? "MISSING_SOURCE" : "";
            mr++;
        }
    }
}