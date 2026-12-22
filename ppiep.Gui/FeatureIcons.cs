using System;
using System.Collections.Generic;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ppiep.Gui;

public static class FeatureIcons
{
    private const string Prefix = "ppiep.Gui.Resources.";
    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.Ordinal);

        public static ImageSource? Get(string key, bool dark = true)
        => Load(Prefix32(dark) + Normalize(key) + ".png");

        public static ImageSource? GetSmall(string key, bool dark = true)
        => Load(Prefix16(dark) + Normalize(key) + ".png");

        public static ImageSource? FromFile(string? fileName, bool dark = true)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return Load(Prefix32(dark) + "generic.png");
        return Load(Themed(fileName!, dark));
    }

        public static string Themed(string fileName, bool dark)
    {
        if (dark) return fileName.Replace("icl16_", "ic16_").Replace("icl_", "ic_");
        if (fileName.StartsWith("ic16_", StringComparison.Ordinal))
            return "icl16_" + fileName.Substring(5);
        if (fileName.StartsWith("ic_", StringComparison.Ordinal))
            return "icl_" + fileName.Substring(3);
        return fileName;
    }

    private static string Prefix32(bool dark) => dark ? "ic_" : "icl_";

    private static string Prefix16(bool dark) => dark ? "ic16_" : "icl16_";

        public static bool Exists(string fileName)
    {
        using var s = typeof(FeatureIcons).Assembly.GetManifestResourceStream(Prefix + fileName);
        return s != null;
    }

    private static string Normalize(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "generic";
        string k = key.Trim();
        if (k.StartsWith("ic16_", StringComparison.Ordinal)) k = k.Substring(5);
        else if (k.StartsWith("ic_", StringComparison.Ordinal)) k = k.Substring(3);
        int dot = k.LastIndexOf('.');
        if (dot > 0) k = k.Substring(0, dot);
        return k;
    }

    private static ImageSource? Load(string fileName)
    {
        if (Cache.TryGetValue(fileName, out var cached)) return cached;

        var asm = typeof(FeatureIcons).Assembly;
        var stream = asm.GetManifestResourceStream(Prefix + fileName);
        if (stream == null)
        {
            string alt = fileName.StartsWith("icl", StringComparison.Ordinal)
                ? fileName.Replace("icl16_", "ic16_").Replace("icl_", "ic_")
                : Themed(fileName, false);
            if (alt != fileName) stream = asm.GetManifestResourceStream(Prefix + alt);
        }
        if (stream == null && fileName != "ic_generic.png")
        {
            fileName = "ic_generic.png";
            if (Cache.TryGetValue(fileName, out var generic)) return generic;
            stream = asm.GetManifestResourceStream(Prefix + fileName);
        }
        if (stream == null) { Cache[fileName] = null; return null; }

        using (stream)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.StreamSource = stream;
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                bmp.Freeze();
                Cache[fileName] = bmp;
                return bmp;
            }
            catch
            {
                Cache[fileName] = null;
                return null;
            }
        }
    }
}