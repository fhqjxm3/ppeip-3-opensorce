using System;
using System.Collections.Generic;
using System.Text;

namespace DocStamp.Core
{
        public static class DocStampLayout
    {
        public static double DisplayWidth(string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return 0.0;
            }

            double maxLine = 0.0;
            double cur = 0.0;
            foreach (char ch in text!)
            {
                if (ch == '\r')
                {
                    continue;
                }

                if (ch == '\n')
                {
                    if (cur > maxLine) maxLine = cur;
                    cur = 0.0;
                    continue;
                }

                cur += ch <= 0x7F ? 1.0 : 1.85;
            }

            if (cur > maxLine) maxLine = cur;
            return maxLine;
        }

        public static double ComputeMTextBoxWidth(string? text, double scale = 1.0)
        {
            double s = NormalizeScale(scale);
            double displayW = DisplayWidth(text);
            return Math.Min(380.0, Math.Max(150.0, displayW * 2.4 + 14.0)) * s;
        }

                public static double[] ComputeColumnWidths(
            TableData table,
            double minWidth = 24.0,
            double maxWidth = 110.0,
            double unitPerChar = 2.4,
            double scale = 1.0)
        {
            if (table == null) throw new ArgumentNullException(nameof(table));
            double s = NormalizeScale(scale);
            int cols = Math.Max(1, table.ColumnCount);
            var widths = new double[cols];
            for (int c = 0; c < cols; c++)
            {
                double maxChars = 4.0;
                for (int r = 0; r < table.Rows.Count; r++)
                {
                    IReadOnlyList<string> row = table.Rows[r];
                    if (c < row.Count)
                    {
                        double w = DisplayWidth(row[c]);
                        if (w > maxChars) maxChars = w;
                    }
                }

                double width = maxChars * unitPerChar + 8.0;
                if (width < minWidth) width = minWidth;
                if (width > maxWidth) width = maxWidth;
                widths[c] = Math.Round(width * s, 2);
            }

            return widths;
        }

        public static double[] ComputeRowHeights(
            TableData table,
            IReadOnlyList<double> colWidths,
            double headerHeight = 10.5,
            double bodyHeight = 8.5,
            double lineStep = 4.2,
            double scale = 1.0)
        {
            if (table == null) throw new ArgumentNullException(nameof(table));
            double s = NormalizeScale(scale);
            var heights = new double[table.Rows.Count];
            for (int r = 0; r < table.Rows.Count; r++)
            {
                int maxLines = 1;
                IReadOnlyList<string> row = table.Rows[r];
                for (int c = 0; c < row.Count; c++)
                {
                    string cell = row[c] ?? string.Empty;
                    double colW = colWidths != null && c < colWidths.Count ? colWidths[c] : 40.0 * s;
                    double charsPerLine = Math.Max(6.0, (colW - 6.0 * s) / (2.2 * s));

                    int cellLines = 0;
                    string[] rawLines = cell.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                    foreach (string raw in rawLines)
                    {
                        double dw = Math.Max(1.0, DisplayWidth(raw));
                        cellLines += Math.Max(1, (int)Math.Ceiling(dw / charsPerLine));
                    }

                    if (cellLines > maxLines) maxLines = cellLines;
                }

                double baseH = r == 0 ? headerHeight : bodyHeight;
                heights[r] = Math.Round((baseH + Math.Max(0, maxLines - 1) * lineStep) * s, 2);
            }

            return heights;
        }

                public static double ResolveScaleMultiplier(string? preset)
        {
            string key = (preset ?? string.Empty).Trim();
            int cut = key.IndexOfAny(new[] { ' ', '(' });
            if (cut > 0)
            {
                key = key.Substring(0, cut);
            }

            switch (key)
            {
                case "1:200":
                    return 0.8;
                case "1:500":
                    return 1.6;
                case "1:1000":
                    return 3.0;
                default:
                    return 1.0;
            }
        }

        private static double NormalizeScale(double scale)
        {
            return double.IsNaN(scale) || double.IsInfinity(scale) || scale <= 0 ? 1.0 : scale;
        }

        public static string EscapeMText(string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            string normalized = text!.Replace("\r\n", "\n").Replace('\r', '\n');
            var sb = new StringBuilder(normalized.Length + 16);
            foreach (char ch in normalized)
            {
                switch (ch)
                {
                    case '\\':
                        sb.Append(@"\\");
                        break;
                    case '{':
                        sb.Append(@"\{");
                        break;
                    case '}':
                        sb.Append(@"\}");
                        break;
                    case '\n':
                        sb.Append(@"\P");
                        break;
                    default:
                        sb.Append(ch);
                        break;
                }
            }

            return sb.ToString();
        }

        public static (double Width, double Height) ComputeImageModelSize(
            int pixelWidth,
            int pixelHeight,
            double targetWidth = 210.0)
        {
            double w = targetWidth > 0 ? targetWidth : 210.0;
            if (pixelWidth <= 0 || pixelHeight <= 0)
            {
                return (w, Math.Round(w * 297.0 / 210.0, 2));
            }

            double h = w * ((double)pixelHeight / pixelWidth);
            return (Math.Round(w, 2), Math.Round(h, 2));
        }

        public static string FormatTableTsv(TableData table)
        {
            if (table == null || table.Rows.Count == 0)
            {
                return string.Empty;
            }

            return table.ToTsv();
        }
    }
}
