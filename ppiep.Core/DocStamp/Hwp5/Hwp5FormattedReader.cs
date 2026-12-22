using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace DocStamp.Core.Hwp5
{
    public sealed class Hwp5CharShape
    {
        public int Id { get; set; }
        public int HeightHundredthPt { get; set; } = 1000;
        public bool Bold { get; set; }
        public bool Italic { get; set; }
        public bool Underline { get; set; }
        public bool Strikeout { get; set; }
        public uint TextColor { get; set; }
        public uint UnderlineColor { get; set; }
        public int FaceIdHangul { get; set; }

        public string Key
        {
            get
            {
                return HeightHundredthPt + "|" + Bold + "|" + Italic + "|" + Underline + "|" + Strikeout
                       + "|" + TextColor + "|" + UnderlineColor;
            }
        }
    }

        public sealed class Hwp5BorderFill
    {
        public int Id { get; set; }
        public int[] Types { get; } = new int[4];
        public int[] Widths { get; } = new int[4];
        public uint[] Colors { get; } = new uint[4];

                public uint? FaceColor { get; set; }
    }

    public sealed class Hwp5ParaShape
    {
        public int Id { get; set; }
        public int Align { get; set; }
        public int LeftMargin { get; set; }
        public int RightMargin { get; set; }
        public int Indent { get; set; }
        public int SpaceBefore { get; set; }
        public int SpaceAfter { get; set; }
        public int LineSpacing { get; set; }

        public string Key
        {
            get
            {
                return Align + "|" + LeftMargin + "|" + RightMargin + "|" + Indent + "|" + SpaceBefore
                       + "|" + SpaceAfter + "|" + LineSpacing;
            }
        }
    }

    public sealed class Hwp5Run
    {
        public string Text { get; set; } = string.Empty;
        public int CharShapeId { get; set; }
    }

    public sealed class Hwp5Paragraph
    {
        public List<Hwp5Run> Runs { get; } = new List<Hwp5Run>();
        public int ParaShapeId { get; set; }
        public int StyleId { get; set; }

        public string Text
        {
            get
            {
                var sb = new StringBuilder();
                foreach (Hwp5Run r in Runs)
                {
                    sb.Append(r.Text);
                }

                return sb.ToString();
            }
        }
    }

    public abstract class Hwp5Block
    {
    }

    public sealed class Hwp5ParaBlock : Hwp5Block
    {
        public Hwp5Paragraph Paragraph { get; set; } = new Hwp5Paragraph();
    }

    public sealed class Hwp5Cell
    {
        public int Col { get; set; }
        public int Row { get; set; }
        public int ColSpan { get; set; } = 1;
        public int RowSpan { get; set; } = 1;
        public int Width { get; set; }
        public int Height { get; set; }
        public int BorderFillId { get; set; }
        public List<Hwp5Paragraph> Paragraphs { get; } = new List<Hwp5Paragraph>();

        public string Text
        {
            get
            {
                var sb = new StringBuilder();
                foreach (Hwp5Paragraph p in Paragraphs)
                {
                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }

                    sb.Append(p.Text);
                }

                return sb.ToString();
            }
        }
    }

    public sealed class Hwp5TableBlock : Hwp5Block
    {
        public int Rows { get; set; }
        public int Cols { get; set; }
        public int BorderFillId { get; set; }
        public List<Hwp5Cell> Cells { get; } = new List<Hwp5Cell>();
    }

    public sealed class Hwp5SectionModel
    {
        public string Name { get; set; } = string.Empty;
        public List<Hwp5Block> Blocks { get; } = new List<Hwp5Block>();
    }

        public sealed class Hwp5FormattedDocument
    {
        public List<Hwp5SectionModel> Sections { get; } = new List<Hwp5SectionModel>();
        public List<Hwp5CharShape> CharShapes { get; } = new List<Hwp5CharShape>();
        public List<Hwp5ParaShape> ParaShapes { get; } = new List<Hwp5ParaShape>();
        public List<string> FaceNames { get; } = new List<string>();
        public List<Hwp5BorderFill> BorderFills { get; } = new List<Hwp5BorderFill>();

        public int TableCount
        {
            get
            {
                int n = 0;
                foreach (Hwp5SectionModel s in Sections)
                {
                    foreach (Hwp5Block b in s.Blocks)
                    {
                        if (b is Hwp5TableBlock)
                        {
                            n++;
                        }
                    }
                }

                return n;
            }
        }
    }

        public static class Hwp5FormattedReader
    {
        private const int TagParaHeader = 0x42;
        private const int TagParaText = 0x43;
        private const int TagParaCharShape = 0x44;
        private const int TagCtrlHeader = 0x47;
        private const int TagListHeader = 0x48;
        private const int TagTable = 0x4D;
        private const int TagFaceName = 0x13;
        private const int TagBorderFill = 0x14;
        private const int TagCharShape = 0x15;
        private const int TagParaShape = 0x19;

        private sealed class Record
        {
            public int Tag;
            public int Level;
            public byte[] Payload = Array.Empty<byte>();
        }

        public static Hwp5FormattedDocument Read(string path)
        {
            CompoundFile cfb = CompoundFile.Open(path);
            var doc = new Hwp5FormattedDocument();

            bool compressed = false;
            byte[] header;
            if (cfb.TryReadStream("FileHeader", out header) && header.Length >= 40)
            {
                compressed = (BitConverter.ToUInt32(header, 36) & 0x1) != 0;
            }

            byte[] docInfo;
            if (cfb.TryReadStream("DocInfo", out docInfo))
            {
                ParseDocInfo(Inflate(docInfo, compressed), doc);
            }

            foreach (CfbEntry section in cfb.FindSectionStreams())
            {
                var model = new Hwp5SectionModel { Name = section.Name };
                List<Record> records = ParseRecords(Inflate(cfb.ReadStream(section), compressed));
                int index = 0;
                ParseBlocks(records, ref index, -1, model.Blocks);
                doc.Sections.Add(model);
            }

            return doc;
        }

                private static List<Record> ParseRecords(byte[] body)
        {
            var records = new List<Record>();
            int i = 0;
            while (i + 4 <= body.Length)
            {
                uint word = (uint)(body[i] | (body[i + 1] << 8) | (body[i + 2] << 16) | (body[i + 3] << 24));
                i += 4;
                int tag = (int)(word & 0x3FF);
                int level = (int)((word >> 10) & 0x3FF);
                int size = (int)((word >> 20) & 0xFFF);
                if (size == 0xFFF)
                {
                    if (i + 4 > body.Length)
                    {
                        break;
                    }

                    size = (int)((uint)(body[i] | (body[i + 1] << 8) | (body[i + 2] << 16) | (body[i + 3] << 24)));
                    i += 4;
                }

                if (size < 0 || i + size > body.Length)
                {
                    break;
                }

                var payload = new byte[size];
                Array.Copy(body, i, payload, 0, size);
                records.Add(new Record { Tag = tag, Level = level, Payload = payload });
                i += size;
            }

            return records;
        }

        private static void ParseDocInfo(byte[] body, Hwp5FormattedDocument doc)
        {
            foreach (Record r in ParseRecords(body))
            {
                if (r.Tag == TagCharShape)
                {
                    doc.CharShapes.Add(ParseCharShape(r.Payload, doc.CharShapes.Count));
                }
                else if (r.Tag == TagParaShape)
                {
                    doc.ParaShapes.Add(ParseParaShape(r.Payload, doc.ParaShapes.Count));
                }
                else if (r.Tag == TagFaceName)
                {
                    string name = ParseFaceName(r.Payload);
                    doc.FaceNames.Add(name);
                }
                else if (r.Tag == TagBorderFill)
                {
                    doc.BorderFills.Add(ParseBorderFill(r.Payload, doc.BorderFills.Count + 1));
                }
            }
        }

        private static Hwp5CharShape ParseCharShape(byte[] p, int id)
        {
            var cs = new Hwp5CharShape { Id = id };
            if (p.Length >= 2)
            {
                cs.FaceIdHangul = ReadU16(p, 0);
            }

            if (p.Length >= 46)
            {
                cs.HeightHundredthPt = ReadI32(p, 42);
            }

            if (p.Length >= 50)
            {
                uint attr = ReadU32(p, 46);
                cs.Italic = (attr & 0x1) != 0;
                cs.Bold = (attr & 0x2) != 0;
                cs.Underline = (attr & 0x4) != 0;
                cs.Strikeout = (attr & 0x8) != 0;
            }

            if (p.Length >= 56)
            {
                cs.TextColor = ReadU32(p, 52);
            }

            if (p.Length >= 60)
            {
                cs.UnderlineColor = ReadU32(p, 56);
            }

            if (cs.HeightHundredthPt <= 0 || cs.HeightHundredthPt > 20000)
            {
                cs.HeightHundredthPt = 1000;
            }

            return cs;
        }

                private static string ParseFaceName(byte[] p)
        {
            if (p.Length < 3)
            {
                return string.Empty;
            }

            int len = ReadU16(p, 1);
            if (len <= 0 || 3 + len * 2 > p.Length)
            {
                return string.Empty;
            }

            return Encoding.Unicode.GetString(p, 3, len * 2);
        }

                private static Hwp5BorderFill ParseBorderFill(byte[] p, int id)
        {
            var bf = new Hwp5BorderFill { Id = id };
            if (p.Length < 26)
            {
                return bf;
            }

            for (int k = 0; k < 4; k++)
            {
                bf.Types[k] = p[2 + k];
                bf.Widths[k] = p[6 + k];
                bf.Colors[k] = ReadU32(p, 10 + k * 4);
            }

            if (p.Length >= 40 && (ReadU32(p, 32) & 0x1u) != 0)
            {
                bf.FaceColor = ReadU32(p, 36);
            }

            return bf;
        }

        private static Hwp5ParaShape ParseParaShape(byte[] p, int id)
        {
            var ps = new Hwp5ParaShape { Id = id };
            if (p.Length >= 28)
            {
                ps.Align = (int)((ReadU32(p, 0) >> 2) & 0x7);
                ps.LeftMargin = ReadI32(p, 4);
                ps.RightMargin = ReadI32(p, 8);
                ps.Indent = ReadI32(p, 12);
                ps.SpaceBefore = ReadI32(p, 16);
                ps.SpaceAfter = ReadI32(p, 20);
                ps.LineSpacing = ReadI32(p, 24);
            }

            if (ps.Align < 0 || ps.Align > 4)
            {
                ps.Align = 0;
            }

            return ps;
        }

        private static void ParseBlocks(List<Record> recs, ref int i, int parentLevel, List<Hwp5Block> output)
        {
            while (i < recs.Count && recs[i].Level > parentLevel)
            {
                Record r = recs[i];
                if (r.Tag == TagCtrlHeader && IsTableControl(r.Payload))
                {
                    Hwp5TableBlock? table = ParseTable(recs, ref i, r.Level);
                    if (table != null && table.Rows > 0 && table.Cols > 0)
                    {
                        output.Add(table);
                    }

                    continue;
                }

                if (r.Tag == TagParaHeader)
                {
                    output.Add(new Hwp5ParaBlock { Paragraph = ParseParagraph(recs, ref i, r.Level) });
                    continue;
                }

                i++;
            }
        }

        private static Hwp5Paragraph ParseParagraph(List<Record> recs, ref int i, int headerLevel)
        {
            Record header = recs[i];
            var para = new Hwp5Paragraph();
            if (header.Payload.Length >= 10)
            {
                para.ParaShapeId = ReadU16(header.Payload, 8);
                para.StyleId = header.Payload[10];
            }

            i++;
            var text = new StringBuilder();
            var runs = new List<KeyValuePair<int, int>>();
            while (i < recs.Count && recs[i].Level > headerLevel)
            {
                Record r = recs[i];
                if (r.Tag == TagParaText)
                {
                    text.Append(Hwp5Reader.DecodeText(r.Payload));
                    i++;
                }
                else if (r.Tag == TagParaCharShape)
                {
                    for (int k = 0; k + 8 <= r.Payload.Length; k += 8)
                    {
                        int pos = ReadI32(r.Payload, k);
                        int shapeId = ReadI32(r.Payload, k + 4);
                        runs.Add(new KeyValuePair<int, int>(pos, shapeId));
                    }

                    i++;
                }
                else if (r.Tag == TagParaHeader || r.Tag == TagCtrlHeader || r.Tag == TagListHeader)
                {
                    break;
                }
                else
                {
                    i++;
                }
            }

            string all = text.ToString();
            if (runs.Count == 0)
            {
                para.Runs.Add(new Hwp5Run { Text = all, CharShapeId = 0 });
                return para;
            }

            runs.Sort((a, b) => a.Key.CompareTo(b.Key));
            for (int k = 0; k < runs.Count; k++)
            {
                int start = Math.Max(0, Math.Min(runs[k].Key, all.Length));
                int end = k + 1 < runs.Count ? Math.Max(start, Math.Min(runs[k + 1].Key, all.Length)) : all.Length;
                if (end > start)
                {
                    para.Runs.Add(new Hwp5Run { Text = all.Substring(start, end - start), CharShapeId = runs[k].Value });
                }
            }

            if (para.Runs.Count == 0)
            {
                para.Runs.Add(new Hwp5Run { Text = all, CharShapeId = 0 });
            }

            return para;
        }

        private static Hwp5TableBlock? ParseTable(List<Record> recs, ref int i, int ctrlLevel)
        {
            var table = new Hwp5TableBlock();
            i++;

            bool sawTable = false;
            Hwp5Cell? cell = null;

            while (i < recs.Count && recs[i].Level > ctrlLevel)
            {
                Record r = recs[i];
                if (r.Tag == TagTable)
                {
                    if (r.Payload.Length >= 8)
                    {
                        table.Rows = ReadU16(r.Payload, 4);
                        table.Cols = ReadU16(r.Payload, 6);
                    }

                    int borderOffset = 18 + 2 * table.Rows;
                    if (r.Payload.Length >= borderOffset + 2)
                    {
                        table.BorderFillId = ReadU16(r.Payload, borderOffset);
                    }

                    sawTable = true;
                    i++;
                    continue;
                }

                int cellLevel = ctrlLevel + 1;
                if (r.Tag == TagListHeader)
                {
                    if (r.Level == cellLevel)
                    {
                        Hwp5Cell parsed = ParseCellHeader(r.Payload);
                        table.Cells.Add(parsed);
                        cell = parsed;
                        i++;
                        continue;
                    }

                    SkipSubtree(recs, ref i, r.Level);
                    continue;
                }

                if (r.Tag == TagParaHeader && cell != null)
                {
                    if (r.Level == cellLevel + 1 || r.Level > ctrlLevel)
                    {
                        cell.Paragraphs.Add(ParseParagraph(recs, ref i, r.Level));
                        continue;
                    }
                }

                i++;
            }

            if (!sawTable || table.Rows <= 0 || table.Cols <= 0)
            {
                return null;
            }

            if (table.Cells.Count == 0)
            {
                return null;
            }

            return table;
        }

        private static void SkipSubtree(List<Record> recs, ref int i, int level)
        {
            i++;
            while (i < recs.Count && recs[i].Level > level)
            {
                i++;
            }
        }

        private static Hwp5Cell ParseCellHeader(byte[] p)
        {
            var cell = new Hwp5Cell();
            if (p.Length >= 16)
            {
                cell.Col = ReadU16(p, 8);
                cell.Row = ReadU16(p, 10);
                cell.ColSpan = Math.Max(1, (int)ReadU16(p, 12));
                cell.RowSpan = Math.Max(1, (int)ReadU16(p, 14));
            }

            if (p.Length >= 24)
            {
                cell.Width = ReadI32(p, 16);
                cell.Height = ReadI32(p, 20);
            }

            if (p.Length >= 34)
            {
                cell.BorderFillId = ReadU16(p, 32);
            }

            return cell;
        }

        private static bool IsTableControl(byte[] payload)
        {
            return payload.Length >= 4 && payload[0] == 0x20 && payload[1] == 0x6C
                   && payload[2] == 0x62 && payload[3] == 0x74;
        }

        private static byte[] Inflate(byte[] raw, bool compressed)
        {
            if (!compressed || raw.Length <= 2)
            {
                return raw;
            }

            try
            {
                using (var input = new MemoryStream(raw))
                using (var inflate = new DeflateStream(input, CompressionMode.Decompress))
                using (var output = new MemoryStream(raw.Length * 4))
                {
                    inflate.CopyTo(output);
                    return output.ToArray();
                }
            }
            catch (InvalidDataException)
            {
                return raw;
            }
        }

        private static ushort ReadU16(byte[] b, int off)
        {
            return (ushort)(b[off] | (b[off + 1] << 8));
        }

        private static int ReadI32(byte[] b, int off)
        {
            return b[off] | (b[off + 1] << 8) | (b[off + 2] << 16) | (b[off + 3] << 24);
        }

        private static uint ReadU32(byte[] b, int off)
        {
            return (uint)ReadI32(b, off);
        }
    }
}