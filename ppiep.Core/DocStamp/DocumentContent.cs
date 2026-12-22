using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using DocStamp.Core.Hwp5;

namespace DocStamp.Core
{
        public sealed class RichRun
    {
        public string Text { get; set; } = string.Empty;
        public bool Bold { get; set; }
        public bool Italic { get; set; }
        public bool Underline { get; set; }
        public double FontSizePt { get; set; }
        public string ColorHex { get; set; } = "#000000";
    }

    public sealed class RichParagraph
    {
        public List<RichRun> Runs { get; } = new List<RichRun>();
        public int Align { get; set; }
        public string Text
        {
            get
            {
                var sb = new System.Text.StringBuilder();
                foreach (RichRun r in Runs)
                {
                    sb.Append(r.Text);
                }

                return sb.ToString();
            }
        }
    }

    public sealed class RichTable
    {
        public List<List<string>> Rows { get; } = new List<List<string>>();
        public int Columns { get; set; }

                public IReadOnlyList<TableMergeRange> Merges { get; set; } = Array.Empty<TableMergeRange>();

                public IReadOnlyDictionary<(int Row, int Col), TableCellStyle> CellStyles { get; set; } =
            new Dictionary<(int Row, int Col), TableCellStyle>();
    }

    public abstract class RichBlock
    {
    }

    public sealed class RichParaBlock : RichBlock
    {
        public RichParagraph Paragraph { get; set; } = new RichParagraph();
    }

    public sealed class RichTableBlock : RichBlock
    {
        public RichTable Table { get; set; } = new RichTable();
    }

    public sealed class DocumentContent
    {
        public string FileName { get; set; } = string.Empty;
        public DocKind Kind { get; set; }
        public List<RichBlock> Blocks { get; } = new List<RichBlock>();
        public string? Note { get; set; }
        public bool HasNote { get { return !string.IsNullOrWhiteSpace(Note); } }
        public bool Formatted { get; set; }

        public int ParagraphCount { get; set; }
        public int TableCount { get; set; }
        public int RunCount { get; set; }
    }

        public static class DocumentContentBuilder
    {
        public static DocumentContent Build(string path, bool preserveFormatting)
            => Build(path, preserveFormatting, null);

        public static DocumentContent Build(string path, bool preserveFormatting, string? sheetName)
        {
            DocKind kind = DocumentProbe.Detect(path);
            var content = new DocumentContent
            {
                FileName = Path.GetFileName(path),
                Kind = kind,
            };

            switch (kind)
            {
                case DocKind.Hwp:
                    BuildHwp(path, preserveFormatting, content);
                    break;

                case DocKind.Xlsx:
                    BuildXlsx(path, sheetName, content);
                    break;

                case DocKind.Hwpx:
                    BuildHwpx(path, content);
                    break;

                case DocKind.Docx:
                    BuildDocx(path, content);
                    break;

                case DocKind.Image:
                {
                    var p = new RichParagraph();
                    p.Runs.Add(new RichRun { Text = "[도장/이미지] " + Path.GetFileName(path), Bold = true });
                    content.Blocks.Add(new RichParaBlock { Paragraph = p });
                    content.ParagraphCount = 1;
                    content.RunCount = 1;
                    break;
                }

                default:
                    BuildText(path, content);
                    break;
            }

            return content;
        }

        public static IReadOnlyList<TableData> ExtractTables(
            string path,
            DocKind kind,
            bool preserveFormatting,
            string? sheetName = null,
            string? fallbackPageText = null)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return Array.Empty<TableData>();
            }

            switch (kind)
            {
                case DocKind.Hwpx:
                    return HwpxTextReader.ExtractTables(path);

                case DocKind.Docx:
                    return DocxTextReader.ExtractTables(path);

                case DocKind.Hwp:
                {
                    DocumentContent content = Build(path, true, sheetName);
                    var list = new List<TableData>();
                    foreach (RichBlock block in content.Blocks)
                    {
                        if (block is RichTableBlock tb && tb.Table.Rows.Count > 0 && tb.Table.Columns > 0)
                        {
                            list.Add(ToTableData("표 " + (list.Count + 1), tb.Table));
                        }
                    }

                    if (list.Count > 0)
                    {
                        return list;
                    }

                    break;
                }

                case DocKind.Xlsx:
                {
                    TableData xlsx = XlsxReader.Read(path, sheetName);
                    return xlsx.RowCount > 0 && xlsx.ColumnCount > 0
                        ? new[] { xlsx }
                        : Array.Empty<TableData>();
                }
            }

