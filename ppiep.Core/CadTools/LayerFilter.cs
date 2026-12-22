using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace ppiep.Core;

public enum FilterPurpose { Elev, Obs, Pave }

public enum ColorMode { Raw, Effective }

public sealed record LayerRule(
    string RawLayerName, string? NestedPath, string ColorCondition, ColorMode Mode);

public sealed record LayerFilterProfile(
    FilterPurpose Purpose,
    IReadOnlyList<string> CommonDefaults,
    IReadOnlyList<LayerRule> Rules,
    string Revision);

public sealed record LayerFilterPlan(
    FilterPurpose Purpose,
    IReadOnlyList<string> ChangeTargets,
    IReadOnlyList<string> UnresolvedCandidates,
    IReadOnlyList<string> Errors,
    string NewRevision,
    string ApplicationScope);

public static class LayerFilterEngine
{
        public static LayerFilterPlan PlanChange(
        FilterPurpose? purpose,
        IReadOnlyList<string> currentLayers,
        IReadOnlyList<string> commonDefaults,
        IReadOnlyList<LayerRule> proposedRules,
        bool viewportDeclared,
        string? previousRevision)
    {
        var errors = new List<string>();
        var unresolved = new List<string>();
        if (purpose == null)
        {
            errors.Add("UNKNOWN_FILTER_SCOPE: 목적 미선택 — 변경 없음(FILTER_SCOPE_UNKNOWN).");
            return new LayerFilterPlan(FilterPurpose.Obs, Array.Empty<string>(), Array.Empty<string>(), errors, "", "NONE");
        }
        if (currentLayers == null) errors.Add("CURRENT_LAYERS_REQUIRED: 현재 레이어 목록 명시(없으면 빈 목록).");
        if (commonDefaults == null) errors.Add("COMMON_DEFAULTS_REQUIRED: 공통 기본 레이어 목록 명시(없으면 빈 목록).");
        if (proposedRules == null) errors.Add("RULES_REQUIRED: 제안 규칙 목록 명시(없으면 빈 목록).");
        if (errors.Count > 0)
            return new LayerFilterPlan(purpose.Value, Array.Empty<string>(), Array.Empty<string>(), errors, "", "NONE");
        if (proposedRules!.Count == 0)
            errors.Add("UNKNOWN_FILTER_SCOPE: 규칙 0건 — 변경 대상 없음.");
        var layerSet = new HashSet<string>(currentLayers!, StringComparer.Ordinal);
        var normGroups = currentLayers.GroupBy(l => l.Trim().ToUpperInvariant(), StringComparer.Ordinal)
            .Where(g => g.Count() > 1).ToList();
        var targets = new List<string>();
        string newRevisionInput = purpose.Value + "|" + string.Join(",", commonDefaults!.OrderBy(x => x, StringComparer.Ordinal)) + "|";
        foreach (var rule in proposedRules)
        {
            if (string.IsNullOrWhiteSpace(rule.RawLayerName))
            { errors.Add("AMBIGUOUS_NAME: 원문 레이어 이름 공백."); continue; }
            if (!layerSet.Contains(rule.RawLayerName))
            {
                var normMatches = currentLayers.Where(l =>
                    string.Equals(l.Trim().ToUpperInvariant(), rule.RawLayerName.Trim().ToUpperInvariant(), StringComparison.Ordinal)).ToList();
                if (normMatches.Count > 1)
                    errors.Add("AMBIGUOUS_NAME: 정규화 다중 충돌(자동 분해 금지) — " + rule.RawLayerName);
                else
                    unresolved.Add("미해결 후보(도면 부재, 원문 보존): " + rule.RawLayerName);
                continue;
            }
            string cc = rule.ColorCondition.Trim().ToUpperInvariant();
            bool colorOk = cc == "BYLAYER" || cc == "BYBLOCK" ||
                (int.TryParse(cc, out int aci) && aci >= 1 && aci <= 255);
            if (!colorOk)
            { errors.Add("UNRESOLVED_COLOR: 색상 조건 해석 불가 — " + rule.ColorCondition); continue; }
            if (rule.Mode == ColorMode.Effective && !viewportDeclared)
            { errors.Add("UNRESOLVED_COLOR: EFFECTIVE 모드 viewport 미지정 — UNKNOWN(명시 선언 필요)."); continue; }
            targets.Add(rule.RawLayerName);
            newRevisionInput += rule.RawLayerName + ":" + (rule.NestedPath ?? "") + ":" + cc + ":" + rule.Mode + ";";
        }
        string newRevision = SwmmSnapshotParser.Sha256Hex(Encoding.UTF8.GetBytes(newRevisionInput));
        if (previousRevision != null && previousRevision == newRevision)
        {
        }
        string scope = purpose.Value switch
        {
            FilterPurpose.Obs => "Layer_OBS만(ELEV/PAVE 전파 금지)",
            FilterPurpose.Pave => "Layer_PAVE만(폭 계산 없음 — 필터는 폭의 기하 증거 아님)",
            _ => "Layer_ELEV만(OBS/PAVE 전파 금지)",
        };
        return new LayerFilterPlan(purpose.Value, targets, unresolved, errors, newRevision, scope);
    }
}

