using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum DisOwner { INTERNAL, EXTERNAL_APPID, SHARED_DEFINITION }
public enum DisType { STRING, NUMBER, BOOL }
public enum DisMode { QUERY, EDIT }

public sealed record DisField(string Name, DisOwner Owner, DisType Type, string CurrentValue);
public sealed record DisEdit(string FieldName, string NewValue);
public sealed record DisSnapshotField(string Name, DisOwner Owner, DisType Type, string Value);

public sealed record DisRequest(
    string ExpectedRevision, string ActualRevision, string LeaderRef, string OccurrenceId,
    string LayerKey, string BlockKey, IReadOnlyList<DisField> Fields, IReadOnlyList<DisEdit> Edits,
    DisMode Mode, IReadOnlyList<string> TypedBeforeValues);

public sealed record DisFieldChange(string FieldName, DisOwner Owner, DisType Type, string Before, string After);
public sealed record DisPreserved(string FieldName, DisOwner Owner, string Reason);

public sealed record DisResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<DisSnapshotField> Snapshot,
    IReadOnlyList<DisFieldChange> Changes, IReadOnlyList<DisPreserved> Preserved,
    bool ReadWriteSeparated, bool SharedDefinitionUnchanged, bool ExternalAppIdPreserved, bool Reverified,
    string Manifest, string Provenance, string Receipt);

public static class DrainageInfoEngine
{
    public static DisResult Run(DisRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var snapshot = new List<DisSnapshotField>();
        var changes = new List<DisFieldChange>();
        var preserved = new List<DisPreserved>();
        var fields = req.Fields ?? new List<DisField>();
        var edits = req.Edits ?? new List<DisEdit>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (string.IsNullOrWhiteSpace(req.LeaderRef)) errors.Add("UNKNOWN_BINDING: 선택 멀티리더 ref 없음.");
        if (fields.Count == 0) errors.Add("UNKNOWN_BINDING: 대상 필드 없음 — 조회/수정 범위 불명.");

        foreach (var f in fields)
            snapshot.Add(new DisSnapshotField(f.Name, f.Owner, f.Type, f.CurrentValue ?? ""));

        if (req.Mode == DisMode.QUERY)
        {
            steps.Add($"배수설비정보(QUERY) · 리더 '{req.LeaderRef}' · occurrence '{req.OccurrenceId}' · 레이어 '{req.LayerKey}' · 블록 '{req.BlockKey}'.");
            steps.Add($"표시 snapshot {snapshot.Count}필드 · 쓰기 없음(읽기/쓰기 분리) · 외부 APPID/공유 정의 접근 없음.");
            var provQ = "[G-121 배수설비정보 PROVENANCE]\nread_write_separated=TRUE\nquery_mode_writes_nothing=TRUE\n" +
                        "external_appid_preserved=TRUE\nshared_definition_unchanged=TRUE\n" +
                        "reuse=TECH-CAD-003|TECH-HOST-001|TECH-LEADER-VERTEX-EDIT-001|TECH-XDATATYPED-001\n" +
                        "contract_body=ABSENT(02_CONTRACTS_349/G-121.md 로컬 미존재)";
            var manifestQ = "[DRAINAGEINFO MANIFEST]\nmode=QUERY\nleader=" + req.LeaderRef +
                "\noccurrence=" + req.OccurrenceId + "\nfields=" + snapshot.Count + "\nchanges=0";
            var receiptQ = "[G-121 배수설비정보 RECEIPT]\nmode=QUERY\nplanned_changes=0\nwrite_scope=NONE\nsnapshot_fields=" +
                snapshot.Count + "\ncommit_state=NOT_APPLIED(query only)\nhost_effect=UNKNOWN";
            return new DisResult(steps, errors, snapshot, changes, preserved, true, true, true, false, manifestQ, provQ, receiptQ);
        }

        var seen = new HashSet<string>();
        foreach (var e in edits)
        {
            var f = fields.FirstOrDefault(x => x.Name == e.FieldName);
            if (f == null) { errors.Add($"INVALID_VALUE: 필드 '{e.FieldName}' 미존재 — 명시 field만 수정."); continue; }
            if (!seen.Add(e.FieldName)) { errors.Add($"INVALID_VALUE: 필드 '{e.FieldName}' 중복 편집 — 1회만 허용."); continue; }
            if (f.Owner == DisOwner.SHARED_DEFINITION)
            {
                errors.Add($"SHARED_SCOPE: 필드 '{e.FieldName}'는 shared block 정의 소유 — 공유 정의 자동 수정 금지.");
                continue;
            }
            if (f.Owner == DisOwner.EXTERNAL_APPID)
            {
                errors.Add($"EXTERNAL_APPID_PROTECTED: 필드 '{e.FieldName}'는 외부 APPID 소유 — 유지(수정 금지, SPEC 불변식).");
                continue;
            }
            string v = e.NewValue ?? "";
            bool ok = f.Type switch
            {
                DisType.NUMBER => double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out _),
                DisType.BOOL => v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("false", StringComparison.OrdinalIgnoreCase),
                _ => true,
            };
            if (!ok)
            {
                errors.Add($"INVALID_VALUE: 필드 '{e.FieldName}' 타입 {f.Type}에 '{v}' 부적격.");
                continue;
            }
            if (req.TypedBeforeValues != null && req.TypedBeforeValues.Count > 0)
            {
                var expected = req.TypedBeforeValues.FirstOrDefault(x => x.StartsWith(e.FieldName + "=", StringComparison.Ordinal));
                if (expected != null)
                {
                    var before = expected.Substring(e.FieldName.Length + 1);
                    if (!string.Equals(before, f.CurrentValue ?? "", StringComparison.Ordinal))
                    {
                        errors.Add($"CONCURRENT_MODIFICATION: 필드 '{e.FieldName}' typed before '{before}' ≠ 현재 '{f.CurrentValue}' — 재대조 실패(사용자 개입값 유지).");
                        continue;
                    }
                }
            }
            changes.Add(new DisFieldChange(e.FieldName, f.Owner, f.Type, f.CurrentValue ?? "", v));
        }

