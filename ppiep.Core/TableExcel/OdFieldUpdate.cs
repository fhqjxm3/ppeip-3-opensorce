using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum OdKind { STRING, NUMERIC }

public sealed record OduField(string Name, OdKind Kind, string Value);
public sealed record OduTarget(string ObjectId, string RecordClass, string Revision, IReadOnlyList<OduField> Fields);
public sealed record OduSource(string EntityId, string SourceKind, string Key, string Value);
public sealed record OduRule(string TargetKeyField, string TargetValueField, OdKind ValueKind);

public sealed record OduUpdate(string ObjectId, string Field, string OldValue, string NewValue, OdKind Kind, string SourceEntityId);
public sealed record OduHold(string Kind, string Reference, string Detail);

public sealed record OduResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<OduUpdate> Updates,
    IReadOnlyList<OduHold> Holds, int MatchCandidates, int HeldCount,
    bool SourceUnchanged, bool MatchedFieldsOnly, bool NoTypeLoss, bool StaleReplanned,
    string Manifest, string ResultRevision, string Provenance, string Receipt);

public static class OdFieldUpdateEngine
{
    public static OduResult Run(
        string sourceRevision, string expectedSourceRevision, string targetRevision, string expectedTargetRevision,
        IReadOnlyList<OduSource> sources, IReadOnlyList<OduTarget> targets, OduRule rule)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var updates = new List<OduUpdate>();
        var holds = new List<OduHold>();

        var srcs = sources ?? new List<OduSource>();
        var tgts = targets ?? new List<OduTarget>();

