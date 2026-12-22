using System;
using System.Collections.Generic;
using System.Linq;

namespace ppiep.Core;

public static class E2tCadTableBuilder
{
    private const string LayerGrid = "PPIEP_E2T_GRID";
    private const string LayerHeader = "PPIEP_E2T_HEADER";
    private const string LayerText = "PPIEP_E2T_TEXT";

    public static double ResolveLegibleUnitScale(double fontSize, int rowCount, double viewHeight)
    {
        if (!IsFinitePositive(fontSize)) throw new ArgumentOutOfRangeException(nameof(fontSize));
        if (!IsFinite(viewHeight) || viewHeight <= 0.0 || rowCount <= 0)
            return 1.0;

        double desiredTextHeight = viewHeight * 0.020;
        double maxTextHeight = (viewHeight * 0.55) / (Math.Max(1, rowCount) * 2.4);
        double effectiveMax = Math.Max(fontSize, maxTextHeight);
        double chosenTextHeight = Math.Max(fontSize, Math.Min(effectiveMax, desiredTextHeight));
        return chosenTextHeight / fontSize;
    }

    public static ShowcaseDrawingPlan Build(
        E2tResult plan,
        double fontSize,
        string alignment,
        double unitScale = 1.0,
        double originX = 0.0,
        double originY = 0.0)
    {
        if (plan == null) throw new ArgumentNullException(nameof(plan));
        if (plan.Errors.Count > 0 || plan.Grid.Count == 0)
            throw new InvalidOperationException("EMPTY_E2T_TABLE: CAD 도면에 작도할 엑셀 표가 없습니다.");
        if (!IsFinitePositive(fontSize)) throw new ArgumentOutOfRangeException(nameof(fontSize));
        if (!IsFinitePositive(unitScale)) throw new ArgumentOutOfRangeException(nameof(unitScale));
        if (!IsFinite(originX)) throw new ArgumentOutOfRangeException(nameof(originX));
        if (!IsFinite(originY)) throw new ArgumentOutOfRangeException(nameof(originY));

        IReadOnlyList<string> header = plan.GridHeader ?? Array.Empty<string>();
        int columnCount = Math.Max(header.Count, plan.Grid.Max(row => row?.Count ?? 0));
        if (columnCount == 0)
            throw new InvalidOperationException("EMPTY_E2T_TABLE: 표 열이 없습니다.");

        double textHeight = fontSize * unitScale;
        if (!IsFinitePositive(textHeight)) throw new ArgumentOutOfRangeException(nameof(unitScale));
        double rowHeight = textHeight * 2.4;
        var colWidths = new double[columnCount];

        for (int c = 0; c < columnCount; c++)
        {
            double maxTextUnits = c < header.Count ? MeasureTextUnits(header[c]) : 0.0;
            foreach (IReadOnlyList<string> row in plan.Grid)
                if (row != null && c < row.Count)
                    maxTextUnits = Math.Max(maxTextUnits, MeasureTextUnits(row[c]));
            colWidths[c] = textHeight * Math.Max(3.2, maxTextUnits + 2.4);
        }

        double totalWidth = colWidths.Sum();
        int rowCount = plan.Grid.Count + 1;
        double tableTopY = originY + rowCount * rowHeight;
        var segments = new List<ShowcaseSegment2D>((rowCount + 1) + (columnCount + 1));
        var labels = new List<ShowcaseLabel2D>(rowCount * columnCount);

        for (int r = 0; r <= rowCount; r++)
        {
            double y = tableTopY - r * rowHeight;
            bool emphasized = r == 0 || r == 1 || r == rowCount;
            segments.Add(new ShowcaseSegment2D(
                originX, y, originX + totalWidth, y, emphasized ? LayerHeader : LayerGrid,
                emphasized ? (short)4 : (short)7));
        }

        double x = originX;
        segments.Add(new ShowcaseSegment2D(x, originY, x, tableTopY, LayerHeader, 4));
        for (int c = 0; c < columnCount; c++)
        {
            x += colWidths[c];
            bool outer = c == columnCount - 1;
            segments.Add(new ShowcaseSegment2D(x, originY, x, tableTopY,
                outer ? LayerHeader : LayerGrid, outer ? (short)4 : (short)7));
        }

        string align = NormalizeAlignment(alignment);
        for (int r = 0; r < rowCount; r++)
        {
            IReadOnlyList<string>? cells = r == 0 ? header : plan.Grid[r - 1];
            double midY = tableTopY - (r + 0.5) * rowHeight;
            x = originX;
            for (int c = 0; c < columnCount; c++)
            {
                string value = cells != null && c < cells.Count ? cells[c] ?? string.Empty : string.Empty;
                double left = x;
                double right = x + colWidths[c];
                bool centered = align == "center";
                double labelX = centered
                    ? (left + right) * 0.5
                    : align == "right"
                        ? right - textHeight * 0.65 - MeasureTextUnits(value) * textHeight
                        : left + textHeight * 0.65;
                double labelY = centered ? midY : midY - textHeight * 0.35;
                labels.Add(new ShowcaseLabel2D(
                    labelX,
                    labelY,
                    value,
                    textHeight,
                    r == 0 ? LayerHeader : LayerText,
                    r == 0 ? (short)4 : (short)7,
                    Centered: centered));
                x = right;
            }
        }

        return new ShowcaseDrawingPlan(
            "E2T",
            $"엑셀 CAD 표 {plan.Grid.Count + 1}행 · {columnCount}열",
            segments,
            Array.Empty<ShowcaseCircle2D>(),
            labels,
            new[] { $"rows={plan.Grid.Count + 1}", $"columns={columnCount}" },
            new[] { "E2T_CAD_TABLE", "WORKBOOK_READ_ONLY" });
    }

    private static string NormalizeAlignment(string? alignment)
    {
        if (string.Equals(alignment, "left", StringComparison.OrdinalIgnoreCase)) return "left";
        if (string.Equals(alignment, "right", StringComparison.OrdinalIgnoreCase)) return "right";
        return "center";
    }

    private static double MeasureTextUnits(string? value)
    {
        if (string.IsNullOrEmpty(value)) return 0.0;
        double width = 0.0;
        foreach (char c in value!)
        {
            if (char.IsWhiteSpace(c)) width += 0.40;
            else if (IsFullWidth(c)) width += 1.28;
            else if (char.IsLetterOrDigit(c)) width += 0.72;
            else width += 0.62;
        }
        return width;
    }

    private static bool IsFullWidth(char c) =>
        (c >= '\u1100' && c <= '\u11FF')
        || (c >= '\u2E80' && c <= '\uA4CF')
        || (c >= '\uAC00' && c <= '\uD7AF')
        || (c >= '\uF900' && c <= '\uFAFF')
        || (c >= '\uFE30' && c <= '\uFE6F')
        || (c >= '\uFF01' && c <= '\uFF60');

    private static bool IsFinitePositive(double value) => IsFinite(value) && value > 0.0;
    private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
}
