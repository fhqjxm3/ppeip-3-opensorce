using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClosedXML.Excel;

namespace ppiep.Core;

public enum TableCellValuePolicy { Display, CachedValue, FormulaText }

public enum TableMergePolicy { PreserveMerge, FlattenLedger }

public sealed record TableCellValue(
    int Row, int Col, string DisplayText, bool HasFormula, string? FormulaText,
    string? CachedValue, string TypeName, bool IsMerged,
    int MergeTopRow, int MergeBottomRow, int MergeLeftCol, int MergeRightCol);

public sealed record TableSnapshot(string Id, int NumRows, int NumColumns, IReadOnlyList<TableCellValue> Cells);

public sealed record Table2ExcelRequest(
    TableSnapshot Snapshot, TableCellValuePolicy ValuePolicy, TableMergePolicy MergePolicy,
    TextTargetMode TargetMode, string? ExistingSheet, int ExistingStartRow,
    string SourceRevision, string TargetPath, TargetConflictPolicy? ConflictPolicy);

public sealed record TableLossEntry(int Row, int Col, string Kind, string Detail);

public sealed record Table2ExcelResult(
    IReadOnlyList<TableLossEntry> Losses, IReadOnlyList<string> Errors,
    string TargetPath, string Receipt);

public static class Table2ExcelEngine
{
        public static Table2ExcelResult Run(Table2ExcelRequest req)
    {
        var errors = new List<string>();
        var losses = new List<TableLossEntry>();
        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("STALE: source revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.TargetPath)) errors.Add("UNKNOWN_EFFECT: 대상 경로 명시 필수.");
        if (req.Snapshot.Cells.Count == 0) errors.Add("UNKNOWN_EFFECT: 테이블 셀 0건.");
        if (req.TargetMode == TextTargetMode.ExistingRange &&
            (string.IsNullOrWhiteSpace(req.ExistingSheet) || req.ExistingStartRow < 1))
            errors.Add("STALE: 기존 범위는 시트명·시작 행 명시 필수.");
        if (errors.Count > 0)
            return new Table2ExcelResult(losses, errors, "", "");
        var values = new Dictionary<(int Row, int Col), string>();
        var mergeRanges = new HashSet<(int Top, int Left, int Bottom, int Right)>();
        foreach (var c in req.Snapshot.Cells)
        {
            bool covered = c.IsMerged && (c.Row != c.MergeTopRow || c.Col != c.MergeLeftCol);
            bool usesDisplay = req.ValuePolicy == TableCellValuePolicy.Display
                || (req.ValuePolicy == TableCellValuePolicy.FormulaText && !c.HasFormula);
            if (covered)
            {
                if (req.MergePolicy == TableMergePolicy.FlattenLedger)
                    losses.Add(new TableLossEntry(c.Row, c.Col, "MERGE_FLATTENED", $"병합({c.MergeTopRow},{c.MergeLeftCol})~({c.MergeBottomRow},{c.MergeRightCol}) 평탄화 — 좌상단만 값"));
            }
            else
            {
                string? chosen = req.ValuePolicy switch
                {
                    TableCellValuePolicy.Display => c.DisplayText,
                    TableCellValuePolicy.CachedValue => c.CachedValue ?? (c.DisplayText.Length == 0 && !c.HasFormula ? "" : null),
                    TableCellValuePolicy.FormulaText => c.HasFormula ? c.FormulaText : c.DisplayText,
                    _ => null,
                };
                if (chosen == null)
                    errors.Add($"UNSUPPORTED: 셀({c.Row},{c.Col}) 정책 필드 '{req.ValuePolicy}' 부재 — 추론 대체 금지·거절.");
                else if (chosen.Length > 0)
                    values[(c.Row, c.Col)] = chosen;
                if (c.IsMerged && req.MergePolicy == TableMergePolicy.PreserveMerge)
                    mergeRanges.Add((c.MergeTopRow, c.MergeLeftCol, c.MergeBottomRow, c.MergeRightCol));
            }
            if (c.HasFormula)
                losses.Add(new TableLossEntry(c.Row, c.Col, "FORMULA_NOT_EXECUTED", $"수식 원문='{c.FormulaText}' — 자동 실행 금지, 문자열 보존"));
            if ((covered || !usesDisplay) && c.DisplayText.Length > 0)
                losses.Add(new TableLossEntry(c.Row, c.Col, "DISPLAY_NOT_CHOSEN", $"표시값='{c.DisplayText}'"));
            if ((covered || req.ValuePolicy != TableCellValuePolicy.CachedValue) && c.CachedValue != null)
                losses.Add(new TableLossEntry(c.Row, c.Col, "CACHE_NOT_CHOSEN", $"캐시='{c.CachedValue}'"));
            if ((covered || req.ValuePolicy != TableCellValuePolicy.FormulaText) && c.HasFormula)
                losses.Add(new TableLossEntry(c.Row, c.Col, "FORMULA_NOT_CHOSEN", $"수식='{c.FormulaText}'"));
        }
        if (errors.Count > 0)
            return new Table2ExcelResult(losses, errors, "", "");

        string target = req.TargetPath;
        bool existingRange = req.TargetMode == TextTargetMode.ExistingRange;
        bool targetExisted = File.Exists(target);
        if (!existingRange && targetExisted)
        {
            if (req.ConflictPolicy == null)
            {
                errors.Add("STALE: 기존 대상 존재 — SeparateName/Replace 명시 선택 필수(자동 overwrite 금지).");
                return new Table2ExcelResult(losses, errors, "", "");
            }
            if (req.ConflictPolicy == TargetConflictPolicy.SeparateName)
            {
                string dir = Path.GetDirectoryName(target) ?? ".";
                string name = Path.GetFileNameWithoutExtension(target);
                int n = 1;
                do { target = Path.Combine(dir, $"{name}-{n}.xlsx"); n++; } while (File.Exists(target));
            }
        }
        if (existingRange && !targetExisted)
        {
            errors.Add("STALE: 기존 범위 대상 워크북 부재.");
            return new Table2ExcelResult(losses, errors, "", "");
        }
        int baseRow = existingRange ? req.ExistingStartRow : 1;
        string sheetName = existingRange ? req.ExistingSheet! : "Table2Excel";
        string staging = target + ".staging-" + Guid.NewGuid().ToString("N") + ".xlsx";
        bool replaceTarget = existingRange || (targetExisted && req.ConflictPolicy == TargetConflictPolicy.Replace);
        try
        {
            string? originalHash = null;
            if (existingRange)
            {
                File.Copy(target, staging);
                originalHash = WorkbookHash(staging);
            }

            using (var workbook = existingRange ? new XLWorkbook(staging) : new XLWorkbook())
            {
                if (existingRange && !workbook.TryGetWorksheet(sheetName, out _))
                {
                    errors.Add($"STALE: 시트 '{sheetName}' 부재.");
                    return new Table2ExcelResult(losses, errors, "", "");
                }

                var sheet = existingRange ? workbook.Worksheet(sheetName) : workbook.AddWorksheet(sheetName);
                if (existingRange)
                {
                    var destination = sheet.Range(baseRow, 1, baseRow + req.Snapshot.NumRows - 1, req.Snapshot.NumColumns);
                    if (destination.CellsUsed(XLCellsUsedOptions.Contents).Any() || sheet.MergedRanges.Any(range => range.Intersects(destination)))
                    {
                        errors.Add("STALE: 대상 범위에 기존 값·수식 또는 병합이 있습니다. 빈 범위를 지정하세요.");
                        return new Table2ExcelResult(losses, errors, "", "");
                    }
                }

                foreach (var entry in values)
                    sheet.Cell(baseRow + entry.Key.Row, entry.Key.Col + 1).SetValue(entry.Value);
                foreach (var (top, left, bottom, right) in mergeRanges)
                    sheet.Range(baseRow + top, left + 1, baseRow + bottom, right + 1).Merge();

                if (existingRange)
                    workbook.Save();
                else
                {
                    AddLossLedger(workbook, req, losses);
                    ExcelTableDefaults.ApplyCenterAlignment(workbook);
                    workbook.SaveAs(staging);
                }
            }

            using (var workbook = new XLWorkbook(staging))
            {
                var sheet = workbook.Worksheet(sheetName);
                foreach (var entry in values)
                {
                    var cell = entry.Key;
                    var exportedCell = sheet.Cell(baseRow + cell.Row, cell.Col + 1);
                    if (exportedCell.HasFormula || exportedCell.GetString() != entry.Value)
                    {
                        errors.Add($"UNKNOWN_EFFECT: 재읽기 대조 실패 — 셀({cell.Row},{cell.Col}).");
                        return new Table2ExcelResult(losses, errors, "", "");
                    }
                }

                foreach (var (top, left, bottom, right) in mergeRanges)
                {
                    if (!sheet.MergedRanges.Any(range =>
                        range.FirstRow().RowNumber() == baseRow + top &&
                        range.LastRow().RowNumber() == baseRow + bottom &&
                        range.FirstColumn().ColumnNumber() == left + 1 &&
                        range.LastColumn().ColumnNumber() == right + 1))
                    {
                        errors.Add($"UNKNOWN_EFFECT: 병합 범위 재읽기 대조 실패 — 셀({top},{left}).");
                        return new Table2ExcelResult(losses, errors, "", "");
                    }
                }
            }

            if (originalHash != null && WorkbookHash(target) != originalHash)
            {
                errors.Add("STALE: 검증 중 기존 통합문서가 변경되었습니다. 다시 선택하세요.");
                return new Table2ExcelResult(losses, errors, "", "");
            }

            string hash = WorkbookHash(staging);
            if (replaceTarget)
                File.Replace(staging, target, null);
            else
                File.Move(staging, target);
            string receipt = $"EXPORT|cells={values.Count}|policy={req.ValuePolicy}|merge={req.MergePolicy}|손실원장={losses.Count}|수식자동실행금지|4분리보존|CAD불변|sha256={hash.Substring(0, 16)}";
            return new Table2ExcelResult(losses, errors, target, receipt);
        }
        finally
        {
            if (File.Exists(staging)) File.Delete(staging);
        }
    }

    internal static string WorkbookHash(string path)
    {
        using var file = File.OpenRead(path);
        using var sha = System.Security.Cryptography.SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
    }

    private static void AddLossLedger(XLWorkbook wb, Table2ExcelRequest req, IReadOnlyList<TableLossEntry> losses)
    {
        var led = wb.AddWorksheet("손실원장");
        led.Cell(1, 1).Value = "Row"; led.Cell(1, 2).Value = "Col";
        led.Cell(1, 3).Value = "Kind"; led.Cell(1, 4).Value = "Detail";
        led.Cell(1, 5).Value = "Display"; led.Cell(1, 6).Value = "Formula";
        led.Cell(1, 7).Value = "Cache"; led.Cell(1, 8).Value = "Type"; led.Cell(1, 9).Value = "Merged";
        int lr = 2;
        foreach (var e in losses)
        {
            led.Cell(lr, 1).Value = e.Row; led.Cell(lr, 2).Value = e.Col;
            led.Cell(lr, 3).SetValue(e.Kind); led.Cell(lr, 4).SetValue(e.Detail);
            lr++;
        }
        foreach (var c in req.Snapshot.Cells)
        {
            led.Cell(lr, 1).Value = c.Row; led.Cell(lr, 2).Value = c.Col;
            led.Cell(lr, 3).SetValue("SNAPSHOT");
            led.Cell(lr, 5).SetValue(c.DisplayText);
            led.Cell(lr, 6).SetValue(c.HasFormula ? (c.FormulaText ?? "") : "");
            led.Cell(lr, 7).SetValue(c.CachedValue ?? "");
            led.Cell(lr, 8).SetValue(c.TypeName);
            led.Cell(lr, 9).SetValue(c.IsMerged ? $"({c.MergeTopRow},{c.MergeLeftCol})~({c.MergeBottomRow},{c.MergeRightCol})" : "");
            lr++;
        }
    }
}