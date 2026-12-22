using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace DocStamp.Core.Hwp5
{
        public sealed class Hwp5ConversionOptions
    {
        public bool PreserveFormatting { get; set; }
    }

    public sealed class Hwp5ConversionResult
    {
        public string SourcePath { get; set; } = string.Empty;
        public string HwpxPath { get; set; } = string.Empty;
        public string Engine { get; set; } = "managed";
        public int Sections { get; set; }
        public int Paragraphs { get; set; }
        public int Characters { get; set; }
        public long ElapsedMs { get; set; }
        public bool FromCache { get; set; }
        public bool FormattingPreserved { get; set; }
        public int Tables { get; set; }
        public int CharShapes { get; set; }
        public int ParaShapes { get; set; }

        public string Summary
        {
            get
            {
                return "HWP 5.0 → HWPX 자동 변환 (" + Engine + (FormattingPreserved ? ", 서식 포함" : ", 텍스트")
                       + ", " + Paragraphs + "문단/" + Characters + "자"
                       + (FormattingPreserved ? ", 표 " + Tables + "개·글자모양 " + CharShapes + "종" : "")
                       + ", " + ElapsedMs + "ms" + (FromCache ? ", 캐시" : "") + ")";
            }
        }
    }

        public static class Hwp5ToHwpxConverter
    {
        private static string _cacheDirectory = Path.Combine(Path.GetTempPath(), "DocStamp", "hwpx-cache");

        public static string CacheDirectory
        {
            get { return _cacheDirectory; }
            set { _cacheDirectory = value; }
        }

        public static Hwp5ConversionResult EnsureConverted(string hwpPath, Hwp5ConversionOptions? options = null)
        {
            bool formatting = options != null && options.PreserveFormatting;
            if (hwpPath == null)
            {
                throw new ArgumentNullException(nameof(hwpPath));
            }

            if (!File.Exists(hwpPath))
            {
                throw new FileNotFoundException("HWP 파일이 없습니다.", hwpPath);
            }

            Directory.CreateDirectory(_cacheDirectory);
            string key = ComputeKey(hwpPath);
            string stem = Path.GetFileNameWithoutExtension(hwpPath);
            string target = Path.Combine(_cacheDirectory,
                SafeName(stem) + "_" + key + (formatting ? "_fmt" : "") + ".hwpx");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (File.Exists(target) && new FileInfo(target).Length > 0)
            {
                Hwp5Info cachedInfo = Hwp5Reader.Inspect(hwpPath);
                Hwp5FormattedDocument? cachedDoc = formatting ? Hwp5FormattedReader.Read(hwpPath) : null;
                sw.Stop();
                return new Hwp5ConversionResult
                {
                    SourcePath = hwpPath,
                    HwpxPath = target,
                    Engine = "managed",
                    Sections = cachedInfo.SectionCount,
                    Paragraphs = cachedInfo.Paragraphs,
                    Characters = cachedInfo.Characters,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    FromCache = true,
                    FormattingPreserved = formatting,
                    Tables = cachedDoc != null ? cachedDoc.TableCount : 0,
                    CharShapes = cachedDoc != null ? cachedDoc.CharShapes.Count : 0,
                    ParaShapes = cachedDoc != null ? cachedDoc.ParaShapes.Count : 0,
                };
            }

            if (formatting)
            {
                Hwp5FormattedDocument doc = Hwp5FormattedReader.Read(hwpPath);
                Hwp5FormattedWriter.Stats stats = Hwp5FormattedWriter.Write(
                    target, Path.GetFileNameWithoutExtension(hwpPath), doc);
                sw.Stop();
                return new Hwp5ConversionResult
                {
                    SourcePath = hwpPath,
                    HwpxPath = target,
                    Engine = "managed+format",
                    Sections = doc.Sections.Count,
                    Paragraphs = stats.Paragraphs,
                    Characters = stats.Characters,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    FromCache = false,
                    FormattingPreserved = true,
                    Tables = stats.Tables,
                    CharShapes = stats.CharShapes,
                    ParaShapes = stats.ParaShapes,
                };
            }

            IReadOnlyList<string> sections = Hwp5Reader.ReadSectionTexts(hwpPath);
            WriteHwpxPackage(target, Path.GetFileNameWithoutExtension(hwpPath), sections);
            sw.Stop();

            int paragraphs = 0;
            int chars = 0;
            foreach (string s in sections)
            {
                foreach (string line in s.Split('\n'))
                {
                    if (line.Trim().Length > 0)
                    {
                        paragraphs++;
                    }
                }

                chars += s.Length;
            }

            return new Hwp5ConversionResult
            {
                SourcePath = hwpPath,
                HwpxPath = target,
                Engine = "managed",
                Sections = sections.Count,
                Paragraphs = paragraphs,
                Characters = chars,
                ElapsedMs = sw.ElapsedMilliseconds,
                FromCache = false,
                FormattingPreserved = false,
            };
        }

        public static void WriteHwpxPackage(string outputPath, string title, IReadOnlyList<string> sectionTexts)
        {
            string dir = Path.GetDirectoryName(outputPath) ?? ".";
            Directory.CreateDirectory(dir);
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
                WriteEntry(zip, "Contents/content.hpf", ContentHpf(title, sectionTexts.Count));
                WriteEntry(zip, "Contents/header.xml", HeaderXml(sectionTexts.Count));
                for (int i = 0; i < sectionTexts.Count; i++)
                {
                    WriteEntry(zip, "Contents/section" + i.ToString(CultureInfo.InvariantCulture) + ".xml",
                               SectionXml(sectionTexts[i]));
                }

                WriteEntry(zip, "META-INF/manifest.xml", ManifestXml(sectionTexts.Count));
            }

            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }

            File.Move(tmp, outputPath);
        }

        private static void WriteEntry(ZipArchive zip, string name, string content, CompressionLevel level)
        {
            ZipArchiveEntry entry = zip.CreateEntry(name, level);
            byte[] bytes = new UTF8Encoding(false).GetBytes(content);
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
            sb.Append("<opf:metadata><opf:title>").Append(Escape(title)).Append("</opf:title>");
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

        private static string HeaderXml(int sections)
        {
            var header = new HwpxHeaderBuilder(sections)
                .FontFaces(1, HwpxHeaderBuilder.DefaultFontFaceElement("맑은 고딕"))
                .BorderFills(1, "<hh:borderFill id=\"1\" threeD=\"0\" shadow=\"0\" centerLine=\"NONE\" breakCellSeparateLine=\"0\">"
                    + "<hh:leftBorder type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/>"
                    + "<hh:rightBorder type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/>"
                    + "<hh:topBorder type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/>"
                    + "<hh:bottomBorder type=\"SOLID\" width=\"0.12 mm\" color=\"#000000\"/>"
                    + "<hh:diagonal type=\"SOLID\" width=\"0.1 mm\" color=\"#000000\"/></hh:borderFill>")
                .CharProperties(1, "<hh:charPr id=\"0\" height=\"1000\" textColor=\"#000000\" shadeColor=\"none\" "
                    + "useFontSpace=\"0\" useKerning=\"0\" symMark=\"NONE\" borderFillIDRef=\"0\">"
                    + "<hh:fontRef hangul=\"0\" latin=\"0\" hanja=\"0\" japanese=\"0\" other=\"0\" symbol=\"0\" user=\"0\"/>"
                    + "<hh:ratio hangul=\"100\" latin=\"100\" hanja=\"100\" japanese=\"100\" other=\"100\" symbol=\"100\" user=\"100\"/>"
                    + "<hh:spacing hangul=\"0\" latin=\"0\" hanja=\"0\" japanese=\"0\" other=\"0\" symbol=\"0\" user=\"0\"/>"
                    + "<hh:relSz hangul=\"100\" latin=\"100\" hanja=\"100\" japanese=\"100\" other=\"100\" symbol=\"100\" user=\"100\"/>"
                    + "<hh:offset hangul=\"0\" latin=\"0\" hanja=\"0\" japanese=\"0\" other=\"0\" symbol=\"0\" user=\"0\"/>"
                    + "</hh:charPr>")
                .TabProperties(0, string.Empty)
                .ParaProperties(1, "<hh:paraPr id=\"0\" tabPrIDRef=\"0\" condense=\"0\" fontLineHeight=\"0\" snapToGrid=\"1\" "
                    + "suppressLineNumbers=\"0\" checked=\"0\">"
                    + "<hh:align horizontal=\"JUSTIFY\" vertical=\"BASELINE\"/>"
                    + "<hh:heading type=\"NONE\" idRef=\"0\" level=\"0\"/>"
                    + "<hh:breakSetting breakLatinWord=\"KEEP_WORD\" breakNonLatinWord=\"KEEP_WORD\" widowOrphan=\"0\" "
                    + "keepWithNext=\"0\" keepLines=\"0\" pageBreakBefore=\"0\" lineWrap=\"BREAK\"/>"
                    + "<hh:autoSpacing eAsianEng=\"0\" eAsianNum=\"0\"/>"
                    + "<hh:margin><hh:intent value=\"0\"/><hh:left value=\"0\"/><hh:right value=\"0\"/>"
                    + "<hh:prev value=\"0\"/><hh:next value=\"0\"/></hh:margin>"
                    + "<hh:lineSpacing type=\"PERCENT\" value=\"160\"/></hh:paraPr>")
                .Styles(1, HwpxHeaderBuilder.DefaultStyleElement());
            return header.Finish();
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

        private static string SectionXml(string text)
        {
            var sb = new StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            sb.Append("<hs:sec xmlns:hs=\"http://www.hancom.co.kr/hwpml/2011/section\" ");
            sb.Append("xmlns:hp=\"http://www.hancom.co.kr/hwpml/2011/paragraph\">");
            string normalized = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
            string[] lines = normalized.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Length == 0)
                {
                    continue;
                }

                sb.Append("<hp:p><hp:run><hp:t>").Append(Escape(lines[i])).Append("</hp:t></hp:run></hp:p>");
            }

            sb.Append("</hs:sec>");
            return sb.ToString();
        }

        private static string Escape(string? s)
        {
            if (s == null)
            {
                return string.Empty;
            }

            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
                    .Replace("\"", "&quot;");
        }

        private static string ComputeKey(string path)
        {
            var info = new FileInfo(path);
            using (SHA256 sha = SHA256.Create())
            {
                var buffer = new List<byte>(65536 + 32);
                buffer.AddRange(BitConverter.GetBytes(info.Length));
                buffer.AddRange(BitConverter.GetBytes(info.LastWriteTimeUtc.Ticks));
                using (FileStream fs = File.OpenRead(path))
                {
                    var head = new byte[(int)Math.Min(65536, info.Length)];
                    int read = fs.Read(head, 0, head.Length);
                    for (int i = 0; i < read; i++)
                    {
                        buffer.Add(head[i]);
                    }
                }

                byte[] hash = sha.ComputeHash(buffer.ToArray());
                var sb = new StringBuilder(16);
                for (int i = 0; i < 8; i++)
                {
                    sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                }

                return sb.ToString();
            }
        }

        private static string SafeName(string name)
        {
            var sb = new StringBuilder(name.Length);
            foreach (char ch in name)
            {
                sb.Append(char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' ? ch : '_');
            }

            return sb.Length == 0 ? "document" : sb.ToString();
        }
    }
}