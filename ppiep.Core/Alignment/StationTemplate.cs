using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ppiep.Core;

public static class StationTemplate
{
        public const string Note = "Labels are user supplied; no survey or design validation.";
        public const string Format = "pipetools.flow-sheet-profile.v1";

    private const long MaxExpanded = 128L * 1024 * 1024;
    private static readonly Regex SafeName = new("^[A-Za-z0-9_.-]+$", RegexOptions.Compiled);

        public static (byte[] Output, string ReceiptJson) MakeTemplate(
        byte[] bundleRaw, (int Index, string Label)[]? labels = null)
    {
        if (bundleRaw.Length == 0 || bundleRaw.Length > MaxExpanded)
            throw new ArgumentException("번들 ZIP 크기가 허용 범위를 벗어났습니다.");

        var files = ReadBundle(bundleRaw);
        try
        {
            return MakeTemplateCore(files, bundleRaw, labels);
        }
        catch (Exception ex) when (ex is JsonException || ex is KeyNotFoundException
            || ex is InvalidOperationException || ex is FormatException)
        {
            throw new ArgumentException("번들 manifest 형식이 올바르지 않습니다.");
        }
    }

    private static (byte[] Output, string ReceiptJson) MakeTemplateCore(
        Dictionary<string, byte[]> files, byte[] bundleRaw, (int Index, string Label)[]? labels)
    {
        if (!files.TryGetValue("manifest.json", out var manifestRaw))
            throw new ArgumentException("번들에 manifest.json이 없습니다.");
        using var mdoc = JsonContracts.Parse(manifestRaw);
        var manifest = mdoc.RootElement;
        if (manifest.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("번들 manifest 형식이 올바르지 않습니다.");
        if (JsonContracts.Text(manifest.GetProperty("format"), "format") != Format)
            throw new ArgumentException("수리계산 시트 검토 번들이 아닙니다.");

        if (manifest.GetProperty("files").ValueKind != JsonValueKind.Object)
            throw new ArgumentException("번들 파일 해시 목록이 없습니다.");
        var declared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in manifest.GetProperty("files").EnumerateObject()) declared.Add(kv.Name);
        var expected = new HashSet<string>(files.Keys.Where(n => n != "manifest.json"), StringComparer.Ordinal);
        if (!declared.SetEquals(expected))
            throw new ArgumentException("번들 파일 목록이 일치하지 않습니다.");
        foreach (var kv in files)
        {
            if (kv.Key == "manifest.json") continue;
            var want = manifest.GetProperty("files").TryGetProperty(kv.Key, out var hv) && hv.ValueKind == JsonValueKind.String
                ? hv.GetString() : null;
            if (want == null || JsonContracts.Sha256Hex(kv.Value) != want)
                throw new ArgumentException($"번들 파일 해시가 일치하지 않습니다: {kv.Key}");
        }

        if (!files.TryGetValue("source.xlsx", out var source))
            throw new ArgumentException("번들에 원본 수리계산 시트가 없습니다.");
        string digest = JsonContracts.Sha256Hex(source);
        if (JsonContracts.Text(manifest.GetProperty("source_sha256"), "source_sha256") != digest)
            throw new ArgumentException("원본 수리계산 시트 해시가 일치하지 않습니다.");

        var profile = ProfileBuilder.Build(files["network.json"], files["route.json"],
            files["lengths.json"], files["elevations.json"]);

        using var rdoc = JsonContracts.Parse(files["route.json"]);
        var steps = new JsonArray();
        foreach (var occ in rdoc.RootElement.GetProperty("occurrences").EnumerateArray())
            steps.Add(new JsonObject
            {
                ["link_id"] = occ.GetProperty("link_id").GetString(),
                ["direction"] = occ.GetProperty("direction").GetString(),
            });
        if (!CanonicalEqual(manifest.GetProperty("steps"), steps))
            throw new ArgumentException("번들 노선 단계가 일치하지 않습니다.");
        if (JsonContracts.Text(manifest.GetProperty("distance_unit"), "distance_unit") != profile.DistanceUnit)
            throw new ArgumentException("번들 거리 단위가 일치하지 않습니다.");
        if (profile.Revision != digest)
            throw new ArgumentException("원본과 노선 계산 revision이 일치하지 않습니다.");

        var visits = new JsonArray();
        foreach (var v in profile.Visits)
            visits.Add(new JsonObject
            {
                ["index"] = v.Base.Base.Index,
                ["node_id"] = v.Base.Base.NodeId,
                ["distance"] = v.Base.Distance,
                ["label"] = null,
            });
        var doc = new JsonObject
        {
            ["source_sha256"] = digest,
            ["steps"] = steps,
            ["distance_unit"] = profile.DistanceUnit,
            ["start_distance"] = profile.Visits[0].Base.Distance,
            ["visits"] = visits,
        };
        labels ??= Array.Empty<(int, string)>();
        var seen = new HashSet<int>();
        foreach (var (index, label) in labels)
        {
            if (index < 0 || index >= profile.Visits.Count)
                throw new ArgumentException("방문 번호가 노선 방문 범위를 벗어났습니다.");
            if (!seen.Add(index))
                throw new ArgumentException($"방문 번호 {index}이 중복되었습니다.");
            if (label == null || label.Trim().Length == 0 || label.Length > 32767)
                throw new ArgumentException("측점 표기는 1~32767자의 비어 있지 않은 문자열이어야 합니다.");
            visits[index]!["label"] = label;
        }

        byte[] output = JsonCanonical.Serialize(doc);
        var receipt = new JsonObject
        {
            ["status"] = "NEW_STATION_TEMPLATE",
            ["bundle_sha256"] = JsonContracts.Sha256Hex(bundleRaw),
            ["source_sha256"] = digest,
            ["output_sha256"] = JsonContracts.Sha256Hex(output),
            ["visit_count"] = profile.Visits.Count,
            ["label_count"] = labels.Length,
            ["note"] = Note,
        };
        return (output, Encoding.UTF8.GetString(JsonCanonical.Serialize(receipt)));
    }

