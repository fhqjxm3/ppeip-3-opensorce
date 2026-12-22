using System;
using System.IO;
using System.Text;

namespace ppiep.Core;

public static class StartupVersionNotice
{
    public static void ShowIfNewer(string receiptPath, Version current, Func<bool> show)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(receiptPath))!;
        Directory.CreateDirectory(directory);
        using var claim = Acquire(receiptPath + ".lock");
        if (claim == null) return;

        if (File.Exists(receiptPath) &&
            Version.TryParse(File.ReadAllText(receiptPath).Trim(), out var previous) &&
            current.CompareTo(previous) <= 0)
            return;

        if (!show()) return;

        string temporary = receiptPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, current.ToString(), new UTF8Encoding(false));
            if (File.Exists(receiptPath)) File.Replace(temporary, receiptPath, null);
            else File.Move(temporary, receiptPath);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static FileStream? Acquire(string path)
    {
        try { return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }
}
