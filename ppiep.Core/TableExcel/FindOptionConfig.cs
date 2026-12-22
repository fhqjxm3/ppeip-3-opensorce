using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace ppiep.Core;

public enum FindPurpose { Lookup, Mark, Zoom }

public sealed record FindFieldRef(string FieldId, string Column, string Type);

public sealed record FindOptionProfile(
    FindPurpose Purpose,
    IReadOnlyList<FindFieldRef> FieldRefs,
    string SchemaSignature,
    string DrawingScope,
    string Units,
    string Crs,
    string? FilterField, IReadOnlyList<string>? FilterValues,
    int? CheckColor, string? CheckStyle,
    string? XColumn, string? YColumn, double? Padding);

public sealed record FindOptionDiagnostics(
    bool Valid, IReadOnlyList<string> Errors, IReadOnlyList<string> ChangedFields, string NewRevision);

public static class FindOptionEngine
{
        public static string SchemaSignature(IReadOnlyList<string> headers)
        => SwmmSnapshotParser.Sha256Hex(Encoding.UTF8.GetBytes(string.Join("\u0001", headers)));

        public static FindOptionDiagnostics Validate(
        FindOptionProfile profile, IReadOnlyList<string> currentHeaders, FindOptionProfile? previous)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(profile.DrawingScope))
            errors.Add("INVALID_SCOPE: drawing scope 명시 필수.");
        var headerSet = new HashSet<string>(currentHeaders, StringComparer.Ordinal);
        var columns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in profile.FieldRefs)
        {
            if (string.IsNullOrWhiteSpace(f.FieldId) || string.IsNullOrWhiteSpace(f.Column))
            { errors.Add("INVALID_FIELD: fieldId/column 공백 — " + f.FieldId); continue; }
            if (!System.Text.RegularExpressions.Regex.IsMatch(f.Column, @"^[A-Za-z]{1,3}$"))
            { errors.Add("INVALID_FIELD: 열 문자 형식 — " + f.Column); continue; }
            if (!columns.Add(f.Column.ToUpperInvariant()))
                errors.Add("INVALID_FIELD: 열 중복 — " + f.Column);
            if (f.Type != "text" && f.Type != "number")
                errors.Add("INVALID_FIELD: 타입은 text/number — " + f.Type);
            if (!headerSet.Contains(f.Column.ToUpperInvariant()) && !headerSet.Contains(f.FieldId))
                errors.Add("UNKNOWN_FIELD: 스키마에 없는 필드(자동 대체 금지) — " + f.FieldId + "/" + f.Column);
        }
        string currentSig = SchemaSignature(currentHeaders);
        if (!string.Equals(profile.SchemaSignature, currentSig, StringComparison.Ordinal))
            errors.Add("STALE_SCHEMA: 스키마 시그니처 불일치 — 현재 헤더로 재바인딩 필요.");
        if (profile.Units != "m" && profile.Units != "mm" && profile.Units != "cm" && profile.Units != "ft" && profile.Units != "in")
            errors.Add("INVALID_FIELD: units 명시 필수(m/mm/cm/ft/in).");
        if (string.IsNullOrWhiteSpace(profile.Crs))
            errors.Add("INVALID_FIELD: CRS 명시 필수(추측 금지).");
        switch (profile.Purpose)
        {
            case FindPurpose.Lookup:
                if (string.IsNullOrWhiteSpace(profile.FilterField))
                    errors.Add("INVALID_FIELD: LOOKUP은 filterField 필수.");
                if (profile.FilterValues == null || profile.FilterValues.Count == 0)
                    errors.Add("INVALID_FIELD: LOOKUP은 filterValues 1개 이상.");
                break;
            case FindPurpose.Mark:
                if (profile.CheckColor == null || profile.CheckColor < 1 || profile.CheckColor > 255)
                    errors.Add("INVALID_FIELD: MARK checkColor 1~255 명시.");
                if (string.IsNullOrWhiteSpace(profile.CheckStyle))
                    errors.Add("INVALID_FIELD: MARK checkStyle 필수.");
                break;
            case FindPurpose.Zoom:
                if (string.IsNullOrWhiteSpace(profile.XColumn) || string.IsNullOrWhiteSpace(profile.YColumn))
                    errors.Add("INVALID_FIELD: ZOOM X/Y 열 필수.");
                if (profile.Padding == null || profile.Padding < 0 || double.IsInfinity(profile.Padding.Value))
                    errors.Add("INVALID_FIELD: ZOOM padding 0 이상 유한값 명시.");
                break;
        }
        var changed = new List<string>();
        if (previous != null)
        {
            if (previous.Purpose != profile.Purpose) changed.Add("purpose");
            if (!string.Equals(previous.SchemaSignature, profile.SchemaSignature, StringComparison.Ordinal)) changed.Add("schemaSignature");
            if (!string.Equals(previous.DrawingScope, profile.DrawingScope, StringComparison.Ordinal)) changed.Add("drawingScope");
            if (!string.Equals(previous.Units, profile.Units, StringComparison.Ordinal)) changed.Add("units");
            if (!string.Equals(previous.Crs, profile.Crs, StringComparison.Ordinal)) changed.Add("crs");
            if (!FieldRefsEqual(previous.FieldRefs, profile.FieldRefs)) changed.Add("fieldRefs");
            if (!string.Equals(previous.FilterField, profile.FilterField, StringComparison.Ordinal)) changed.Add("filterField");
            if (!SeqEqual(previous.FilterValues, profile.FilterValues)) changed.Add("filterValues");
            if (previous.CheckColor != profile.CheckColor) changed.Add("checkColor");
            if (!string.Equals(previous.CheckStyle, profile.CheckStyle, StringComparison.Ordinal)) changed.Add("checkStyle");
            if (!string.Equals(previous.XColumn, profile.XColumn, StringComparison.Ordinal)) changed.Add("xColumn");
            if (!string.Equals(previous.YColumn, profile.YColumn, StringComparison.Ordinal)) changed.Add("yColumn");
            if (previous.Padding != profile.Padding) changed.Add("padding");
        }
        string revision = SwmmSnapshotParser.Sha256Hex(Encoding.UTF8.GetBytes(Canonical(profile)));
        return new FindOptionDiagnostics(errors.Count == 0, errors, changed, revision);
    }

    private static bool FieldRefsEqual(IReadOnlyList<FindFieldRef> a, IReadOnlyList<FindFieldRef> b)
        => a.Count == b.Count && a.OrderBy(x => x.FieldId, StringComparer.Ordinal)
            .SequenceEqual(b.OrderBy(x => x.FieldId, StringComparer.Ordinal));

    private static bool SeqEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
        => (a == null && b == null) || (a != null && b != null && a.SequenceEqual(b, StringComparer.Ordinal));

        public static string Canonical(FindOptionProfile p) => JsonSerializer.Serialize(new Dictionary<string, object?>
    {
        ["purpose"] = p.Purpose.ToString(),
        ["fieldRefs"] = p.FieldRefs.OrderBy(f => f.FieldId, StringComparer.Ordinal)
            .Select(f => new Dictionary<string, object?> { ["fieldId"] = f.FieldId, ["column"] = f.Column, ["type"] = f.Type }).ToList(),
        ["schemaSignature"] = p.SchemaSignature,
        ["drawingScope"] = p.DrawingScope,
        ["units"] = p.Units,
        ["crs"] = p.Crs,
        ["filterField"] = p.FilterField,
        ["filterValues"] = p.FilterValues?.OrderBy(x => x, StringComparer.Ordinal).ToList(),
        ["checkColor"] = p.CheckColor,
        ["checkStyle"] = p.CheckStyle,
        ["xColumn"] = p.XColumn,
        ["yColumn"] = p.YColumn,
        ["padding"] = p.Padding,
    });
}

