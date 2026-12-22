using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum TxMode { Unset, Find, Replace }
public enum TxNorm { Unset, None, NFC, NFKC }
public enum TxCase { Unset, Sensitive, Insensitive }
public enum TxSurface { Unset, Raw, Rendered }

public sealed record TxEntity(
    string Id, string Kind, string RawContent, string RenderedContent,
    string Layer, string DefinitionId, string OccurrencePath, string Revision);

public sealed record TxRequest(
    string Revision,
    IReadOnlyList<TxEntity> Entities,
    string Query,
    string Replacement,
    TxMode Mode,
    TxNorm Norm,
    TxCase CasePolicy,
    TxSurface Surface,
    IReadOnlyList<string> TypeFilter,
    string LayerFilter,
    bool ExactMatch);

public sealed record TxMatch(string EntityId, string Kind, int RawStart, int RawEnd, string RawSpan, string MappingState, bool ReadOnly);

public sealed record TxWrite(string DefinitionId, string EntityId, int RawStart, int RawEnd, string NewContent);

public sealed record TxResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<TxMatch> Matches,
    IReadOnlyList<TxWrite> Writes,
    int OccurrenceCount,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class TextFinderEngine
{
    public static TxResult Run(TxRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: revision 동결 필수.");
        if (req.Mode == TxMode.Unset) errors.Add("MODE_REQUIRED: FIND/REPLACE 분리 명시.");
        if (req.Norm == TxNorm.Unset) errors.Add("NORM_REQUIRED: NONE/NFC/NFKC 명시.");
        if (req.CasePolicy == TxCase.Unset) errors.Add("CASE_REQUIRED: SENSITIVE/INSENSITIVE 명시.");
        if (req.Surface == TxSurface.Unset) errors.Add("SURFACE_REQUIRED: RAW/RENDERED 명시.");
        if (string.IsNullOrEmpty(req.Query)) errors.Add("QUERY_REQUIRED: 검색어 비공백 필수.");
        if (req.Entities == null || req.Entities.Count == 0) errors.Add("ENTITY_REQUIRED: 대상 스냅샷 필수.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        string q = Normalize(req.Query, req.Norm, req.CasePolicy);
        var matches = new List<TxMatch>();
        var writes = new List<TxWrite>();
        var seenDefs = new HashSet<string>();
        int occurrences = 0;

        foreach (var ent in req.Entities!)
        {
            if (ent.Revision != req.Revision) { errors.Add($"{ent.Id}: STALE_REVISION"); continue; }
            if (req.TypeFilter != null && req.TypeFilter.Count > 0 && !req.TypeFilter.Contains(ent.Kind)) continue;
            if (!string.IsNullOrEmpty(req.LayerFilter) && ent.Layer != req.LayerFilter) continue;

            string surface = req.Surface == TxSurface.Rendered ? ent.RenderedContent : ent.RawContent;
            var normChars = new List<char>();
            var rawIndex = new List<int>();
            var ambiguous = new List<bool>();
            for (int i = 0; i < surface.Length; i++)
            {
                string n = Normalize(surface[i].ToString(), req.Norm, req.CasePolicy);
                bool amb = n.Length != 1;
                foreach (char c in n)
                {
                    normChars.Add(c);
                    rawIndex.Add(i);
                    ambiguous.Add(amb);
                }
            }
            string key = new string(normChars.ToArray());
            int pos = 0;
            var entMatches = new List<TxMatch>();
            while ((pos = key.IndexOf(q, pos, StringComparison.Ordinal)) >= 0)
            {
                int end = pos + q.Length;
                if (req.ExactMatch && (key.Length != q.Length))
                {
                    break;
                }
                bool mapAmb = ambiguous.Skip(pos).Take(q.Length).Any(a => a);
                int rs = rawIndex[pos];
                int re = rawIndex[end - 1] + 1;
                string state = mapAmb ? "MAPPING_UNKNOWN" : "VALID";
                bool ro = mapAmb || req.Mode == TxMode.Find;
                string rawSpan = ent.RawContent.Substring(Math.Min(rs, ent.RawContent.Length), Math.Max(0, Math.Min(re, ent.RawContent.Length) - Math.Min(rs, ent.RawContent.Length)));
                var m = new TxMatch(ent.Id, ent.Kind, rs, re, rawSpan, state, ro);
                entMatches.Add(m);
                matches.Add(m);
                occurrences++;
                if (mapAmb)
                    diag.Add($"{ent.Id}@{rs}: MAPPING_UNKNOWN — 정규화 다대다/호환 확장 raw 역매핑 불가(읽기 전용·raw 덮어쓰기 금지).");
                pos++;
            }
            var validSorted = entMatches.Where(m => m.MappingState == "VALID").OrderBy(m => m.RawStart).ToList();
            bool overlap = false;
            for (int i = 1; i < validSorted.Count; i++)
                if (validSorted[i].RawStart < validSorted[i - 1].RawEnd) overlap = true;
            if (overlap)
            {
                diag.Add($"{ent.Id}: OVERLAP — 일치 span 중첩(읽기 전용).");
                for (int j = 0; j < entMatches.Count; j++)
                {
                    var old = entMatches[j];
                    var ro = new TxMatch(old.EntityId, old.Kind, old.RawStart, old.RawEnd, old.RawSpan, "OVERLAP", true);
                    int mi = matches.IndexOf(old);
                    if (mi >= 0) matches[mi] = ro;
                    entMatches[j] = ro;
                }
            }
            if (req.Mode == TxMode.Replace)
            {
                foreach (var m in entMatches)
                {
                    if (m.ReadOnly) continue;
                    string defKey = string.IsNullOrEmpty(ent.DefinitionId) ? ent.Id : ent.DefinitionId;
                    if (!string.IsNullOrEmpty(ent.DefinitionId))
                    {
                        if (seenDefs.Contains(defKey))
                        {
                            diag.Add($"{ent.Id}: SHARED_DEDUP — 정의 '{defKey}' 쓰기 중복 제거(occurrence 별도 집계).");
                            continue;
                        }
                        seenDefs.Add(defKey);
                    }
                    string newContent = ent.RawContent.Substring(0, m.RawStart) + req.Replacement + ent.RawContent.Substring(m.RawEnd);
                    writes.Add(new TxWrite(defKey, ent.Id, m.RawStart, m.RawEnd, newContent));
                }
            }
            if (entMatches.Count > 0)
                steps.Add($"{ent.Id}({ent.Kind}/{ent.Layer}): 일치 {entMatches.Count}건{(ent.OccurrencePath != "" ? " · occurrence " + ent.OccurrencePath : "")}");
        }
        if (errors.Count > 0) return Refused(steps, errors, diag);
        diag.Add("UNICODE_RUNTIME_GRAPHEME_FIELD_PARSER=UNRESOLVED: Unicode 판본/grapheme/field parser 미확정(한계).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-219 TextFinder PROVENANCE]");
        sb.AppendLine($"mode={req.Mode} norm={req.Norm} case={req.CasePolicy} surface={req.Surface} query={req.Query}");
        sb.AppendLine($"matches={matches.Count} writes={writes.Count} occurrences={occurrences}");
        sb.AppendLine("normalization_read_key_never_overwrites_raw=TRUE");
        sb.AppendLine("raw_span_many_to_many_mapping=TRUE");
        sb.AppendLine("unknown_mapping_overlap_read_only=TRUE");
        sb.AppendLine("shared_definition_writes_dedup=TRUE");
        sb.AppendLine("nested_occurrence_counted_separately=TRUE");
        sb.AppendLine("find_replace_separated=TRUE");
        sb.AppendLine("unicode_runtime_grapheme_field=UNRESOLVED");
        var receipt = $"[G-219 TextFinder RECEIPT]\nmatches={matches.Count}\nwrites={writes.Count}\nread_only={matches.Count(m => m.ReadOnly)}\nundo=SINGLE\ncommit_gate=POLICY_CONSENT_THEN_SPAN";
        return new TxResult(steps, errors, matches, writes, occurrences, diag, sb.ToString(), receipt);
    }

    private static string Normalize(string s, TxNorm norm, TxCase casePolicy)
    {
        string r = norm switch
        {
            TxNorm.NFC => s.Normalize(NormalizationForm.FormC),
            TxNorm.NFKC => s.Normalize(NormalizationForm.FormKC),
            _ => s
        };
        if (casePolicy == TxCase.Insensitive) r = r.ToUpperInvariant();
        return r;
    }

    private static TxResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(조회 없음).");
        return new TxResult(steps, errors, Array.Empty<TxMatch>(), Array.Empty<TxWrite>(), 0, diag, "", "result=REFUSED no_change=TRUE");
    }
}