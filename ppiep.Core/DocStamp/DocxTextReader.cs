using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace DocStamp.Core
{
    public static class DocxTextReader
    {
        public static string ExtractText(string path)
        {
            var sb = new StringBuilder();
            try
            {
                using (WordprocessingDocument doc = WordprocessingDocument.Open(path, false))
                {
                    Body? body = doc.MainDocumentPart?.Document?.Body;
                    if (body == null)
                    {
                        return string.Empty;
                    }

                    foreach (OpenXmlElement element in body.ChildElements)
                    {
                        AppendBodyText(element, sb);
                    }
                }
            }
            catch (Exception)
            {
                return string.Empty;
            }

            return sb.ToString().Trim();
        }

        public static IReadOnlyList<TableData> ExtractTables(string path)
        {
            var result = new List<TableData>();
            try
            {
                using (WordprocessingDocument doc = WordprocessingDocument.Open(path, false))
                {
                    Body? body = doc.MainDocumentPart?.Document?.Body;
                    if (body == null)
                    {
                        return result;
                    }

                    foreach (Table tbl in body.Descendants<Table>())
                    {
                        if (tbl.Ancestors<Table>().Any())
                        {
                            continue;
                        }

                        TableData? table = ReadTable(tbl, result.Count + 1);
                        if (table != null)
                        {
                            result.Add(table);
                        }
                    }
                }
            }
            catch (Exception)
            {
            }

            return result;
        }

                private static TableData? ReadTable(Table tbl, int ordinal)
        {
            var rawRows = new List<List<string>>();
            var merges = new List<TableMergeRange>();
            var cellStyles = new Dictionary<(int Row, int Col), TableCellStyle>();
            var openVertical = new Dictionary<int, int>();
            int maxCols = 0;
            bool hasContent = false;

            foreach (TableRow tr in tbl.Elements<TableRow>())
            {
                List<TableCell> cells = tr.Elements<TableCell>().ToList();
                if (cells.Count == 0)
                {
                    continue;
                }

                int rowIndex = rawRows.Count;
                var line = new List<string>();
                foreach (TableCell tc in cells)
                {
                    int col = line.Count;
                    int span = TableStyleRules.ClampSpan(ReadGridSpan(tc));
                    VerticalRole role = ReadVerticalRole(tc);
                    string text = ExtractCellText(tc);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        hasContent = true;
                    }

                    int open = -1;
                    bool continued = role == VerticalRole.Continue && openVertical.TryGetValue(col, out open);
                    if (continued)
                    {
                        merges[open] = merges[open] with { EndRow = rowIndex };
                    }
                    else if (role == VerticalRole.Restart)
                    {
                        merges.Add(new TableMergeRange(rowIndex, col, rowIndex, col + span - 1));
                        int index = merges.Count - 1;
                        for (int k = 0; k < span; k++)
                        {
                            openVertical[col + k] = index;
                        }
                    }
                    else
                    {
                        for (int k = 0; k < span; k++)
                        {
                            openVertical.Remove(col + k);
                        }

                        if (span > 1)
                        {
                            merges.Add(new TableMergeRange(rowIndex, col, rowIndex, col + span - 1));
                        }
                    }

                    line.Add(text);
                    for (int k = 1; k < span; k++)
                    {
                        line.Add(string.Empty);
                    }

                    TableCellStyle? style = continued ? null : ReadCellStyle(tc, rowIndex, col);
                    if (style != null)
                    {
                        cellStyles[(rowIndex, col)] = style;
                    }
                }

                if (line.Count > maxCols)
                {
                    maxCols = line.Count;
                }

                rawRows.Add(line);
            }

            if (maxCols == 0 || !hasContent)
            {
                return null;
            }

            var normalized = new List<IReadOnlyList<string>>(rawRows.Count);
            foreach (List<string> source in rawRows)
            {
                var padded = new List<string>(maxCols);
                for (int c = 0; c < maxCols; c++)
                {
                    padded.Add(c < source.Count ? source[c] : string.Empty);
                }

                normalized.Add(padded);
            }

            return new TableData("표 " + ordinal, normalized, maxCols)
            {
                Merges = merges.Where(TableStyleRules.IsSpanning).ToList(),
                CellStyles = cellStyles,
            };
        }

        private enum VerticalRole
        {
            None,
            Restart,
            Continue,
        }

        private static int ReadGridSpan(TableCell tc)
        {
            int? value = tc.TableCellProperties?.GridSpan?.Val?.Value;
            return value ?? 1;
        }

        private static VerticalRole ReadVerticalRole(TableCell tc)
        {
            VerticalMerge? vm = tc.TableCellProperties?.VerticalMerge;
            if (vm == null)
            {
                return VerticalRole.None;
            }

            if (vm.Val == null)
            {
                return VerticalRole.Continue;
            }

            return vm.Val.Value == MergedCellValues.Restart ? VerticalRole.Restart : VerticalRole.Continue;
        }

                private static TableCellStyle? ReadCellStyle(TableCell tc, int row, int col)
        {
            try
            {
                uint? fill = TableStyleRules.FillOrNull(TableStyleRules.ParseHexRgb(tc.TableCellProperties?.Shading?.Fill?.Value));

                bool allBold = true;
                bool anyText = false;
                bool textTaken = false;
                uint? text = null;
                foreach (Run run in tc.Descendants<Run>())
                {
                    if (!RunHasText(run))
                    {
                        continue;
                    }

                    anyText = true;
                    if (!IsBoldRun(run))
                    {
                        allBold = false;
                    }

                    if (!textTaken)
                    {
                        textTaken = true;
                        text = TableStyleRules.TextOrNull(TableStyleRules.ParseHexRgb(run.RunProperties?.Color?.Val?.Value));
                    }
                }

                return TableStyleRules.Make(row, col, allBold && anyText, fill, text, ReadCellAlign(tc));
            }
            catch (Exception)
            {
                return null;
            }
        }

                private static TableCellAlign ReadCellAlign(TableCell tc)
        {
            Paragraph? first = null;
            foreach (Paragraph p in tc.Elements<Paragraph>())
            {
                first ??= p;
                if (ParagraphHasText(p))
                {
                    return JustificationOf(p);
                }
            }

            return first == null ? TableCellAlign.Default : JustificationOf(first);
        }

        private static TableCellAlign JustificationOf(Paragraph p)
        {
            JustificationValues? value = p.ParagraphProperties?.Justification?.Val?.Value;
            if (value == JustificationValues.Left)
            {
                return TableCellAlign.Left;
            }

            if (value == JustificationValues.Center)
            {
                return TableCellAlign.Center;
            }

            if (value == JustificationValues.Right)
            {
                return TableCellAlign.Right;
            }

            return TableCellAlign.Default;
        }

        private static bool ParagraphHasText(Paragraph p)
        {
            return p.Descendants<Text>().Any(t => !string.IsNullOrWhiteSpace(t.Text));
        }

        private static bool RunHasText(Run run)
        {
            return run.Descendants<Text>().Any(t => !string.IsNullOrWhiteSpace(t.Text));
        }

        private static bool IsBoldRun(Run run)
        {
            Bold? bold = run.RunProperties?.Bold;
            if (bold == null)
            {
                return false;
            }

            var val = bold.Val;
            return val == null || val.Value;
        }

        private static string ExtractCellText(TableCell tc)
        {
            var sb = new StringBuilder();
            bool firstPara = true;
            foreach (Paragraph p in tc.Elements<Paragraph>())
            {
                if (!firstPara && sb.Length > 0)
                {
                    sb.Append('\n');
                }

                firstPara = false;
                foreach (var el in p.Descendants())
                {
                    if (el is Text t)
                    {
                        sb.Append(t.Text);
                    }
                    else if (el is TabChar)
                    {
                        sb.Append('\t');
                    }
                    else if (el is Break)
                    {
                        sb.Append('\n');
                    }
                }
            }

            return sb.ToString().Trim();
        }

        private static void AppendBodyText(OpenXmlElement element, StringBuilder sb)
        {
            if (element is Paragraph paragraph)
            {
                if (sb.Length > 0)
                {
                    sb.Append('\n');
                }

                AppendParagraphContents(paragraph, sb);
                return;
            }

            if (element is Table table)
            {
                bool firstRow = true;
                foreach (TableRow row in table.Elements<TableRow>())
                {
                    if (!firstRow)
                    {
                        sb.Append('\n');
                    }
                    else if (sb.Length > 0 && sb[sb.Length - 1] != '\n')
                    {
                        sb.Append('\n');
                    }

                    string[] cells = row.Elements<TableCell>()
                        .Select(cell => ExtractCellText(cell)
                            .Replace("\r\n", " ")
                            .Replace('\r', ' ')
                            .Replace('\n', ' '))
                        .ToArray();
                    sb.Append(string.Join(" | ", cells));
                    firstRow = false;
                }

                return;
            }

            foreach (OpenXmlElement child in element.ChildElements)
            {
                AppendBodyText(child, sb);
            }
        }

        private static void AppendParagraphContents(Paragraph paragraph, StringBuilder sb)
        {
            foreach (OpenXmlElement element in paragraph.Descendants())
            {
                if (element is Text text)
                {
                    sb.Append(text.Text);
                }
                else if (element is TabChar)
                {
                    sb.Append('\t');
                }
                else if (element is Break)
                {
                    sb.Append('\n');
                }
            }
        }
    }
}