public sealed class FindOptionStore
{
    private const string Schema = "ppiep.findoption.v1";
    private readonly string _path;
    public FindOptionStore(string path) { _path = path; }

    private sealed class VersionEntry
    {
        public string Revision { get; set; } = "";
        public string Purpose { get; set; } = "";
        public string SavedAt { get; set; } = "";
        public JsonElement Profile { get; set; }
    }

    private List<VersionEntry> LoadAll()
    {
        if (!File.Exists(_path)) return new List<VersionEntry>();
        using var doc = JsonDocument.Parse(File.ReadAllText(_path));
        if (doc.RootElement.GetProperty("schema").GetString() != Schema)
            throw new InvalidDataException("설정 스키마 불일치: " + _path);
        return doc.RootElement.GetProperty("versions").EnumerateArray()
            .Select(v => new VersionEntry
            {
                Revision = v.GetProperty("revision").GetString() ?? "",
                Purpose = v.GetProperty("purpose").GetString() ?? "",
                SavedAt = v.GetProperty("savedAt").GetString() ?? "",
                Profile = v.GetProperty("profile").Clone(),
            }).ToList();
    }

        public string? LatestRevision(FindPurpose purpose)
    {
        var all = LoadAll().Where(v => v.Purpose == purpose.ToString()).ToList();
        return all.Count == 0 ? null : all[all.Count - 1].Revision;
    }

        public string Save(FindOptionProfile profile, FindOptionDiagnostics diag, string? expectedRevision)
    {
        if (!diag.Valid) throw new InvalidOperationException("검증 실패 프로필 저장 불가: " + string.Join("; ", diag.Errors));
        var all = LoadAll();
        string? current = all.Where(v => v.Purpose == profile.Purpose.ToString()).Select(v => v.Revision).LastOrDefault();
        if (expectedRevision != null && !string.Equals(current, expectedRevision, StringComparison.Ordinal))
            throw new InvalidOperationException($"CONFIG_CONFLICT: expected {expectedRevision} ≠ current {current ?? "(없음)"} — 재바인딩 후 저장.");
        if (current == diag.NewRevision) return diag.NewRevision;
        all.Add(new VersionEntry
        {
            Revision = diag.NewRevision,
            Purpose = profile.Purpose.ToString(),
            SavedAt = DateTimeOffset.UtcNow.ToString("O"),
            Profile = JsonDocument.Parse(FindOptionEngine.Canonical(profile)).RootElement.Clone(),
        });
        string json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = Schema,
            ["versions"] = all.Select(v => new Dictionary<string, object?>
            {
                ["revision"] = v.Revision, ["purpose"] = v.Purpose, ["savedAt"] = v.SavedAt, ["profile"] = v.Profile,
            }).ToList(),
        }, new JsonSerializerOptions { WriteIndented = true });
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        string expected = SwmmSnapshotParser.Sha256Hex(bytes);
        string? dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(tmp, bytes);
        try { if (File.Exists(_path)) File.Replace(tmp, _path, null); else File.Move(tmp, _path); }
        catch { try { File.Delete(tmp); } catch { } throw; }
        if (SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(_path)) != expected)
            throw new IOException("저장한 내용을 다시 읽어 보니 달랐습니다. 이 저장은 무효입니다.");
        return diag.NewRevision;
    }

        public int VersionCount(FindPurpose purpose)
        => LoadAll().Count(v => v.Purpose == purpose.ToString());

        public bool IsStale(FindPurpose purpose, string jobRevision)
    {
        string? latest = LatestRevision(purpose);
        return latest != null && !string.Equals(latest, jobRevision, StringComparison.Ordinal);
    }
}