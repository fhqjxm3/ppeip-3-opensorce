using System;
using System.Collections.Generic;
using System.Globalization;

namespace ppiep.Core;

public static class EarthworkCadTableBuilder
{
    private const string LayerGrid = "PT_ET_GRID";
    private const string LayerHeader = "PT_ET_HEADER";
    private const string LayerText = "PT_ET_TEXT";

    public static ShowcaseDrawingPlan Build(
        EtResult plan,
        double originX = 0.0,
        double originY = 0.0,
        string title = "토적표 (EARTHWORK TABLE)")
    {
        if (plan == null) throw new ArgumentNullException(nameof(plan));
        if (plan.Errors.Count > 0 || plan.ExportRows.Count == 0)
            throw new InvalidOperationException("EMPTY_EARTHWORK_TABLE: CAD 도면에 작도할 토적표 행이 없습니다.");

        double[] colWidths = { 12.0, 9.0, 10.0, 7.0, 14.0 };
        double totalWidth = 0.0;
        foreach (double w in colWidths) totalWidth += w;
        double rowHeight = 2.6;
        double textHeight = 0.9;

        var rows = new List<(string[] Cells, bool IsHeaderOrTotal)>();
        rows.Add((new[] { "행 키", "거리(m)", "수량", "단위", "상태" }, true));

        foreach (EtExportRow item in plan.ExportRows)
        {
            rows.Add((new[]
            {
                item.RowKey,
                item.Distance.ToString("0.###", CultureInfo.InvariantCulture),
                item.Quantity.ToString("0.###", CultureInfo.InvariantCulture),
                item.Unit,
                ToDisplayOutcome(item.Outcome)
            }, false));
        }

        foreach (EtTotal total in plan.Totals)
        {
            rows.Add((new[]
            {
                $"소계({total.ParentKey})",
                "-",
                total.Total.HasValue ? total.Total.Value.ToString("0.###", CultureInfo.InvariantCulture) : "미충족",
                plan.ExportRows[0].Unit,
                ToDisplayOutcome(total.Outcome)
            }, true));
        }

        var segments = new List<ShowcaseSegment2D>();
        var circles = new List<ShowcaseCircle2D>();
        var labels = new List<ShowcaseLabel2D>();

        double titleHeight = 3.2;
        double tableTopY = originY - titleHeight;
        segments.Add(new ShowcaseSegment2D(originX, originY, originX + totalWidth, originY, LayerHeader, 2));
        segments.Add(new ShowcaseSegment2D(originX, originY, originX, tableTopY, LayerHeader, 2));
        segments.Add(new ShowcaseSegment2D(originX + totalWidth, originY, originX + totalWidth, tableTopY, LayerHeader, 2));
        labels.Add(new ShowcaseLabel2D(
            originX + totalWidth * 0.5,
            originY - titleHeight * 0.5,
            string.IsNullOrWhiteSpace(title) ? "토적표 (EARTHWORK TABLE)" : title,
            1.2,
            LayerHeader,
            2,
            Centered: true));

        int totalRows = rows.Count;
        double tableBottomY = tableTopY - totalRows * rowHeight;

        for (int r = 0; r <= totalRows; r++)
        {
            double y = tableTopY - r * rowHeight;
            short color = (r <= 1 || r == totalRows) ? (short)2 : (short)7;
            segments.Add(new ShowcaseSegment2D(originX, y, originX + totalWidth, y, LayerGrid, color));
        }

        double curX = originX;
        segments.Add(new ShowcaseSegment2D(curX, tableTopY, curX, tableBottomY, LayerGrid, 2));
        for (int c = 0; c < colWidths.Length; c++)
        {
            curX += colWidths[c];
            short color = c == colWidths.Length - 1 ? (short)2 : (short)7;
            segments.Add(new ShowcaseSegment2D(curX, tableTopY, curX, tableBottomY, LayerGrid, color));
        }

        for (int r = 0; r < totalRows; r++)
        {
            double midY = tableTopY - (r + 0.5) * rowHeight;
            string[] cells = rows[r].Cells;
            bool highlight = rows[r].IsHeaderOrTotal;
            double cellX = originX;
            for (int c = 0; c < colWidths.Length; c++)
            {
                double midX = cellX + colWidths[c] * 0.5;
                labels.Add(new ShowcaseLabel2D(
                    midX,
                    midY,
                    cells[c],
                    textHeight,
                    highlight ? LayerHeader : LayerText,
                    highlight ? (short)2 : (short)7,
                    Centered: true));
                cellX += colWidths[c];
            }
        }

        return new ShowcaseDrawingPlan(
            "PPEARTHWORKTABLE",
            $"토적표 CAD 표 {plan.ExportRows.Count}행 · 소계 {plan.Totals.Count}건",
            segments,
            circles,
            labels,
            new[] { $"earthwork_rows={plan.ExportRows.Count}", $"totals={plan.Totals.Count}" },
            new[] { "EARTHWORK_CAD_TABLE", "NO_REVERSE_CALCULATION" });
    }

    private static string ToDisplayOutcome(string? outcome)
    {
        string value = outcome ?? string.Empty;
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        return value switch
        {
            "EXPORTED_EXISTING_VALUE" => "반영",
            "TOTAL_COMPLETE_DISJOINT" => "집계 완료",
            "NO_TOTAL_INCOMPLETE_OR_OVERLAP" => "점검 필요",
            _ => IsUpperSnakeCode(value) ? "확인" : value,
        };
    }

    private static bool IsUpperSnakeCode(string value)
    {
        if (value.Length < 3 || value[0] == '_' || value[value.Length - 1] == '_') return false;
        bool hasSeparator = false;
        bool previousSeparator = false;
        foreach (char c in value)
        {
            if (c == '_')
            {
                if (previousSeparator) return false;
                hasSeparator = true;
                previousSeparator = true;
                continue;
            }
            if (!(c >= 'A' && c <= 'Z') && !(c >= '0' && c <= '9')) return false;
            previousSeparator = false;
        }
        return hasSeparator;
    }
}
