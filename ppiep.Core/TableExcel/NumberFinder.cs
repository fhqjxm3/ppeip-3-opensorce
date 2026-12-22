using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ClosedXML.Excel;

namespace ppiep.Core;

public enum LeadingZeroPolicy { Preserve, Normalize }

public enum CasePolicy { Sensitive, Insensitive }

public enum NumberMatchStatus { NoMatch, Unique, Multiple }

public sealed record CellSnapshot(
    string RawValue, string Kind, string WorkbookRevision, string Sheet, string Address);

public sealed record BlockRef(
    string ObjectId, string BlockName, IReadOnlyDictionary<string, string> Attributes);

public sealed record NumberMatch(string ObjectId, string BlockName, string AttributeTag, string AttributeValue);

public sealed record NumberMatchResult(
    NumberMatchStatus Status, IReadOnlyList<NumberMatch> Matches, CellSnapshot Cell);

public static class NumberFinder
{
        public static CellSnapshot ReadCell(byte[] xlsx, string sheet, string address)
    {
        if (string.IsNullOrWhiteSpace(address))
            throw new InvalidOperationException("INVALID_CELL: 셀 주소 필수.");
        using var ms = new MemoryStream(xlsx, writable: false);
        using var wb = new XLWorkbook(ms);
        var ws = wb.Worksheets.FirstOrDefault(w => string.Equals(w.Name, sheet, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("INVALID_CELL: 시트 없음 — " + sheet);
        var cell = ws.Cell(address.Trim());
        if (cell.IsEmpty())
            throw new InvalidOperationException("INVALID_CELL: 빈 셀 — " + address);
        string raw; string kind;
        if (cell.HasFormula)
            throw new InvalidOperationException("INVALID_CELL: 수식 셀은 번호 원문으로 사용 불가(값 셀 필요).");
        if (cell.DataType == XLDataType.Number)
        {
            raw = cell.GetDouble().ToString("R", CultureInfo.InvariantCulture);
            kind = "number";
        }
        else
        {
            raw = cell.Value.ToString();
            kind = "text";
        }
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException("INVALID_CELL: 원문 공백.");
        string revision = XyZoomEngine.ComputeRevision(xlsx, sheet, "A", "A", 1, Math.Max(1, ws.LastRowUsed()?.RowNumber() ?? 1));
        return new CellSnapshot(raw, kind, revision, ws.Name, address.Trim());
    }

        public static NumberMatchResult Find(
        CellSnapshot cell,
        IReadOnlyList<BlockRef> scope,
        IReadOnlyDictionary<string, string> namespaceToTag,
        LeadingZeroPolicy leadingZero,
        CasePolicy casePolicy)
    {
        if (cell == null) throw new ArgumentNullException(nameof(cell));
        if (namespaceToTag.Count == 0)
            throw new ArgumentException("블록 속성 매핑(namespace→tag) 필수.");
        string needle = Normalize(cell.RawValue, leadingZero);
        var matches = new List<NumberMatch>();
        foreach (var block in scope)
        {
            if (!namespaceToTag.TryGetValue(block.BlockName, out var tag)) continue;
            if (!block.Attributes.TryGetValue(tag, out var value)) continue;
            string hay = Normalize(value, leadingZero);
            bool equal = casePolicy == CasePolicy.Insensitive
                ? string.Equals(hay, needle, StringComparison.OrdinalIgnoreCase)
                : string.Equals(hay, needle, StringComparison.Ordinal);
            if (equal) matches.Add(new NumberMatch(block.ObjectId, block.BlockName, tag, value));
        }
        var status = matches.Count == 0 ? NumberMatchStatus.NoMatch
            : matches.Count == 1 ? NumberMatchStatus.Unique : NumberMatchStatus.Multiple;
        return new NumberMatchResult(status, matches, cell);
    }

        public static string NormalizeValue(string value, LeadingZeroPolicy policy)
    {
        if (policy == LeadingZeroPolicy.Preserve) return value;
        string sign = value.StartsWith("-", StringComparison.Ordinal) ? "-" : "";
        string digits = sign.Length > 0 ? value.Substring(1) : value;
        string trimmed = digits.TrimStart('0');
        return sign + (trimmed.Length == 0 ? "0" : trimmed);
    }

    private static string Normalize(string value, LeadingZeroPolicy policy) => NormalizeValue(value, policy);
}