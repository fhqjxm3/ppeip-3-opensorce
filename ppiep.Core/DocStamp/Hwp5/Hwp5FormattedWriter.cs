using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace DocStamp.Core.Hwp5
{
        public static class Hwp5FormattedWriter
    {
        public sealed class Stats
        {
            public int Tables { get; set; }
            public int Paragraphs { get; set; }
            public int Runs { get; set; }
            public int Characters { get; set; }
            public int CharShapes { get; set; }
            public int ParaShapes { get; set; }
        }

        public static Stats Write(string outputPath, string title, Hwp5FormattedDocument doc)
        {
            var stats = new Stats { Tables = doc.TableCount };

            var charMap = new Dictionary<string, int>(StringComparer.Ordinal);
            var charList = new List<Hwp5CharShape>();
            var paraMap = new Dictionary<string, int>(StringComparer.Ordinal);
            var paraList = new List<Hwp5ParaShape>();

            foreach (Hwp5SectionModel section in doc.Sections)
            {
                WalkParagraphs(section.Blocks, p =>
                {
                    Hwp5ParaShape ps = ResolveParaShape(doc, p.ParaShapeId);
                    if (!paraMap.ContainsKey(ps.Key))
                    {
                        paraMap[ps.Key] = paraList.Count;
                        paraList.Add(ps);
                    }

                    foreach (Hwp5Run run in p.Runs)
                    {
                        Hwp5CharShape cs = ResolveCharShape(doc, run.CharShapeId);
                        if (!charMap.ContainsKey(cs.Key))
                        {
                            charMap[cs.Key] = charList.Count;
                            charList.Add(cs);
                        }

                        stats.Runs++;
                        stats.Characters += run.Text.Length;
                    }

                    stats.Paragraphs++;
                });
            }

            if (charList.Count == 0)
            {
                charList.Add(new Hwp5CharShape { Id = 0 });
                charMap[charList[0].Key] = 0;
            }

            if (paraList.Count == 0)
            {
                paraList.Add(new Hwp5ParaShape { Id = 0 });
                paraMap[paraList[0].Key] = 0;
            }

            stats.CharShapes = charList.Count;
            stats.ParaShapes = paraList.Count;

            string tmp = outputPath + ".tmp";
            if (File.Exists(tmp))
            {
                File.Delete(tmp);
            }

            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                WriteEntry(zip, "mimetype", "application/hwp+zip", CompressionLevel.NoCompression);
                WriteEntry(zip, "version.xml", VersionXml());
                WriteEntry(zip, "META-INF/container.xml", ContainerXml());
                WriteEntry(zip, "Contents/content.hpf", ContentHpf(title, doc.Sections.Count));
                WriteEntry(zip, "Contents/header.xml", HeaderXml(charList, paraList, doc));
                for (int i = 0; i < doc.Sections.Count; i++)
                {
                    WriteEntry(zip, "Contents/section" + i.ToString(CultureInfo.InvariantCulture) + ".xml",
                               SectionXml(doc.Sections[i], doc, charMap, paraMap));
                }

                WriteEntry(zip, "META-INF/manifest.xml", ManifestXml(doc.Sections.Count));
            }

            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }

            File.Move(tmp, outputPath);
            return stats;
        }

        private static void WalkParagraphs(List<Hwp5Block> blocks, Action<Hwp5Paragraph> visit)
        {
            foreach (Hwp5Block b in blocks)
            {
                if (b is Hwp5ParaBlock pb)
                {
                    visit(pb.Paragraph);
                }
                else if (b is Hwp5TableBlock tb)
                {
                    foreach (Hwp5Cell cell in tb.Cells)
                    {
                        foreach (Hwp5Paragraph p in cell.Paragraphs)
                        {
                            visit(p);
                        }
                    }
                }
            }
        }

        private static Hwp5CharShape ResolveCharShape(Hwp5FormattedDocument doc, int id)
        {
            if (id >= 0 && id < doc.CharShapes.Count)
            {
                return doc.CharShapes[id];
            }

            return new Hwp5CharShape { Id = id };
        }

        private static Hwp5ParaShape ResolveParaShape(Hwp5FormattedDocument doc, int id)
        {
            if (id >= 0 && id < doc.ParaShapes.Count)
            {
                return doc.ParaShapes[id];
            }

            return new Hwp5ParaShape { Id = id };
        }

        private static void WriteEntry(ZipArchive zip, string name, string content, CompressionLevel level)
        {
            byte[] bytes = new UTF8Encoding(false).GetBytes(UnicodeText.Sanitize(content));
            ZipArchiveEntry entry = zip.CreateEntry(name, level);
            using (Stream s = entry.Open())
            {
                s.Write(bytes, 0, bytes.Length);
            }
        }

        private static void WriteEntry(ZipArchive zip, string name, string content)
        {
            WriteEntry(zip, name, content, CompressionLevel.Optimal);
        }

        private static string VersionXml()
        {
            return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                   "<hv:HCFVersion xmlns:hv=\"http://www.hancom.co.kr/hwpml/2011/version\" " +
                   "tagetApplication=\"WORDPROCESSOR\" major=\"5\" minor=\"1\" micro=\"1\" buildNumber=\"0\" " +
                   "os=\"1\" xmlVersion=\"1.4\" application=\"DocStamp\" appVersion=\"0.1.0\"/>";
        }

        private static string ContainerXml()
        {
            return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                   "<ocf:container xmlns:ocf=\"urn:oasis:names:tc:opendocument:xmlns:container\" version=\"1.0\">" +
                   "<ocf:rootfiles><ocf:rootfile full-path=\"Contents/content.hpf\" " +
                   "media-type=\"application/hwpml-package+xml\"/></ocf:rootfiles></ocf:container>";
        }

        private static string ContentHpf(string title, int sections)
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<opf:package xmlns:opf=\"http://www.idpf.org/2007/opf/\" version=\"1.1\" unique-identifier=\"uid\">");
            sb.Append("<opf:metadata><opf:title>").Append(UnicodeText.EscapeXml(title)).Append("</opf:title>");
            sb.Append("<opf:language>ko</opf:language></opf:metadata>");
            sb.Append("<opf:manifest><opf:item id=\"header\" href=\"header.xml\" media-type=\"application/xml\"/>");
            for (int i = 0; i < sections; i++)
            {
                sb.Append("<opf:item id=\"section").Append(i).Append("\" href=\"section").Append(i)
                  .Append(".xml\" media-type=\"application/xml\"/>");
            }

            sb.Append("</opf:manifest><opf:spine><opf:itemref idref=\"header\"/>");
            for (int i = 0; i < sections; i++)
            {
                sb.Append("<opf:itemref idref=\"section").Append(i).Append("\"/>");
            }

            sb.Append("</opf:spine></opf:package>");
            return sb.ToString();
        }

        private static string HeaderXml(List<Hwp5CharShape> chars, List<Hwp5ParaShape> paras, Hwp5FormattedDocument doc)
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<hh:head xmlns:hh=\"http://www.hancom.co.kr/hwpml/2011/head\" version=\"1.5\" secCnt=\"")
              .Append(Math.Max(1, doc.Sections.Count)).Append("\">");
            sb.Append("<hh:beginNum page=\"1\" footnote=\"1\" endnote=\"1\" pic=\"1\" tbl=\"1\" equation=\"1\"/>");
            sb.Append("<hh:refList>");

            var fontNames = new List<string>();
            foreach (Hwp5CharShape cs in chars)
            {
                string face = FaceNameOf(doc, cs.FaceIdHangul);
                if (!fontNames.Contains(face))
                {
                    fontNames.Add(face);
                }
            }

            if (fontNames.Count == 0)
            {
                fontNames.Add("맑은 고딕");
            }

            sb.Append("<hh:fontfaces itemCnt=\"1\"><hh:fontface lang=\"HANGUL\" fontCnt=\"").Append(fontNames.Count).Append("\">");
            for (int i = 0; i < fontNames.Count; i++)
            {
                sb.Append("<hh:font id=\"").Append(i).Append("\" face=\"").Append(UnicodeText.EscapeXml(fontNames[i], true))
                  .Append("\" type=\"TTF\" isEmbedded=\"0\"/>");
            }

            sb.Append("</hh:fontface></hh:fontfaces>");

            AppendBorderFills(sb, doc);

            sb.Append("<hh:charProperties itemCnt=\"").Append(chars.Count).Append("\">");
            for (int i = 0; i < chars.Count; i++)
            {
                Hwp5CharShape cs = chars[i];
                sb.Append("<hh:charPr id=\"").Append(i).Append("\" height=\"").Append(cs.HeightHundredthPt)
                  .Append("\" textColor=\"").Append(UnicodeText.HwpColorToHex(cs.TextColor))
                  .Append("\" shadeColor=\"none\" useFontSpace=\"0\" useKerning=\"0\" symMark=\"NONE\" borderFillIDRef=\"0\">");
                int fontIdx = fontNames.IndexOf(FaceNameOf(doc, cs.FaceIdHangul));
                if (fontIdx < 0)
                {
                    fontIdx = 0;
                }

                sb.Append("<hh:fontRef hangul=\"").Append(fontIdx).Append("\" latin=\"").Append(fontIdx)
                  .Append("\" hanja=\"").Append(fontIdx).Append("\" japanese=\"").Append(fontIdx)
                  .Append("\" other=\"").Append(fontIdx).Append("\" symbol=\"").Append(fontIdx)
                  .Append("\" user=\"").Append(fontIdx).Append("\"/>");
                sb.Append("<hh:ratio hangul=\"100\" latin=\"100\" hanja=\"100\" japanese=\"100\" other=\"100\" symbol=\"100\" user=\"100\"/>");
                sb.Append("<hh:spacing hangul=\"0\" latin=\"0\" hanja=\"0\" japanese=\"0\" other=\"0\" symbol=\"0\" user=\"0\"/>");
                sb.Append("<hh:relSz hangul=\"100\" latin=\"100\" hanja=\"100\" japanese=\"100\" other=\"100\" symbol=\"100\" user=\"100\"/>");
                sb.Append("<hh:offset hangul=\"0\" latin=\"0\" hanja=\"0\" japanese=\"0\" other=\"0\" symbol=\"0\" user=\"0\"/>");
                if (cs.Bold)
                {
                    sb.Append("<hh:bold/>");
                }

                if (cs.Italic)
                {
                    sb.Append("<hh:italic/>");
                }

                if (cs.Underline)
                {
                    sb.Append("<hh:underline type=\"BOTTOM\" shape=\"SOLID\" color=\"")
                      .Append(UnicodeText.HwpColorToHex(cs.UnderlineColor)).Append("\"/>");
                }

                if (cs.Strikeout)
                {
                    sb.Append("<hh:strikeout shape=\"SOLID\" color=\"").Append(UnicodeText.HwpColorToHex(cs.TextColor)).Append("\"/>");
                }

                sb.Append("</hh:charPr>");
            }

            sb.Append("</hh:charProperties>");

            sb.Append("<hh:tabProperties itemCnt=\"0\"/>");
            sb.Append("<hh:paraProperties itemCnt=\"").Append(paras.Count).Append("\">");
            for (int i = 0; i < paras.Count; i++)
            {
                Hwp5ParaShape ps = paras[i];
                sb.Append("<hh:paraPr id=\"").Append(i).Append("\" tabPrIDRef=\"0\" condense=\"0\" fontLineHeight=\"0\" ")
                  .Append("snapToGrid=\"1\" suppressLineNumbers=\"0\" checked=\"0\">");
                sb.Append("<hh:align horizontal=\"").Append(AlignName(ps.Align)).Append("\" vertical=\"BASELINE\"/>");
                sb.Append("<hh:heading type=\"NONE\" idRef=\"0\" level=\"0\"/>");
                sb.Append("<hh:breakSetting breakLatinWord=\"KEEP_WORD\" breakNonLatinWord=\"KEEP_WORD\" widowOrphan=\"0\" keepWithNext=\"0\" keepLines=\"0\" pageBreakBefore=\"0\" lineWrap=\"BREAK\"/>");
                sb.Append("<hh:autoSpacing eAsianEng=\"0\" eAsianNum=\"0\"/>");
                sb.Append("<hh:margin><hh:intent value=\"").Append(ps.Indent).Append("\"/>");
                sb.Append("<hh:left value=\"").Append(ps.LeftMargin).Append("\"/>");
                sb.Append("<hh:right value=\"").Append(ps.RightMargin).Append("\"/>");
                sb.Append("<hh:prev value=\"").Append(ps.SpaceBefore).Append("\"/>");
                sb.Append("<hh:next value=\"").Append(ps.SpaceAfter).Append("\"/></hh:margin>");
                int percent = ps.LineSpacing > 0 ? Math.Max(50, Math.Min(500, ps.LineSpacing)) : 160;
                sb.Append("<hh:lineSpacing type=\"PERCENT\" value=\"").Append(percent).Append("\"/>");
                sb.Append("</hh:paraPr>");
            }

            sb.Append("</hh:paraProperties>");
            sb.Append("<hh:styles itemCnt=\"1\"><hh:style id=\"0\" type=\"PARA\" name=\"바탕글\" engName=\"Normal\" ")
              .Append("paraPrIDRef=\"0\" charPrIDRef=\"0\" nextStyleIDRef=\"0\" langID=\"1042\" lockForm=\"0\"/></hh:styles>");
            sb.Append("</hh:refList>");
            sb.Append("<hh:compatibleDocument targetProgram=\"HWP201X\"><hh:layoutCompatibility/></hh:compatibleDocument>");
            sb.Append("<hh:docOption><hh:linkinfo path=\"\" pageInherit=\"0\" footnoteInherit=\"0\"/></hh:docOption>");
            sb.Append("<hh:trackchageConfig flags=\"56\"/>");
            sb.Append("</hh:head>");
            return sb.ToString();
        }

        private static string FaceNameOf(Hwp5FormattedDocument doc, int faceId)
        {
            if (faceId >= 0 && faceId < doc.FaceNames.Count)
            {
                string name = doc.FaceNames[faceId];
                if (!string.IsNullOrWhiteSpace(name))
                {
                    return name;
                }
            }

            return doc.FaceNames.Count > 0 ? doc.FaceNames[0] : "맑은 고딕";
        }

        private static int BorderId(Hwp5FormattedDocument doc, int id)
        {
            if (id > 0 && id <= doc.BorderFills.Count)
            {
                return id;
            }

            return 1;
        }

        private static string BorderTypeName(int type, int width)
        {
            if (width == 0)
            {
                return "NONE";
            }

            switch (type)
            {
                case 0: return "SOLID";
                case 1: return "LONG_DASH";
                case 2: return "DOT";
                case 3: return "DASH_DOT";
                case 4: return "DASH_DOT_DOT";
                case 5: return "LONG_DASH";
                case 6: return "CIRCLE";
                default: return "SOLID";
            }
        }

        private static string BorderWidthMm(int width)
        {
            switch (width)
            {
                case 0: return "0.1 mm";
                case 1: return "0.12 mm";
                case 2: return "0.15 mm";
                case 3: return "0.2 mm";
                case 4: return "0.25 mm";
                case 5: return "0.3 mm";
                case 6: return "0.4 mm";
                case 7: return "0.5 mm";
                case 8: return "0.6 mm";
                case 9: return "0.7 mm";
                case 10: return "1.0 mm";
                case 11: return "1.5 mm";
                case 12: return "2.0 mm";
                default: return "0.12 mm";
            }
        }

        private static void AppendBorderFills(StringBuilder sb, Hwp5FormattedDocument doc)
        {
            int count = Math.Max(1, doc.BorderFills.Count);
            sb.Append("<hh:borderFills itemCnt=\"").Append(count).Append("\">");
            if (doc.BorderFills.Count == 0)
            {
                sb.Append("<hh:borderFill id=\"1\" threeD=\"0\" shadow=\"0\" centerLine=\"NONE\" breakCellSeparateLine=\"0\">");
                sb.Append("<hh:leftBorder type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/>");
                sb.Append("<hh:rightBorder type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/>");
                sb.Append("<hh:topBorder type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/>");
                sb.Append("<hh:bottomBorder type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/>");
                sb.Append("<hh:diagonal type=\"SOLID\" width=\"0.1 mm\" color=\"#000000\"/>");
                sb.Append("</hh:borderFill>");
            }
            else
            {
                foreach (Hwp5BorderFill bf in doc.BorderFills)
                {
                    sb.Append("<hh:borderFill id=\"").Append(bf.Id).Append("\" threeD=\"0\" shadow=\"0\" centerLine=\"NONE\" breakCellSeparateLine=\"0\">");
                    string[] dirs = { "leftBorder", "rightBorder", "topBorder", "bottomBorder" };
                    for (int k = 0; k < 4; k++)
                    {
                        sb.Append("<hh:").Append(dirs[k])
                          .Append(" type=\"").Append(BorderTypeName(bf.Types[k], bf.Widths[k]))
                          .Append("\" width=\"").Append(BorderWidthMm(bf.Widths[k]))
                          .Append("\" color=\"").Append(UnicodeText.HwpColorToHex(bf.Colors[k])).Append("\"/>");
                    }

                    sb.Append("<hh:diagonal type=\"SOLID\" width=\"0.1 mm\" color=\"#000000\"/>");
                    sb.Append("</hh:borderFill>");
                }
            }

            sb.Append("</hh:borderFills>");
        }

        private static string AlignName(int align)
        {
            switch (align)
            {
                case 1: return "LEFT";
                case 2: return "RIGHT";
                case 3: return "CENTER";
                case 4: return "DISTRIBUTE";
                default: return "JUSTIFY";
            }
        }

        private static string ManifestXml(int sections)
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<odf:manifest xmlns:odf=\"urn:oasis:names:tc:opendocument:xmlns:manifest:1.0\" version=\"1.2\">");
            sb.Append("<odf:file-entry odf:full-path=\"/\" odf:media-type=\"application/hwp+zip\"/>");
            sb.Append("<odf:file-entry odf:full-path=\"Contents/content.hpf\" odf:media-type=\"application/hwpml-package+xml\"/>");
            sb.Append("<odf:file-entry odf:full-path=\"Contents/header.xml\" odf:media-type=\"application/xml\"/>");
            for (int i = 0; i < sections; i++)
            {
                sb.Append("<odf:file-entry odf:full-path=\"Contents/section").Append(i)
                  .Append(".xml\" odf:media-type=\"application/xml\"/>");
            }

            sb.Append("</odf:manifest>");
            return sb.ToString();
        }

        private static string SectionXml(Hwp5SectionModel section, Hwp5FormattedDocument doc,
                                         Dictionary<string, int> charMap, Dictionary<string, int> paraMap)
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<hs:sec xmlns:hs=\"http://www.hancom.co.kr/hwpml/2011/section\" ");
            sb.Append("xmlns:hp=\"http://www.hancom.co.kr/hwpml/2011/paragraph\">");

            int idSeq = 0;
            foreach (Hwp5Block block in section.Blocks)
            {
                if (block is Hwp5ParaBlock pb)
                {
                    AppendParagraph(sb, pb.Paragraph, doc, charMap, paraMap, idSeq++);
                }
                else if (block is Hwp5TableBlock tb)
                {
                    AppendTable(sb, tb, doc, charMap, paraMap, idSeq++);
                }
            }

            sb.Append("</hs:sec>");
            return sb.ToString();
        }

        private static void AppendParagraph(StringBuilder sb, Hwp5Paragraph p, Hwp5FormattedDocument doc,
                                            Dictionary<string, int> charMap, Dictionary<string, int> paraMap, int id)
        {
            Hwp5ParaShape ps = ResolveParaShape(doc, p.ParaShapeId);
            int paraPr = paraMap.TryGetValue(ps.Key, out int pv) ? pv : 0;

            sb.Append("<hp:p id=\"").Append(id).Append("\" paraPrIDRef=\"").Append(paraPr)
              .Append("\" styleIDRef=\"0\" pageBreak=\"0\" columnBreak=\"0\" merged=\"0\">");

            bool any = false;
            foreach (Hwp5Run run in p.Runs)
            {
                string text = UnicodeText.EscapeXml(run.Text);
                if (text.Length == 0)
                {
                    continue;
                }

                Hwp5CharShape cs = ResolveCharShape(doc, run.CharShapeId);
                int charPr = charMap.TryGetValue(cs.Key, out int cv) ? cv : 0;
                sb.Append("<hp:run charPrIDRef=\"").Append(charPr).Append("\"><hp:t>").Append(text)
                  .Append("</hp:t></hp:run>");
                any = true;
            }

            if (!any)
            {
                sb.Append("<hp:run charPrIDRef=\"0\"><hp:t/></hp:run>");
            }

            sb.Append("</hp:p>");
        }

        private static void AppendTable(StringBuilder sb, Hwp5TableBlock table, Hwp5FormattedDocument doc,
                                        Dictionary<string, int> charMap, Dictionary<string, int> paraMap, int id)
        {
            int cols = table.Cols;
            int rows = table.Rows;
            foreach (Hwp5Cell c in table.Cells)
            {
                cols = Math.Max(cols, c.Col + Math.Max(1, c.ColSpan));
                rows = Math.Max(rows, c.Row + Math.Max(1, c.RowSpan));
            }

            int totalWidth = 0;
            int totalHeight = 0;
            foreach (Hwp5Cell c in table.Cells)
            {
                totalWidth = Math.Max(totalWidth, c.Width);
                totalHeight = Math.Max(totalHeight, c.Height);
            }

            if (totalWidth <= 0)
            {
                totalWidth = cols * 6000;
            }

            if (totalHeight <= 0)
            {
                totalHeight = rows * 1200;
            }

            sb.Append("<hp:tbl id=\"").Append(1000 + id).Append("\" zOrder=\"0\" numberingType=\"TABLE\" ")
              .Append("textWrap=\"TOP_AND_BOTTOM\" textFlow=\"BOTH_SIDES\" lock=\"0\" dropcapstyle=\"None\" ")
              .Append("pageBreak=\"CELL\" repeatHeader=\"0\" rowCnt=\"").Append(rows)
              .Append("\" colCnt=\"").Append(cols).Append("\" cellSpacing=\"0\" borderFillIDRef=\"")
              .Append(BorderId(doc, table.BorderFillId)).Append("\" noAdjust=\"0\">");
            sb.Append("<hp:sz width=\"").Append(totalWidth).Append("\" widthRelTo=\"ABSOLUTE\" height=\"")
              .Append(totalHeight).Append("\" heightRelTo=\"ABSOLUTE\" protect=\"0\"/>");
            sb.Append("<hp:pos treatAsChar=\"0\" affectLSpacing=\"0\" flowWithText=\"1\" allowOverlap=\"0\" ")
              .Append("holdAnchorAndSO=\"0\" vertRelTo=\"PARA\" horzRelTo=\"COLUMN\" vertAlign=\"TOP\" horzAlign=\"LEFT\" ")
              .Append("vertOffset=\"0\" horzOffset=\"0\"/>");
            sb.Append("<hp:outMargin left=\"0\" right=\"0\" top=\"0\" bottom=\"0\"/>");
            sb.Append("<hp:inMargin left=\"0\" right=\"0\" top=\"0\" bottom=\"0\"/>");

            var byRow = new SortedDictionary<int, List<Hwp5Cell>>();
            foreach (Hwp5Cell cell in table.Cells)
            {
                if (!byRow.ContainsKey(cell.Row))
                {
                    byRow[cell.Row] = new List<Hwp5Cell>();
                }

                byRow[cell.Row].Add(cell);
            }

            foreach (KeyValuePair<int, List<Hwp5Cell>> row in byRow)
            {
                row.Value.Sort((a, b) => a.Col.CompareTo(b.Col));
                sb.Append("<hp:tr>");
                foreach (Hwp5Cell cell in row.Value)
                {
                    sb.Append("<hp:tc name=\"\" header=\"0\" hasMargin=\"1\" protect=\"0\" editable=\"1\" dirty=\"0\" borderFillIDRef=\"")
                      .Append(BorderId(doc, cell.BorderFillId > 0 ? cell.BorderFillId : table.BorderFillId)).Append("\">");
                    sb.Append("<hp:cellAddr colAddr=\"").Append(cell.Col).Append("\" rowAddr=\"").Append(cell.Row).Append("\"/>");
                    sb.Append("<hp:cellSpan colSpan=\"").Append(cell.ColSpan).Append("\" rowSpan=\"")
                      .Append(cell.RowSpan).Append("\"/>");
                    int w = cell.Width > 0 ? cell.Width : 6000;
                    int h = cell.Height > 0 ? cell.Height : 1200;
                    sb.Append("<hp:cellSz width=\"").Append(w).Append("\" height=\"").Append(h).Append("\"/>");
                    sb.Append("<hp:cellMargin left=\"141\" right=\"141\" top=\"141\" bottom=\"141\"/>");
                    sb.Append("<hp:subList id=\"\" textDirection=\"HORIZONTAL\" lineWrap=\"BREAK\" vertAlign=\"TOP\" ")
                      .Append("linkListIDRef=\"0\" linkListNextIDRef=\"0\" textWidth=\"0\" textHeight=\"0\" ")
                      .Append("hasTextRef=\"0\" hasNumRef=\"0\">");
                    if (cell.Paragraphs.Count == 0)
                    {
                        sb.Append("<hp:p id=\"0\" paraPrIDRef=\"0\" styleIDRef=\"0\" pageBreak=\"0\" columnBreak=\"0\" merged=\"0\">")
                          .Append("<hp:run charPrIDRef=\"0\"><hp:t/></hp:run></hp:p>");
                    }
                    else
                    {
                        int innerId = 0;
                        foreach (Hwp5Paragraph p in cell.Paragraphs)
                        {
                            AppendParagraph(sb, p, doc, charMap, paraMap, innerId++);
                        }
                    }

                    sb.Append("</hp:subList></hp:tc>");
                }

                sb.Append("</hp:tr>");
            }

            sb.Append("</hp:tbl>");
        }
    }
}