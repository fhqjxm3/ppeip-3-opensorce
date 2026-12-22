using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace ppiep.Core;

public enum SwmmEngineKind
{
    CliExecutable,
    NativeSharedLibrary
}

public sealed record SwmmEngineLocation(
    string Path,
    SwmmEngineKind Kind,
    string SourceLabel);

public static class SwmmEngineLocator
{
    public const string SampleResourceName = "ppiep.Core.Samples.swmm52_urban_sample.inp";

    public static SwmmEngineLocation? FindDefault(
        string? explicitPath = null,
        string? assemblyDirOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            string trimmed = explicitPath!.Trim().Trim('"');
            if (File.Exists(trimmed))
                return new SwmmEngineLocation(Path.GetFullPath(trimmed), Classify(trimmed), "explicit");
        }

        bool isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        string[] candidateNames = isWin
            ? new[] { "runswmm.exe", "swmm5.dll" }
            : new[] { "runswmm", "libswmm5.so" };

        string asmDir = !string.IsNullOrWhiteSpace(assemblyDirOverride)
            ? assemblyDirOverride!
            : Path.GetDirectoryName(typeof(SwmmEngineLocator).Assembly.Location) ?? AppContext.BaseDirectory;

        var bundledBases = new List<string>();
        if (!string.IsNullOrWhiteSpace(asmDir))
        {
            bundledBases.Add(Path.Combine(asmDir, "Engines", "swmm5"));
            bundledBases.Add(Path.Combine(asmDir, "Engines"));
            string? parent = Path.GetDirectoryName(asmDir);
            if (!string.IsNullOrEmpty(parent))
                bundledBases.Add(Path.Combine(parent!, "Engines", "swmm5"));
            var probe = new DirectoryInfo(asmDir);
            for (int i = 0; i < 6 && probe != null; i++, probe = probe.Parent)
            {
                bundledBases.Add(Path.Combine(probe.FullName, "vendor", "engines", "swmm5"));
            }
        }

        foreach (string dir in bundledBases)
        {
            foreach (string name in candidateNames)
            {
                string full = Path.Combine(dir, name);
                if (File.Exists(full))
                    return new SwmmEngineLocation(Path.GetFullPath(full), Classify(full), "bundled");
            }
        }

        foreach (string envName in new[] { "PPIEP_SWMM5_PATH", "SWMM5_PATH" })
        {
            string? envVal = Environment.GetEnvironmentVariable(envName);
            if (string.IsNullOrWhiteSpace(envVal)) continue;
            string cleaned = envVal!.Trim().Trim('"');
            if (File.Exists(cleaned))
                return new SwmmEngineLocation(Path.GetFullPath(cleaned), Classify(cleaned), $"env:{envName}");
            if (Directory.Exists(cleaned))
            {
                foreach (string name in candidateNames)
                {
                    string full = Path.Combine(cleaned, name);
                    if (File.Exists(full))
                        return new SwmmEngineLocation(Path.GetFullPath(full), Classify(full), $"env:{envName}");
                }
            }
        }

        if (isWin)
        {
            foreach (string root in new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            })
            {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
                try
                {
                    foreach (string dir in Directory.GetDirectories(root, "EPA SWMM 5.2*"))
                    {
                        foreach (string name in candidateNames)
                        {
                            string full = Path.Combine(dir, name);
                            if (File.Exists(full))
                                return new SwmmEngineLocation(Path.GetFullPath(full), Classify(full), "installed");
                        }
                    }
                }
                catch
                {
                }
            }
        }
        else
        {
            foreach (string dir in new[] { "/usr/local/bin", "/usr/bin", "/opt/swmm5" })
            {
                foreach (string name in candidateNames)
                {
                    string full = Path.Combine(dir, name);
                    if (File.Exists(full))
                        return new SwmmEngineLocation(Path.GetFullPath(full), Classify(full), "installed");
                }
            }
        }

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (string entry in pathEnv.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            string dir = entry.Trim();
            foreach (string name in candidateNames)
            {
                string full = Path.Combine(dir, name);
                if (File.Exists(full))
                    return new SwmmEngineLocation(Path.GetFullPath(full), Classify(full), "path");
            }
        }

        return null;
    }

    public static SwmmEngineKind Classify(string path)
    {
        string ext = Path.GetExtension(path ?? string.Empty).ToLowerInvariant();
        if (ext == ".dll" || ext == ".so" || ext == ".dylib")
            return SwmmEngineKind.NativeSharedLibrary;
        return SwmmEngineKind.CliExecutable;
    }

    public static byte[] ReadEmbeddedSampleInp()
    {
        using Stream? stream = typeof(SwmmEngineLocator).Assembly.GetManifestResourceStream(SampleResourceName);
        if (stream == null)
            throw new FileNotFoundException($"내장 SWMM 샘플 리소스를 찾을 수 없습니다: {SampleResourceName}");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
