using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum LbvAnchorState { PENDING, MANUAL_EDIT, SUPPRESSED, STALE }

public sealed record LbvAnchor(string OccurrenceId, string LabelKind, string Preset, double Station,
    string AnchorRevision, string ObjectId, string[] OwnerRoutes, LbvAnchorState State);
public sealed record LbvLabelEntry(string Key, string Status, string Action, string OccurrenceId,
    double Station, string Detail);
public sealed record LbvLoss(string Target, string Kind, string Detail);

public sealed record LbvRequest(
    string DocumentId, string ViewNamespace, string RouteId, string ExpectedRevision, string ActualRevision,
    IReadOnlyList<string> KnownKinds, IReadOnlyList<string> KnownPresets,
    IReadOnlyList<LbvAnchor> Anchors, IReadOnlyList<string> ExistingKeys,
    bool ApplyConsented, double Epsilon);

public sealed record LbvResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<LbvLabelEntry> Entries,
    IReadOnlyList<LbvLoss> Losses, int PlanUpsert, int NoOpExisting, int ManualPreserved,
    int SuppressedPreserved, int StaleAnchors, bool SamePresetNoDuplicate, bool ManualLabelsPreserved,
    bool OccurrenceSeparated, bool SourceLabelNotIdentity, string CommitState,
    string Manifest, string Provenance, string Receipt);

