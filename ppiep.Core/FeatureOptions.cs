using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;

namespace ppiep.Core;

public sealed record OptionSelection(
    string Scope,
    string OptionId,
    string AlternativeKey,
    DateTimeOffset SelectedUtc);

public enum OptionsLoadState { Absent, Ok, Corrupt }

public sealed record OptionsLoadResult(OptionsLoadState State, string? Diagnostic);

public sealed class FeatureOptionsStore
{
        public const string GlobalScope = "*";
    private const string Format = "ppiep.options.v1";

    private readonly string _storePath;
    private readonly List<OptionSelection> _selections = new();
    private DateTimeOffset _updatedUtc;

        public OptionsLoadState State { get; private set; } = OptionsLoadState.Absent;

    public string? LoadDiagnostic { get; private set; }

    public FeatureOptionsStore(string storePath)
    {
        _storePath = storePath ?? throw new ArgumentNullException(nameof(storePath));
    }

        public IReadOnlyList<OptionSelection> Selections => _selections.AsReadOnly();

        public OptionsLoadResult Load()
    {
        _selections.Clear();
        LoadDiagnostic = null;
        if (!File.Exists(_storePath))
        {
            State = OptionsLoadState.Absent;
            return new OptionsLoadResult(OptionsLoadState.Absent, null);
        }
        try
        {
            var node = JsonNode.Parse(File.ReadAllBytes(_storePath));
            if (node is not JsonObject root) return Corrupt("최상위가 JSON 객체가 아님");
            if ((string?)root["format"] != Format) return Corrupt("format 불일치(지원: " + Format + ")");
            var updatedText = (string?)root["updated_utc"];
            if (updatedText == null || !DateTimeOffset.TryParse(updatedText, out var updated))
                return Corrupt("updated_utc 누락·형식 오류");
            _updatedUtc = updated;
            if (root["selections"] is not JsonArray array) return Corrupt("selections 배열 누락");
            var seen = new HashSet<(string, string)>();
            foreach (var item in array)
            {
                if (item is not JsonObject sel) return Corrupt("selection 항목이 객체가 아님");
                var scope = (string?)sel["scope"];
                var optionId = (string?)sel["option_id"];
                var key = (string?)sel["alternative_key"];
                var selectedText = (string?)sel["selected_utc"];
                if (scope == null || optionId == null || key == null || selectedText == null)
                    return Corrupt("selection 필수 문자열 필드 누락");
                if (scope.Length == 0 || optionId.Length == 0 || key.Length == 0 || selectedText.Length == 0)
                    return Corrupt("selection 필수 문자열 필드가 빈 문자열");
                if (!DateTimeOffset.TryParse(selectedText, out var selected))
                    return Corrupt("selected_utc 형식 오류: " + optionId);
                if (!OptionLedger.IsAlternative(optionId, key))
                    return Corrupt("원장에 없는 옵션/대안: " + optionId + "/" + key);
                if (!seen.Add((scope, optionId)))
                    return Corrupt("중복 선택(scope+option): " + scope + "/" + optionId);
                _selections.Add(new OptionSelection(scope, optionId, key, selected));
            }
            State = OptionsLoadState.Ok;
            return new OptionsLoadResult(OptionsLoadState.Ok, null);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException || ex is IOException)
        {
            return Corrupt("파싱 실패: " + ex.Message);
        }
    }

        public bool TryGet(string scope, string optionId, out OptionSelection? selection)
    {
        if (scope == null) throw new ArgumentNullException(nameof(scope));
        if (optionId == null) throw new ArgumentNullException(nameof(optionId));
        foreach (var sel in _selections)
        {
            if (sel.Scope == scope && sel.OptionId == optionId)
            {
                selection = sel;
                return true;
            }
        }
        if (scope != GlobalScope)
        {
            foreach (var sel in _selections)
            {
                if (sel.Scope == GlobalScope && sel.OptionId == optionId)
                {
                    selection = sel;
                    return true;
                }
            }
        }
        selection = null;
        return false;
    }

        public void Set(string scope, string optionId, string alternativeKey, DateTimeOffset nowUtc)
    {
        if (scope == null) throw new ArgumentNullException(nameof(scope));
        if (optionId == null) throw new ArgumentNullException(nameof(optionId));
        if (alternativeKey == null) throw new ArgumentNullException(nameof(alternativeKey));
        if (scope.Length == 0) throw new ArgumentException("scope는 비어 있을 수 없음", nameof(scope));
        if (State == OptionsLoadState.Corrupt)
            throw new InvalidOperationException("손상 저장소(Corrupt)에서는 선택을 기록할 수 없다 — 진단 후 복구 필요");
        if (!OptionLedger.IsAlternative(optionId, alternativeKey))
            throw new ArgumentException("원장에 없는 옵션/대안: " + optionId + "/" + alternativeKey);
        _selections.RemoveAll(s => s.Scope == scope && s.OptionId == optionId);
        _selections.Add(new OptionSelection(scope, optionId, alternativeKey, nowUtc));
        _updatedUtc = nowUtc;
        State = OptionsLoadState.Ok;
    }

        public void Save()
    {
        if (State == OptionsLoadState.Corrupt)
            throw new InvalidOperationException("손상 저장소(Corrupt)는 덮어쓸 수 없다 — 진단 후 복구 필요");
        var root = new JsonObject
        {
            ["format"] = Format,
            ["updated_utc"] = _updatedUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"),
        };
        var array = new JsonArray();
        foreach (var sel in _selections)
        {
            array.Add(new JsonObject
            {
                ["scope"] = sel.Scope,
                ["option_id"] = sel.OptionId,
                ["alternative_key"] = sel.AlternativeKey,
                ["selected_utc"] = sel.SelectedUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"),
            });
        }
        root["selections"] = array;
        byte[] bytes = JsonCanonical.Serialize(root);
        string dir = Path.GetDirectoryName(Path.GetFullPath(_storePath)) ?? ".";
        Directory.CreateDirectory(dir);
        string temp = Path.Combine(dir, ".ppiep-options-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            if (File.Exists(_storePath)) File.Replace(temp, _storePath, null);
            else File.Move(temp, _storePath);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private OptionsLoadResult Corrupt(string reason)
    {
        _selections.Clear();
        State = OptionsLoadState.Corrupt;
        LoadDiagnostic = reason;
        return new OptionsLoadResult(OptionsLoadState.Corrupt, reason);
    }
}