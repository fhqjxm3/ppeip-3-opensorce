using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum OxdMode { PLAN, EDIT }
public enum OxdFieldType { TEXT, REAL, INTEGER }
public enum OxdValueKind { MISSING, ZERO_NUMERIC, STRING_ID, NUMERIC, TEXT, DIRECTION_UNKNOWN }

public sealed record OxdFieldMap(string SourceField, string XDataField, OxdFieldType Type, bool Required);
public sealed record OxdOdRecord(string RecordId, IReadOnlyDictionary<string, string?> Values);
public sealed record OxdWriteEntry(string XDataField, OxdFieldType Type, string RawValue, OxdValueKind Kind,
    string PlannedValue, bool NormalizeDeferred, string Detail);
public sealed record OxdLoss(string Target, string Kind, string Detail);

public sealed record OxdRequest(
    OxdMode Mode, IReadOnlyList<OxdOdRecord> Records, IReadOnlyList<OxdFieldMap> Mapping,
    bool MappingExplicit, string SourceUnits, string SourceDatum, string TargetUnits, string TargetDatum,
    bool UnitsExplicit, string AppId, bool AppIdExplicit,
    bool DirectionResolved, string DirectionValue,
    bool ReadbackPerformed, bool ReadbackMatched, bool EditConsented);

