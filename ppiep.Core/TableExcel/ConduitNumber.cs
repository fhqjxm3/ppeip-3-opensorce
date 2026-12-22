using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public sealed record CnxField(int Code, string Name);
public sealed record CnxSchema(string AppId, CnxField LabelField, CnxField LinkIdField, CnxField NetworkField, bool TagBased = false);
public sealed record CnxEntry(string AppId, int Code, string Value, bool Opaque, string? Role = null);
public sealed record CnxTarget(string Handle, string Revision, IReadOnlyList<CnxEntry> Entries);

public sealed record CnxRequest(
    string Handle, string ExpectedRevision, string ActualRevision, string NetworkScope,
    string Label, string StableLinkId, CnxSchema Schema, IReadOnlyList<string> KnownSchemas,
    long CapacityBytes, IReadOnlyList<CnxTarget> OtherEntities);

public sealed record CnxWrite(string AppId, int Code, string Name, string OldValue, string NewValue);

public sealed record CnxResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<CnxWrite> Writes,
    IReadOnlyList<string> PreservedApps, int PreservedOpaqueCount, long ResidualBytes, bool CapacityKnown,
    bool NetworkScopeEnforced, bool StableIdDistinct, bool OpaqueTokensPreserved, bool NoLayoutAssumption,
    string Manifest, string ResultRevision, string Provenance, string Receipt);

