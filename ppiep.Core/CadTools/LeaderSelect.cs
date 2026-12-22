using System;
using System.Collections.Generic;
using System.Text;

namespace ppiep.Core;


public enum LsValueKind { Unset, Raw, Display }
public enum LsBindMode { Unset, Snapshot, Link }
public enum LsSourcePolicy { Unset, Keep, ConsumeOnce }
public enum LsDuplicate { Unset, Allow, Reject }

public sealed record LsSource(string Id, string Kind, string RawContent, string DisplayContent, string Revision, bool IsField);

public sealed record LsRequest(
    string Revision,
    IReadOnlyList<LsSource> Sources,
    string UpperSourceId, string LowerSourceId,
    LsValueKind ValueKind, LsBindMode BindMode, LsSourcePolicy SourcePolicy, LsDuplicate DuplicatePolicy,
    double ArrowX, double ArrowY, double LandingX, double LandingY);

public sealed record LsBinding(string Slot, string SourceId, string Value, string BindState, string Freshness);

public sealed record LsResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<LsBinding> Bindings,
    IReadOnlyList<string> ConsumeWriteSet,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class LeaderSelectEngine
{
    public static LsResult Run(LsRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: revision 동결 필수.");
        if (req.ValueKind == LsValueKind.Unset) errors.Add("VALUE_KIND_REQUIRED: RAW/DISPLAY 명시.");
        if (req.BindMode == LsBindMode.Unset) errors.Add("BIND_MODE_REQUIRED: SNAPSHOT/LINK 명시.");
        if (req.SourcePolicy == LsSourcePolicy.Unset) errors.Add("SOURCE_POLICY_REQUIRED: KEEP/CONSUME_ONCE 명시.");
        if (req.UpperSourceId == req.LowerSourceId && req.DuplicatePolicy == LsDuplicate.Unset)
            errors.Add("DUPLICATE_POLICY_REQUIRED: 동일 원본 두 슬롯 ALLOW/REJECT 명시.");
        if (string.IsNullOrEmpty(req.UpperSourceId) || string.IsNullOrEmpty(req.LowerSourceId))
            errors.Add("SOURCE_REQUIRED: 상하 원본 ID 필수.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        if (req.UpperSourceId == req.LowerSourceId && req.DuplicatePolicy == LsDuplicate.Reject)
        {
            errors.Add("DUPLICATE_SLOT: 동일 원본 두 슬롯 REJECT 정책 — 미생성.");
            return Refused(steps, errors, diag);
        }

        var byId = new Dictionary<string, LsSource>();
        foreach (var s in req.Sources) byId[s.Id] = s;

        var bindings = new List<LsBinding>();
        var consumeSet = new List<string>();
        var consumedIds = new HashSet<string>();

        foreach (var (slot, srcId) in new[] { ("UPPER", req.UpperSourceId), ("LOWER", req.LowerSourceId) })
        {
            if (!byId.TryGetValue(srcId, out var src))
            {
                if (req.BindMode == LsBindMode.Link)
                {
                    bindings.Add(new LsBinding(slot, srcId, "", "LINK", "DANGLING"));
                    diag.Add($"{slot}/{srcId}: DANGLING — 원본 부재(link freshness·snapshot 별도).");
                }
                else
                {
                    errors.Add($"{slot}/{srcId}: SOURCE_MISSING — snapshot 원본 부재.");
                }
                continue;
            }
            string value = req.ValueKind == LsValueKind.Display ? src.DisplayContent : src.RawContent;
            string freshness = "N/A";
            if (req.BindMode == LsBindMode.Link)
                freshness = src.Revision == req.Revision ? "FRESH" : "STALE";
            string bindState = req.BindMode == LsBindMode.Snapshot ? "SNAPSHOT" : "LINK";
            bindings.Add(new LsBinding(slot, srcId, value, bindState, freshness));
            if (freshness == "STALE") diag.Add($"{slot}/{srcId}: STALE — link revision 불일치(snapshot 독립).");

            if (req.SourcePolicy == LsSourcePolicy.ConsumeOnce)
            {
                if (src.IsField || src.Kind == "MTEXT")
                {
                    diag.Add($"{slot}/{srcId}: FIELD_MTEXT_CONSUME_UNRESOLVED — MTEXT/field 소비 미확정(보존 기본·소비 거절).");
                }
                else if (consumedIds.Add(srcId))
                {
                    consumeSet.Add(srcId);
                }
                else
                {
                    diag.Add($"{slot}/{srcId}: CONSUME_DEDUP — 동일 원본 이미 write-set 1회(두 슬롯 ≠ 두 번 삭제).");
                }
            }
            steps.Add($"{slot} ← {srcId}({src.Kind}) 값 '{value}' [{bindState}/{freshness}]");
        }
        if (errors.Count > 0) return Refused(steps, errors, diag);

        steps.Add($"리더 arrow({req.ArrowX:0.###},{req.ArrowY:0.###})→landing({req.LandingX:0.###},{req.LandingY:0.###}) · 소비 write-set {consumeSet.Count}건(고유 원본 1회).");
        diag.Add("MTEXT_PRESERVE_CONSUME_FIELD_LIFECYCLE_ZWCAD=UNRESOLVED: MTEXT 보존/소비·field 원문 lifecycle 미확정(한계).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-225 리더선택 PROVENANCE]");
        sb.AppendLine($"value_kind={req.ValueKind} bind_mode={req.BindMode} source_policy={req.SourcePolicy} duplicate={req.DuplicatePolicy}");
        sb.AppendLine($"bindings={bindings.Count} consume_write_set={consumeSet.Count}");
        sb.AppendLine("same_source_two_slots_allowed=TRUE");
        sb.AppendLine("consume_once_per_source_dedup=TRUE");
        sb.AppendLine("same_source_two_slots_not_two_deletes=TRUE");
        sb.AppendLine("link_freshness_snapshot_separate=TRUE");
        sb.AppendLine("stale_dangling_distinct=TRUE");
        sb.AppendLine("new_leader_only=TRUE");
        sb.AppendLine("mtext_field_consume=UNRESOLVED");
        var receipt = $"[G-225 리더선택 RECEIPT]\nbindings={bindings.Count}\nconsume_write_set={consumeSet.Count}\nundo=SINGLE\ncommit_gate=POLICY_CONSENT_THEN_CREATE_CONSUME";
        return new LsResult(steps, errors, bindings, consumeSet, diag, sb.ToString(), receipt);
    }

    private static LsResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(리더 미생성·소비 없음).");
        return new LsResult(steps, errors, Array.Empty<LsBinding>(), Array.Empty<string>(), diag, "", "result=REFUSED no_change=TRUE");
    }
}