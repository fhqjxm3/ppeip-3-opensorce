using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace DocStamp.Core
{
        public static class HwpxTextReader
    {
        private const string ParaNs = "http://www.hancom.co.kr/hwpml/2011/paragraph";

        public static int CountSections(string path)
        {
            int count = 0;
            foreach (string name in SectionEntryNames(path))
            {
                GC.KeepAlive(name);
                count++;
            }

            return count;
        }

        public static IReadOnlyList<string> ReadSectionTexts(string path)
        {
            var result = new List<string>();
            foreach (string entryName in SectionEntryNames(path))
            {
                result.Add(ReadEntryText(path, entryName));
            }

            return result;
        }

        public static string ExtractText(string path)
        {
            var sb = new StringBuilder();
            foreach (string text in ReadSectionTexts(path))
            {
                if (sb.Length > 0)
                {
                    sb.Append("\n\n");
                }

                sb.Append(text);
            }

            return sb.ToString();
        }

        public static IReadOnlyList<TableData> ExtractTables(string path)
        {
            var tables = new List<TableData>();
            HwpxStyleMaps styles = LoadStyleMaps(path);
            foreach (string entryName in SectionEntryNames(path))
            {
                ExtractTablesFromEntry(path, entryName, styles, tables);
            }

            return tables;
        }

                private sealed class HwpxStyleMaps
        {
            public Dictionary<string, bool> CharBold { get; } = new Dictionary<string, bool>(StringComparer.Ordinal);

            public Dictionary<string, uint?> CharText { get; } = new Dictionary<string, uint?>(StringComparer.Ordinal);

            public Dictionary<string, TableCellAlign> ParaAlign { get; } = new Dictionary<string, TableCellAlign>(StringComparer.Ordinal);

            public Dictionary<string, uint?> BorderFace { get; } = new Dictionary<string, uint?>(StringComparer.Ordinal);
        }

                private sealed class HwpxCell
        {
            public string Text { get; set; } = string.Empty;

            public int ColAddr { get; set; } = -1;

            public int ColSpan { get; set; } = 1;

            public int RowSpan { get; set; } = 1;

            public bool Bold { get; set; }

            public uint? TextRgb { get; set; }

            public uint? FillRgb { get; set; }

            public TableCellAlign Align { get; set; }
        }

                private sealed class CellScan
        {
            public string? BorderRef { get; set; }

            public int ColAddr { get; set; } = -1;

            public int ColSpan { get; set; } = 1;

            public int RowSpan { get; set; } = 1;

            public string? CurrentCharRef { get; set; }

            public List<string?> ParaRefs { get; } = new List<string?>();

            public List<bool> ParaHasText { get; } = new List<bool>();

            public List<string?> TextRunRefs { get; } = new List<string?>();
        }

        private sealed class TableBuildState
        {
            public List<List<HwpxCell>> Rows { get; } = new List<List<HwpxCell>>();

            public List<HwpxCell>? CurrentRow;

            public StringBuilder? CurrentCell;

            public bool CellHasParagraph;

            public CellScan? Scan;
        }

        private sealed class TextTableState
        {
            public StringBuilder Text { get; } = new StringBuilder();

            public List<string>? CurrentRow;

            public StringBuilder? CurrentCell;

            public bool CellHasParagraph;
        }

        private static void ExtractTablesFromEntry(string path, string entryName, HwpxStyleMaps styles, List<TableData> output)
        {
            try
            {
                using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
                {
                    var entry = zip.GetEntry(entryName);
                    if (entry == null)
                    {
                        return;
                    }

                    using (var es = entry.Open())
                    using (var reader = XmlReader.Create(es, new XmlReaderSettings { IgnoreWhitespace = true, DtdProcessing = DtdProcessing.Prohibit }))
                    {
                        var stack = new Stack<TableBuildState>();
                        while (reader.Read())
                        {
                            if (reader.NodeType == XmlNodeType.Element)
                            {
                                string local = reader.LocalName;
                                bool isEmpty = reader.IsEmptyElement;
                                if (local == "tbl")
                                {
                                    if (!isEmpty)
                                    {
                                        stack.Push(new TableBuildState());
                                    }
                                    continue;
                                }

                                if (stack.Count == 0)
                                {
                                    continue;
                                }

                                var top = stack.Peek();
                                if (local == "tr")
                                {
                                    if (!isEmpty)
                                    {
                                        top.CurrentRow = new List<HwpxCell>();
                                    }
                                }
                                else if (local == "tc" && top.CurrentRow != null)
                                {
                                    if (isEmpty)
                                    {
                                        top.CurrentRow.Add(new HwpxCell());
                                    }
                                    else
                                    {
                                        top.CurrentCell = new StringBuilder();
                                        top.CellHasParagraph = false;
                                        top.Scan = new CellScan { BorderRef = reader.GetAttribute("borderFillIDRef") };
                                    }
                                }
                                else if (local == "p" && top.CurrentCell != null)
                                {
                                    if (!isEmpty)
                                    {
                                        if (top.CellHasParagraph && top.CurrentCell.Length > 0)
                                        {
                                            top.CurrentCell.Append('\n');
                                        }

                                        top.CellHasParagraph = true;
                                        if (top.Scan != null)
                                        {
                                            top.Scan.ParaRefs.Add(reader.GetAttribute("paraPrIDRef"));
                                            top.Scan.ParaHasText.Add(false);
                                        }
                                    }
                                }
                                else if (local == "run" && top.Scan != null && !isEmpty)
                                {
                                    top.Scan.CurrentCharRef = reader.GetAttribute("charPrIDRef");
                                }
                                else if (local == "cellAddr" && top.Scan != null)
                                {
                                    top.Scan.ColAddr = TableStyleRules.ParseIntOr(reader.GetAttribute("colAddr"), -1);
                                }
                                else if (local == "cellSpan" && top.Scan != null)
                                {
                                    top.Scan.ColSpan = TableStyleRules.ClampSpan(TableStyleRules.ParseIntOr(reader.GetAttribute("colSpan"), 1));
                                    top.Scan.RowSpan = TableStyleRules.ClampSpan(TableStyleRules.ParseIntOr(reader.GetAttribute("rowSpan"), 1));
                                }
                                else if (local == "t" && top.CurrentCell != null && !isEmpty)
                                {
                                    string ns = reader.NamespaceURI;
                                    if (string.IsNullOrEmpty(ns) || ns == ParaNs || ns.IndexOf("hwpml", StringComparison.OrdinalIgnoreCase) >= 0)
                                    {
                                        string piece = ReadTextElementContent(reader, tabReplacement: " ");
                                        top.CurrentCell.Append(piece);
                                        if (top.Scan != null && piece.Trim().Length > 0)
                                        {
                                            top.Scan.TextRunRefs.Add(top.Scan.CurrentCharRef);
                                            if (top.Scan.ParaHasText.Count > 0)
                                            {
                                                top.Scan.ParaHasText[top.Scan.ParaHasText.Count - 1] = true;
                                            }
                                        }
                                    }
                                }
                                else if (local == "lineBreak" && top.CurrentCell != null)
                                {
                                    top.CurrentCell.Append('\n');
                                }
                                else if ((local == "tab" || local == "fwSpace" || local == "nbSpace") && top.CurrentCell != null)
                                {
                                    top.CurrentCell.Append(' ');
                                }
                            }
                            else if (reader.NodeType == XmlNodeType.EndElement && stack.Count > 0)
                            {
                                string local = reader.LocalName;
                                var top = stack.Peek();
                                if (local == "tc" && top.CurrentRow != null && top.CurrentCell != null)
                                {
                                    top.CurrentRow.Add(BuildCell(top.CurrentCell.ToString().Trim(), top.Scan, styles));
                                    top.CurrentCell = null;
                                    top.Scan = null;
                                }
                                else if (local == "tr" && top.CurrentRow != null)
                                {
                                    if (top.CurrentRow.Count > 0)
                                    {
                                        top.Rows.Add(top.CurrentRow);
                                    }

                                    top.CurrentRow = null;
                                }
                                else if (local == "tbl")
                                {
                                    stack.Pop();
                                    FinalizeHwpxTable(top.Rows, output);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
            }
        }

                private static HwpxCell BuildCell(string text, CellScan? scan, HwpxStyleMaps styles)
        {
            var cell = new HwpxCell { Text = text };
            if (scan == null)
            {
                return cell;
            }

            cell.ColAddr = scan.ColAddr;
            cell.ColSpan = scan.ColSpan;
            cell.RowSpan = scan.RowSpan;

            if (scan.BorderRef != null && styles.BorderFace.TryGetValue(scan.BorderRef, out uint? fill))
            {
                cell.FillRgb = fill;
            }

            if (scan.TextRunRefs.Count > 0)
            {
                bool allBold = true;
                foreach (string? runRef in scan.TextRunRefs)
                {
                    if (runRef == null || !styles.CharBold.TryGetValue(runRef, out bool bold) || !bold)
                    {
                        allBold = false;
                        break;
                    }
                }

                cell.Bold = allBold;
                string? firstRef = scan.TextRunRefs[0];
                if (firstRef != null && styles.CharText.TryGetValue(firstRef, out uint? textRgb))
                {
                    cell.TextRgb = textRgb;
                }
            }

            cell.Align = ResolveCellAlign(scan, styles);
            return cell;
        }

        private static TableCellAlign ResolveCellAlign(CellScan scan, HwpxStyleMaps styles)
        {
            int pick = scan.ParaHasText.IndexOf(true);
            if (pick < 0 && scan.ParaRefs.Count > 0)
            {
                pick = 0;
            }

            if (pick < 0)
            {
                return TableCellAlign.Default;
            }

            string? paraRef = scan.ParaRefs[pick];
            return paraRef != null && styles.ParaAlign.TryGetValue(paraRef, out TableCellAlign align)
                ? align
                : TableCellAlign.Default;
        }

                private static void FinalizeHwpxTable(List<List<HwpxCell>> rawRows, List<TableData> output)
        {
            if (rawRows.Count == 0)
            {
                return;
            }

            var placed = new List<(int Row, int Col, HwpxCell Cell)>();
            int maxCols = 0;
            bool hasContent = false;
            for (int r = 0; r < rawRows.Count; r++)
            {
                int running = 0;
                foreach (HwpxCell cell in rawRows[r])
                {
                    int col = cell.ColAddr >= 0 ? cell.ColAddr : running;
                    running = col + cell.ColSpan;
                    if (col < 0 || col >= TableStyleRules.MaxGridCols)
                    {
                        continue;
                    }

                    int span = Math.Min(cell.ColSpan, TableStyleRules.MaxGridCols - col);
                    placed.Add((r, col, cell));
                    maxCols = Math.Max(maxCols, col + span);
                    if (!string.IsNullOrWhiteSpace(cell.Text))
                    {
                        hasContent = true;
                    }
                }
            }

            if (maxCols == 0 || !hasContent)
            {
                return;
            }

            int rows = rawRows.Count;
            var grid = new List<List<string>>(rows);
            for (int r = 0; r < rows; r++)
            {
                grid.Add(Enumerable.Repeat(string.Empty, maxCols).ToList());
            }

            var merges = new List<TableMergeRange>();
            var cellStyles = new Dictionary<(int Row, int Col), TableCellStyle>();
            foreach (var p in placed)
            {
                grid[p.Row][p.Col] = p.Cell.Text;
                int endRow = Math.Min(rows - 1, p.Row + Math.Max(1, p.Cell.RowSpan) - 1);
                int endCol = Math.Min(maxCols - 1, p.Col + Math.Max(1, p.Cell.ColSpan) - 1);
                if (endRow > p.Row || endCol > p.Col)
                {
                    merges.Add(new TableMergeRange(p.Row, p.Col, endRow, endCol));
                }

                TableCellStyle? style = TableStyleRules.Make(p.Row, p.Col, p.Cell.Bold, p.Cell.FillRgb, p.Cell.TextRgb, p.Cell.Align);
                if (style != null)
                {
                    cellStyles[(p.Row, p.Col)] = style;
                }
            }

            var normalized = new List<IReadOnlyList<string>>(rows);
            foreach (List<string> line in grid)
            {
                normalized.Add(line);
            }

            output.Add(new TableData("표 " + (output.Count + 1), normalized, maxCols)
            {
                Merges = merges,
                CellStyles = cellStyles,
            });
        }

                private static HwpxStyleMaps LoadStyleMaps(string path)
        {
            var maps = new HwpxStyleMaps();
            try
            {
                using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
                {
                    var entry = zip.GetEntry("Contents/header.xml");
                    if (entry == null)
                    {
                        return maps;
                    }

                    using (var es = entry.Open())
                    using (var reader = XmlReader.Create(es, new XmlReaderSettings { IgnoreWhitespace = true, DtdProcessing = DtdProcessing.Prohibit }))
                    {
                        XDocument doc = XDocument.Load(reader);
                        foreach (XElement el in doc.Descendants())
                        {
                            string id = el.Attribute("id")?.Value ?? string.Empty;
                            if (id.Length == 0)
                            {
                                continue;
                            }

                            switch (el.Name.LocalName)
                            {
                                case "charPr":
                                    maps.CharBold[id] = el.Elements().Any(c => c.Name.LocalName == "bold");
                                    maps.CharText[id] = TableStyleRules.TextOrNull(TableStyleRules.ParseHexRgb(el.Attribute("textColor")?.Value));
                                    break;

                                case "paraPr":
                                    XElement? align = el.Elements().FirstOrDefault(c => c.Name.LocalName == "align");
                                    maps.ParaAlign[id] = TableStyleRules.AlignFromHorizontalName(align?.Attribute("horizontal")?.Value);
                                    break;

                                case "borderFill":
                                    XElement? brush = el.Descendants().FirstOrDefault(c => c.Name.LocalName == "winBrush");
                                    maps.BorderFace[id] = TableStyleRules.FillOrNull(TableStyleRules.ParseHexRgb(brush?.Attribute("faceColor")?.Value));
                                    break;
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
            }

            return maps;
        }

        public static IReadOnlyList<string> SectionEntryNames(string path)
        {
            var names = new List<string>();
            try
            {
                using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
                {
                    foreach (var entry in zip.Entries)
                    {
                        string full = entry.FullName.Replace('\\', '/');
                        if (full.StartsWith("Contents/section", StringComparison.OrdinalIgnoreCase)
                            && full.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                        {
                            names.Add(full);
                        }
                    }
                }
            }
            catch (Exception)
            {
            }

            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }

        private static string ReadEntryText(string path, string entryName)
        {
            try
            {
                using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
                {
                    var entry = zip.GetEntry(entryName);
                    if (entry == null)
                    {
                        return string.Empty;
                    }

                    using (var es = entry.Open())
                    using (var reader = XmlReader.Create(es, new XmlReaderSettings { IgnoreWhitespace = true, DtdProcessing = DtdProcessing.Prohibit }))
                    {
                        var sb = new StringBuilder();
                        bool paraHasContent = false;
                        var tables = new Stack<TextTableState>();
                        while (reader.Read())
                        {
                            if (reader.NodeType == XmlNodeType.Element)
                            {
                                string local = reader.LocalName;
                                bool isEmpty = reader.IsEmptyElement;
                                if (local == "tbl")
                                {
                                    if (tables.Count == 0 && sb.Length > 0 && sb[sb.Length - 1] != '\n')
                                    {
                                        sb.Append('\n');
                                        paraHasContent = false;
                                    }

                                    if (!isEmpty)
                                    {
                                        tables.Push(new TextTableState());
                                    }

                                    continue;
                                }

                                if (tables.Count > 0)
                                {
                                    TextTableState table = tables.Peek();
                                    if (local == "tr")
                                    {
                                        if (isEmpty)
                                        {
                                            table.Text.Append('\n');
                                        }
                                        else
                                        {
                                            table.CurrentRow = new List<string>();
                                        }
                                    }
                                    else if (local == "tc" && table.CurrentRow != null)
                                    {
                                        if (isEmpty)
                                        {
                                            table.CurrentRow.Add(string.Empty);
                                        }
                                        else
                                        {
                                            table.CurrentCell = new StringBuilder();
                                            table.CellHasParagraph = false;
                                        }
                                    }
                                    else if (local == "p" && table.CurrentCell != null && !isEmpty)
                                    {
                                        if (table.CellHasParagraph && table.CurrentCell.Length > 0)
                                        {
                                            AppendTableCellSpace(table.CurrentCell);
                                        }

                                        table.CellHasParagraph = true;
                                    }
                                    else if (local == "t" && table.CurrentCell != null && !isEmpty)
                                    {
                                        string ns = reader.NamespaceURI;
                                        if (string.IsNullOrEmpty(ns) || ns == ParaNs || ns.IndexOf("hwpml", StringComparison.OrdinalIgnoreCase) >= 0)
                                        {
                                            string piece = ReadTextElementContent(reader, tabReplacement: " ");
                                            AppendTableCellText(table.CurrentCell, piece);
                                        }
                                    }
                                    else if (local == "lineBreak" && table.CurrentCell != null)
                                    {
                                        AppendTableCellSpace(table.CurrentCell);
                                    }
                                    else if ((local == "tab" || local == "fwSpace" || local == "nbSpace") && table.CurrentCell != null)
                                    {
                                        table.CurrentCell.Append(' ');
                                    }

                                    continue;
                                }

                                if (local == "p")
                                {
                                    if (!isEmpty && sb.Length > 0 && paraHasContent)
                                    {
                                        sb.Append('\n');
                                        paraHasContent = false;
                                    }
                                }
                                else if (local == "t")
                                {
                                    string ns = reader.NamespaceURI;
                                    if (!isEmpty
                                        && (string.IsNullOrEmpty(ns) || ns == ParaNs || ns.IndexOf("hwpml", StringComparison.OrdinalIgnoreCase) >= 0))
                                    {
                                        string piece = ReadTextElementContent(reader, tabReplacement: "\t");
                                        if (piece.Length > 0)
                                        {
                                            sb.Append(piece);
                                            if (!string.IsNullOrWhiteSpace(piece))
                                            {
                                                paraHasContent = true;
                                            }
                                        }
                                    }
                                }
                                else if (local == "lineBreak")
                                {
                                    sb.Append('\n');
                                    paraHasContent = false;
                                }
                                else if (local == "tab")
                                {
                                    sb.Append('\t');
                                }
                                else if (local == "fwSpace" || local == "nbSpace")
                                {
                                    sb.Append(' ');
                                }
                            }
                            else if (reader.NodeType == XmlNodeType.EndElement && tables.Count > 0)
                            {
                                string local = reader.LocalName;
                                TextTableState table = tables.Peek();
                                if (local == "tc" && table.CurrentRow != null && table.CurrentCell != null)
                                {
                                    table.CurrentRow.Add(CollapseTableCellText(table.CurrentCell.ToString()));
                                    table.CurrentCell = null;
                                    table.CellHasParagraph = false;
                                }
                                else if (local == "tr" && table.CurrentRow != null)
                                {
                                    table.Text.Append(string.Join(" | ", table.CurrentRow));
                                    table.Text.Append('\n');
                                    table.CurrentRow = null;
                                }
                                else if (local == "tbl")
                                {
                                    tables.Pop();
                                    string nestedText = table.Text.ToString().Trim();
                                    if (tables.Count > 0)
                                    {
                                        TextTableState parent = tables.Peek();
                                        if (parent.CurrentCell != null && nestedText.Length > 0)
                                        {
                                            AppendTableCellSpace(parent.CurrentCell);
                                            AppendTableCellText(parent.CurrentCell, nestedText);
                                            AppendTableCellSpace(parent.CurrentCell);
                                        }
                                    }
                                    else
                                    {
                                        sb.Append(table.Text);
                                        paraHasContent = false;
                                    }
                                }
                            }
                        }

                        return sb.ToString().Trim();
                    }
                }
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static void AppendTableCellSpace(StringBuilder cell)
        {
            if (cell.Length > 0 && !char.IsWhiteSpace(cell[cell.Length - 1]))
            {
                cell.Append(' ');
            }
        }

        private static void AppendTableCellText(StringBuilder cell, string text)
        {
            foreach (char ch in text)
            {
                if (ch == '\r' || ch == '\n')
                {
                    AppendTableCellSpace(cell);
                }
                else
                {
                    cell.Append(ch);
                }
            }
        }

        private static string CollapseTableCellText(string text)
        {
            return text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
        }

                private static string ReadTextElementContent(XmlReader reader, string tabReplacement)
        {
            if (reader.IsEmptyElement)
            {
                return string.Empty;
            }

            var sb = new StringBuilder();
            using (XmlReader sub = reader.ReadSubtree())
            {
                while (sub.Read())
                {
                    if (sub.NodeType == XmlNodeType.Text
                        || sub.NodeType == XmlNodeType.CDATA
                        || sub.NodeType == XmlNodeType.SignificantWhitespace)
                    {
                        sb.Append(sub.Value);
                    }
                    else if (sub.NodeType == XmlNodeType.Element && sub.Depth > 0)
                    {
                        switch (sub.LocalName)
                        {
                            case "tab":
                                sb.Append(tabReplacement);
                                break;
                            case "lineBreak":
                                sb.Append('\n');
                                break;
                            case "fwSpace":
                            case "nbSpace":
                                sb.Append(' ');
                                break;
                            case "hyphen":
                                sb.Append('-');
                                break;
                        }
                    }
                }
            }

            return sb.ToString();
        }
    }
}