public static class ConduitNumberEngine
{
    public static CnxResult Run(CnxRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var writes = new List<CnxWrite>();

        var known = req.KnownSchemas ?? new List<string>();
        var others = req.OtherEntities ?? new List<CnxTarget>();
        var schemaIn = req.Schema;
        var schema = schemaIn ?? new CnxSchema("", new CnxField(-1, ""), new CnxField(-1, ""), new CnxField(-1, ""));

        if (string.IsNullOrWhiteSpace(req.Handle)) errors.Add("UNSUPPORTED: 선택 폴리선 handle 없음.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_ENTITY: 엔티티 revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (string.IsNullOrWhiteSpace(req.NetworkScope))
            errors.Add("UNSUPPORTED: network scope 필수 — 동일 표시 관번호가 다른 network에 존재할 수 있음.");
        if (string.IsNullOrWhiteSpace(req.Label)) errors.Add("UNSUPPORTED: 표시 관번호(label) 없음.");
        if (string.IsNullOrWhiteSpace(req.StableLinkId))
            errors.Add("UNSUPPORTED: stable link ID 없음 — 라벨과 별개의 논리 ID가 필요.");
        else if (string.Equals(req.StableLinkId, req.Label, StringComparison.OrdinalIgnoreCase))
            errors.Add("UNSUPPORTED: stable link ID가 표시 라벨과 동일 — 안정 식별자 분리 위반.");
        if (schemaIn == null || string.IsNullOrWhiteSpace(schema.AppId))
            errors.Add("UNKNOWN_SCHEMA: app-scoped schema 미지정.");
        else if (known.Count > 0 && !known.Contains(schema.AppId))
            errors.Add($"UNKNOWN_SCHEMA: '{schema.AppId}'는 알려진 스키마 목록에 없음.");
        if (schemaIn != null && (schema.LabelField.Code < 0 || schema.LinkIdField.Code < 0 || schema.NetworkField.Code < 0))
            errors.Add("UNKNOWN_SCHEMA: label/link/network field code 미확정 — 레이아웃 가정 금지.");

        bool Matches(CnxEntry entry, CnxField field) =>
            entry.AppId == schema.AppId && entry.Code == field.Code && (!schema.TagBased || entry.Role == field.Name);

        if (errors.Count == 0)
        {
            var competitors = others.Where(o => o.Handle != req.Handle && o.Entries != null).ToArray();
            var sameScope = competitors.Where(o => o.Entries.Any(e => Matches(e, schema.NetworkField) &&
                string.Equals(e.Value, req.NetworkScope, StringComparison.OrdinalIgnoreCase)));
            if (sameScope.Any(o => o.Entries.Any(e => Matches(e, schema.LabelField) &&
                string.Equals(e.Value, req.Label, StringComparison.OrdinalIgnoreCase))))
                errors.Add($"DUPLICATE_ID: 관망 '{req.NetworkScope}'에 표시 번호 '{req.Label}'이 이미 있습니다.");
            if (competitors.Any(o => o.Entries.Any(e => Matches(e, schema.LinkIdField) &&
                string.Equals(e.Value, req.StableLinkId, StringComparison.OrdinalIgnoreCase))))
                errors.Add($"DUPLICATE_KEY: 고정 링크 ID '{req.StableLinkId}'가 도면에 이미 있습니다.");
        }

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(엔티티·scope·라벨/ID 분리·schema·충돌 확인).");
            return new CnxResult(steps, errors, writes, new List<string>(), 0, -1, false,
                true, true, true, true, "", req.ActualRevision ?? "", "result=REFUSED no_change=TRUE", "");
        }

        var target = others.FirstOrDefault(o => o.Handle == req.Handle);
        var entries = target?.Entries ?? new List<CnxEntry>();
        long used = 0;
        foreach (var e in entries) used += 3 + (e.Value ?? "").Length;

        void Plan(CnxField f, string val)
        {
            var prior = entries.FirstOrDefault(e => Matches(e, f));
            writes.Add(new CnxWrite(schema.AppId, f.Code, f.Name, prior?.Value ?? "", val));
        }
        Plan(schema.LabelField, req.Label);
        Plan(schema.LinkIdField, req.StableLinkId);
        Plan(schema.NetworkField, req.NetworkScope);

        long delta = writes.Sum(w => 3 + w.NewValue.Length) - writes.Sum(w => 3 + w.OldValue.Length);
        bool capacityKnown = req.CapacityBytes > 0;
        long residual = capacityKnown ? req.CapacityBytes - (used + delta) : -1;
        if (capacityKnown && residual < 0)
        {
            errors.Add($"UNSUPPORTED: XData 저장 한도 초과(필요 {used + delta}B > 상한 {req.CapacityBytes}B).");
            steps.Add("거절: storage limit — 무변경.");
            return new CnxResult(steps, errors, new List<CnxWrite>(), new List<string>(), 0, residual, capacityKnown,
                true, true, true, true, "", req.ActualRevision ?? "", "result=REFUSED no_change=TRUE", "");
        }

        var preservedApps = entries.Where(e => e.AppId != schema.AppId).Select(e => e.AppId).Distinct().ToList();
        int opaque = entries.Count(e => e.Opaque);

        steps.Add($"관번호입력(EDIT) · 폴리선 '{req.Handle}' · network '{req.NetworkScope}' · 표시 '{req.Label}' · link '{req.StableLinkId}'.");
        steps.Add($"app-scoped '{schema.AppId}' 필드 3개만 갱신(label {schema.LabelField.Code}/link {schema.LinkIdField.Code}/network {schema.NetworkField.Code}).");
        steps.Add($"보존: 외부 앱 {preservedApps.Count}종 · opaque 토큰 {opaque}개 · storage 잔여 {(capacityKnown ? residual + "B" : "UNKNOWN")}.");
        steps.Add("원제품 CONDUITS 내부 레이아웃 가정 없음(FieldCodes 명시) · 실호스트 적용 효과 UNKNOWN.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-329 관번호입력 PROVENANCE]");
        sb.AppendLine("stable_link_id_distinct_from_label=TRUE");
        sb.AppendLine("network_scope_required=TRUE");
        sb.AppendLine("unrelated_apps_and_opaque_tokens_preserved=TRUE");
        sb.AppendLine("no_proprietary_conduits_layout_assumption=TRUE");
        sb.AppendLine("explicit_conduit_field_and_revision_only=TRUE");
        sb.AppendLine("reuse=TECH-XDATATYPED-001");

        var manifest = "[CONDUITNUMBER MANIFEST]\nhandle=" + req.Handle + "\nrevision=" + req.ExpectedRevision +
            "\nnetwork=" + req.NetworkScope + "\nlabel=" + req.Label + "\nlink_id=" + req.StableLinkId +
            "\napp=" + schema.AppId + "\nwrites=" + writes.Count +
            "\npreserved_apps=" + preservedApps.Count + "\nopaque=" + opaque +
            "\nresidual=" + (capacityKnown ? residual.ToString(CultureInfo.InvariantCulture) : "UNKNOWN");

        var receipt = "[G-329 관번호입력 RECEIPT]\nplanned_writes=" + writes.Count +
            "\nwrite_scope=CONDUIT_XDATA_FIELDS_ONLY\nnetwork_scope=" + req.NetworkScope +
            "\nunrelated_apps_unchanged=TRUE\ncommit_state=NOT_APPLIED(plan only)" +
            "\nhost_effect=UNKNOWN\nauto_retry=FALSE\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";

        return new CnxResult(steps, errors, writes, preservedApps, opaque, residual, capacityKnown,
            true, true, true, true, manifest, req.ActualRevision, sb.ToString(), receipt);
    }
}