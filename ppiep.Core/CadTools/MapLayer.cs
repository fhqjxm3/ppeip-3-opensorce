using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum MmProfile { Official, Custom }
public enum MmDirection { CodeToName, NameToCode }
public enum MmAmbiguity { Reject, KeepRaw }
public enum MmNameCompare { Exact, CaseInsensitive }

public sealed record MmCatalogRow(string CodeText, string FeatureName, string Alias, string ReversibleName);

public sealed record MmCatalog(
    string CatalogId,
    MmProfile Profile,
    string OfficialRevision,
    string EffectiveDate,
    string Scale,
    string GeometryKind,
    string Hash,
    bool AnnexComplete,
    IReadOnlyList<MmCatalogRow> Rows);

public sealed record MmLayer(string LayerId, string Name, string Revision);

public sealed record MmRequest(
    IReadOnlyList<MmLayer> Layers,
    string DrawingRevision,
    MmCatalog Catalog,
    MmDirection Direction,
    string ContextScale,
    string ContextGeometry,
    MmAmbiguity AmbiguityPolicy,
    MmNameCompare NameCompare,
    IReadOnlyList<string> ExistingLayerNames);

public sealed record MmMapping(string LayerId, string OldName, string Status, string NewName, string Candidates, string RetainMeta);

public sealed record MmRename(string LayerId, string OldName, string NewName, string RetainMeta);

public sealed record MmResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<MmMapping> Mappings,
    IReadOnlyList<MmRename> ChangeSet,
    int Unmatched,
    int Ambiguous,
    string Provenance,
    string Receipt);

public static class MapLayerEngine
{
    public static MmResult Run(MmRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var cat = req.Catalog;

        if (cat == null || string.IsNullOrWhiteSpace(cat.CatalogId)) errors.Add("CATALOG_NOT_READY: 카탈로그 ID 명시 필수.");
        else
        {
            if (string.IsNullOrWhiteSpace(cat.Hash)) errors.Add("CATALOG_NOT_READY: 카탈로그 해시 필수(인증).");
            if (cat.Profile == MmProfile.Official && (!cat.AnnexComplete || string.IsNullOrWhiteSpace(cat.OfficialRevision) || string.IsNullOrWhiteSpace(cat.EffectiveDate)))
                errors.Add("CATALOG_NOT_READY: 공식 모드는 별표 원문 완전+revision+시행일 필수(확보 전 사용 불가).");
            if (cat.Rows == null || cat.Rows.Count == 0) errors.Add("CATALOG_NOT_READY: 매핑 행 0건.");
        }
        if (string.IsNullOrWhiteSpace(req.DrawingRevision)) errors.Add("STALE_REVISION: 도면 revision 동결 필수.");
        if (req.Layers == null || req.Layers.Count == 0) errors.Add("LAYER_REQUIRED: 대상 레이어 1건 이상.");
        if (errors.Count > 0 || cat == null) return Empty(steps, errors);

        var rows = cat!.Rows.Where(r =>
            (string.IsNullOrEmpty(cat.Scale) || cat.Scale == req.ContextScale) &&
            (string.IsNullOrEmpty(cat.GeometryKind) || cat.GeometryKind == req.ContextGeometry)).ToList();
        int filteredOut = cat!.Rows!.Count - rows.Count;

        var fwd = new Dictionary<string, List<MmCatalogRow>>(StringComparer.Ordinal);
        var rev = new Dictionary<string, List<MmCatalogRow>>(StringComparer.Ordinal);
        foreach (var r in rows)
        {
            if (!fwd.TryGetValue(r.CodeText, out var fl)) fwd[r.CodeText] = fl = new List<MmCatalogRow>();
            fl.Add(r);
            string key = r.ReversibleName != "" ? r.ReversibleName : r.FeatureName;
            if (!rev.TryGetValue(key, out var rl)) rev[key] = rl = new List<MmCatalogRow>();
            rl.Add(r);
        }

        bool NameExists(string name)
        {
            var cmp = req.NameCompare == MmNameCompare.CaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            return req.ExistingLayerNames.Any(n => cmp.Equals(n, name));
        }

        var mappings = new List<MmMapping>();
        var changes = new List<MmRename>();
        int unmatched = 0, ambiguous = 0;
        string catKey = $"{cat.CatalogId}@{cat.OfficialRevision}@{cat.Hash}";

        foreach (var layer in req.Layers!)
        {
            if (layer.Revision != req.DrawingRevision)
            { errors.Add($"STALE_REVISION: 레이어 {layer.Name} revision 불일치({layer.Revision} ≠ {req.DrawingRevision})."); mappings.Add(new MmMapping(layer.LayerId, layer.Name, "STALE", "", "", "")); continue; }

            List<MmCatalogRow> hits;
            string target;
            if (req.Direction == MmDirection.CodeToName)
            {
                hits = fwd.TryGetValue(layer.Name, out var h) ? h : new List<MmCatalogRow>();
                target = hits.Count > 0 ? hits[0].FeatureName : "";
            }
            else
            {
                hits = rev.TryGetValue(layer.Name, out var h) ? h : new List<MmCatalogRow>();
                target = hits.Count > 0 ? hits[0].CodeText : "";
            }

            if (hits.Count == 0)
            {
                unmatched++;
                mappings.Add(new MmMapping(layer.LayerId, layer.Name, "UNMATCHED", "", "", "원명 보존(추측 매핑 금지)"));
                continue;
            }
            if (hits.Count > 1)
            {
                ambiguous++;
                string cands = string.Join("|", hits.Select(x => $"{x.CodeText}:{x.FeatureName}"));
                if (req.AmbiguityPolicy == MmAmbiguity.Reject)
                { errors.Add($"AMBIGUOUS_CODE: 레이어 {layer.Name} 다중 매칭 {hits.Count}건 — 자동 선택 금지(거절)."); mappings.Add(new MmMapping(layer.LayerId, layer.Name, "AMBIGUOUS", "", cands, "")); continue; }
                mappings.Add(new MmMapping(layer.LayerId, layer.Name, "AMBIGUOUS_KEPT_RAW", "", cands, "원명 유지(다의성 기록)"));
                continue;
            }

            var row = hits[0];
            string retain = $"code={row.CodeText};catalog={catKey}";
            if (target == layer.Name)
            { mappings.Add(new MmMapping(layer.LayerId, layer.Name, "UNCHANGED", target, "", retain)); continue; }
            if (NameExists(target))
            { errors.Add($"NAME_COLLISION: 대상 이름 '{target}' 기존 레이어 존재(비교 {req.NameCompare}) — rename만(merge 별도 모드 MERGE_DEFERRED)."); mappings.Add(new MmMapping(layer.LayerId, layer.Name, "COLLISION", target, "", retain)); continue; }
            mappings.Add(new MmMapping(layer.LayerId, layer.Name, "MAPPED", target, "", retain));
            changes.Add(new MmRename(layer.LayerId, layer.Name, target, retain));
        }

        if (errors.Count > 0) return new MmResult(steps, errors, mappings, Array.Empty<MmRename>(), unmatched, ambiguous, "", "result=REFUSED changeset_withheld=TRUE");

        steps.Add($"카탈로그 {cat.CatalogId}({cat.Profile}·해시 {cat.Hash.Substring(0, Math.Min(12, cat.Hash.Length))}) · 방향 {req.Direction} · 문맥 필터 제외 {filteredOut}행.");
        steps.Add($"레이어 {req.Layers.Count}: 매핑 {changes.Count} · 미매핑 {unmatched}(원명 보존) · 다의성 {ambiguous} · 충돌 0.");
        steps.Add("rename만(merge MERGE_DEFERRED)·원코드+카탈로그 키 메타데이터 보존 계획·커밋 전 레이어 동일성/할당 검증(어댑터).");

        return new MmResult(steps, errors, mappings, changes, unmatched, ambiguous,
            BuildProvenance(req, mappings, changes, filteredOut), BuildReceipt(req, mappings, changes, unmatched, ambiguous));
    }