        if (string.IsNullOrWhiteSpace(sourceRevision) || sourceRevision != expectedSourceRevision)
            errors.Add($"STALE_REVISION: source '{sourceRevision}' expected '{expectedSourceRevision}' — 재계획 필요.");
        if (string.IsNullOrWhiteSpace(targetRevision) || targetRevision != expectedTargetRevision)
            errors.Add($"STALE_REVISION: target '{targetRevision}' expected '{expectedTargetRevision}' — 재계획 필요(target revision stale).");
        var rl = rule ?? new OduRule("", "", OdKind.STRING);
        if (string.IsNullOrWhiteSpace(rl.TargetKeyField) || string.IsNullOrWhiteSpace(rl.TargetValueField))
            errors.Add("UNSUPPORTED: match rule(대상 key field·value field) 미지정.");
        if (srcs.Count == 0) errors.Add("INCOMPLETE_INPUT: ATT/TEXT 원본 없음.");
        if (tgts.Count == 0) errors.Add("INCOMPLETE_INPUT: 대상 OD record 없음.");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(revision·rule·원본/대상 존재 확인).");
            return new OduResult(steps, errors, updates, holds, 0, 0, true, true, true, false,
                "", targetRevision ?? "", "result=REFUSED no_change=TRUE", "");
        }

        int candidates = 0;
        var keyGroups = srcs.GroupBy(s => s.Key ?? "").ToList();

        foreach (var keyGroup in keyGroups)
        {
            var sameKey = keyGroup.ToList();
            if (sameKey.Select(s => s.Value ?? "").Distinct(StringComparer.Ordinal).Count() > 1)
            {
                holds.Add(new OduHold("DUPLICATE_VALUE", "key=" + keyGroup.Key,
                    "동일 key에 상이한 값 " + sameKey.Count + "건 — 보류(수동 확인)."));
                continue;
            }
            if (sameKey.Count > 1)
            {
                holds.Add(new OduHold("MANY_TO_ONE", "key=" + keyGroup.Key,
                    "원본 " + sameKey.Count + "건이 하나의 key — 보류(임의 병합 금지)."));
                continue;
            }
            var src = sameKey[0];
            var matched = tgts.Where(t => (t.Fields ?? new List<OduField>())
                .Any(f => f.Name == rl.TargetKeyField && string.Equals(f.Value, src.Key, StringComparison.Ordinal))).ToList();
            candidates += matched.Count;
            if (matched.Count == 0)
            {
                holds.Add(new OduHold("UNMATCHED", src.EntityId + " key=" + src.Key, "대상 OD record 없음 — 미적용."));
                continue;
            }
            if (matched.Count > 1)
            {
                holds.Add(new OduHold("AMBIGUOUS_TIE", src.EntityId + " key=" + src.Key,
                    "동률 후보 " + matched.Count + "건 — 공차/동률 정책 미확정으로 보류."));
                continue;
            }
            var tgt = matched[0];
            var tgtFields = tgt.Fields ?? new List<OduField>();
            var field = tgtFields.FirstOrDefault(f => f.Name == rl.TargetValueField);
            if (field == null)
            {
                holds.Add(new OduHold("FIELD_MISSING", tgt.ObjectId + " [" + rl.TargetValueField + "]", "대상 field 없음 — field 생성 금지."));
                continue;
            }
            string newValue = src.Value ?? "";
            if (rl.ValueKind == OdKind.NUMERIC)
            {
                var norm = newValue.Replace(",", "").Trim();
                if (!double.TryParse(norm, NumberStyles.Float, CultureInfo.InvariantCulture, out var num)
                    || double.IsNaN(num) || double.IsInfinity(num))
                {
                    holds.Add(new OduHold("TYPE_LOSS", src.EntityId + " [" + rl.TargetValueField + "]",
                        "NUMERIC field에 비수치 값 '" + newValue + "' — 타입 손실 금지(미적용)."));
                    continue;
                }
                newValue = num.ToString("G17", CultureInfo.InvariantCulture);
            }
            updates.Add(new OduUpdate(tgt.ObjectId, rl.TargetValueField, field.Value ?? "", newValue, rl.ValueKind, src.EntityId));
        }

        steps.Add($"odFieldUpdate(PLAN;EDIT) · 원본 ATT/TEXT {srcs.Count} · 대상 OD record {tgts.Count} · 매칭 후보 {candidates} · 갱신 {updates.Count} · 보류 {holds.Count}.");
        steps.Add($"ODMATCH: key field '{rl.TargetKeyField}' 문자열 완전 일치 · value field '{rl.TargetValueField}' ({rl.ValueKind}) · 다대일/중복값/동률 보류.");
        steps.Add("source ATT/TEXT 불변 · 매칭된 대상 OD field만 · commit/readback 분리(계획 단계) · revision stale은 재계획.");
        steps.Add("OD record ID 안정성·동률 공차·허용 변환·호스트 원자성 UNKNOWN → 추정 금지.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-302 odFiieldUpdate PROVENANCE]");
        sb.AppendLine("source_att_text_unchanged=TRUE");
        sb.AppendLine("matched_target_od_fields_only=TRUE");
        sb.AppendLine("tie_duplicate_many_to_one_held=TRUE");
        sb.AppendLine("type_loss_prohibited=TRUE");
        sb.AppendLine("stale_target_triggers_replan=TRUE");
        sb.AppendLine("commit_and_readback_separated=TRUE");
        sb.AppendLine("reuse=TECH-EXCEL-COMPOSITE-KEY-001|TECH-ODMATCH-001");

        var manifest = "[ODFIELDUPDATE MANIFEST]\nsource_rev=" + expectedSourceRevision + "\ntarget_rev=" + expectedTargetRevision +
            "\nsources=" + srcs.Count + "\ntargets=" + tgts.Count + "\ncandidates=" + candidates +
            "\nupdates=" + updates.Count + "\nholds=" + holds.Count +
            "\nvalue_field=" + rl.TargetValueField + "\nvalue_kind=" + rl.ValueKind;

        var receipt = "[G-302 odFiieldUpdate RECEIPT]\nplanned_updates=" + updates.Count +
            "\nheld=" + holds.Count + "\nwrite_scope=MATCHED_TARGET_OD_FIELDS_ONLY" +
            "\nsource_unchanged=TRUE\ncommit_state=NOT_APPLIED(plan only)" +
            "\nundo_scope=UPDATED_OD_FIELDS_ONLY\nreadback=SEPARATE_STEP\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";

        return new OduResult(steps, errors, updates, holds, candidates, holds.Count,
            true, true, true, true, manifest, targetRevision, sb.ToString(), receipt);
    }
}