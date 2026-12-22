using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using ClosedXML.Excel;

namespace ppiep.Core;

public enum CrsPolicy { AssignAndValidate, ExternalTransformedInput }

public enum PaddingPolicy { FixedPadding, ViewPercent }

public enum XyCellKind { Empty, Formula, Number, Text, Other }

public sealed record XyCell(int Row, string Column, XyCellKind Kind, string? Text, double? Number);

public sealed record XyRow(int Row, XyCell X, XyCell Y);

public sealed record XyExcluded(int Row, string Reason);

public sealed record XyExtent(double MinX, double MinY, double MaxX, double MaxY);

public sealed record XyZoomPlan(
    XyExtent Extent,
    int ValidCount,
    int ExcludedCount,
    IReadOnlyList<XyExcluded> Excluded,
    double AppliedPadding,
    bool SinglePoint,
    bool ZeroWidth,
    string SourceCrs,
    string TargetCrs,
    CrsPolicy CrsPolicy,
    string? TransformProvenance,
    string Revision,
    IReadOnlyList<string> LossReport);

public static class XyZoomEngine
{
    private const int MaxRows = 100_000;

        public static string ComputeRevision(byte[] xlsx, string sheet, string xCol, string yCol, int firstRow, int lastRow)
    {
        if (xlsx == null) throw new ArgumentNullException(nameof(xlsx));
        var root = new JsonObject
        {
            ["file_sha256"] = SwmmSnapshotParser.Sha256Hex(xlsx),
            ["sheet"] = sheet,
            ["x_column"] = xCol,
            ["y_column"] = yCol,
            ["first_row"] = firstRow,
            ["last_row"] = lastRow,
        };
        return SwmmSnapshotParser.Sha256Hex(JsonCanonical.Serialize(root));
    }

        public static IReadOnlyList<XyRow> ReadColumns(byte[] xlsx, string sheet, string xCol, string yCol, int firstRow, int lastRow)
    {
        if (xlsx == null) throw new ArgumentNullException(nameof(xlsx));
        if (string.IsNullOrWhiteSpace(sheet)) throw new ArgumentException("시트 이름 필수");
        ValidateColumn(xCol, nameof(xCol));
        ValidateColumn(yCol, nameof(yCol));
        if (firstRow < 1) throw new ArgumentException("첫 행은 1 이상");
        if (lastRow < firstRow) throw new ArgumentException("끝 행이 첫 행보다 작음");
        if (lastRow - firstRow + 1 > MaxRows) throw new ArgumentException($"행 한계 초과({MaxRows})");

        using var stream = new MemoryStream(xlsx);
        using var workbook = new XLWorkbook(stream);
        var ws = workbook.Worksheet(sheet);
        var rows = new List<XyRow>();
        for (int r = firstRow; r <= lastRow; r++)
        {
            rows.Add(new XyRow(r, ReadCell(ws, r, xCol), ReadCell(ws, r, yCol)));
        }
        return rows;
    }

    private static void ValidateColumn(string col, string name)
    {
        if (string.IsNullOrWhiteSpace(col)) throw new ArgumentException("열 문자 필수", name);
        string c = col.Trim().ToUpperInvariant();
        if (c.Length < 1 || c.Length > 3) throw new ArgumentException("열 문자 형식 오류: " + col, name);
        foreach (char ch in c)
            if (ch < 'A' || ch > 'Z') throw new ArgumentException("열 문자 형식 오류: " + col, name);
        int index = 0;
        foreach (char ch in c) index = index * 26 + (ch - 'A' + 1);
        if (index > 16384) throw new ArgumentException("열 범위 초과(XFD): " + col, name);
    }

    private static XyCell ReadCell(IXLWorksheet ws, int row, string col)
    {
        var cell = ws.Cell(row, col.Trim().ToUpperInvariant());
        if (cell.HasFormula) return new XyCell(row, col, XyCellKind.Formula, cell.FormulaA1, null);
        if (cell.IsEmpty()) return new XyCell(row, col, XyCellKind.Empty, null, null);
        if (cell.DataType == XLDataType.Number)
        {
            double v = cell.GetDouble();
            return new XyCell(row, col, XyCellKind.Number, v.ToString("R", CultureInfo.InvariantCulture), v);
        }
        if (cell.DataType == XLDataType.Text)
            return new XyCell(row, col, XyCellKind.Text, cell.GetString(), null);
        return new XyCell(row, col, XyCellKind.Other, cell.GetString(), null);
    }

        public static XyZoomPlan Plan(
        IReadOnlyList<XyRow> rows,
        string sourceCrs,
        string targetCrs,
        CrsPolicy crsPolicy,
        string? transformProvenance,
        PaddingPolicy paddingPolicy,
        double paddingValue,
        double viewWidth,
        string revision)
    {
        if (rows == null) throw new ArgumentNullException(nameof(rows));
        if (string.IsNullOrWhiteSpace(sourceCrs)) throw new ArgumentException("UNKNOWN_CRS: source CRS 선언 필수");
        if (string.IsNullOrWhiteSpace(targetCrs)) throw new ArgumentException("UNKNOWN_CRS: target CRS 선언 필수");
        if (string.IsNullOrWhiteSpace(revision)) throw new ArgumentException("revision 필수");
        if (crsPolicy == CrsPolicy.AssignAndValidate)
        {
            if (!string.Equals(sourceCrs, targetCrs, StringComparison.Ordinal))
                throw new ArgumentException("UNKNOWN_CRS: ASSIGN_AND_VALIDATE는 source==target 선언 필수(임의 변환 금지)");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(transformProvenance))
                throw new ArgumentException("UNKNOWN_CRS: EXTERNAL_TRANSFORMED_INPUT는 변환 provenance(도구·버전·CRS) 필수");
        }

