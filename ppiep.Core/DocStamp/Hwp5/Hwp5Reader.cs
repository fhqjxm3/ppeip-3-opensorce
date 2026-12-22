using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace DocStamp.Core.Hwp5
{
    public sealed class Hwp5Info
    {
        public int Version { get; set; }
        public bool Compressed { get; set; }
        public bool Encrypted { get; set; }
        public int SectionCount { get; set; }
        public int Paragraphs { get; set; }
        public int Characters { get; set; }
    }

        public static class Hwp5Reader
    {
        private const int HwpTagBegin = 0x10;
        private const int TagParaHeader = HwpTagBegin + 50;
        private const int TagParaText = HwpTagBegin + 51;

        public static Hwp5Info Inspect(string path)
        {
            var info = new Hwp5Info();
            CompoundFile cfb = CompoundFile.Open(path);

            byte[] header;
            if (cfb.TryReadStream("FileHeader", out header) && header.Length >= 40)
            {
                info.Version = (int)BitConverter.ToUInt32(header, 32);
                uint flags = BitConverter.ToUInt32(header, 36);
                info.Compressed = (flags & 0x1) != 0;
                info.Encrypted = (flags & 0x2) != 0;
            }

            List<CfbEntry> sections = cfb.FindSectionStreams();
            info.SectionCount = sections.Count;
            foreach (CfbEntry section in sections)
            {
                foreach (string text in ReadStreamParagraphs(cfb.ReadStream(section), info.Compressed))
                {
                    info.Paragraphs++;
                    info.Characters += text.Length;
                }
            }

            return info;
        }

        public static IReadOnlyList<string> ReadSectionTexts(string path)
        {
            CompoundFile cfb = CompoundFile.Open(path);
            byte[] header;
            bool compressed = false;
            if (cfb.TryReadStream("FileHeader", out header) && header.Length >= 40)
            {
                compressed = (BitConverter.ToUInt32(header, 36) & 0x1) != 0;
            }

            var result = new List<string>();
            foreach (CfbEntry section in cfb.FindSectionStreams())
            {
                var sb = new StringBuilder();
                foreach (string para in ReadStreamParagraphs(cfb.ReadStream(section), compressed))
                {
                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }

                    sb.Append(para);
                }

                result.Add(sb.ToString().Trim());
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

                public static string DecodeText(byte[] payload)
        {
            return DecodeParaText(payload, 0, payload.Length);
        }

                public static IReadOnlyList<string> ReadParagraphsFromSection(byte[] raw, bool compressed)
        {
            return new List<string>(ReadStreamParagraphs(raw, compressed));
        }

        private static IEnumerable<string> ReadStreamParagraphs(byte[] raw, bool compressed)
        {
            byte[] body = raw;
            if (compressed && raw.Length > 2)
            {
                try
                {
                    using (var input = new MemoryStream(raw))
                    using (var inflate = new DeflateStream(input, CompressionMode.Decompress))
                    using (var output = new MemoryStream(raw.Length * 4))
                    {
                        inflate.CopyTo(output);
                        body = output.ToArray();
                    }
                }
                catch (InvalidDataException)
                {
                    body = raw;
                }
            }

            var paragraphs = new List<string>();
            var current = new StringBuilder();
            int i = 0;
            while (i + 4 <= body.Length)
            {
                uint headerWord = (uint)(body[i] | (body[i + 1] << 8) | (body[i + 2] << 16) | (body[i + 3] << 24));
                i += 4;

                int tag = (int)(headerWord & 0x3FF);
                int size = (int)((headerWord >> 20) & 0xFFF);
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

                if (tag == TagParaHeader)
                {
                    if (current.Length > 0)
                    {
                        paragraphs.Add(current.ToString());
                        current.Clear();
                    }
                }
                else if (tag == TagParaText)
                {
                    current.Append(DecodeParaText(body, i, size));
                }

                i += size;
            }

            if (current.Length > 0)
            {
                paragraphs.Add(current.ToString());
            }

            var filtered = new List<string>(paragraphs.Count);
            foreach (string rawPara in paragraphs)
            {
                string p = CleanArtifacts(rawPara).Trim();
                string t = p.TrimEnd();
                if (t.Trim().Length > 0)
                {
                    filtered.Add(t);
                }
            }

            return filtered;
        }

        private static string DecodeParaText(byte[] buf, int offset, int size)
        {
            int count = size / 2;
            var codes = new int[count];
            for (int k = 0; k < count; k++)
            {
                int p = offset + k * 2;
                codes[k] = buf[p] | (buf[p + 1] << 8);
            }

            var sb = new StringBuilder(count);
            int i = 0;
            while (i < count)
            {
                int w = codes[i];
                if (w >= 0x20)
                {
                    if (w >= 0xD800 && w <= 0xDBFF && i + 1 < count
                        && codes[i + 1] >= 0xDC00 && codes[i + 1] <= 0xDFFF)
                    {
                        sb.Append((char)w);
                        sb.Append((char)codes[i + 1]);
                        i += 2;
                        continue;
                    }

                    if (IsBinaryPair(w) && NullRunAt(codes, i + 1, 4))
                    {
                        i++;
                        while (i < count && codes[i] == 0)
                        {
                            i++;
                        }

                        continue;
                    }

                    sb.Append((char)w);
                    i++;
                    continue;
                }

                switch (w)
                {
                    case 0x000A:
                        sb.Append('\n');
                        i += 1;
                        break;
                    case 0x000D:
                        i = count;
                        break;
                    case 0x0018:
                        sb.Append('-');
                        i += 1;
                        break;
                    case 0x001E:
                    case 0x001F:
                        sb.Append(' ');
                        i += 1;
                        break;
                    case 0x0009:
                        sb.Append('\t');
                        i += 8;
                        break;
                    case 0x0000:
                    case 0x0019:
                    case 0x001A:
                    case 0x001B:
                    case 0x001C:
                    case 0x001D:
                        i += 1;
                        break;
                    default:
                        i += 8;
                        break;
                }
            }

            return CleanArtifacts(sb.ToString());
        }

                private static string CleanArtifacts(string text)
        {
            if (text.Length == 0)
            {
                return text;
            }

            var keep = new bool[text.Length];
            for (int i = 0; i < text.Length; i++)
            {
                keep[i] = true;
            }

            int idx = 0;
            while (idx < text.Length)
            {
                if (!IsBinaryPair(text[idx]))
                {
                    idx++;
                    continue;
                }

                int end = idx;
                while (end < text.Length && IsBinaryPair(text[end]))
                {
                    end++;
                }

                if (end - idx >= 2)
                {
                    for (int k = idx; k < end; k++)
                    {
                        keep[k] = false;
                    }
                }

                idx = end;
            }

            var sb = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                if (keep[i])
                {
                    sb.Append(text[i]);
                }
            }

            return sb.ToString();
        }

        private static bool IsBinaryPair(char c)
        {
            return IsBinaryPair((int)c);
        }

                private static bool IsBinaryPair(int code)
        {
            int hi = (code >> 8) & 0xFF;
            int lo = code & 0xFF;
            return hi >= 0x20 && hi <= 0x7E && lo >= 0x20 && lo <= 0x7E;
        }

        private static bool NullRunAt(int[] codes, int start, int length)
        {
            if (start + length > codes.Length)
            {
                return false;
            }

            for (int k = 0; k < length; k++)
            {
                if (codes[start + k] != 0)
                {
                    return false;
                }
            }

            return true;
        }

    }
}