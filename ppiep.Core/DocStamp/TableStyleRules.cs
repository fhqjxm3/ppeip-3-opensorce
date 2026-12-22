using System;
using System.Globalization;

namespace DocStamp.Core
{
        internal static class TableStyleRules
    {
                public const int MaxGridRows = 2000;

        public const int MaxGridCols = 256;

        public static int ClampSpan(int value)
        {
            if (value < 1)
            {
                return 1;
            }

            return value > MaxGridCols ? MaxGridCols : value;
        }

        public static int ParseIntOr(string? text, int fallback)
        {
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : fallback;
        }

                public static uint? ParseHexRgb(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            string hex = text!.Trim();
            if (hex.StartsWith("#", StringComparison.Ordinal))
            {
                hex = hex.Substring(1);
            }

            if (hex.Length != 6)
            {
                return null;
            }

            uint rgb = 0;
            foreach (char ch in hex)
            {
                int digit = HexDigit(ch);
                if (digit < 0)
                {
                    return null;
                }

                rgb = (rgb << 4) | (uint)digit;
            }

            return rgb;
        }

                public static uint? FillOrNull(uint? rgb)
        {
            return rgb.HasValue && rgb.Value != 0xFFFFFFu ? rgb : null;
        }

                public static uint? TextOrNull(uint? rgb)
        {
            return rgb.HasValue && rgb.Value != 0x000000u ? rgb : null;
        }

                public static uint? HwpColorOrNull(uint colorRef)
        {
            if (colorRef == 0u || colorRef == 0xFFFFFFFFu)
            {
                return null;
            }

            uint r = colorRef & 0xFFu;
            uint g = (colorRef >> 8) & 0xFFu;
            uint b = (colorRef >> 16) & 0xFFu;
            return (r << 16) | (g << 8) | b;
        }

                public static TableCellAlign AlignFromHorizontalName(string? name)
        {
            switch (name?.Trim().ToUpperInvariant())
            {
                case "LEFT":
                    return TableCellAlign.Left;
                case "CENTER":
                    return TableCellAlign.Center;
                case "RIGHT":
                    return TableCellAlign.Right;
                default:
                    return TableCellAlign.Default;
            }
        }

                public static TableCellAlign AlignFromHwpCode(int code)
        {
            switch (code)
            {
                case 1:
                    return TableCellAlign.Left;
                case 2:
                    return TableCellAlign.Right;
                case 3:
                    return TableCellAlign.Center;
                default:
                    return TableCellAlign.Default;
            }
        }

                public static TableCellStyle? Make(int row, int col, bool bold, uint? fill, uint? text, TableCellAlign align)
        {
            if (!bold && !fill.HasValue && !text.HasValue && align == TableCellAlign.Default)
            {
                return null;
            }

            return new TableCellStyle(row, col, bold, fill, text, align);
        }

                public static bool IsSpanning(TableMergeRange merge)
        {
            return merge.StartRow != merge.EndRow || merge.StartCol != merge.EndCol;
        }

        private static int HexDigit(char ch)
        {
            if (ch >= '0' && ch <= '9')
            {
                return ch - '0';
            }

            if (ch >= 'a' && ch <= 'f')
            {
                return ch - 'a' + 10;
            }

            if (ch >= 'A' && ch <= 'F')
            {
                return ch - 'A' + 10;
            }

            return -1;
        }
    }
}