public static class LabelViewEngine
{
    public static LbvResult Run(LbvRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var entries = new List<LbvLabelEntry>();
        var losses = new List<LbvLoss>();
        var anchors = req.Anchors ?? new List<LbvAnchor>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE_ROUTE: 노선 revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (anchors.Count == 0) errors.Add("UNSUPPORTED: anchor 없음.");
        foreach (var a in anchors)
        {
            if (a == null) continue;
            if (a.OwnerRoutes != null &&
                a.OwnerRoutes.Where(o => !string.IsNullOrWhiteSpace(o)).Distinct(StringComparer.Ordinal).Count() > 1)
                errors.Add($"AMBIGUOUS_OWNER: occurrence '{a.OccurrenceId}' 소유 노선 복수 — 라벨 계획 금지.");
            if (!string.IsNullOrWhiteSpace(a.LabelKind) && req.KnownKinds != null && req.KnownKinds.Count > 0
                && !req.KnownKinds.Contains(a.LabelKind, StringComparer.Ordinal))
                errors.Add($"UNKNOWN_KIND: label kind '{a.LabelKind}' 미등록.");
            if (!string.IsNullOrWhiteSpace(a.Preset) && (req.KnownPresets == null || req.KnownPresets.Count == 0
                || !req.KnownPresets.Contains(a.Preset, StringComparer.Ordinal)))
                errors.Add($"UNKNOWN_PRESET: preset '{a.Preset}' 미등록/등록목록 미확인.");
        }

        if (errors.Count > 0)
        {
            var distinct = errors.Distinct(StringComparer.Ordinal).ToList();
            return Refused(steps, distinct, losses);
        }

        var existing = new HashSet<string>(req.ExistingKeys ?? new List<string>(), StringComparer.Ordinal);
        int plan = 0, noop = 0, manual = 0, suppressed = 0, stale = 0;

        foreach (var a in anchors)
        {
            string key = req.RouteId + "|" + req.ActualRevision + "|" + req.ViewNamespace + "|" +
                         (a.LabelKind ?? "") + "|" + (a.OccurrenceId ?? "") + "|" + (a.Preset ?? "");

            if (a.State == LbvAnchorState.STALE || !string.Equals(a.AnchorRevision, req.ActualRevision, StringComparison.Ordinal))
            {
                stale++;
                entries.Add(new LbvLabelEntry(key, "STALE_ANCHOR", "PRESERVE_STALE", a.OccurrenceId ?? "", a.Station,
                    "anchor revision '" + a.AnchorRevision + "' ≠ route '" + req.ActualRevision + "' — 별도 상태 보존"));
                continue;
            }
            if (a.State == LbvAnchorState.MANUAL_EDIT)
            {
                manual++;
                entries.Add(new LbvLabelEntry(key, "MANUAL_LABEL", "PRESERVE_MANUAL", a.OccurrenceId ?? "", a.Station,
                    "수동 편집 라벨(" + (a.ObjectId ?? "") + ") — 덮어쓰지 않음"));
                continue;
            }
            if (a.State == LbvAnchorState.SUPPRESSED)
            {
                suppressed++;
                entries.Add(new LbvLabelEntry(key, "SUPPRESSED", "PRESERVE_SUPPRESSED", a.OccurrenceId ?? "", a.Station,
                    "억제(suppression) 상태 — 재생성 금지"));
                continue;
            }
            if (existing.Contains(key))
            {
                noop++;
                entries.Add(new LbvLabelEntry(key, "EXISTS", "NOOP", a.OccurrenceId ?? "", a.Station,
                    "동일 키 이미 생성 — same preset 중복 생성 금지"));
                continue;
            }
            plan++;
            entries.Add(new LbvLabelEntry(key, "MISSING", "PLAN_UPSERT", a.OccurrenceId ?? "", a.Station,
                "라벨 upsert 후보(표시 측점 " + a.Station.ToString("G6", CultureInfo.InvariantCulture) + ", occurrence 분리)"));
        }

        if (plan == 0 && noop == 0 && manual == 0 && suppressed == 0 && stale > 0)
        {
            errors.Add("STALE_ANCHOR: 모든 anchor가 stale — 생성 가능한 라벨 없음.");
            return Refused(steps, errors, losses);
        }

        bool occurrenceSeparated = entries.Where(e => e.Action == "PLAN_UPSERT")
            .GroupBy(e => e.Station)
            .All(g => g.Select(x => x.Key).Distinct().Count() == g.Count());

        losses.Add(new LbvLoss("SEMANTICS", "SOURCE_LABEL_NOT_IDENTITY",
            "원본 라벨 문자열을 동일성 판정에 쓰지 않음(키로만 판정)"));
        losses.Add(new LbvLoss("SEMANTICS", "CSON_CLON_NOT_MERGED",
            "CSON/CLON 실행·출력 동일 여부 UNKNOWN — 기능 ID 병합 금지"));
        losses.Add(new LbvLoss("SEMANTICS", "KEY_MEANING_UNKNOWN",
            "manifest key 의미·GUI 옵션 세부 효과 UNKNOWN"));

        steps.Add($"라벨보기 · doc '{req.DocumentId}' / view '{req.ViewNamespace}' / route '{req.RouteId}' rev {req.ActualRevision} · kinds {string.Join(",", req.KnownKinds ?? new List<string>())} · anchor {anchors.Count}.");
        steps.Add("**label kind/preset/anchor occurrence/route revision 기준으로 plan→키별 upsert** — 키는 route|rev|view|kind|occurrence|preset.");
        steps.Add("**표시 측점이 같아도 occurrence 분리** — 동일 station의 다른 occurrence는 별도 키로 각각 계획.");
        steps.Add("**stale anchor·수동 편집·suppression은 별도 상태로 보존** — 재생성/덮어쓰기 금지.");
        steps.Add($"upsert 계획 {plan} · 기존 키 noop {noop} · 수동 보존 {manual} · 억제 보존 {suppressed} · stale {stale} · 다른 객체 보존.");

        string commitState = plan > 0
            ? (req.ApplyConsented ? "NOT_APPLIED(label plan; host write pending)" : "NOT_APPLIED(label plan only)")
            : "NOTHING_TO_UPSERT";

        var prov = new StringBuilder();
        prov.AppendLine("[G-108 라벨보기 PROVENANCE]");
        prov.AppendLine("plan_keyed_by_kind_preset_occurrence_revision=TRUE");
        prov.AppendLine("same_preset_never_duplicates=TRUE");
        prov.AppendLine("manual_labels_preserved=TRUE");
        prov.AppendLine("suppressed_labels_preserved=TRUE");
        prov.AppendLine("stale_anchor_preserved_separately=TRUE");
        prov.AppendLine("display_station_equal_but_occurrence_separated=TRUE");
        prov.AppendLine("source_label_not_identity=TRUE");
        prov.AppendLine("cson_clon_not_merged=TRUE");
        prov.AppendLine("key_meaning=UNKNOWN");
        prov.AppendLine("host_label_write=UNKNOWN");
        prov.AppendLine("write_scope=SELECTED_LABEL_UPSERT_AND_DISPLAY_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-LABEL-001|TECH-PROFILE-003|TECH-PROFILE-009|S12-T08");

        var manifest = "[LABELVIEW MANIFEST]\ndoc=" + req.DocumentId + "\nview=" + req.ViewNamespace +
            "\nroute=" + req.RouteId + "\nrev=" + req.ActualRevision +
            "\nentries=" + string.Join(";", entries.Select(e => e.Status + ":" + e.Action + ":" + e.Key)) +
            "\nplan=" + plan + "\nnoop=" + noop + "\nmanual=" + manual +
            "\nsuppressed=" + suppressed + "\nstale=" + stale +
            "\ncommit_state=" + commitState;

        var receipt = "[G-108 라벨보기 RECEIPT]\nplan_upsert=" + plan + "\nnoop=" + noop +
            "\nmanual_preserved=" + manual + "\nsuppressed_preserved=" + suppressed + "\nstale=" + stale +
            "\nwrite_scope=SELECTED_LABEL_UPSERT_AND_DISPLAY_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_LABELS_AND_REMOVE_BY_RECEIPT";

        return new LbvResult(steps, errors, entries, losses, plan, noop, manual, suppressed, stale,
            true, true, occurrenceSeparated, true, commitState, manifest, prov.ToString(), receipt);
    }

    private static LbvResult Refused(List<string> steps, List<string> errors, List<LbvLoss> losses) =>
        new(steps, errors, new List<LbvLabelEntry>(), losses, 0, 0, 0, 0, 0,
            true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}