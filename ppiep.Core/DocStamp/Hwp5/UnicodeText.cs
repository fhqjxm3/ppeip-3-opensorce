using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace DocStamp.Core.Hwp5
{
        public static class UnicodeText
    {
                public static bool IsXmlInvalid(int codePoint)
        {
            if (codePoint < 0x20)
            {
                return codePoint != 0x09 && codePoint != 0x0A && codePoint != 0x0D;
            }

            if (codePoint >= 0xD800 && codePoint <= 0xDFFF)
            {
                return true;
            }

            if (codePoint == 0xFFFE || codePoint == 0xFFFF)
            {
                return true;
            }

            return false;
        }

                public static string Sanitize(string? value)
        {
            if (value == null || value.Length == 0)
            {
                return string.Empty;
            }

            var sb = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];

                if (c == '\r')
                {
                    if (i + 1 < value.Length && value[i + 1] == '\n')
                    {
                        i++;
                    }

                    sb.Append('\n');
                    continue;
                }

                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                    {
                        sb.Append(c);
                        sb.Append(value[i + 1]);
                        i++;
                        continue;
                    }

                    continue;
                }

                if (char.IsLowSurrogate(c))
                {
                    continue;
                }

                if (IsXmlInvalid(c))
                {
                    continue;
                }

                sb.Append(c);
            }

            return sb.ToString();
        }

                public static string EscapeXml(string? value, bool attribute = false)
        {
            string s = Sanitize(value);
            if (s.Length == 0)
            {
                return string.Empty;
            }

            var sb = new StringBuilder(s.Length + 16);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '&': sb.Append("&amp;"); break;
                    case '<': sb.Append("&lt;"); break;
                    case '>': sb.Append("&gt;"); break;
                    case '"': sb.Append(attribute ? "&quot;" : "\""); break;
                    case '\'': sb.Append(attribute ? "&apos;" : "'"); break;
                    default: sb.Append(c); break;
                }
            }

            return sb.ToString();
        }

                public static string HwpColorToHex(uint colorRef)
        {
            if (colorRef == 0 || colorRef == 0xFFFFFFFF)
            {
                return "#000000";
            }

            int r = (int)(colorRef & 0xFF);
            int g = (int)((colorRef >> 8) & 0xFF);
            int b = (int)((colorRef >> 16) & 0xFF);
            return string.Format(CultureInfo.InvariantCulture, "#{0:X2}{1:X2}{2:X2}", r, g, b);
        }

                public static int CountInvalid(string? value)
        {
            if (value == null || value.Length == 0)
            {
                return 0;
            }

            int bad = 0;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                    {
                        i++;
                        continue;
                    }

                    bad++;
                    continue;
                }

                if (char.IsLowSurrogate(c) || IsXmlInvalid(c))
                {
                    bad++;
                }
            }

            return bad;
        }
    }
}