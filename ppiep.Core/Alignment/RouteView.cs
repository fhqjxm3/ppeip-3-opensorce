using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum RvwVisibility { VISIBLE, HIDDEN }

public sealed record RvwAnchor(string OccurrenceId, string Kind, string ObjectId, bool ObjectModified,
    IReadOnlyList<string> OwnerRoutes);
public sealed record RvwManifestEntry(string Key, string Status, string Action, string Detail);
public sealed record RvwLabelState(string LabelId, string VisibilityObserved);
public sealed record RvwLoss(string Target, string Kind, string Detail);

public sealed record RvwRequest(
    string DocumentId, string ViewNamespace, string RouteId, string ExpectedRevision, string ActualRevision,
    string Preset, IReadOnlyList<string> KnownPresets,
    IReadOnlyList<RvwAnchor> Anchors, RvwVisibility Visibility,
    IReadOnlyList<string> ExistingManifestKeys, IReadOnlyList<string> ModifiedObjectIds,
    IReadOnlyList<RvwLabelState> Labels, bool ApplyConsented, double Epsilon);

public sealed record RvwResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<RvwManifestEntry> Entries,
    IReadOnlyList<RvwLoss> Losses,
    int UpsertCandidates, int SkippedModified, int NoOpExisting, bool Idempotent, bool RouteSourceUnchanged,
    bool LabelsSeparatelyScoped, string DisplayState, string CommitState,
    string Manifest, string Provenance, string Receipt);