public sealed class LayerFilterStore
{
    private const string Schema = "ppiep.layerfilter.v1";
    private readonly string _path;
    public LayerFilterStore(string path) { _path = path; }

    private List<JsonElement> LoadVersions()
    {
        if (!File.Exists(_path)) return new List<JsonElement>();
        using var doc = JsonDocument.Parse(File.ReadAllText(_path));
        if (doc.RootElement.GetProperty("schema").GetString() != Schema)
            throw new InvalidDataException("설정 스키마 불일치: " + _path);
        return doc.RootElement.GetProperty("versions").EnumerateArray().Select(v => v.Clone()).ToList();
    }

        public string? LatestRevision(FilterPurpose purpose)
    {
        var all = LoadVersions().Where(v => v.GetProperty("purpose").GetString() == purpose.ToString()).ToList();
        return all.Count == 0 ? null : all[all.Count - 1].GetProperty("revision").GetString();
    }

        public int VersionCount(FilterPurpose purpose)
        => LoadVersions().Count(v => v.GetProperty("purpose").GetString() == purpose.ToString());

        public string Save(LayerFilterPlan plan, IReadOnlyList<string> commonDefaults, string? expectedRevision)
    {
        if (plan.Errors.Count > 0)
            throw new InvalidOperationException("검증 실패 계획 저장 불가: " + string.Join("; ", plan.Errors));
        if (plan.ChangeTargets.Count == 0)
            throw new InvalidOperationException("변경 대상 0건 — 저장하지 않음(목적 미선택/규칙 없음).");
        var all = LoadVersions();
        string? current = all.Where(v => v.GetProperty("purpose").GetString() == plan.Purpose.ToString())
            .Select(v => v.GetProperty("revision").GetString()).LastOrDefault();
        if (expectedRevision != null && !string.Equals(current, expectedRevision, StringComparison.Ordinal))
            throw new InvalidOperationException($"STALE_REVISION: expected {expectedRevision} ≠ current {current ?? "(없음)"}.");
        if (current == plan.NewRevision) return plan.NewRevision;
        all.Add(JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["purpose"] = plan.Purpose.ToString(),
            ["revision"] = plan.NewRevision,
            ["targets"] = plan.ChangeTargets.ToList(),
            ["commonDefaults"] = commonDefaults.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            ["scope"] = plan.ApplicationScope,
            ["savedAt"] = DateTimeOffset.UtcNow.ToString("O"),
        })).RootElement.Clone());
        string json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = Schema,
            ["versions"] = all,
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
        return plan.NewRevision;
    }
}