            TableData? single = ExtractBestTableCore(path, kind, preserveFormatting, sheetName, fallbackPageText);
            return single != null ? new[] { single } : Array.Empty<TableData>();
        }

        public static TableData? ExtractBestTable(
            string path,
            DocKind kind,
            bool preserveFormatting,
            string? sheetName = null,
            string? fallbackPageText = null)
            => ExtractBestTableWithNote(path, kind, preserveFormatting, sheetName, fallbackPageText, out _);

                public static TableData? ExtractBestTableWithNote(
            string path,
            DocKind kind,
            bool preserveFormatting,
            string? sheetName,
            string? fallbackPageText,
            out string? note)
        {
            TableData? table = ExtractBestTableCore(path, kind, preserveFormatting, sheetName, fallbackPageText);
            note = null;
            if (table == null && kind == DocKind.Xlsx && !string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                TableData probe = XlsxReader.Read(path, sheetName);
                if (probe.HasNote)
                {
                    note = probe.Note;
                }
            }

            return table;
        }

        private static TableData? ExtractBestTableCore(
            string path,
            DocKind kind,
            bool preserveFormatting,
            string? sheetName,
            string? fallbackPageText)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return null;
            }

            switch (kind)
            {
                case DocKind.Image:
                {
                    long sizeBytes = new FileInfo(path).Length;
                    var imgRows = new List<IReadOnlyList<string>>
                    {
                        new[] { "항목", "내용" },
                        new[] { "파일명", Path.GetFileName(path) },
                        new[] { "형식", "도장/이미지" },
                        new[] { "크기(Bytes)", sizeBytes.ToString() },
                    };
                    return new TableData("이미지 정보", imgRows, 2);
                }

                case DocKind.Xlsx:
                {
                    TableData xlsx = XlsxReader.Read(path, sheetName);
                    return xlsx.RowCount > 0 && xlsx.ColumnCount > 0 ? xlsx : null;
                }

                case DocKind.Hwp:
                {
                    DocumentContent content = Build(path, true, sheetName);
                    RichTable? best = null;
                    foreach (RichBlock block in content.Blocks)
                    {
                        if (block is RichTableBlock tb && tb.Table.Rows.Count > 0 && tb.Table.Columns > 0)
                        {
                            if (tb.Table.Rows.Count >= 2)
                            {
                                best = tb.Table;
                                break;
                            }

                            best ??= tb.Table;
                        }
                    }

                    if (best != null)
                    {
                        return ToTableData(Path.GetFileNameWithoutExtension(path), best);
                    }

                    break;
                }

                case DocKind.Hwpx:
                {
                    IReadOnlyList<TableData> tables = HwpxTextReader.ExtractTables(path);
                    if (tables.Count > 0) return tables[0];
                    break;
                }

                case DocKind.Docx:
                {
                    IReadOnlyList<TableData> tables = DocxTextReader.ExtractTables(path);
                    if (tables.Count > 0) return tables[0];
                    break;
                }
            }

            string text = fallbackPageText ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text))
            {
                LoadedDocument loaded = DocumentLoader.Load(path, preserveFormatting);
                if (loaded.Pages.Count > 0)
                {
                    text = loaded.Pages[0];
                }
            }

            return ParseTextAsTable(text, Path.GetFileNameWithoutExtension(path));
        }

        private static TableData ToTableData(string sheetName, RichTable rich)
        {
            int cols = Math.Max(1, rich.Columns);
            var rows = new List<IReadOnlyList<string>>(rich.Rows.Count);
            foreach (List<string> row in rich.Rows)
            {
                var line = new List<string>(cols);
                for (int c = 0; c < cols; c++)
                {
                    line.Add(c < row.Count ? row[c] : string.Empty);
                }

                rows.Add(line);
            }

            return new TableData(sheetName, rows, cols)
            {
                Merges = rich.Merges,
                CellStyles = rich.CellStyles,
            };
        }

        private static TableData? ParseTextAsTable(string text, string title)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            var rawLines = new List<string>();
            foreach (string line in normalized.Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.Length > 0)
                {
                    rawLines.Add(trimmed);
                    if (rawLines.Count >= 200) break;
                }
            }

            if (rawLines.Count == 0)
            {
                return null;
            }

            var splitRows = new List<string[]>();
            int maxCols = 1;
            int multiColLines = 0;
            foreach (string line in rawLines)
            {
                string[] parts;
                if (line.IndexOf('\t') >= 0)
                {
                    parts = line.Split('\t');
                }
                else if (line.IndexOf('|') >= 0)
                {
                    parts = line.Split('|');
                }
                else
                {
                    parts = Regex.Split(line, @"\s{2,}");
                }

                for (int i = 0; i < parts.Length; i++)
                {
                    parts[i] = parts[i].Trim();
                }

                if (parts.Length > 1)
                {
                    multiColLines++;
                    if (parts.Length > maxCols) maxCols = parts.Length;
                }

                splitRows.Add(parts);
            }

            var tableRows = new List<IReadOnlyList<string>>();
            if (multiColLines >= 2 && maxCols > 1)
            {
                foreach (string[] parts in splitRows)
                {
                    var row = new List<string>(maxCols);
                    for (int c = 0; c < maxCols; c++)
                    {
                        row.Add(c < parts.Length ? parts[c] : string.Empty);
                    }

                    tableRows.Add(row);
                }

                return new TableData(string.IsNullOrWhiteSpace(title) ? "문서" : title, tableRows, maxCols);
            }

            tableRows.Add(new[] { "번호", "내용" });
            for (int i = 0; i < rawLines.Count; i++)
            {
                tableRows.Add(new[] { (i + 1).ToString(), rawLines[i] });
            }

            return new TableData(string.IsNullOrWhiteSpace(title) ? "문서" : title, tableRows, 2);
        }

        private static void BuildHwp(string path, bool preserveFormatting, DocumentContent content)
        {
            try
            {
                Hwp5ConversionResult conv = Hwp5ToHwpxConverter.EnsureConverted(
                    path, new Hwp5ConversionOptions { PreserveFormatting = preserveFormatting });
                content.Note = conv.Summary;

                if (preserveFormatting)
                {
                    content.Formatted = true;
                    Hwp5FormattedDocument doc = Hwp5FormattedReader.Read(path);
                    foreach (Hwp5SectionModel section in doc.Sections)
                    {
                        AppendBlocks(doc, section.Blocks, content);
                    }
                }
                else
                {
                    foreach (string text in HwpxTextReader.ReadSectionTexts(conv.HwpxPath))
                    {
                        AppendPlainText(text, content);
                    }
                }
            }
            catch (Exception ex)
            {
                content.Note = "HWP 변환 실패: " + ex.Message;
                AppendPlainText("HWP 5.0 자동 변환에 실패했습니다: " + ex.Message, content);
            }
        }

        private static void AppendBlocks(Hwp5FormattedDocument doc, IReadOnlyList<Hwp5Block> blocks, DocumentContent content)
        {
            foreach (Hwp5Block block in blocks)
            {
                if (block is Hwp5ParaBlock pb)
                {
                    content.Blocks.Add(new RichParaBlock { Paragraph = ToParagraph(doc, pb.Paragraph) });
                    content.ParagraphCount++;
                    content.RunCount += pb.Paragraph.Runs.Count;
                }
                else if (block is Hwp5TableBlock tb)
                {
                    AppendHwpTable(doc, tb, content);
                }
            }
        }

                private static void AppendHwpTable(Hwp5FormattedDocument doc, Hwp5TableBlock tb, DocumentContent content)
        {
            var placed = new List<Hwp5Cell>();
            int rowCount = 0;
            int colCount = Math.Max(1, tb.Cols);
            foreach (Hwp5Cell cell in tb.Cells)
            {
                if (cell.Row < 0 || cell.Col < 0 || cell.Row >= TableStyleRules.MaxGridRows || cell.Col >= TableStyleRules.MaxGridCols)
                {
                    continue;
                }

                placed.Add(cell);
                rowCount = Math.Max(rowCount, cell.Row + Math.Max(1, cell.RowSpan));
                colCount = Math.Max(colCount, cell.Col + Math.Max(1, cell.ColSpan));
            }

            rowCount = Math.Min(rowCount, TableStyleRules.MaxGridRows);
            colCount = Math.Min(colCount, TableStyleRules.MaxGridCols);

            var grid = new List<List<string>>(rowCount);
            for (int r = 0; r < rowCount; r++)
            {
                grid.Add(Enumerable.Repeat(string.Empty, colCount).ToList());
            }

            var merges = new List<TableMergeRange>();
            var cellStyles = new Dictionary<(int Row, int Col), TableCellStyle>();
            foreach (Hwp5Cell cell in placed.OrderBy(c => c.Row).ThenBy(c => c.Col))
            {
                if (cell.Row >= rowCount || cell.Col >= colCount)
                {
                    continue;
                }

                grid[cell.Row][cell.Col] = cell.Text;
                int endRow = Math.Min(rowCount - 1, cell.Row + Math.Max(1, cell.RowSpan) - 1);
                int endCol = Math.Min(colCount - 1, cell.Col + Math.Max(1, cell.ColSpan) - 1);
                if (endRow > cell.Row || endCol > cell.Col)
                {
                    merges.Add(new TableMergeRange(cell.Row, cell.Col, endRow, endCol));
                }

                TableCellStyle? style = ReadHwpCellStyle(doc, cell);
                if (style != null)
                {
                    cellStyles[(cell.Row, cell.Col)] = style;
                }
            }

            var table = new RichTable { Columns = colCount, Merges = merges, CellStyles = cellStyles };
            foreach (List<string> line in grid)
            {
                table.Rows.Add(line);
            }

            content.Blocks.Add(new RichTableBlock { Table = table });
            content.TableCount++;
        }

                private static TableCellStyle? ReadHwpCellStyle(Hwp5FormattedDocument doc, Hwp5Cell cell)
        {
            try
            {
                bool allBold = true;
                bool anyText = false;
                bool textTaken = false;
                uint? text = null;
                Hwp5Paragraph? firstTextPara = null;
                Hwp5Paragraph? firstPara = null;
                foreach (Hwp5Paragraph para in cell.Paragraphs)
                {
                    firstPara ??= para;
                    foreach (Hwp5Run run in para.Runs)
                    {
                        if (string.IsNullOrWhiteSpace(run.Text))
                        {
                            continue;
                        }

                        anyText = true;
                        firstTextPara ??= para;
                        Hwp5CharShape? cs = run.CharShapeId >= 0 && run.CharShapeId < doc.CharShapes.Count
                            ? doc.CharShapes[run.CharShapeId]
                            : null;
                        if (cs == null || !cs.Bold)
                        {
                            allBold = false;
                        }

                        if (!textTaken)
                        {
                            textTaken = true;
                            text = TableStyleRules.TextOrNull(TableStyleRules.HwpColorOrNull(cs?.TextColor ?? 0u));
                        }
                    }
                }

                uint? fill = null;
                Hwp5BorderFill? border = doc.BorderFills.FirstOrDefault(b => b.Id == cell.BorderFillId);
                if (border != null)
                {
                    fill = TableStyleRules.FillOrNull(TableStyleRules.HwpColorOrNull(border.FaceColor ?? 0xFFFFFFFFu));
                }

                Hwp5Paragraph? alignPara = firstTextPara ?? firstPara;
                TableCellAlign align = alignPara == null
                    ? TableCellAlign.Default
                    : TableStyleRules.AlignFromHwpCode(ParaAlignOf(doc, alignPara.ParaShapeId));
                return TableStyleRules.Make(cell.Row, cell.Col, anyText && allBold, fill, text, align);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static RichParagraph ToParagraph(Hwp5FormattedDocument doc, Hwp5Paragraph source)
        {
            var para = new RichParagraph { Align = ParaAlignOf(doc, source.ParaShapeId) };
            foreach (Hwp5Run run in source.Runs)
            {
                Hwp5CharShape? cs = null;
                if (run.CharShapeId >= 0 && run.CharShapeId < doc.CharShapes.Count)
                {
                    cs = doc.CharShapes[run.CharShapeId];
                }

                para.Runs.Add(new RichRun
                {
                    Text = run.Text,
                    Bold = cs != null && cs.Bold,
                    Italic = cs != null && cs.Italic,
                    Underline = cs != null && cs.Underline,
                    FontSizePt = cs != null ? cs.HeightHundredthPt / 100.0 : 0,
                    ColorHex = cs != null ? UnicodeText.HwpColorToHex(cs.TextColor) : "#000000",
                });
            }

            if (para.Runs.Count == 0)
            {
                para.Runs.Add(new RichRun { Text = string.Empty });
            }

            return para;
        }

        private static int ParaAlignOf(Hwp5FormattedDocument doc, int paraShapeId)
        {
            if (paraShapeId >= 0 && paraShapeId < doc.ParaShapes.Count)
            {
                return doc.ParaShapes[paraShapeId].Align;
            }

            return 0;
        }

        private static void BuildXlsx(string path, string? sheetName, DocumentContent content)
        {
            TableData table = XlsxReader.Read(path, sheetName);

            if (table.HasNote)
            {
                content.Note = table.Note;
                content.TableCount = 0;
                return;
            }

            var rich = new RichTable { Columns = Math.Max(1, table.ColumnCount), Merges = table.Merges, CellStyles = table.CellStyles };
            foreach (IReadOnlyList<string> row in table.Rows)
            {
                var line = new List<string>();
                foreach (string cell in row)
                {
                    line.Add(cell);
                }

                rich.Rows.Add(line);
            }

            content.Blocks.Add(new RichTableBlock { Table = rich });
            content.TableCount = 1;
            content.Note = "Excel (ClosedXML): " + table.SheetName;
        }

        private static void BuildHwpx(string path, DocumentContent content)
        {
            foreach (string page in HwpxTextReader.ReadSectionTexts(path))
            {
                AppendPlainText(page, content);
            }

            IReadOnlyList<TableData> tables = HwpxTextReader.ExtractTables(path);
            AppendTables(tables, content);
            content.Formatted = tables.Count > 0;
            content.Note = tables.Count > 0
                ? $"HWPX (자체 파서 · 표 {tables.Count}개)"
                : "HWPX (자체 파서)";
        }

        private static void BuildDocx(string path, DocumentContent content)
        {
            AppendPlainText(DocxTextReader.ExtractText(path), content);
            IReadOnlyList<TableData> tables = DocxTextReader.ExtractTables(path);
            AppendTables(tables, content);
            content.Formatted = tables.Count > 0;
            content.Note = tables.Count > 0
                ? $"DOCX (OpenXml · 표 {tables.Count}개)"
                : "DOCX (OpenXml)";
        }

        private static void AppendTables(IReadOnlyList<TableData> tables, DocumentContent content)
        {
            foreach (TableData table in tables)
            {
                var rich = new RichTable { Columns = Math.Max(1, table.ColumnCount), Merges = table.Merges, CellStyles = table.CellStyles };
                foreach (IReadOnlyList<string> row in table.Rows)
                {
                    var line = new List<string>(row.Count);
                    foreach (string cell in row)
                    {
                        line.Add(cell);
                    }

                    rich.Rows.Add(line);
                }

                content.Blocks.Add(new RichTableBlock { Table = rich });
                content.TableCount++;
            }
        }

        private static void BuildText(string path, DocumentContent content)
        {
            LoadedDocument loaded = DocumentLoader.Load(path);
            content.Note = loaded.Note;
            foreach (string page in loaded.Pages)
            {
                AppendPlainText(page, content);
            }
        }

        private static void AppendPlainText(string text, DocumentContent content)
        {
            string normalized = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
            foreach (string line in normalized.Split('\n'))
            {
                var para = new RichParagraph();
                para.Runs.Add(new RichRun { Text = line });
                content.Blocks.Add(new RichParaBlock { Paragraph = para });
                content.ParagraphCount++;
                content.RunCount++;
            }
        }
    }
}