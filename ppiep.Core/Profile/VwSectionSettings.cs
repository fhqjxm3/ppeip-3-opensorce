using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace ppiep.Core;

public sealed record VwSectionDraft(
    string Units,
    string RouteRevision,
    double RouteLength,
    double Interval,
    double Width,
    int SampleCount,
    IReadOnlyList<string> ProfileCandidates);

public sealed record VwSectionSettings(
    VwSectionDraft Draft, int PreviewCount, string SettingsRevision);

public sealed record VwSectionRequest(
    string RequestId, string Contract, VwSectionDraft Draft,
    int PreviewCount, string SettingsRevision, DateTimeOffset CreatedAt);

public static class VwSectionSettingsEngine
{
        public static VwSectionSettings Validate(VwSectionDraft draft)
    {
        if (draft == null) throw new ArgumentNullException(nameof(draft));
        if (draft.Units != "m" && draft.Units != "ft")
            throw new ArgumentException("단위는 m 또는 ft로 명시 필수(기본값 자동 채택 금지).");
        if (string.IsNullOrWhiteSpace(draft.RouteRevision))
            throw new ArgumentException("노선 revision 필수.");
        if (!(draft.RouteLength > 0) || double.IsInfinity(draft.RouteLength))
            throw new ArgumentException("노선 길이는 유한 양수.");
        if (!(draft.Interval > 0) || double.IsInfinity(draft.Interval))
            throw new ArgumentException("간격은 유한 양수.");
        if (!(draft.Width > 0) || double.IsInfinity(draft.Width))
            throw new ArgumentException("폭은 유한 양수.");
        if (draft.SampleCount < 2)
            throw new ArgumentException("표본수는 2 이상 정수.");
        if (draft.Interval > draft.RouteLength)
            throw new ArgumentException("간격이 노선 길이보다 큽니다(표본 구간 없음).");
        if (draft.ProfileCandidates == null)
            throw new ArgumentException("프로필 후보 목록 null 불가(빈 목록은 허용).");
        int sections = (int)Math.Floor(draft.RouteLength / draft.Interval) + 1;
        int preview = checked(sections * draft.SampleCount);
        string canonical = CanonicalJson(draft);
        string revision = SwmmSnapshotParser.Sha256Hex(Encoding.UTF8.GetBytes(canonical));
        return new VwSectionSettings(draft, preview, revision);
    }

        public static VwSectionRequest BuildRequest(VwSectionSettings settings)
        => new(Guid.NewGuid().ToString("N"), "VWSECTION/G-271", settings.Draft,
            settings.PreviewCount, settings.SettingsRevision, DateTimeOffset.UtcNow);

        public static string CanonicalJson(VwSectionDraft d)
    {
        var obj = new Dictionary<string, object?>
        {
            ["units"] = d.Units,
            ["routeRevision"] = d.RouteRevision,
            ["routeLength"] = d.RouteLength,
            ["interval"] = d.Interval,
            ["width"] = d.Width,
            ["sampleCount"] = d.SampleCount,
            ["profileCandidates"] = d.ProfileCandidates.OrderBy(x => x, StringComparer.Ordinal).ToList(),
        };
        return JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = false });
    }
}

public sealed class VwSectionSettingsStore
{
    private const string Schema = "ppiep.vwsection.v1";
    private readonly string _path;

    public VwSectionSettingsStore(string path) { _path = path; }

        public string Save(VwSectionSettings settings)
    {
        string json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = Schema,
            ["settingsRevision"] = settings.SettingsRevision,
            ["previewCount"] = settings.PreviewCount,
            ["draft"] = JsonSerializer.Deserialize<Dictionary<string, object?>>(VwSectionSettingsEngine.CanonicalJson(settings.Draft)),
            ["savedAt"] = DateTimeOffset.UtcNow.ToString("O"),
        }, new JsonSerializerOptions { WriteIndented = true });
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        string expected = SwmmSnapshotParser.Sha256Hex(bytes);
        string? dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(tmp, bytes);
        try
        {
            if (File.Exists(_path)) File.Replace(tmp, _path, null);
            else File.Move(tmp, _path);
        }
        catch
        {
            try { File.Delete(tmp); } catch {  }
            throw;
        }
        string actual = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(_path));
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
            throw new IOException("저장한 설정을 다시 읽어 보니 달랐습니다. 이 저장은 무효입니다.");
        return settings.SettingsRevision;
    }

        public VwSectionSettings? Load()
    {
        if (!File.Exists(_path)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllText(_path));
        var root = doc.RootElement;
        if (root.GetProperty("schema").GetString() != Schema)
            throw new InvalidDataException("설정 스키마 불일치: " + _path);
        var d = root.GetProperty("draft");
        var candidates = d.GetProperty("profileCandidates").EnumerateArray()
            .Select(x => x.GetString() ?? "").ToList();
        var draft = new VwSectionDraft(
            d.GetProperty("units").GetString() ?? "",
            d.GetProperty("routeRevision").GetString() ?? "",
            d.GetProperty("routeLength").GetDouble(),
            d.GetProperty("interval").GetDouble(),
            d.GetProperty("width").GetDouble(),
            d.GetProperty("sampleCount").GetInt32(),
            candidates);
        return VwSectionSettingsEngine.Validate(draft);
    }
}