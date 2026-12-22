using System;
using System.Collections.Generic;
using System.Linq;

namespace ppiep.Core;

public enum FeatureLayout { WorkPage, TablePage, Palette, Print, Catalog }

public sealed record SearchHit(
    string Key, string Title, string Command, string Description,
    FeatureLayout Layout, int Score, int Tier);

public static class FeatureLayouts
{
    private static readonly HashSet<string> TableKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "table2excel", "excel2table", "tableupdate", "attributetable", "xdatatable", "blocktable",
        "cadtable2excel", "odtableexport", "vertex2excel", "textexport", "pointexport", "block2excel",
        "earthworktable", "stationcell", "crosssectionfile", "inp2excel", "flowdata",
    };

    private static readonly HashSet<string> PaletteKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "profilepalette", "profileview", "profileviewsync", "sectionview", "sectionviewstation",
        "netbrowser", "stationexplorer",
    };

    private static readonly HashSet<string> PrintKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "multiplot", "screenshot", "regionplot", "numberplot",
    };


    public static FeatureLayout For(string key)
    {
        if (key == null) return FeatureLayout.WorkPage;
        if (PaletteKeys.Contains(key)) return FeatureLayout.Palette;
        if (PrintKeys.Contains(key)) return FeatureLayout.Print;
        if (TableKeys.Contains(key)) return FeatureLayout.TablePage;
        if (key.IndexOf("table", StringComparison.Ordinal) >= 0) return FeatureLayout.TablePage;
        return FeatureLayout.WorkPage;
    }

    public static int Count(FeatureLayout layout)
    {
        int n = 0;
        foreach (var f in FeatureCatalog.Ordered) if (For(f.Key) == layout) n++;
        return n;
    }
}

public static class FeatureSearch
{
    public static IReadOnlyList<SearchHit> Query(string? query, int limit = 12, FeatureLayout? layout = null,
        string? tag = null, bool productionOnly = false, FeatureMaturity? maturity = null,
        Func<string, long>? usageCountProvider = null)
    {
        string q = (query ?? string.Empty).Trim();
        Func<string, long> countOf = usageCountProvider ?? FeatureUsageTracker.GetCount;
        var hits = new List<SearchHit>();
        foreach (var f in FeatureCatalog.Ordered)
        {
            var lay = FeatureLayouts.For(f.Key);
            var mat = FeatureMaturityRegistry.Get(f.Key);
            bool exact = q.Length > 0 && (Eq(f.Title, q) || Eq(f.Command, q));
            if (!exact)
            {
                if (layout.HasValue && lay != layout.Value) continue;
                if (!string.IsNullOrEmpty(tag) && !MatchesTag(f, lay, tag)) continue;
                if (productionOnly && mat == FeatureMaturity.ReviewPlan) continue;
                if (maturity.HasValue && mat != maturity.Value) continue;
            }

            int score = Score(f.Key, f.Title, f.Command, f.Description, q);
            if (q.Length > 0 && score == 0) continue;
            hits.Add(new SearchHit(f.Key, f.Title, f.Command, f.Description, lay, score, TierOf(f.Title, f.Command, q)));
        }
        if (q.Length == 0)
        {
            hits = hits.OrderByDescending(h => countOf(h.Key)).ToList();
        }
        else
        {
            hits.Sort((a, b) =>
            {
                int tier = b.Tier.CompareTo(a.Tier);
                if (tier != 0) return tier;
                int s = b.Score.CompareTo(a.Score);
                if (s != 0) return s;
                int usage = countOf(b.Key).CompareTo(countOf(a.Key));
                if (usage != 0) return usage;
                int prod = FeatureMaturityRegistry.IsProduction(b.Key).CompareTo(FeatureMaturityRegistry.IsProduction(a.Key));
                if (prod != 0) return prod;
                int len = a.Title.Length.CompareTo(b.Title.Length);
                return len != 0 ? len : string.CompareOrdinal(a.Key, b.Key);
            });
        }
        if (limit > 0 && hits.Count > limit) hits.RemoveRange(limit, hits.Count - limit);
        return hits;
    }

    private static bool MatchesTag(Feature f, FeatureLayout lay, string? tag)
    {
        if (tag == null) return true;
        if (tag == "recent") return true;
        switch (tag)
        {
            case "work": return lay == FeatureLayout.WorkPage;
            case "table": return lay == FeatureLayout.TablePage;
            case "palette": return lay == FeatureLayout.Palette;
            case "print": return lay == FeatureLayout.Print;
            case "catalog": return lay == FeatureLayout.Catalog;
            default: return true;
        }
    }

