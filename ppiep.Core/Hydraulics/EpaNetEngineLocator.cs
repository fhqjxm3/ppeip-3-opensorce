using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace ppiep.Core;

public enum EpaNetEngineKind
{
    CliExecutable,
    NativeSharedLibrary
}

public sealed record EpaNetEngineLocation(
    string Path,
    EpaNetEngineKind Kind,
    string SourceLabel);

public static class EpaNetEngineLocator
{
    public const string SampleResourceName = "ppiep.Core.Samples.epanet22_sample.inp";

    public static EpaNetEngineLocation? FindDefault(
        string? explicitPath = null,
        string? assemblyDirOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            string trimmed = explicitPath!.Trim().Trim('"');
            if (File.Exists(trimmed))
                return new EpaNetEngineLocation(Path.GetFullPath(trimmed), Classify(trimmed), "explicit");
        }

        bool isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        string[] candidateNames = isWin
            ? new[] { "runepanet.exe", "epanet22.dll", "epanet2.dll" }
            : new[] { "runepanet", "libepanet22.so", "libepanet2.so" };

        string asmDir = !string.IsNullOrWhiteSpace(assemblyDirOverride)
            ? assemblyDirOverride!
            : Path.GetDirectoryName(typeof(EpaNetEngineLocator).Assembly.Location) ?? AppContext.BaseDirectory;

        var bundledBases = new List<string>();
        if (!string.IsNullOrWhiteSpace(asmDir))
        {
            bundledBases.Add(Path.Combine(asmDir, "Engines", "epanet22"));
            bundledBases.Add(Path.Combine(asmDir, "Engines"));
            string? parent = Path.GetDirectoryName(asmDir);
            if (!string.IsNullOrEmpty(parent))
                bundledBases.Add(Path.Combine(parent!, "Engines", "epanet22"));
            var probe = new DirectoryInfo(asmDir);
            for (int i = 0; i < 6 && probe != null; i++, probe = probe.Parent)
            {
                bundledBases.Add(Path.Combine(probe.FullName, "vendor", "engines", "epanet22"));
            }
        }

        foreach (string dir in bundledBases)
        {
            foreach (string name in candidateNames)
            {
                string full = Path.Combine(dir, name);
                if (File.Exists(full))
                    return new EpaNetEngineLocation(Path.GetFullPath(full), Classify(full), "bundled");
            }
        }

        foreach (string envName in new[] { "PPIEP_EPANET_ENGINE", "PPIEP_EPANET22_PATH", "EPANET_PATH" })
        {
            string? envVal = Environment.GetEnvironmentVariable(envName);
            if (string.IsNullOrWhiteSpace(envVal)) continue;
            string cleaned = envVal!.Trim().Trim('"');
            if (File.Exists(cleaned))
                return new EpaNetEngineLocation(Path.GetFullPath(cleaned), Classify(cleaned), $"env:{envName}");
            if (Directory.Exists(cleaned))
            {
                foreach (string name in candidateNames)
                {
                    string full = Path.Combine(cleaned, name);
                    if (File.Exists(full))
                        return new EpaNetEngineLocation(Path.GetFullPath(full), Classify(full), $"env:{envName}");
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
                    foreach (string dir in Directory.GetDirectories(root, "EPANET 2.2*"))
                    {
                        foreach (string name in candidateNames)
                        {
                            string full = Path.Combine(dir, name);
                            if (File.Exists(full))
                                return new EpaNetEngineLocation(Path.GetFullPath(full), Classify(full), "installed");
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
            foreach (string dir in new[] { "/usr/local/bin", "/usr/bin", "/opt/epanet22" })
            {
                foreach (string name in candidateNames)
                {
                    string full = Path.Combine(dir, name);
                    if (File.Exists(full))
                        return new EpaNetEngineLocation(Path.GetFullPath(full), Classify(full), "installed");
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
                    return new EpaNetEngineLocation(Path.GetFullPath(full), Classify(full), "path");
            }
        }

        return null;
    }

    public static EpaNetEngineKind Classify(string path)
    {
        string ext = Path.GetExtension(path ?? string.Empty).ToLowerInvariant();
        if (ext == ".dll" || ext == ".so" || ext == ".dylib")
            return EpaNetEngineKind.NativeSharedLibrary;
        return EpaNetEngineKind.CliExecutable;
    }

    public static byte[] ReadEmbeddedSampleInp()
    {
        using Stream? stream = typeof(EpaNetEngineLocator).Assembly.GetManifestResourceStream(SampleResourceName);
        if (stream == null)
            throw new InvalidOperationException($"내장 EPANET 샘플 리소스를 찾을 수 없습니다: {SampleResourceName}");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