        var excluded = new List<XyExcluded>();
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        int valid = 0;
        foreach (var row in rows)
        {
            string? xerr = ValidateCell(row.X);
            string? yerr = ValidateCell(row.Y);
            if (xerr != null || yerr != null)
            {
                var reasons = new List<string>();
                if (xerr != null) reasons.Add("X: " + xerr);
                if (yerr != null) reasons.Add("Y: " + yerr);
                excluded.Add(new XyExcluded(row.Row, string.Join("; ", reasons)));
                continue;
            }
            double x = Value(row.X), y = Value(row.Y);
            valid++;
            if (x < minX) minX = x;
            if (y < minY) minY = y;
            if (x > maxX) maxX = x;
            if (y > maxY) maxY = y;
        }
        if (valid == 0)
            throw new ArgumentException("NO_VALID_POINT(EMPTY_EXTENT): 유한 좌표가 하나도 없음 — 제외 사유 확인");

        bool singlePoint = valid == 1;
        bool zeroWidth = maxX - minX == 0 || maxY - minY == 0;
        double appliedPadding = 0;
        if (singlePoint || zeroWidth)
        {
            if (paddingPolicy == PaddingPolicy.FixedPadding)
            {
                if (double.IsNaN(paddingValue) || double.IsInfinity(paddingValue) || paddingValue <= 0)
                    throw new ArgumentException("FIXED_PADDING 값은 양의 유한수 필수(기본값 없음)");
                appliedPadding = paddingValue;
            }
            else
            {
                if (double.IsNaN(paddingValue) || double.IsInfinity(paddingValue) || paddingValue <= 0 || paddingValue > 100)
                    throw new ArgumentException("VIEW_PERCENT는 0 초과 100 이하 필수");
                if (double.IsNaN(viewWidth) || double.IsInfinity(viewWidth) || viewWidth <= 0)
                    throw new ArgumentException("VIEW_PERCENT에는 현재 뷰 폭(양의 유한수) 필수");
                appliedPadding = viewWidth * paddingValue / 100.0;
                if (appliedPadding <= 0) throw new ArgumentException("계산된 padding이 0 — 거절");
            }
            minX -= appliedPadding; minY -= appliedPadding;
            maxX += appliedPadding; maxY += appliedPadding;
        }

        var loss = new List<string>();
        foreach (var x in excluded) loss.Add($"행 {x.Row}: {x.Reason}");
        loss.Add(crsPolicy == CrsPolicy.AssignAndValidate
            ? "CRS 정책 ASSIGN_AND_VALIDATE: 항등 변환(사용자 선언 source==target), 측지 변환 미수행"
            : "CRS 정책 EXTERNAL_TRANSFORMED_INPUT: 변환 provenance=" + transformProvenance + " (도구는 변환 미계산)");
        loss.Add("viewport만 변경 — geometry 생성/수정 없음. missing/invalid는 0으로 취급하지 않음");
        if (singlePoint || zeroWidth)
            loss.Add($"단일점/zero-width extent — {paddingPolicy} padding {appliedPadding.ToString("R", CultureInfo.InvariantCulture)} 적용");

        return new XyZoomPlan(
            new XyExtent(minX, minY, maxX, maxY),
            valid, excluded.Count, excluded, appliedPadding, singlePoint, zeroWidth,
            sourceCrs, targetCrs, crsPolicy, transformProvenance, revision, loss);
    }

    private static string? ValidateCell(XyCell cell)
    {
        switch (cell.Kind)
        {
            case XyCellKind.Empty:
                return "MISSING(빈 셀 — 0 취급 금지)";
            case XyCellKind.Formula:
                return "FORMULA(수식 셀 거절 — 계산하지 않음)";
            case XyCellKind.Other:
                return "INVALID_COORDINATE(미지원 셀 형식)";
            case XyCellKind.Number:
                double v = cell.Number ?? double.NaN;
                if (double.IsNaN(v) || double.IsInfinity(v)) return "INVALID_COORDINATE(비유한)";
                return null;
            case XyCellKind.Text:
                string t = (cell.Text ?? "").Trim();
                if (t.Length == 0) return "MISSING(빈 문자열)";
                if (t.IndexOf(',') >= 0) return "INVALID_COORDINATE(locale 불일치 — comma 소수점, 암묵 추론 금지)";
                if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                    return "INVALID_COORDINATE(파싱 실패 — 단위 접미사·비수치)";
                if (double.IsNaN(parsed) || double.IsInfinity(parsed)) return "INVALID_COORDINATE(비유한)";
                return null;
            default:
                return "INVALID_COORDINATE";
        }
    }

    private static double Value(XyCell cell) =>
        cell.Kind == XyCellKind.Number
            ? cell.Number!.Value
            : double.Parse((cell.Text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);
}