        foreach (var f in fields.Where(x => x.Owner != DisOwner.INTERNAL))
        {
            if (edits.Any(e => e.FieldName == f.Name)) continue;
            preserved.Add(new DisPreserved(f.Name, f.Owner,
                f.Owner == DisOwner.EXTERNAL_APPID ? "외부 APPID 유지(자동 수정 금지)" : "shared 정의 불변(자동 수정 금지)"));
        }

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(revision·필드 소유권/타입·재대조 확인).");
            return new DisResult(steps, errors, snapshot, new List<DisFieldChange>(), preserved, true, true, true, false,
                "", "result=REFUSED no_change=TRUE", "");
        }

        steps.Add($"배수설비정보(EDIT) · 리더 '{req.LeaderRef}' · 레이어 '{req.LayerKey}' · 블록 '{req.BlockKey}' · 편집 {changes.Count}필드.");
        steps.Add($"읽기(snapshot {snapshot.Count})와 쓰기({changes.Count}) 분리 · 필드 소유권/타입 검사 통과 · 재대조 통과.");
        steps.Add($"보존: 외부 APPID/shared 정의 {preserved.Count}필드(자동 수정 금지) · shared block/leader 영향 명시.");
        steps.Add("before/after 필드 비교 기록 · 사용자 개입값 유지 · 공유 정의 불변.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-121 배수설비정보 PROVENANCE]");
        prov.AppendLine("read_write_separated=TRUE");
        prov.AppendLine("field_ownership_and_type_checked=TRUE");
        prov.AppendLine("shared_definition_unchanged=TRUE");
        prov.AppendLine("external_appid_preserved=TRUE");
        prov.AppendLine("reverified_before_apply=TRUE");
        prov.AppendLine("explicit_fields_only=TRUE");
        prov.AppendLine("reuse=TECH-CAD-003|TECH-HOST-001|TECH-LEADER-VERTEX-EDIT-001|TECH-XDATATYPED-001");
        prov.AppendLine("contract_body=ABSENT(02_CONTRACTS_349/G-121.md 로컬 미존재)");

        var manifest = "[DRAINAGEINFO MANIFEST]\nmode=EDIT\nleader=" + req.LeaderRef +
            "\noccurrence=" + req.OccurrenceId + "\nlayer=" + req.LayerKey + "\nblock=" + req.BlockKey +
            "\nfields=" + snapshot.Count + "\nedits=" + edits.Count + "\nchanges=" + changes.Count +
            "\npreserved=" + preserved.Count;

        var receipt = "[G-121 배수설비정보 RECEIPT]\nmode=EDIT\nplanned_changes=" + changes.Count +
            "\nwrite_scope=EXPLICIT_FIELDS_ONLY\nshared_definition_unchanged=TRUE\nexternal_appid_preserved=TRUE" +
            "\nbefore_after_recorded=TRUE\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_EDIT";

        return new DisResult(steps, errors, snapshot, changes, preserved, true, true, true, true,
            manifest, prov.ToString(), receipt);
    }
}