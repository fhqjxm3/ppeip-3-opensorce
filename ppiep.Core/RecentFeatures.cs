using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ppiep.Core;

public static class RecentFeatures
{
    public const int Capacity = 5;
    private static readonly List<string> _keys = new List<string>();
    private static bool _loaded;

        public static string? StorePath { get; set; }

    public static IReadOnlyList<string> Items
    {
        get { EnsureLoaded(); return _keys.ToArray(); }
    }

    public static void Push(string featureKey)
    {
        if (string.IsNullOrWhiteSpace(featureKey)) return;
        EnsureLoaded();
        _keys.Remove(featureKey);
        _keys.Insert(0, featureKey);
        while (_keys.Count > Capacity) _keys.RemoveAt(_keys.Count - 1);
        Save();
    }

        public static void Reset()
    {
        _keys.Clear();
        _loaded = false;
        StorePath = null;
    }

    private static string ResolvePath()
    {
        if (!string.IsNullOrEmpty(StorePath)) return StorePath!;
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ppiep");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "recent.json");
        }
        catch
        {
            return Path.Combine(Path.GetTempPath(), "ppiep_recent.json");
        }
    }

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            string path = ResolvePath();
            if (!File.Exists(path)) return;
            string raw = File.ReadAllText(path, Encoding.UTF8);
            foreach (var line in raw.Split('\n'))
            {
                string k = line.Trim().Trim(',', '"', '[', ']', ' ');
                if (k.Length > 0 && k != "keys" && !_keys.Contains(k)) _keys.Add(k);
                if (_keys.Count >= Capacity) break;
            }
        }
        catch {  }
    }

    private static void Save()
    {
        try
        {
            var sb = new StringBuilder();
            sb.Append("[\n");
            for (int i = 0; i < _keys.Count; i++)
                sb.Append("  \"").Append(_keys[i]).Append('"').Append(i == _keys.Count - 1 ? "\n" : ",\n");
            sb.Append("]\n");
            File.WriteAllText(ResolvePath(), sb.ToString(), Encoding.UTF8);
        }
        catch {  }
    }
}