        private static Dictionary<string, byte[]> ReadBundle(byte[] bundleRaw)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        try
        {
            using var ms = new MemoryStream(bundleRaw);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            if (zip.Entries.Count == 0 || zip.Entries.Count > 64)
                throw new ArgumentException("번들 ZIP 크기가 허용 범위를 벗어났습니다.");
            long expanded = 0;
            foreach (var entry in zip.Entries)
            {
                if (files.ContainsKey(entry.FullName))
                    throw new ArgumentException("번들 파일명이 중복되었습니다.");
                if (!SafeName.IsMatch(entry.FullName) || entry.FullName == "." || entry.FullName == "..")
                    throw new ArgumentException($"번들 파일명이 안전하지 않습니다: {entry.FullName}");
                if (entry.Length > MaxExpanded)
                    throw new ArgumentException("번들 ZIP 해제 크기가 허용 범위를 벗어났습니다.");
                expanded += entry.Length;
                if (expanded > MaxExpanded)
                    throw new ArgumentException("번들 ZIP 해제 크기가 허용 범위를 벗어났습니다.");
                using var s = entry.Open();
                using var buf = new MemoryStream();
                s.CopyTo(buf);
                if (buf.Length != entry.Length)
                    throw new ArgumentException("번들 ZIP을 읽을 수 없습니다.");
                files[entry.FullName] = buf.ToArray();
            }
        }
        catch (InvalidDataException)
        {
            throw new ArgumentException("번들 ZIP을 읽을 수 없습니다.");
        }
        catch (ArgumentException) { throw; }
        catch (Exception)
        {
            throw new ArgumentException("번들 ZIP을 읽을 수 없습니다.");
        }
        return files;
    }

        private static bool CanonicalEqual(JsonElement element, JsonNode node)
    {
        var left = JsonNode.Parse(element.GetRawText());
        if (left == null) return false;
        return JsonCanonical.Serialize(left).SequenceEqual(JsonCanonical.Serialize(node));
    }
}
