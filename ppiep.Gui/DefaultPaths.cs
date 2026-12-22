using System;
using System.IO;

namespace ppiep.Gui;

public static class DefaultPaths
{
    public static string OutputDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ppiep");

    public static string OutputFile(string fileName) =>
        Path.Combine(OutputDirectory, fileName);

    public static string ResolveOutputPath(string? raw, string defaultFileName)
    {
        string trimmed = (raw ?? string.Empty).Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(trimmed)
            || trimmed.StartsWith(@"C:\ppiep_samples", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith(@"C:\ppiep_out", StringComparison.OrdinalIgnoreCase))
        {
            return OutputFile(defaultFileName);
        }
        return trimmed;
    }
}
