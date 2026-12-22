using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum AvValueSource { Unset, AttdefDefault, AttribCurrent, FieldEvaluated }
public enum AvStatePolicy { Unset, Skip, Include }

public sealed record AvItem(
    string Id, string Kind, string Tag,
    string DefaultValue, string CurrentValue,
    bool HasField, string FieldDisplayValue,
    bool IsConstant, bool IsInvisible, bool IsEmpty,
    double LocalX, double LocalY,
    string OccurrencePath);

public sealed record AvTransform(double Tx, double Ty, double RotationDeg, double Scale);

public sealed record AvRequest(
    string Revision,
    IReadOnlyList<AvItem> Items,
    AvValueSource ValueSource,
    AvStatePolicy InvisiblePolicy,
    AvStatePolicy EmptyPolicy,
    AvTransform Transform);

public sealed record AvTextCandidate(string SourceId, string Kind, string Tag, string Value, string ValueBasis, double WorldX, double WorldY, string State);

public sealed record AvResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<AvTextCandidate> Candidates,
    IReadOnlyList<string> Correspondence,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class Attribute2TextEngine
{
    public static AvResult Run(AvRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: revision 동결 필수.");
        if (req.ValueSource == AvValueSource.Unset) errors.Add("VALUE_SOURCE_REQUIRED: ATTDEF_DEFAULT/ATTRIB_CURRENT/FIELD_EVALUATED 3출처 명시 분리.");
        if (req.InvisiblePolicy == AvStatePolicy.Unset) errors.Add("INVISIBLE_POLICY_REQUIRED: SKIP/INCLUDE 명시(빈값과 별도 상태).");
        if (req.EmptyPolicy == AvStatePolicy.Unset) errors.Add("EMPTY_POLICY_REQUIRED: SKIP/INCLUDE 명시(invisible과 별도 상태).");
        if (req.Items == null || req.Items.Count == 0) errors.Add("ITEM_REQUIRED: 선택 속성 스냅샷 필수.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        var candidates = new List<AvTextCandidate>();
        var corr = new List<string>();
        double rad = req.Transform.RotationDeg * Math.PI / 180.0;
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        foreach (var it in req.Items!)
        {
            string value; string basis;
            if (req.ValueSource == AvValueSource.AttdefDefault)
            {
                if (it.Kind != "ATTDEF") { errors.Add($"{it.Id}: VALUE_SOURCE_KIND_MISMATCH — ATTDEF_DEFAULT는 정의만."); continue; }
                value = it.DefaultValue; basis = "ATTDEF_DEFAULT";
            }
            else if (req.ValueSource == AvValueSource.AttribCurrent)
            {
                if (it.Kind != "ATTRIB") { errors.Add($"{it.Id}: VALUE_SOURCE_KIND_MISMATCH — ATTRIB_CURRENT는 occurrence만."); continue; }
                value = it.CurrentValue; basis = "ATTRIB_CURRENT";
            }
            else
            {
                if (!it.HasField || string.IsNullOrEmpty(it.FieldDisplayValue))
                {
                    errors.Add($"{it.Id}: FIELD_EVAL_UNAVAILABLE — 필드 평가값 미확보(추정 금지·평가 API UNRESOLVED).");
                    continue;
                }
                value = it.FieldDisplayValue; basis = "FIELD_EVALUATED";
            }

            if (it.IsConstant && string.IsNullOrWhiteSpace(it.OccurrencePath))
            {
                errors.Add($"{it.Id}: CONSTANT_PATH_REQUIRED — 상수 정의는 occurrence 배치 경로 명시 필수.");
                continue;
            }

            string state = it.IsInvisible ? "INVISIBLE" : (it.IsEmpty || value == "" ? "EMPTY" : "NORMAL");
            if (it.IsInvisible && req.InvisiblePolicy == AvStatePolicy.Skip)
            {
                diag.Add($"{it.Id}: INVISIBLE_SKIPPED — 보이지 않는 값 별도 상태(빈값과 구분).");
                continue;
            }
            if ((it.IsEmpty || value == "") && req.EmptyPolicy == AvStatePolicy.Skip)
            {
                diag.Add($"{it.Id}: EMPTY_SKIPPED — 빈값 별도 상태(invisible과 구분).");
                continue;
            }

            double wx = req.Transform.Tx + (it.LocalX * cos - it.LocalY * sin) * req.Transform.Scale;
            double wy = req.Transform.Ty + (it.LocalX * sin + it.LocalY * cos) * req.Transform.Scale;
            candidates.Add(new AvTextCandidate(it.Id, it.Kind, it.Tag, value, basis, wx, wy, state));
            corr.Add($"{it.Id}({it.Kind}/{basis}) → TEXT@({wx:0.###},{wy:0.###}) state={state}");
            steps.Add($"{it.Id}: TEXT 후보 '{value}' ({basis} · {state} · world 1회 변환)");
        }
        if (errors.Count > 0) return Refused(steps, errors, diag);
        diag.Add("FIELD_EVAL_API_MULTILINE_ZRX=UNRESOLVED: 필드 평가 API/다중행 표시/ZRX 호스트 미검증(한계).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-214 Attribute2Text PROVENANCE]");
        sb.AppendLine($"value_source={req.ValueSource} invisible={req.InvisiblePolicy} empty={req.EmptyPolicy} candidates={candidates.Count}");
        sb.AppendLine("default_current_field_separated=TRUE");
        sb.AppendLine("constant_definition_path_required=TRUE");
        sb.AppendLine("invisible_vs_empty_distinct=TRUE");
        sb.AppendLine("local_to_world_once=TRUE");
        sb.AppendLine("original_definition_occurrence_kept=TRUE");
        sb.AppendLine("source_result_correspondence=TRUE");
        sb.AppendLine("field_eval_api_multiline_zrx=UNRESOLVED");
        var receipt = $"[G-214 Attribute2Text RECEIPT]\ncandidates={candidates.Count}\nsource={req.ValueSource}\noriginals_kept=TRUE\nundo=SINGLE\ncommit_gate=SOURCE_STATE_CONSENT_THEN_CREATE";
        return new AvResult(steps, errors, candidates, corr, diag, sb.ToString(), receipt);
    }

    private static AvResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(원본 유지).");
        return new AvResult(steps, errors, Array.Empty<AvTextCandidate>(), Array.Empty<string>(), diag, "", "result=REFUSED originals_kept=TRUE");
    }
}