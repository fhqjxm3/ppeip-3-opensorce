using System;
using System.Text;

namespace DocStamp.Core
{
        public static class StampNaming
    {
        public const string Prefix = "DOC";
        private const int MaxLayerLength = 255;

        public static string LayerForKind(DocKind kind)
        {
            return Prefix + "_" + kind.ToString().ToUpperInvariant();
        }

        public static string LayerForMode(StampMode mode)
        {
            switch (mode)
            {
                case StampMode.Table:
                    return Prefix + "_TABLE";
                case StampMode.Vector:
                    return Prefix + "_VECTOR";
                case StampMode.Image:
                    return Prefix + "_IMAGE";
                default:
                    return Prefix + "_MISC";
            }
        }

                public static string DocumentLayer(DocKind kind, string? fileName)
        {
            string baseLayer = LayerForKind(kind);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                return baseLayer;
            }

            string stem = System.IO.Path.GetFileNameWithoutExtension(fileName) ?? string.Empty;
            string safe = Sanitize(stem);
            if (safe.Length == 0)
            {
                return baseLayer;
            }

            if (safe.Length > 40)
            {
                safe = safe.Substring(0, 40);
            }

            return Sanitize(baseLayer + "_" + safe);
        }

                public static string Sanitize(string raw)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return string.Empty;
            }

            const string invalid = "<>/\\\":;?*|,=`";
            var sb = new StringBuilder(raw.Length);
            foreach (char ch in raw)
            {
                if (char.IsControl(ch) || invalid.IndexOf(ch) >= 0)
                {
                    sb.Append('_');
                }
                else if (ch == ' ')
                {
                    sb.Append('_');
                }
                else
                {
                    sb.Append(ch);
                }
            }

            string s = sb.ToString().Trim('_', '.');
            while (s.IndexOf("__", StringComparison.Ordinal) >= 0)
            {
                s = s.Replace("__", "_");
            }

            if (s.Length > MaxLayerLength)
            {
                s = s.Substring(0, MaxLayerLength);
            }

            return s;
        }

                public static string EnsureLayerScript(string layerName)
        {
            string safe = Sanitize(layerName);
            if (safe.Length == 0)
            {
                safe = Prefix + "_MISC";
            }

            return "_.-LAYER\n_M\n" + safe + "\n\n";
        }

        public static string SetCurrentLayerScript(string layerName)
        {
            string safe = Sanitize(layerName);
            return "_.CLAYER\n" + safe + "\n";
        }
    }
}