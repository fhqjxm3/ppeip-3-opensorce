using System;
using System.Collections.Generic;
using System.Text;
using ClosedXML.Excel;
using ppiep.Core;

namespace DocStamp.Core
{
        public sealed record TableMergeRange(int StartRow, int StartCol, int EndRow, int EndCol);

        public enum TableCellAlign
    {
        Default,
        Left,
        Center,
        Right,
    }

        public sealed record TableCellStyle(int Row, int Col, bool Bold, uint? FillRgb, uint? TextRgb, TableCellAlign Align);

    public sealed class TableData
    {
        public string SheetName { get; }
        public IReadOnlyList<IReadOnlyList<string>> Rows { get; }
        public int RowCount { get { return Rows.Count; } }
        public int ColumnCount { get; }

                public string? Note { get; set; }

        public bool HasNote { get { return !string.IsNullOrWhiteSpace(Note); } }

                public IReadOnlyList<TableMergeRange> Merges { get; set; } = Array.Empty<TableMergeRange>();

                public IReadOnlyDictionary<(int Row, int Col), TableCellStyle> CellStyles { get; set; } =
            new Dictionary<(int Row, int Col), TableCellStyle>();

        public bool HasRichFormatting => Merges.Count > 0 || CellStyles.Count > 0;

        public TableData(string sheetName, List<IReadOnlyList<string>> rows, int columnCount)
        {
            SheetName = sheetName;
            Rows = rows;
            ColumnCount = columnCount;
        }

        public string ToDelimited(string delimiter)
        {
            var sb = new StringBuilder();
            for (int r = 0; r < Rows.Count; r++)
            {
                if (r > 0)
                {
                    sb.Append('\n');
                }

                IReadOnlyList<string> row = Rows[r];
                for (int c = 0; c < row.Count; c++)
                {
                    if (c > 0)
                    {
                        sb.Append(delimiter);
                    }

                    sb.Append(Quote(row[c], delimiter));
                }
            }

            return sb.ToString();
        }

        public string ToCsv()
        {
            return ToDelimited(",");
        }

        public string ToTsv()
        {
            return ToDelimited("\t");
        }

        private static string Quote(string value, string delimiter)
        {
            string v = value ?? string.Empty;
            bool need = v.IndexOf('"') >= 0 || v.IndexOf('\n') >= 0 || v.IndexOf('\r') >= 0
                        || (delimiter.Length == 1 && v.IndexOf(delimiter[0]) >= 0);
            if (!need)
            {
                return v;
            }

            return "\"" + v.Replace("\"", "\"\"") + "\"";
        }
    }

    public static class XlsxReader
    {
        public static IReadOnlyList<string> SheetNames(string path)
        {
            var names = new List<string>();
            try
            {
                using (var wb = SafeExcelWorkbook.OpenReadOnly(path))
                {
                    foreach (var ws in wb.Worksheets)
                    {
                        names.Add(ws.Name);
                    }
                }
            }
            catch (Exception)
            {
            }

            return names;
        }

        public static TableData Read(string path, string? sheetName)
        {
            using (var wb = SafeExcelWorkbook.OpenReadOnly(path))
            {
                IXLWorksheet? ws = null;
                bool sheetRequested = !string.IsNullOrWhiteSpace(sheetName);
                if (sheetRequested)
                {
                    foreach (var candidate in wb.Worksheets)
                    {
                        if (string.Equals(candidate.Name, sheetName, StringComparison.OrdinalIgnoreCase))
                        {
                            ws = candidate;
                            break;
                        }
                    }

                    if (ws == null)
                    {
                        var names = new List<string>();
                        foreach (var candidate in wb.Worksheets) names.Add(candidate.Name);
                        return new TableData(sheetName!, new List<IReadOnlyList<string>>(), 0)
                        {
                            Note = "SHEET_NOT_FOUND: '" + sheetName + "' — 폴백 금지(시트: " +
                                   string.Join("|", names) + ")",
                        };
                    }
                }

                if (ws == null)
                {
                    foreach (var candidate in wb.Worksheets)
                    {
                        ws = candidate;
                        break;
                    }
                }

                if (ws == null)
                {
                    return new TableData(string.Empty, new List<IReadOnlyList<string>>(), 0)
                    {
                        Note = "NO_SHEETS: 워크북에 시트가 없습니다",
                    };
                }

                int maxRow = 0;
                int maxCol = 0;
                foreach (var row in ws.RowsUsed())
                {
                    int rowNumber = row.RowNumber();
                    if (rowNumber > maxRow)
                    {
                        maxRow = rowNumber;
                    }

                    foreach (var cell in row.CellsUsed())
                    {
                        if (cell.Address.ColumnNumber > maxCol)
                        {
                            maxCol = cell.Address.ColumnNumber;
                        }
                    }
                }

                var rows = new List<IReadOnlyList<string>>(maxRow);
                var styles = new Dictionary<(int Row, int Col), TableCellStyle>();
                for (int r = 1; r <= maxRow; r++)
                {
                    var line = new List<string>(maxCol);
                    for (int c = 1; c <= maxCol; c++)
                    {
                        IXLCell cell = ws.Cell(r, c);
                        line.Add(CellText(cell));
                        TableCellStyle? style = ReadCellStyle(wb, cell, r - 1, c - 1);
                        if (style != null)
                        {
                            styles[(r - 1, c - 1)] = style;
                        }
                    }

                    rows.Add(line);
                }

                return new TableData(ws.Name, rows, maxCol)
                {
                    Merges = CollectMerges(ws, maxRow, maxCol),
                    CellStyles = styles,
                };
            }
        }

