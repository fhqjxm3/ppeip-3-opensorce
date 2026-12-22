using System;
using System.Text;

namespace DocStamp.Core.Hwp5
{
        public sealed class HwpxHeaderBuilder
    {
        private readonly StringBuilder _sb = new StringBuilder(4096);
        private readonly int _sectionCount;

        public HwpxHeaderBuilder(int sectionCount)
        {
            _sectionCount = Math.Max(1, sectionCount);
            _sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            _sb.Append("<hh:head xmlns:hh=\"http://www.hancom.co.kr/hwpml/2011/head\" version=\"1.5\" secCnt=\"")
               .Append(_sectionCount).Append("\">");
            _sb.Append("<hh:beginNum page=\"1\" footnote=\"1\" endnote=\"1\" pic=\"1\" tbl=\"1\" equation=\"1\"/>");
            _sb.Append("<hh:refList>");
        }

                public HwpxHeaderBuilder FontFaces(int itemCount, string inner)
        {
            _sb.Append("<hh:fontfaces itemCnt=\"").Append(Math.Max(0, itemCount)).Append("\">")
               .Append(inner ?? string.Empty).Append("</hh:fontfaces>");
            return this;
        }

        public HwpxHeaderBuilder BorderFills(int itemCount, string inner)
        {
            _sb.Append("<hh:borderFills itemCnt=\"").Append(Math.Max(0, itemCount)).Append("\">")
               .Append(inner ?? string.Empty).Append("</hh:borderFills>");
            return this;
        }

        public HwpxHeaderBuilder CharProperties(int itemCount, string inner)
        {
            _sb.Append("<hh:charProperties itemCnt=\"").Append(Math.Max(0, itemCount)).Append("\">")
               .Append(inner ?? string.Empty).Append("</hh:charProperties>");
            return this;
        }

        public HwpxHeaderBuilder TabProperties(int itemCount, string inner)
        {
            _sb.Append("<hh:tabProperties itemCnt=\"").Append(Math.Max(0, itemCount)).Append("\">")
               .Append(inner ?? string.Empty).Append("</hh:tabProperties>");
            return this;
        }

        public HwpxHeaderBuilder ParaProperties(int itemCount, string inner)
        {
            _sb.Append("<hh:paraProperties itemCnt=\"").Append(Math.Max(0, itemCount)).Append("\">")
               .Append(inner ?? string.Empty).Append("</hh:paraProperties>");
            return this;
        }

        public HwpxHeaderBuilder Styles(int itemCount, string inner)
        {
            _sb.Append("<hh:styles itemCnt=\"").Append(Math.Max(0, itemCount)).Append("\">")
               .Append(inner ?? string.Empty).Append("</hh:styles>");
            return this;
        }

        public string Finish()
        {
            _sb.Append("</hh:refList>");
            _sb.Append("<hh:compatibleDocument targetProgram=\"HWP201X\"><hh:layoutCompatibility/></hh:compatibleDocument>");
            _sb.Append("<hh:docOption><hh:linkinfo path=\"\" pageInherit=\"0\" footnoteInherit=\"0\"/></hh:docOption>");
            _sb.Append("<hh:trackchageConfig flags=\"56\"/>");
            _sb.Append("</hh:head>");
            return _sb.ToString();
        }

                public static string DefaultStyleElement()
        {
            return "<hh:style id=\"0\" type=\"PARA\" name=\"바탕글\" engName=\"Normal\" paraPrIDRef=\"0\" "
                   + "charPrIDRef=\"0\" nextStyleIDRef=\"0\" langID=\"1042\" lockForm=\"0\"/>";
        }

                public static string DefaultFontFaceElement(string faceName)
        {
            return "<hh:fontface lang=\"HANGUL\" fontCnt=\"1\">"
                   + "<hh:font id=\"0\" face=\"" + UnicodeText.EscapeXml(faceName, true) + "\" type=\"TTF\" isEmbedded=\"0\"/>"
                   + "</hh:fontface>";
        }
    }
}