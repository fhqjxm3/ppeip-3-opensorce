using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace ppiep.Core;

public enum WBlockScope { Definition, Occurrence }

public enum WBlockPlacement { BasePointOrigin, InsertionPoint }

public enum WBlockItemStatus { Planned, Rejected, Ok, Fail }

public sealed record WBlockItem(
    string DefinitionName, string? OccurrenceHandle, string TargetPath,
    WBlockItemStatus Status, string Reason);

public sealed record WBlockPlan(
    WBlockScope Scope, WBlockPlacement Placement,
    IReadOnlyList<WBlockItem> Items, IReadOnlyList<string> Errors,
    string SourceRevision, string ManifestFingerprint);

public static class WBlockBatchEngine
{
    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

        public static WBlockPlan Plan(
        WBlockScope scope, WBlockPlacement placement,
        IReadOnlyList<string> selectedDefinitions,
        IReadOnlyList<(string Handle, string DefinitionName)> selectedOccurrences,
        string template, string outputDir, string sourceRevision,
        IReadOnlyList<string>? existingFiles = null)
    {
        var errors = new List<string>();
        var items = new List<WBlockItem>();
        if (string.IsNullOrWhiteSpace(sourceRevision))
            errors.Add("STALE: sourceRevision 명시 필수.");
        if (string.IsNullOrWhiteSpace(template) || !template.Contains("{name}"))
            errors.Add("UNSUPPORTED: 파일명 템플릿 명시 필수({name} 포함) — 기본값 자동 채택 금지.");
        if (string.IsNullOrWhiteSpace(outputDir))
            errors.Add("UNSUPPORTED: 출력 디렉터리 명시 필수.");
        if (template.IndexOfAny(new[] { '/', '\\', ':' }) >= 0)
            errors.Add("UNSUPPORTED: 템플릿에 경로 구분자 금지(파일명만).");
        if (errors.Count > 0)
            return new WBlockPlan(scope, placement, items, errors, sourceRevision, "");

        var selections = scope == WBlockScope.Definition
            ? selectedDefinitions.Select(d => (Name: d, Handle: (string?)null)).ToList()
            : selectedOccurrences.Select(o => (Name: o.DefinitionName, Handle: (string?)o.Handle)).ToList();
        if (selections.Count == 0)
            errors.Add("UNSUPPORTED: 선택 0건 — 출력 없음.");

        var existing = new HashSet<string>(existingFiles ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var seenDefs = new HashSet<string>(StringComparer.Ordinal);
        var plannedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int index = 0;
        foreach (var sel in selections)
        {
            index++;
            if (string.IsNullOrWhiteSpace(sel.Name))
            { items.Add(new WBlockItem(sel.Name ?? "", sel.Handle, "", WBlockItemStatus.Rejected, "정의명 공백")); continue; }
            string name = sel.Name!;
            if (!seenDefs.Add(name))
            { items.Add(new WBlockItem(name, sel.Handle, "", WBlockItemStatus.Rejected, "DUPLICATE_DEFINITION: 동일 정의 중복 출력 거절")); continue; }
            string fileName = template.Replace("{name}", name).Replace("{index}", index.ToString());
            if (fileName.IndexOfAny(InvalidChars) >= 0 || fileName.Length == 0)
            { items.Add(new WBlockItem(name, sel.Handle, fileName, WBlockItemStatus.Rejected, "UNSUPPORTED: 무효 파일명 문자")); continue; }
            if (!fileName.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase))
                fileName += ".dwg";
            string full = Path.GetFullPath(Path.Combine(outputDir, fileName));
            string norm = full.ToUpperInvariant();
            if (!plannedPaths.Add(norm))
            { items.Add(new WBlockItem(name, sel.Handle, full, WBlockItemStatus.Rejected, "PATH_COLLISION: 경로 정규화 충돌(대소문자 무시)")); continue; }
            if (existing.Contains(full) || File.Exists(full))
            { items.Add(new WBlockItem(name, sel.Handle, full, WBlockItemStatus.Rejected, "FILE_EXISTS: 기존 파일 — 새 파일만")); continue; }
            items.Add(new WBlockItem(name, sel.Handle, full, WBlockItemStatus.Planned, ""));
        }
        string fp = SwmmSnapshotParser.Sha256Hex(Encoding.UTF8.GetBytes(
            scope + "|" + placement + "|" + string.Join(";", items.Select(i => $"{i.DefinitionName}>{i.TargetPath}:{i.Status}"))));
        return new WBlockPlan(scope, placement, items, errors, sourceRevision, fp);
    }

        public static string WriteManifest(string path, WBlockPlan plan, IReadOnlyList<WBlockItem> results)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        if (plan == null || results == null) return "";
        string json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = "ppiep.wblock-manifest.v1",
            ["scope"] = plan.Scope.ToString(),
            ["placement"] = plan.Placement.ToString(),
            ["sourceRevision"] = plan.SourceRevision,
            ["fingerprint"] = plan.ManifestFingerprint,
            ["items"] = results.Select(i => new Dictionary<string, object?>
            {
                ["definition"] = i.DefinitionName,
                ["occurrence"] = i.OccurrenceHandle,
                ["target"] = i.TargetPath,
                ["status"] = i.Status.ToString(),
                ["reason"] = i.Reason,
            }).ToList(),
        }, new JsonSerializerOptions { WriteIndented = true });
        AtomicWrite(path, Encoding.UTF8.GetBytes(json));
        return path;
    }

        public static void AppendLedger(string ledgerPath, WBlockItem result, string? fileSha256)
    {
        string line = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["at"] = DateTimeOffset.UtcNow.ToString("O"),
            ["definition"] = result.DefinitionName,
            ["occurrence"] = result.OccurrenceHandle,
            ["target"] = result.TargetPath,
            ["status"] = result.Status.ToString(),
            ["reason"] = result.Reason,
            ["fileSha256"] = fileSha256,
        });
        string? dir = Path.GetDirectoryName(ledgerPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.AppendAllText(ledgerPath, line + "\n", Encoding.UTF8);
    }

    internal static void AtomicWrite(string path, byte[] bytes)
    {
        string expected = SwmmSnapshotParser.Sha256Hex(bytes);
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(tmp, bytes);
        try { if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path); }
        catch { try { File.Delete(tmp); } catch { } throw; }
        if (SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(path)) != expected)
            throw new IOException("출력 목록을 다시 읽어 보니 달랐습니다. 이 출력은 무효입니다.");
    }
}