        private static IReadOnlyList<TableMergeRange> CollectMerges(IXLWorksheet ws, int maxRow, int maxCol)
        {
            var result = new List<TableMergeRange>();
            try
            {
                foreach (IXLRange range in ws.MergedRanges)
                {
                    IXLRangeAddress address = range.RangeAddress;
                    int startRow = address.FirstAddress.RowNumber;
                    int startCol = address.FirstAddress.ColumnNumber;
                    if (startRow < 1 || startCol < 1 || startRow > maxRow || startCol > maxCol)
                    {
                        continue;
                    }

                    int endRow = Math.Min(address.LastAddress.RowNumber, maxRow);
                    int endCol = Math.Min(address.LastAddress.ColumnNumber, maxCol);
                    if (endRow == startRow && endCol == startCol)
                    {
                        continue;
                    }

                    result.Add(new TableMergeRange(startRow - 1, startCol - 1, endRow - 1, endCol - 1));
                }
            }
            catch (Exception)
            {
            }

            return result;
        }

        private static TableCellStyle? ReadCellStyle(XLWorkbook wb, IXLCell cell, int row0, int col0)
        {
            try
            {
                IXLStyle style = cell.Style;
                bool bold = style.Font.Bold;

                uint? fill = null;
                if (style.Fill.PatternType == XLFillPatternValues.Solid
                    && TryResolveRgb(wb, style.Fill.BackgroundColor, out uint fillRgb)
                    && fillRgb != 0xFFFFFFu)
                {
                    fill = fillRgb;
                }

                uint? text = null;
                if (TryResolveRgb(wb, style.Font.FontColor, out uint textRgb) && textRgb != 0x000000u)
                {
                    text = textRgb;
                }

                TableCellAlign align = MapAlign(style.Alignment.Horizontal);
                if (!bold && fill == null && text == null && align == TableCellAlign.Default)
                {
                    return null;
                }

                return new TableCellStyle(row0, col0, bold, fill, text, align);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static TableCellAlign MapAlign(XLAlignmentHorizontalValues horizontal)
        {
            switch (horizontal)
            {
                case XLAlignmentHorizontalValues.Left:
                    return TableCellAlign.Left;
                case XLAlignmentHorizontalValues.Center:
                    return TableCellAlign.Center;
                case XLAlignmentHorizontalValues.Right:
                    return TableCellAlign.Right;
                default:
                    return TableCellAlign.Default;
            }
        }

                private static bool TryResolveRgb(XLWorkbook wb, XLColor? color, out uint rgb)
        {
            rgb = 0;
            try
            {
                if (color == null)
                {
                    return false;
                }

                System.Drawing.Color resolved;
                double tint = 0;
                switch (color.ColorType)
                {
                    case XLColorType.Color:
                        resolved = color.Color;
                        break;
                    case XLColorType.Theme:
                        resolved = wb.Theme.ResolveThemeColor(color.ThemeColor).Color;
                        tint = color.ThemeTint;
                        break;
                    default:
                        return false;
                }

                if (resolved.A == 0)
                {
                    return false;
                }

                rgb = ApplyTint(resolved, tint);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

                private static uint ApplyTint(System.Drawing.Color c, double tint)
        {
            if (Math.Abs(tint) < 1e-9)
            {
                return ((uint)c.R << 16) | ((uint)c.G << 8) | (uint)c.B;
            }

            double r = c.R / 255.0;
            double g = c.G / 255.0;
            double b = c.B / 255.0;
            double max = Math.Max(r, Math.Max(g, b));
            double min = Math.Min(r, Math.Min(g, b));
            double l = (max + min) / 2.0;
            double h = 0.0;
            double s = 0.0;
            if (max != min)
            {
                double d = max - min;
                s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
                if (max == r)
                {
                    h = (g - b) / d + (g < b ? 6.0 : 0.0);
                }
                else if (max == g)
                {
                    h = (b - r) / d + 2.0;
                }
                else
                {
                    h = (r - g) / d + 4.0;
                }

                h /= 6.0;
            }

            l = tint < 0 ? l * (1.0 + tint) : l * (1.0 - tint) + tint;
            l = Math.Max(0.0, Math.Min(1.0, l));

            double rr;
            double gg;
            double bb;
            if (s == 0.0)
            {
                rr = l;
                gg = l;
                bb = l;
            }
            else
            {
                double q = l < 0.5 ? l * (1.0 + s) : l + s - l * s;
                double p = 2.0 * l - q;
                rr = HueToRgb(p, q, h + 1.0 / 3.0);
                gg = HueToRgb(p, q, h);
                bb = HueToRgb(p, q, h - 1.0 / 3.0);
            }

            return ((uint)Math.Round(rr * 255.0) << 16)
                 | ((uint)Math.Round(gg * 255.0) << 8)
                 | (uint)Math.Round(bb * 255.0);
        }

        private static double HueToRgb(double p, double q, double t)
        {
            if (t < 0.0)
            {
                t += 1.0;
            }

            if (t > 1.0)
            {
                t -= 1.0;
            }

            if (t < 1.0 / 6.0)
            {
                return p + (q - p) * 6.0 * t;
            }

            if (t < 0.5)
            {
                return q;
            }

            if (t < 2.0 / 3.0)
            {
                return p + (q - p) * (2.0 / 3.0 - t) * 6.0;
            }

            return p;
        }

        private static string CellText(IXLCell cell)
        {
            try
            {
                if (cell.IsEmpty())
                {
                    return string.Empty;
                }

                return cell.GetFormattedString();
            }
            catch (Exception)
            {
                try
                {
                    return cell.Value.ToString() ?? string.Empty;
                }
                catch (Exception)
                {
                    return string.Empty;
                }
            }
        }
    }
}