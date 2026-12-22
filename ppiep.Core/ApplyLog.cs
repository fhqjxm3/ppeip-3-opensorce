using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace ppiep.Core;

public sealed record ApplyLogEntry(string Timestamp, string FeatureKey, string Command, string Receipt);

public static class ApplyLog
{
        public static string? Directory { get; set; }

    private static string ResolveDir()
    {
        if (!string.IsNullOrEmpty(Directory)) return Directory!;
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ppiep", "receipts");
            System.IO.Directory.CreateDirectory(dir);
            return dir;
        }
        catch
        {
            string fallback = Path.Combine(Path.GetTempPath(), "ppiep_receipts");
            System.IO.Directory.CreateDirectory(fallback);
            return fallback;
        }
    }

        public static string? Append(string featureKey, string command, string receipt, DateTime? at = null)
    {
        try
        {
            var ts = (at ?? DateTime.Now);
            string path = Path.Combine(ResolveDir(), ts.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".jsonl");
            string line = "{\"ts\":\"" + ts.ToString("o", CultureInfo.InvariantCulture) +
                          "\",\"feature\":\"" + Esc(featureKey) +
                          "\",\"command\":\"" + Esc(command) +
                          "\",\"receipt\":\"" + Esc(receipt) + "\"}";
            File.AppendAllText(path, line + "\n", Encoding.UTF8);
            return path;
        }
        catch
        {
            return null;
        }
    }

        public static IReadOnlyList<ApplyLogEntry> Recent(int limit = 50)
    {
        var list = new List<ApplyLogEntry>();
        try
        {
            string dir = ResolveDir();
            var files = System.IO.Directory.GetFiles(dir, "*.jsonl");
            Array.Sort(files, StringComparer.Ordinal);
            for (int i = files.Length - 1; i >= 0 && list.Count < limit; i--)
            {
                string[] lines;
                try { lines = File.ReadAllLines(files[i], Encoding.UTF8); }
                catch { continue; }
                for (int j = lines.Length - 1; j >= 0 && list.Count < limit; j--)
                {
                    var e = Parse(lines[j]);
                    if (e != null) list.Add(e);
                }
            }
        }
        catch {  }
        return list;
    }

        public static void Reset()
    {
        try
        {
            if (!string.IsNullOrEmpty(Directory) && System.IO.Directory.Exists(Directory))
                foreach (var f in System.IO.Directory.GetFiles(Directory, "*.jsonl")) File.Delete(f);
        }
        catch {  }
        Directory = null;
    }

    private static ApplyLogEntry? Parse(string line)
    {
        try
        {
            if (line.IndexOf("\"feature\":\"", StringComparison.Ordinal) < 0) return null;
            return new ApplyLogEntry(
                Str(line, "ts"), Str(line, "feature"), Str(line, "command"), Str(line, "receipt"));
        }
        catch { return null; }
    }

    private static string Str(string line, string key)
    {
        string pat = "\"" + key + "\":\"";
        int i = line.IndexOf(pat, StringComparison.Ordinal);
        if (i < 0) return "";
        int start = i + pat.Length;
        int end = start;
        while (end < line.Length)
        {
            if (line[end] == '\\') { end += 2; continue; }
            if (line[end] == '"') break;
            end++;
        }
        return Unesc(line.Substring(start, end - start));
    }

    private static string Esc(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"")
                .Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
    }

    private static string Unesc(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("\\n", "\n").Replace("\\r", "\r").Replace("\\t", "\t")
                .Replace("\\\"", "\"").Replace("\\\\", "\\");
    }
}