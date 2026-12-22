using System;

namespace DocStamp.Core
{
        public static class TableTextContrast
    {
                public const double MinimumRatio = 4.5;

                public static double RelativeLuminance(uint rgb)
        {
            double r = Linearize((rgb >> 16) & 0xFFu);
            double g = Linearize((rgb >> 8) & 0xFFu);
            double b = Linearize(rgb & 0xFFu);
            return 0.2126 * r + 0.7152 * g + 0.0722 * b;
        }

                public static double Ratio(uint first, uint second)
        {
            double a = RelativeLuminance(first & 0xFFFFFFu);
            double b = RelativeLuminance(second & 0xFFFFFFu);
            double hi = Math.Max(a, b);
            double lo = Math.Min(a, b);
            return (hi + 0.05) / (lo + 0.05);
        }

                public static uint ReadableTextRgb(uint background, uint? preferred)
        {
            uint bg = background & 0xFFFFFFu;
            if (preferred.HasValue && Ratio(preferred.Value, bg) >= MinimumRatio)
            {
                return preferred.Value & 0xFFFFFFu;
            }

            return Ratio(0x000000u, bg) >= Ratio(0xFFFFFFu, bg) ? 0x000000u : 0xFFFFFFu;
        }

        private static double Linearize(uint channel)
        {
            double c = channel / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
    }
}