public static class RouteViewEngine
{
    public static RvwResult Run(RvwRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var entries = new List<RvwManifestEntry>();
        var losses = new List<RvwLoss>();
        var anchors = req.Anchors ?? new List<RvwAnchor>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE_ROUTE: 노선 revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        bool presetListed = req.KnownPresets != null && req.KnownPresets.Count > 0;
        if (string.IsNullOrWhiteSpace(req.Preset) || !presetListed
            || !req.KnownPresets!.Contains(req.Preset, StringComparer.Ordinal))
            errors.Add($"UNKNOWN_PRESET: preset '{req.Preset}' 미등록/등록목록 미확인 — 표시 규칙 확정 불가.");
        foreach (var a in anchors)
        {
            if (a?.OwnerRoutes == null) continue;
            var owners = a.OwnerRoutes.Where(o => !string.IsNullOrWhiteSpace(o)).Distinct(StringComparer.Ordinal).ToList();
            if (owners.Count > 1)
                errors.Add($"AMBIGUOUS_OWNER: occurrence '{a.OccurrenceId}' 소유 노선 복수 [{string.Join(",", owners)}] — upsert 금지.");
        }
        if (anchors.Count == 0) errors.Add("UNSUPPORTED: anchor occurrence 없음.");

        if (errors.Count > 0) return Refused(steps, errors);

        var existing = new HashSet<string>(req.ExistingManifestKeys ?? new List<string>(), StringComparer.Ordinal);
        var modified = new HashSet<string>(req.ModifiedObjectIds ?? new List<string>(), StringComparer.Ordinal);

        int upserts = 0, skippedModified = 0, noop = 0;

        foreach (var a in anchors)
        {
            string key = req.DocumentId + "|" + req.ViewNamespace + "|" + req.RouteId + "|" +
                         (a.OccurrenceId ?? "") + "|" + req.Preset + "|" + (a.Kind ?? "");
            string obj = a.ObjectId ?? "";

            if (modified.Contains(obj) || a.ObjectModified)
            {
                skippedModified++;
                entries.Add(new RvwManifestEntry(key, "EXISTS_MODIFIED", "SKIP",
                    "사용자 수정 객체(" + obj + ") — 덮어쓰지 않음"));
                continue;
            }
            if (existing.Contains(key))
            {
                noop++;
                entries.Add(new RvwManifestEntry(key, "EXISTS_UNMODIFIED", "NOOP",
                    "동일 키 등록·무수정 — upsert 후보 아님(멱등)"));
                continue;
            }
            upserts++;
            entries.Add(new RvwManifestEntry(key, "MISSING", "UPSERT_CANDIDATE",
                "신규 표현 키 — 표시 객체 생성 후보(물리 노선 불변)"));
        }

        bool idempotent = entries.All(e => e.Action != "UPSERT_CANDIDATE" || !existing.Contains(e.Key));

        var labels = req.Labels ?? new List<RvwLabelState>();
        if (labels.Count > 0)
            losses.Add(new RvwLoss("LABELS", "LABEL_STATE_NOT_USED_FOR_ROUTE_DISPLAY",
                $"라벨 {labels.Count}건 상태는 관측 기록만(노선 표시 독립)"));
        losses.Add(new RvwLoss("SEMANTICS", "CSON_CLON_EQUIVALENCE_UNKNOWN",
            "CSON/CLON 실제 실행·출력 동일 여부 UNKNOWN — 기능 ID 병합 금지"));
        losses.Add(new RvwLoss("SEMANTICS", "MANIFEST_KEY_MEANING_UNKNOWN",
            "manifest key 의미·GUI 옵션 세부 효과 UNKNOWN"));

        steps.Add($"노선보기 · doc '{req.DocumentId}' / view '{req.ViewNamespace}' / route '{req.RouteId}' rev {req.ActualRevision} · preset '{req.Preset}' · anchor {anchors.Count} · visibility {req.Visibility}.");
        steps.Add("**document/view/route/occurrence/preset/kind 키를 동결**해 표현 키를 만들었다.");
        steps.Add("**생성 manifest 조회** 후 **등록·무수정 ID만 upsert 후보**로 분류(수정 객체는 SKIP).");
        steps.Add("**재호출 중복 방지** — 동일 키가 이미 등록되어 있으면 NOOP(멱등).");
        steps.Add("**route 표시는 label 상태와 독립** — 라벨 상태는 관측만 하고 표시 결정에 쓰지 않음.");
        steps.Add($"upsert 후보 {upserts} · 수정 스킵 {skippedModified} · 멱등 noop {noop} · 물리 노선 불변.");

        string display = req.Visibility == RvwVisibility.VISIBLE ? "VISIBLE" : "HIDDEN";
        string commitState = upserts > 0
            ? (req.ApplyConsented ? "NOT_APPLIED(view plan; host write pending)" : "NOT_APPLIED(view plan only)")
            : "NOTHING_TO_UPDATE";

        var prov = new StringBuilder();
        prov.AppendLine("[G-106 노선보기 PROVENANCE]");
        prov.AppendLine("manifest_key_frozen_from_document_view_route_occurrence_preset_kind=TRUE");
        prov.AppendLine("repeated_same_key_idempotent=TRUE");
        prov.AppendLine("route_source_not_generated_representation=TRUE");
        prov.AppendLine("labels_separately_scoped=TRUE");
        prov.AppendLine("route_display_independent_of_label_state=TRUE");
        prov.AppendLine("physical_route_modified=FALSE");
        prov.AppendLine("cson_clon_equivalence=UNKNOWN");
        prov.AppendLine("manifest_key_meaning=UNKNOWN");
        prov.AppendLine("host_view_write=UNKNOWN");
        prov.AppendLine("write_scope=SCOPED_ROUTE_REPRESENTATION_AND_VISIBILITY_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-LABEL-001|TECH-PROFILE-003|TECH-PROFILE-009|AL10-T09|S12-T08");

        var manifest = "[ROUTEVIEW MANIFEST]\ndoc=" + req.DocumentId + "\nview=" + req.ViewNamespace +
            "\nroute=" + req.RouteId + "\nrev=" + req.ActualRevision +
            "\npreset=" + req.Preset + "\nvisibility=" + req.Visibility +
            "\nentries=" + string.Join(";", entries.Select(e => e.Status + ":" + e.Action + ":" + e.Key)) +
            "\nupserts=" + upserts + "\nskipped_modified=" + skippedModified + "\nnoop=" + noop +
            "\ncommit_state=" + commitState;

        var receipt = "[G-106 노선보기 RECEIPT]\nupsert_candidates=" + upserts +
            "\nskipped_modified=" + skippedModified + "\nnoop=" + noop +
            "\ndisplay=" + display +
            "\nphysical_route_modified=FALSE" +
            "\nwrite_scope=SCOPED_ROUTE_REPRESENTATION_AND_VISIBILITY_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_REPRESENTATION_AND_REMOVE_BY_RECEIPT";

        return new RvwResult(steps, errors, entries, losses, upserts, skippedModified, noop, idempotent,
            true, true, display, commitState, manifest, prov.ToString(), receipt);
    }

    private static RvwResult Refused(List<string> steps, List<string> errors) =>
        new(steps, errors, new List<RvwManifestEntry>(), new List<RvwLoss>(), 0, 0, 0, true, true, true,
            "UNCHANGED", "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}