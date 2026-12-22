using System;
using System.Text;

namespace DocStamp.Core
{
        public sealed class StampPayload
    {
        public StampMode Mode { get; }
        public string Format { get; }
        public string Text { get; }
        public string LayerName { get; }
        public string Description { get; }
        public TableData? Table { get; }
        public string PlainText { get; }
        public string? ImagePath { get; }
        public int PixelWidth { get; }
        public int PixelHeight { get; }
        public VectorStampData? VectorStamp { get; }

                public double? InsertionX { get; set; }

                public double? InsertionY { get; set; }

        public bool HasInsertionPoint { get { return InsertionX.HasValue && InsertionY.HasValue; } }

                public bool PreserveFormatting { get; set; } = true;

                public double TableScaleMultiplier { get; set; } = 1.0;

        public StampPayload(StampMode mode, string format, string text, string layerName, string description)
            : this(mode, format, text, layerName, description, null, string.Empty, null, 0, 0, null)
        {
        }

        public StampPayload(
            StampMode mode,
            string format,
            string text,
            string layerName,
            string description,
            TableData? table,
            string plainText,
            string? imagePath,
            int pixelWidth,
            int pixelHeight,
            VectorStampData? vectorStamp = null)
        {
            Mode = mode;
            Format = format;
            Text = text ?? string.Empty;
            LayerName = layerName ?? string.Empty;
            Description = description ?? string.Empty;
            Table = table;
            PlainText = plainText ?? string.Empty;
            ImagePath = imagePath;
            PixelWidth = pixelWidth;
            PixelHeight = pixelHeight;
            VectorStamp = vectorStamp;
        }
    }

    public static class ClipboardPayload
    {
        public const string FormatHtml = "HTML Format";
        public const string FormatUnicodeText = "UnicodeText";
        public const string FormatBitmap = "Bitmap";

                public static StampPayload ForTable(TableData table, DocKind kind, string? fileName, bool preserveFormatting = true, double tableScale = 1.0)
        {
            string layer = StampNaming.DocumentLayer(kind, fileName);
            string html = BuildTableHtml(table);
            string cfHtml = BuildCfHtml(html);
            string plain = DocStampLayout.FormatTableTsv(table);
            string desc = "표 " + table.RowCount + "행 x " + table.ColumnCount + "열 (시트: " + table.SheetName + ")";
            double scale = double.IsNaN(tableScale) || double.IsInfinity(tableScale) || tableScale <= 0 ? 1.0 : tableScale;
            return new StampPayload(StampMode.Table, FormatHtml, cfHtml, layer, desc, table, plain, null, 0, 0)
            {
                PreserveFormatting = preserveFormatting,
                TableScaleMultiplier = scale,
            };
        }

        public static StampPayload ForText(string text, DocKind kind, string? fileName, double textScale = 1.0)
        {
            string safe = text ?? string.Empty;
            string layer = StampNaming.DocumentLayer(kind, fileName);
            string html = BuildTextHtml(safe);
            string cfHtml = BuildCfHtml(html);
            int lines = 1;
            foreach (char ch in safe)
            {
                if (ch == '\n')
                {
                    lines++;
                }
            }

            double scale = double.IsNaN(textScale) || double.IsInfinity(textScale) || textScale <= 0 ? 1.0 : textScale;
            return new StampPayload(
                StampMode.Vector, FormatHtml, cfHtml, layer,
                "텍스트 " + lines + "행 (" + safe.Length + "자)",
                null, safe, null, 0, 0)
            {
                TableScaleMultiplier = scale,
            };
        }

        public static StampPayload ForImage(
            string imagePath,
            int pixelWidth,
            int pixelHeight,
            DocKind kind,
            string? fileName,
            string? description = null)
        {
            string layer = StampNaming.DocumentLayer(kind, fileName);
            string desc = description ?? ("이미지 " + pixelWidth + "×" + pixelHeight + "px (" + System.IO.Path.GetFileName(imagePath) + ")");
            return new StampPayload(
                StampMode.Image, FormatBitmap, string.Empty, layer, desc,
                null, string.Empty, imagePath, pixelWidth, pixelHeight, null);
        }

        public static StampPayload ForVectorStamp(VectorStampData stamp, DocKind kind, string? fileName)
        {
            if (stamp == null) throw new ArgumentNullException(nameof(stamp));
            string layer = StampNaming.DocumentLayer(kind, fileName);
            string desc = $"도장 CAD 객체 ({stamp.Runs.Count}개 벡터 스트립 · {stamp.WidthMm:0.#}×{stamp.HeightMm:0.#}mm)";
            return new StampPayload(
                StampMode.Vector, FormatUnicodeText, string.Empty, layer, desc,
                null, stamp.BlockNameHint, null, stamp.SourcePixelWidth, stamp.SourcePixelHeight, stamp);
        }

        public static string BuildTableHtml(TableData table)
        {
            var sb = new StringBuilder();
            sb.Append("<table border=\"1\" cellspacing=\"0\" cellpadding=\"2\" style=\"text-align:center;vertical-align:middle;\">");
            for (int r = 0; r < table.Rows.Count; r++)
            {
                sb.Append("<tr align=\"center\" valign=\"middle\">");
                var row = table.Rows[r];
                for (int c = 0; c < row.Count; c++)
                {
                    sb.Append("<td align=\"center\" valign=\"middle\" style=\"text-align:center;vertical-align:middle;\">");
                    sb.Append(EscapeHtml(row[c]));
                    sb.Append("</td>");
                }

                sb.Append("</tr>");
            }

            sb.Append("</table>");
            return sb.ToString();
        }

        public static string BuildTextHtml(string text)
        {
            var sb = new StringBuilder();
            string normalized = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
            string[] lines = normalized.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                {
                    sb.Append("<br>");
                }

                sb.Append(EscapeHtml(lines[i]));
            }

            return sb.ToString();
        }

                public static string BuildCfHtml(string fragmentHtml)
        {
            const string headerFormat =
                "Version:0.9\r\n" +
                "StartHTML:{0:0000000000}\r\n" +
                "EndHTML:{1:0000000000}\r\n" +
                "StartFragment:{2:0000000000}\r\n" +
                "EndFragment:{3:0000000000}\r\n";

            const string pre = "<html>\r\n<body>\r\n<!--StartFragment-->";
            const string post = "<!--EndFragment-->\r\n</body>\r\n</html>";

            int headerLength = string.Format(headerFormat, 0, 0, 0, 0).Length;
            int startHtml = headerLength;
            int startFragment = startHtml + Encoding.UTF8.GetByteCount(pre);
            int endFragment = startFragment + Encoding.UTF8.GetByteCount(fragmentHtml);
            int endHtml = endFragment + Encoding.UTF8.GetByteCount(post);

            string header = string.Format(headerFormat, startHtml, endHtml, startFragment, endFragment);
            return header + pre + fragmentHtml + post;
        }

        public static string EscapeHtml(string? value)
        {
            if (value == null || value.Length == 0)
            {
                return string.Empty;
            }

            return value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
                        .Replace("\"", "&quot;");
        }
    }
}