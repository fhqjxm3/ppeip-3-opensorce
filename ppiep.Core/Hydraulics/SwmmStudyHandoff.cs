using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ppiep.Core;

public sealed record SwmmStudyHandoffReceipt(int FileCount, string ZipSha256);

public static class SwmmStudyHandoff
{
    private const string SheetName = "diameter-study.xlsx";
    private const string ManifestName = "SHA256SUMS.txt";
    private const int MiB = 1024 * 1024;
    private const int ZipLimit = 210 * MiB;
    private const int ManifestLimit = 4 * 1024;

    private static readonly IReadOnlyDictionary<string, int> Limits = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        [SheetName] = 32 * MiB,
        ["baseline/model.inp"] = 8 * MiB,
        ["baseline/result.rpt"] = 16 * MiB,
        ["baseline/result.out"] = 64 * MiB,
        ["baseline/run-receipt.txt"] = 4096,
        ["alternative/model.inp"] = 8 * MiB,
        ["alternative/result.rpt"] = 16 * MiB,
        ["alternative/result.out"] = 64 * MiB,
        ["alternative/run-receipt.txt"] = 4096,
    };

    public static SwmmStudyHandoffReceipt Export(string path, SwmmDiameterStudyResult study)
    {
        var workbook = SwmmDiameterStudyExporter.BuildWorkbook(study, portable: true);
        string staged = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
            {
                var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
                void Add(string name, Stream stream, string? expected = null)
                {
                    using var entry = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                    string hash = CopyAndHash(stream, entry, Limits[name], name);
                    if (expected != null && hash != expected)
                        throw new InvalidDataException("해석 당시 SHA-256과 일치하지 않습니다. " + name);
                    hashes.Add(name, hash);
                }
                void Run(string prefix, SwmmPipelineResult run)
                {
                    var evidence = run.VerifiedEvidence ?? throw new InvalidDataException("해석 증거가 없습니다.");
                    void Artifact(string name, string hash)
                    {
                        using var source = new FileStream(Path.Combine(run.RunResult.RunDir, name),
                            FileMode.Open, FileAccess.Read, FileShare.Read);
                        Add(prefix + "/" + name, source, hash);
                    }

                    Artifact("model.inp", evidence.InputSha256);
                    Artifact("result.rpt", evidence.ReportSha256);
                    Artifact("result.out", evidence.OutputSha256);
                    string report = string.Join("\n", new[]
                    {
                        "PPiep PPAP F06 / EPA SWMM " + PpapSwmmPipeline.EngineRelease,
                        "Run ID: " + evidence.RunId,
                        "Continuity limit (%): " + evidence.ContinuityLimit.ToString("G17", CultureInfo.InvariantCulture),
                        "Flow routing continuity (%): " + run.ParsedReport!.RoutingContinuityErrorPct?.ToString("G17", CultureInfo.InvariantCulture),
                        "Runoff continuity (%): " + run.ParsedReport.RunoffContinuityErrorPct?.ToString("G17", CultureInfo.InvariantCulture),
                        "Engine SHA-256: " + evidence.EngineSha256,
                        "INP SHA-256: " + evidence.InputSha256,
                        "RPT SHA-256: " + evidence.ReportSha256,
                        "OUT SHA-256: " + evidence.OutputSha256,
                        "",
                    });
                    using var receipt = new MemoryStream(Encoding.UTF8.GetBytes(report));
                    Add(prefix + "/run-receipt.txt", receipt);
                }

                using var sheet = new MemoryStream(workbook, writable: false);
                Add(SheetName, sheet);
                Run("baseline", study.Baseline);
                Run("alternative", study.Alternative);
                using var manifest = new StreamWriter(zip.CreateEntry(ManifestName).Open(), new UTF8Encoding(false));
                manifest.NewLine = "\n";
                foreach (var item in hashes) manifest.WriteLine(item.Value + "  " + item.Key);
            }
            var verified = Verify(staged);
            if (File.Exists(path)) File.Replace(staged, path, null);
            else File.Move(staged, path);
            return verified;
        }
        finally
        {
            if (File.Exists(staged)) File.Delete(staged);
        }
    }

    public static SwmmStudyHandoffReceipt Verify(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > ZipLimit) throw new InvalidDataException("인계 ZIP의 크기 한도를 초과했습니다.");
        using (var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true))
        {
            if (zip.Entries.Count != Limits.Count + 1 ||
                zip.Entries.GroupBy(entry => entry.FullName, StringComparer.Ordinal).Any(group => group.Count() != 1) ||
                zip.Entries.Any(entry => entry.FullName != ManifestName && !Limits.ContainsKey(entry.FullName)))
                throw new InvalidDataException("인계 ZIP의 파일 목록에 누락, 중복 또는 승인되지 않은 항목이 있습니다.");

            var manifest = zip.GetEntry(ManifestName);
            if (manifest == null || manifest.Length > ManifestLimit)
                throw new InvalidDataException("인계 ZIP의 SHA-256 목록을 읽을 수 없습니다.");
            using var contents = new MemoryStream();
            using (var source = manifest.Open()) CopyAndHash(source, contents, ManifestLimit, ManifestName);
            string[] lines = Encoding.ASCII.GetString(contents.ToArray()).TrimEnd('\n').Split('\n');
            if (lines.Length != Limits.Count) throw new InvalidDataException("SHA-256 목록의 줄 수가 올바르지 않습니다.");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string line in lines)
            {
                if (line.Length < 67 || line.Substring(64, 2) != "  ")
                    throw new InvalidDataException("SHA-256 목록 형식을 확인하세요.");
                string name = line.Substring(66);
                if (!Limits.TryGetValue(name, out int limit) || !seen.Add(name))
                    throw new InvalidDataException("SHA-256 목록에 중복 또는 알 수 없는 파일이 있습니다.");
                var entry = zip.GetEntry(name);
                if (entry == null || entry.Length <= 0 || entry.Length > limit)
                    throw new InvalidDataException("인계 파일이 없거나 크기 한도를 초과했습니다. " + name);
                using var source = entry.Open();
                string hash = CopyAndHash(source, Stream.Null, limit, name);
                if (!string.Equals(hash, line.Substring(0, 64), StringComparison.Ordinal))
                    throw new InvalidDataException("인계 파일 SHA-256 불일치. " + name);
            }
        }

        file.Position = 0;
        using var sha = SHA256.Create();
        return new SwmmStudyHandoffReceipt(Limits.Count, Hex(sha.ComputeHash(file)));
    }

    private static string CopyAndHash(Stream source, Stream target, int limit, string name)
    {
        using var sha = SHA256.Create();
        byte[] buffer = new byte[65536];
        int count = 0;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            count += read;
            if (count > limit) throw new InvalidDataException("인계 파일 크기 한도를 초과했습니다. " + name);
            sha.TransformBlock(buffer, 0, read, buffer, 0);
            target.Write(buffer, 0, read);
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Hex(sha.Hash!);
    }

    private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
}
