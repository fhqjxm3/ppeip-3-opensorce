using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum OdlMode { Unset, DefineLayer, AssignLayer }
public enum OdlMatch { Unset, Exact, Substring, Prefix, Suffix }

public sealed record OdlRecord(string Id, string FieldValue, string SourceClassification, string Revision);
public sealed record OdlLayer(string Name, string CompareKey, string Color, bool AttributesPreserved);

public sealed record OdlRequest(
    IReadOnlyList<OdlRecord> Records,
    IReadOnlyList<OdlLayer> ExistingLayers,
    string Field, OdlMatch Match, string Token,
    OdlMode Mode, string ExpectedRevision, string ActualRevision);

public sealed record OdlLayerPlan(string DisplayName, string CompareKey, string SourceClassification, bool IsNew, string Outcome);
public sealed record OdlAssignment(string RecordId, string LayerName, string Outcome);

public sealed record OdlResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<OdlLayerPlan> LayerPlan,
    IReadOnlyList<OdlAssignment> Assignments,
    IReadOnlyList<string> Collisions,
    bool DefineAssignSeparate, bool ExistingAttributesPreserved,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class OdLayerEngine
{
    private const string Sep = "::";

    public static OdlResult Run(OdlRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (req.Mode == OdlMode.Unset) errors.Add("MODE_REQUIRED: DEFINE_LAYER/ASSIGN_LAYER 명시(정의/할당 분리·자동 채택 금지).");
        if (req.Match == OdlMatch.Unset) errors.Add("MATCH_REQUIRED: EXACT/SUBSTRING/PREFIX/SUFFIX 명시.");
        if (string.IsNullOrWhiteSpace(req.Field)) errors.Add("FIELD_REQUIRED: OD 필드 명시.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (req.Records.Count == 0) errors.Add("EMPTY_RECORDS: OD 레코드 부재 — 무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        foreach (var rec in req.Records)
        {
            if (rec.FieldValue.Contains("|") || rec.FieldValue.Contains(";"))
            {
                errors.Add($"MULTI_VALUE_AMBIGUOUS: record '{rec.Id}' 다중 값 '{rec.FieldValue}' — 임의 first 금지·정확 목록 보고.");
                return Refused(steps, errors, diag);
            }
        }

        var plan = new List<OdlLayerPlan>();
        var assignments = new List<OdlAssignment>();
        var collisions = new List<string>();
        var groupDisplay = new Dictionary<string, string>();
        var existingKeys = new HashSet<string>();
        foreach (var l in req.ExistingLayers) existingKeys.Add(l.CompareKey);

        foreach (var rec in req.Records)
        {
            string matched = MatchToken(rec.FieldValue, req.Match, req.Token);
            if (matched.Length == 0) { collisions.Add("NO_MATCH:" + rec.Id); assignments.Add(new OdlAssignment(rec.Id, "", "NO_MATCH")); continue; }
            string compareKey = Normalize(matched);
            string displayName = matched;
            string groupKey = compareKey + Sep + rec.SourceClassification;

            if (groupDisplay.TryGetValue(groupKey, out var existingDisplay))
            {
                if (existingDisplay != displayName)
                    collisions.Add("DISPLAY_NAME_CONFLICT:" + groupKey);
            }
            else
            {
                groupDisplay[groupKey] = displayName;
                bool isNew = !existingKeys.Contains(compareKey);
                string outcome = req.Mode == OdlMode.DefineLayer
                    ? (isNew ? "DEFINED" : "EXISTING_ATTR_PRESERVED")
                    : "ASSIGN_ONLY";
                plan.Add(new OdlLayerPlan(displayName, compareKey, rec.SourceClassification, isNew, outcome));
                foreach (var kv in groupDisplay)
                    if (kv.Key != groupKey && kv.Key.StartsWith(compareKey + Sep))
                        collisions.Add("SAME_STRING_DIFFERENT_SOURCE:" + compareKey);
            }
            string assignOutcome = req.Mode == OdlMode.AssignLayer ? "APPLIED" : "PLANNED_NOT_APPLIED";
            assignments.Add(new OdlAssignment(rec.Id, displayName, assignOutcome));
        }

        steps.Add($"모드 {req.Mode}: layer plan {plan.Count}개 · assignment {assignments.Count}개 · 정의/할당 분리(DEFINE는 정의만·ASSIGN은 소속만).");
        steps.Add($"비교키 정규화/표시 이름 원형 분리 · 동일 문자열 다른 원본 분류 미병합 · 기존 속성 보존 · 다중값 임의 first 금지.");

        diag.Add("HOST_OD_LAYER_API=UNRESOLVED: 실 호스트 Map 3D OD layer 정의/할당 API 미확정(계획 보고·실호출 검증 필요).");
        diag.Add("EVIDENCE=INHERITED_ONLY_NO_FACT_UPGRADE: 승계 명세·사실 업그레이드 없음.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-294 LAYER생성 PROVENANCE]");
        sb.AppendLine("mode=" + req.Mode + " field=" + req.Field + " match=" + req.Match + " layer_plan=" + plan.Count + " assignments=" + assignments.Count);
        sb.AppendLine("define_assign_separate=TRUE");
        sb.AppendLine("no_auto_merge_different_source=TRUE");
        sb.AppendLine("unicode_key_display_distinct=TRUE");
        sb.AppendLine("multi_value_no_arbitrary_first=TRUE");
        sb.AppendLine("existing_attributes_preserved=TRUE");
        sb.AppendLine("reuse=TECH-ODLAYER-001");
        sb.AppendLine("host_od_layer_api=UNRESOLVED evidence=INHERITED_ONLY");
        var receipt = "[G-294 LAYER생성 RECEIPT]\nmode=" + req.Mode + "\nlayer_plan=" + plan.Count + "\nassignments=" + assignments.Count + "\ndefine_assign_separate=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_DEFINE_ASSIGN";
        return new OdlResult(steps, errors, plan, assignments, collisions, true, true, diag, sb.ToString(), receipt);
    }

    private static string MatchToken(string value, OdlMatch match, string token)
    {
        switch (match)
        {
            case OdlMatch.Exact: return value;
            case OdlMatch.Substring: return value.Contains(token) ? token : "";
            case OdlMatch.Prefix: return value.StartsWith(token, StringComparison.Ordinal) ? token : "";
            case OdlMatch.Suffix: return value.EndsWith(token, StringComparison.Ordinal) ? token : "";
            default: return "";
        }
    }

    private static string Normalize(string s)
    {
        return s.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
    }

    private static OdlResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(레이어 정의/할당 미적용).");
        return new OdlResult(steps, errors, Array.Empty<OdlLayerPlan>(), Array.Empty<OdlAssignment>(), Array.Empty<string>(), true, true, diag, "", "result=REFUSED no_change=TRUE");
    }
}