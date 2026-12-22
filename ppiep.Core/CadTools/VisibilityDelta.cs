using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace ppiep.Core;

public enum VisibilityScope { RouteRepresentation, GeneratedLabel }

public enum EntityOwner { GeneratedRoute, GeneratedLabel, Manual, Unknown }

public enum VisibilityAction { Hide, Show }

public sealed record RegisteredEntity(
    string Handle, EntityOwner Owner, VisibilityScope Scope,
    string Kind, string? Preset, string RouteId, string ViewId,
    bool SupportsVisibility, bool CurrentlyVisible);

public sealed record VisibilityDelta(string Handle, bool OldVisible, bool NewVisible);

public sealed record SuppressionRecord(
    string Handle, VisibilityAction Action, string At, string RouteId, string ViewId);

public sealed record VisibilityPlan(
    VisibilityScope Scope, VisibilityAction Action,
    IReadOnlyList<VisibilityDelta> Deltas,
    IReadOnlyList<string> Errors,
    IReadOnlyList<SuppressionRecord> Lineage,
    string SourceRevision, string ResourceReceipt);

public sealed class VisibilityRegistry
{
    private const string Schema = "ppiep.visibility-registry.v1";
    private readonly string _path;
    public VisibilityRegistry(string path) { _path = path; }

    public List<RegisteredEntity> Load()
    {
        if (!File.Exists(_path)) return new List<RegisteredEntity>();
        using var doc = JsonDocument.Parse(File.ReadAllText(_path));
        if (doc.RootElement.GetProperty("schema").GetString() != Schema)
            throw new InvalidDataException("레지스트리 스키마 불일치: " + _path);
        return doc.RootElement.GetProperty("entities").EnumerateArray()
            .Select(e => JsonSerializer.Deserialize<RegisteredEntity>(e.GetRawText())!).ToList();
    }

        public void Register(RegisteredEntity entity)
    {
        var all = Load();
        if (all.Any(e => e.Handle == entity.Handle))
            throw new InvalidOperationException("DUPLICATE_HANDLE: 이미 등록된 핸들 — " + entity.Handle);
        all.Add(entity);
        Save(all);
    }

        public void UpdateVisibility(string handle, bool visible)
    {
        var all = Load();
        int idx = all.FindIndex(e => e.Handle == handle);
        if (idx < 0) throw new InvalidOperationException("UNKNOWN_OWNERSHIP: 미등록 핸들 — " + handle);
        all[idx] = all[idx] with { CurrentlyVisible = visible };
        Save(all);
    }

    private void Save(List<RegisteredEntity> all)
    {
        string json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = Schema,
            ["entities"] = all,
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
            throw new IOException("레지스트리에 쓴 값을 다시 읽어 보니 달랐습니다. 이 변경은 무효입니다.");
    }
}

public static class VisibilityDeltaEngine
{
        public static VisibilityPlan Plan(
        VisibilityScope scope, VisibilityAction action,
        IReadOnlyList<string> requestedHandles,
        IReadOnlyList<RegisteredEntity> registry,
        string routeId, string viewId, string sourceRevision)
    {
        var errors = new List<string>();
        var deltas = new List<VisibilityDelta>();
        var lineage = new List<SuppressionRecord>();
        if (string.IsNullOrWhiteSpace(sourceRevision))
            errors.Add("STALE_REVISION: sourceRevision 명시 필수.");
        var byHandle = registry.ToDictionary(e => e.Handle, StringComparer.Ordinal);
        string now = DateTimeOffset.UtcNow.ToString("O");
        foreach (string handle in requestedHandles)
        {
            if (!byHandle.TryGetValue(handle, out var entity))
            { errors.Add("UNKNOWN_OWNERSHIP: 미등록 핸들(자동 등록 금지) — " + handle); continue; }
            if (entity.Owner == EntityOwner.Manual || entity.Owner == EntityOwner.Unknown)
            { errors.Add("UNKNOWN_OWNERSHIP: 수동/미확인 소유 객체 제외 — " + handle); continue; }
            if (entity.Scope != scope)
            { errors.Add($"SCOPE_CONFLICT: {scope} scope에 {entity.Scope} 엔티티 혼입(교차 숨김 금지) — " + handle); continue; }
            if (!entity.SupportsVisibility)
            { errors.Add("UNSUPPORTED_VISIBILITY: 가시성 미지원 엔티티 — " + handle); continue; }
            bool target = action == VisibilityAction.Show;
            if (entity.CurrentlyVisible == target)
            {
                continue;
            }
            deltas.Add(new VisibilityDelta(handle, entity.CurrentlyVisible, target));
            if (scope == VisibilityScope.GeneratedLabel)
                lineage.Add(new SuppressionRecord(handle, action, now, routeId, viewId));
        }
        string deltaFingerprint = SwmmSnapshotParser.Sha256Hex(Encoding.UTF8.GetBytes(
            scope + "|" + action + "|" + string.Join(";", deltas.Select(d => $"{d.Handle}:{d.OldVisible}>{d.NewVisible}"))));
        string resourceReceipt = $"VIEW|scope={scope}|deltas={deltas.Count}|errors={errors.Count}|fp={deltaFingerprint.Substring(0, 16)}";
        return new VisibilityPlan(scope, action, deltas, errors, lineage, sourceRevision, resourceReceipt);
    }
}