public sealed record OxdResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<OxdWriteEntry> Writes,
    IReadOnlyList<OxdLoss> Losses, int MissingCount, int ZeroCount, int StringIdCount,
    bool NormalizeDeferred, bool SourceOdPreserved, bool AppIdScopeOnly, bool ReadbackVerified,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class OdPipeMapXDataEngine
{
    public const int RequiredFieldCount = 12;

    public static OxdResult Run(OxdRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var writes = new List<OxdWriteEntry>();
        var losses = new List<OxdLoss>();
        var records = req.Records ?? new List<OxdOdRecord>();
        var map = req.Mapping ?? new List<OxdFieldMap>();

        if (records.Count == 0) errors.Add("UNSUPPORTED: OD 레코드 없음.");
        if (records.Count > 1)
            errors.Add("MULTI_RECORD_MERGE_FORBIDDEN: 다중 레코드 임의 병합 금지 — 레코드별로 분리 요청해야 함.");
        if (!req.MappingExplicit) errors.Add("UNSUPPORTED: 12필드 매핑 미명시.");
        else
        {
            if (map.Count != RequiredFieldCount)
                errors.Add($"FIELD_MAPPING_INCOMPLETE: 매핑 {map.Count}개 ≠ 필수 {RequiredFieldCount}개.");
            var dupXd = map.GroupBy(m => m.XDataField ?? "", StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            if (dupXd.Count > 0) errors.Add($"FIELD_MAPPING_DUPLICATE: XData 필드 중복 [{string.Join(",", dupXd)}].");
            var dupSrc = map.GroupBy(m => m.SourceField ?? "", StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            if (dupSrc.Count > 0) errors.Add($"FIELD_MAPPING_DUPLICATE: 원본 필드 중복 [{string.Join(",", dupSrc)}].");
        }
        if (!req.AppIdExplicit || string.IsNullOrWhiteSpace(req.AppId))
            errors.Add("UNSUPPORTED: 지정 APPID 미명시 — 임의 APPID 쓰기 금지.");
        if (req.Mode == OxdMode.EDIT && !req.EditConsented)
            errors.Add("EDIT_CONSENT_REQUIRED: XData 입력은 명시 동의 필요.");
        if (req.Mode == OxdMode.EDIT && !req.ReadbackPerformed)
            errors.Add("UNSUPPORTED: 재조회(readback) 없이 XData 기록 완료 보고 금지.");

        if (errors.Count > 0) return Refused(steps, errors, losses);

        bool unitsKnown = req.UnitsExplicit && !string.IsNullOrWhiteSpace(req.SourceUnits) &&
                          !string.IsNullOrWhiteSpace(req.SourceDatum) &&
                          !string.IsNullOrWhiteSpace(req.TargetUnits) && !string.IsNullOrWhiteSpace(req.TargetDatum);
        bool normalizeDeferred = !unitsKnown || !req.DirectionResolved;
        if (!unitsKnown)
            losses.Add(new OxdLoss("UNITS", "NORMALIZE_DEFERRED", "단위/datum 미확정 — 정규화 보류(원값 보존)"));
        if (!req.DirectionResolved)
            losses.Add(new OxdLoss("DIRECTION", "DIRECTION_UNKNOWN", $"방향 미확정('{req.DirectionValue}') — 정규화 보류"));

        int missing = 0, zero = 0, stringId = 0;
        var rec = records[0];
        var values = rec.Values ?? new Dictionary<string, string?>();

        foreach (var m in map)
        {
            string src = m.SourceField ?? "";
            values.TryGetValue(src, out var raw);
            OxdValueKind kind;
            string planned;

            if (!values.ContainsKey(src) || raw == null || raw.Length == 0)
            {
                kind = OxdValueKind.MISSING;
                planned = "";
                missing++;
            }
            else if (m.Type != OxdFieldType.TEXT && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) && num == 0)
            {
                kind = OxdValueKind.ZERO_NUMERIC;
                planned = "0";
                zero++;
            }
            else if (m.Type == OxdFieldType.TEXT && raw.Length > 0 && raw.All(char.IsDigit) && raw.Length > 1 && raw[0] == '0')
            {
                kind = OxdValueKind.STRING_ID;
                planned = raw;
                stringId++;
            }
            else if (src.IndexOf("DIR", StringComparison.OrdinalIgnoreCase) >= 0 && !req.DirectionResolved)
            {
                kind = OxdValueKind.DIRECTION_UNKNOWN;
                planned = raw;
            }
            else if (m.Type == OxdFieldType.TEXT) { kind = OxdValueKind.TEXT; planned = raw; }
            else { kind = OxdValueKind.NUMERIC; planned = raw; }

            writes.Add(new OxdWriteEntry(m.XDataField ?? "", m.Type, raw ?? "", kind, planned,
                normalizeDeferred,
                kind == OxdValueKind.MISSING ? "결측 — 0으로 대체하지 않음"
                : kind == OxdValueKind.ZERO_NUMERIC ? "숫자 0 — 결측과 구분"
                : kind == OxdValueKind.STRING_ID ? "문자열 ID 원형 보존(선행 0 유지)"
                : kind == OxdValueKind.DIRECTION_UNKNOWN ? "방향 미확정 — 방향 의존 변환 보류"
                : "그대로 기록"));
        }

        bool readbackOk = req.Mode == OxdMode.PLAN || (req.ReadbackPerformed && req.ReadbackMatched);
        if (req.Mode == OxdMode.EDIT && req.ReadbackPerformed && !req.ReadbackMatched)
            losses.Add(new OxdLoss("READBACK", "READBACK_MISMATCH", "재조회 값 불일치 — 성공 단정 금지"));

        steps.Add($"관제원Xdata입력({req.Mode}) · OD 레코드 '{rec.RecordId}' · 매핑 {map.Count}/{RequiredFieldCount} · APPID {req.AppId}.");
        steps.Add("ODPIPEMAP → TECH-XDATATYPED-001 연계로 **지정 APPID/필드만** write plan 작성.");
        steps.Add("**결측/숫자 0/문자열 ID를 분리** — 결측은 0 대체 금지, 선행 0 ID는 원형 보존.");
        steps.Add($"단위/datum {(unitsKnown ? "확정" : "미확정")} · 방향 {(req.DirectionResolved ? "확정" : "미확정")} → **정규화 {(normalizeDeferred ? "보류" : "적용")}**.");
        steps.Add("원시 OD와 다중 레코드는 보존/분리(병합 금지) · EDIT는 **재조회 결과**로만 성공 판정.");
        steps.Add($"write 항목 {writes.Count}건(결측 {missing}/0 {zero}/문자열ID {stringId}) · 손실 {losses.Count}건.");

        string commitState = req.Mode == OxdMode.PLAN ? "NOT_APPLIED(plan only)"
            : !readbackOk ? "PARTIAL_READBACK"
            : "APPLIED_AND_READBACK_VERIFIED";

        var prov = new StringBuilder();
        prov.AppendLine("[G-300 관제원Xdata입력 PROVENANCE]");
        prov.AppendLine("missing_zero_and_string_id_separated=TRUE");
        prov.AppendLine("normalize_deferred_when_units_or_direction_unknown=TRUE");
        prov.AppendLine("specified_appid_and_fields_only=TRUE");
        prov.AppendLine("source_od_preserved=TRUE");
        prov.AppendLine("multi_record_merge_forbidden=TRUE");
        prov.AppendLine("actual_total_ok_t_not_applied_readback_check=TRUE");
        prov.AppendLine("write_scope=SPECIFIED_APPID_XDATA_FIELDS_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-ODPIPEMAP-001|TECH-XDATATYPED-001|G06-T07|T-01");

        var manifest = "[ODPIPEMAPXDATA MANIFEST]\nmode=" + req.Mode +
            "\nrecord=" + (rec.RecordId ?? "") + "\nappid=" + req.AppId +
            "\nunits=" + req.SourceUnits + "/" + req.SourceDatum + "->" + req.TargetUnits + "/" + req.TargetDatum +
            "\nunits_known=" + unitsKnown + "\ndirection_resolved=" + req.DirectionResolved +
            "\nnormalize_deferred=" + normalizeDeferred +
            "\nmapping=" + string.Join(";", map.Select(m => m.SourceField + "->" + m.XDataField + ":" + m.Type)) +
            "\nwrites=" + string.Join(";", writes.Select(w => w.XDataField + "=" + w.PlannedValue + "[" + w.Kind + "]")) +
            "\nlosses=" + string.Join(";", losses.Select(l => l.Target + ":" + l.Kind)) +
            "\nreadback=" + (req.Mode == OxdMode.PLAN ? "N/A" : req.ReadbackMatched.ToString()) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-300 관제원Xdata입력 RECEIPT]\nwrites=" + writes.Count +
            "\nmissing=" + missing + "\nzero=" + zero + "\nstring_id=" + stringId +
            "\nnormalize_deferred=" + normalizeDeferred +
            "\nsource_od_modified=FALSE" +
            "\nreadback_verified=" + readbackOk +
            "\nwrite_scope=SPECIFIED_APPID_XDATA_FIELDS_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_RESTORE_PREVIOUS_XDATA_BY_RECEIPT";

        return new OxdResult(steps, errors, writes, losses, missing, zero, stringId,
            normalizeDeferred, true, true, readbackOk, commitState, manifest, prov.ToString(), receipt);
    }

    private static OxdResult Refused(List<string> steps, List<string> errors, List<OxdLoss> losses) =>
        new(steps, errors, new List<OxdWriteEntry>(), losses, 0, 0, 0, true, true, true, false,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}