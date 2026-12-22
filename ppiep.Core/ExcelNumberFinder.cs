using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;

namespace ppiep.Core;

public enum KeyComparePolicy { StringExact, NumericEquivalent }

public sealed record ExcelNumberMatch(int Row, string Address, string RawValue);

public sealed record ExcelNumberResult(
    NumberMatchStatus Status, IReadOnlyList<ExcelNumberMatch> Matches,
    string SheetRevision, string NeedleRaw, int TypeMismatchCount);

public static class ExcelNumberFinder
{
        public static ExcelNumberResult Find(
        byte[] xlsx, string sheet, string searchColumn, int firstRow, int lastRow,
        string blockNumberRaw, LeadingZeroPolicy leadingZero, CasePolicy casePolicy,
        KeyComparePolicy comparePolicy = KeyComparePolicy.StringExact)
    {
        if (string.IsNullOrWhiteSpace(blockNumberRaw))
            throw new InvalidOperationException("MISSING_ATTRIBUTE: 블록 번호 원문이 비었습니다.");
        if (string.IsNullOrWhiteSpace(searchColumn) || !System.Text.RegularExpressions.Regex.IsMatch(searchColumn.Trim(), @"^[A-Za-z]{1,3}$"))
            throw new ArgumentException("검색 열은 열 문자(A~XFD)여야 합니다.");
        if (firstRow < 1 || lastRow < firstRow)
            throw new ArgumentException("행 범위 오류(firstRow≥1, lastRow≥firstRow).");
        if (comparePolicy == KeyComparePolicy.NumericEquivalent &&
            !decimal.TryParse(blockNumberRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            throw new InvalidOperationException("KEY_TYPE_MISMATCH: NumericEquivalent 정책에서 키가 숫자가 아닙니다 — " + blockNumberRaw);
        using var ms = new MemoryStream(xlsx, writable: false);
        using var wb = new XLWorkbook(ms);
        var ws = wb.Worksheets.FirstOrDefault(w => string.Equals(w.Name, sheet, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("시트 없음: " + sheet);
        int col = ColumnNumber(searchColumn.Trim().ToUpperInvariant());
        string needle = NumberFinder.NormalizeValue(blockNumberRaw, leadingZero);
        decimal needleNum = 0;
        if (comparePolicy == KeyComparePolicy.NumericEquivalent)
            decimal.TryParse(blockNumberRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out needleNum);
        var matches = new List<ExcelNumberMatch>();
        int typeMismatch = 0;
        var revBuilder = new StringBuilder();
        for (int r = firstRow; r <= lastRow; r++)
        {
            var cell = ws.Cell(r, col);
            string raw = CellRawValue(cell);
            revBuilder.Append(r).Append('=').Append(raw).Append('\n');
            if (raw.Length == 0) continue;
            bool equal;
            if (comparePolicy == KeyComparePolicy.NumericEquivalent)
            {
                if (decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal hayNum))
                    equal = hayNum == needleNum;
                else { equal = false; typeMismatch++; }
            }
            else
            {
                string hay = NumberFinder.NormalizeValue(raw, leadingZero);
                equal = casePolicy == CasePolicy.Insensitive
                    ? string.Equals(hay, needle, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(hay, needle, StringComparison.Ordinal);
            }
            if (equal) matches.Add(new ExcelNumberMatch(r, cell.Address.ToStringRelative(), raw));
        }
        string revision = SwmmSnapshotParser.Sha256Hex(Encoding.UTF8.GetBytes(revBuilder.ToString()));
        var status = matches.Count == 0 ? NumberMatchStatus.NoMatch
            : matches.Count == 1 ? NumberMatchStatus.Unique : NumberMatchStatus.Multiple;
        return new ExcelNumberResult(status, matches, revision, blockNumberRaw, typeMismatch);
    }

        public static string CellRawValue(IXLCell cell)
    {
        if (cell.IsEmpty()) return "";
        if (cell.HasFormula) return cell.FormulaA1;
        if (cell.DataType == XLDataType.Number)
            return cell.GetDouble().ToString("R", CultureInfo.InvariantCulture);
        return cell.Value.ToString();
    }

    private static int ColumnNumber(string letters)
    {
        int n = 0;
        foreach (char c in letters) n = n * 26 + (c - 'A' + 1);
        return n;
    }
}