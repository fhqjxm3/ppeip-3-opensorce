using System;
using System.IO;
using System.Text;

namespace ppiep.Core;

public sealed record DemoTextStyleSetting(string StyleName, string FontFile)
{
        public static readonly DemoTextStyleSetting Inherit = new("", "");

        public bool IsActive => !string.IsNullOrWhiteSpace(StyleName);
}

public static class DemoTextStyle
{
        public static string? Directory { get; set; }

    private static string ResolvePath()
    {
        string dir = !string.IsNullOrEmpty(Directory)
            ? Directory!
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ppiep");
        System.IO.Directory.CreateDirectory(dir);
        return Path.Combine(dir, "demo-text-style.json");
    }

        public static DemoTextStyleSetting Load()
    {
        try
        {
            string path = ResolvePath();
            if (!File.Exists(path)) return DemoTextStyleSetting.Inherit;
            string json = File.ReadAllText(path, Encoding.UTF8);
            string style = ExtractString(json, "styleName");
            string font = ExtractString(json, "fontFile");
            return new DemoTextStyleSetting(style, font);
        }
        catch
        {
            return DemoTextStyleSetting.Inherit;
        }
    }

        public static string? Save(DemoTextStyleSetting setting)
    {
        try
        {
            string path = ResolvePath();
            string json = "{\"styleName\":\"" + Esc(setting.StyleName) +
                          "\",\"fontFile\":\"" + Esc(setting.FontFile) + "\"}";
            File.WriteAllText(path, json, Encoding.UTF8);
            return path;
        }
        catch
        {
            return null;
        }
    }

        public static string? Clear() => Save(DemoTextStyleSetting.Inherit);

    private static string Esc(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s ?? "")
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    private static string ExtractString(string json, string key)
    {
        string needle = "\"" + key + "\"";
        int k = json.IndexOf(needle, StringComparison.Ordinal);
        if (k < 0) return "";
        int colon = json.IndexOf(':', k + needle.Length);
        if (colon < 0) return "";
        int q1 = json.IndexOf('"', colon + 1);
        if (q1 < 0) return "";
        var sb = new StringBuilder();
        for (int i = q1 + 1; i < json.Length; i++)
        {
            char c = json[i];
            if (c == '\\' && i + 1 < json.Length)
            {
                char n = json[++i];
                switch (n)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (i + 4 < json.Length &&
                            int.TryParse(json.Substring(i + 1, 4), System.Globalization.NumberStyles.HexNumber,
                                System.Globalization.CultureInfo.InvariantCulture, out int code))
                        { sb.Append((char)code); i += 4; }
                        break;
                    default: sb.Append(n); break;
                }
            }
            else if (c == '"') break;
            else sb.Append(c);
        }
        return sb.ToString();
    }
}