    private static int Score(string key, string title, string command, string desc, string q)
    {
        if (q.Length == 0) return 1;
        int score = 0;
        if (Eq(title, q)) score += 120;
        else if (Starts(title, q)) score += 90;
        else if (Has(title, q)) score += 60;

        if (Eq(command, q)) score += 100;
        else if (Starts(command, q)) score += 80;
        else if (Has(command, q)) score += 55;

        if (Has(key, q)) score += 40;
        if (Has(desc, q)) score += 20;

        foreach (var tok in q.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (tok == q) continue;
            if (Has(title, tok)) score += 25;
            if (Has(desc, tok)) score += 10;
        }

        if (score == 0) score += FuzzyScore(key, title, command, desc, q);
        return score;
    }

        private static int FuzzyScore(string key, string title, string command, string desc, string q)
    {
        int s = 0;
        if (Subsequence(title, q)) s += 45;
        else if (Subsequence(key, q)) s += 22;
        else if (Subsequence(command, q)) s += 18;
        else if (Subsequence(desc, q)) s += 10;

        if (ChosungSubsequence(title, q)) s += 40;

        foreach (var tok in q.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (tok.Length < 4) continue;
            if (NearWord(title, tok)) { s += 28; break; }
        }
        return s;
    }

    private static bool Subsequence(string? haystack, string needle)
    {
        if (haystack == null || haystack.Length == 0 || needle.Length < 2) return false;
        int i = 0;
        foreach (var c in haystack)
        {
            if (i >= needle.Length) break;
            if (char.ToLowerInvariant(c) == char.ToLowerInvariant(needle[i])) i++;
        }
        return i == needle.Length;
    }

    private static bool NearWord(string? haystack, string token)
    {
        if (haystack == null || haystack.Length == 0) return false;
        foreach (var w in haystack.Split(new[] { ' ', '-', '_', '·', '/', '(', ')' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (Math.Abs(w.Length - token.Length) > 1) continue;
            if (Levenshtein(w, token, 2) <= 1) return true;
        }
        return false;
    }

        private static int Levenshtein(string a, string b, int cap)
    {
        int n = a.Length, m = b.Length;
        if (Math.Abs(n - m) > cap) return cap + 1;
        var prev = new int[m + 1];
        var cur = new int[m + 1];
        for (int j = 0; j <= m; j++) prev[j] = j;
        for (int i = 1; i <= n; i++)
        {
            cur[0] = i;
            int rowMin = cur[0];
            for (int j = 1; j <= m; j++)
            {
                int cost = char.ToLowerInvariant(a[i - 1]) == char.ToLowerInvariant(b[j - 1]) ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
                if (cur[j] < rowMin) rowMin = cur[j];
            }
            if (rowMin > cap) return cap + 1;
            var tmp = prev; prev = cur; cur = tmp;
        }
        return prev[m];
    }

    private const string ChosungTable = "ㄱㄲㄴㄷㄸㄹㅁㅂㅃㅅㅆㅇㅈㅉㅊㅋㅌㅍㅎ";

        private static string ToChosung(string s)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var ch in s ?? string.Empty)
        {
            if (ch >= '\uAC00' && ch <= '\uD7A3') sb.Append(ChosungTable[(ch - '\uAC00') / 588]);
            else if (ChosungTable.IndexOf(ch) >= 0) sb.Append(ch);
        }
        return sb.ToString();
    }

    private static bool ChosungSubsequence(string? title, string q)
    {
        var qc = ToChosung(q);
        if (qc.Length < 2) return false;
        var tc = ToChosung(title ?? string.Empty);
        return tc.Length >= qc.Length && Subsequence(tc, qc);
    }

        private static int TierOf(string title, string command, string q)
    {
        if (q.Length == 0) return 0;
        if (Eq(title, q) || Eq(command, q) || Starts(title, q) || Starts(command, q)) return 3;
        if (Has(title, q) || Has(command, q)) return 2;
        return 1;
    }

    private static bool Has(string? s, string q) =>
        s != null && q.Length > 0 && s.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;

    private static bool Starts(string? s, string q) =>
        s != null && q.Length > 0 && s.StartsWith(q, StringComparison.OrdinalIgnoreCase);

    private static bool Eq(string? s, string q) =>
        s != null && string.Equals(s.Trim(), q, StringComparison.OrdinalIgnoreCase);
}