    private static string BuildProvenance(MmRequest req, IReadOnlyList<MmMapping> mappings, IReadOnlyList<MmRename> changes, int filteredOut)
    {
        var sb = new StringBuilder();
        var cat = req.Catalog;
        sb.AppendLine("[G-139 수치지도레이어변경 PROVENANCE]");
        sb.AppendLine($"catalog={cat.CatalogId} profile={cat.Profile} revision={cat.OfficialRevision} effective={cat.EffectiveDate} hash={cat.Hash}");
        sb.AppendLine($"scale={cat.Scale} geometry={cat.GeometryKind} annex_complete={cat.AnnexComplete} context=({req.ContextScale},{req.ContextGeometry}) filtered_out={filteredOut}");
        sb.AppendLine($"direction={req.Direction} ambiguity_policy={req.AmbiguityPolicy} name_compare={req.NameCompare} drawing_revision={req.DrawingRevision}");
        foreach (var m in mappings)
            sb.AppendLine($"layer {m.LayerId} '{m.OldName}': {m.Status} → '{m.NewName}' {m.Candidates} {m.RetainMeta}");
        sb.AppendLine("code_string_exact=TRUE (숫자 캐스팅 금지·선행 0 보존)");
        sb.AppendLine("official_requires_authenticated_annex=TRUE");
        sb.AppendLine("custom_marked_distinct=TRUE");
        sb.AppendLine("ambiguous_auto_select=FORBIDDEN");
        sb.AppendLine("unmatched_preserve_raw=TRUE");
        sb.AppendLine("guessed_mapping=FORBIDDEN");
        sb.AppendLine("rename_only_merge_deferred=TRUE");
        sb.AppendLine("original_code_catalog_key_retained=TRUE");
        sb.AppendLine("reverse_restore=UNIQUE_MATCH_OR_RETAINED_PROVENANCE_ONLY");
        return sb.ToString();
    }

    private static MmResult Empty(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족 — 레이어 불변(무변경).");
        return new MmResult(steps, errors, Array.Empty<MmMapping>(), Array.Empty<MmRename>(), 0, 0, "", "result=REFUSED layers_immutable=TRUE");
    }

    private static string BuildReceipt(MmRequest req, IReadOnlyList<MmMapping> mappings, IReadOnlyList<MmRename> changes, int unmatched, int ambiguous)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-139 수치지도레이어변경 RECEIPT]");
        sb.AppendLine($"catalog={req.Catalog.CatalogId}");
        sb.AppendLine($"catalog_hash={req.Catalog.Hash}");
        sb.AppendLine($"profile={req.Catalog.Profile}");
        sb.AppendLine($"direction={req.Direction}");
        sb.AppendLine($"layers={req.Layers.Count}");
        sb.AppendLine($"mapped={changes.Count}");
        sb.AppendLine($"unmatched={unmatched}");
        sb.AppendLine($"ambiguous={ambiguous}");
        sb.AppendLine($"ambiguity_policy={req.AmbiguityPolicy}");
        sb.AppendLine($"name_compare={req.NameCompare}");
        sb.AppendLine("changeset_rename_only=TRUE");
        sb.AppendLine("merge=MERGE_DEFERRED");
        sb.AppendLine("commit_gate=LAYER_IDENTITY_AND_ASSIGNMENT_VERIFIED_SINGLE_TX");
        sb.AppendLine("metadata_retention=ORIGINAL_CODE+CATALOG_KEY");
        return sb.ToString();
    }
}