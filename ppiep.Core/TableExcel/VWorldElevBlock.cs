using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum VwbAttrKind { TEXT, CONSTANT, FIELD }

public sealed record VwbAttribute(string Tag, string Value, VwbAttrKind Kind, bool Locked);
public sealed record VwbProviderValue(double? Elevation, string Datum, string Unit, string ProviderClaimed);

public sealed record VwbTagPlan(string Tag, string ExistingValue, double? RawValue, double? DerivedValue,
    string DisplayValue, string State, string Detail);
public sealed record VwbDiagnostic(string Kind, string Tag, string Detail);
public sealed record VwbResidual(string Kind, string Target, string Detail);
public sealed record VwbLoss(string Target, string Kind, string Detail);

public sealed record VwbRequest(
    string BlockId, string ExpectedRevision, string ActualRevision,
    double? AnchorX, double? AnchorY, double? AnchorZ,
    IReadOnlyList<VwbAttribute> Attributes, string? TargetTag,
    VwbProviderValue? Provider, string ExpectedDatum, string ExpectedProvider,
    int Decimals, bool EditConsented, double Epsilon);

public sealed record VwbResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, VwbTagPlan? Plan,
    IReadOnlyList<VwbDiagnostic> Diagnostics, IReadOnlyList<VwbResidual> Residuals,
    IReadOnlyList<VwbLoss> Losses, int AttributeCount, int DuplicateTagCount,
    bool TagDiagnosticsDone, bool RoundingDisplayOnly, bool RawDerivedPreserved,
    bool OtherTagsUnchanged, bool BlockPositionUnchanged, bool DatumDeferRule,
    bool RealProviderCallMade, string CommitState, string Manifest, string Provenance, string Receipt);

public static class VWorldElevBlockEngine
{
    public static VwbResult Run(VwbRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diags = new List<VwbDiagnostic>();
        var residuals = new List<VwbResidual>();
        var losses = new List<VwbLoss>();
        var attrs = req.Attributes ?? new List<VwbAttribute>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: block revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (req.AnchorX == null || req.AnchorY == null || req.AnchorZ == null)
            errors.Add("ANCHOR_UNRESOLVED: 블록 삽입 anchor 미확인.");
        if (attrs.Count == 0) errors.Add("UNSUPPORTED: 블록 속성 없음.");
        if (string.IsNullOrWhiteSpace(req.TargetTag)) errors.Add("TARGET_TAG_UNSPECIFIED: 갱신할 TAG 미지정.");
        if (req.Provider == null)
            errors.Add("NO_PROVIDER_RESPONSE: 공급자 응답 미주입 — 실호출하지 않음(값 날조 금지).");
        if (string.IsNullOrWhiteSpace(req.ExpectedDatum)) errors.Add("DATUM_UNRESOLVED: 기대 수직기준 미확인.");
        if (req.Decimals < 0 || req.Decimals > 12) errors.Add("DECIMALS_INVALID: 표시 소수 자릿수 범위 초과.");
        if (errors.Count > 0) return Refused(errors);

        var prov = req.Provider!;
        steps.Add($"vWorld표고블록 · '{req.BlockId}' rev {req.ActualRevision} · anchor ({req.AnchorX:G6},{req.AnchorY:G6},{req.AnchorZ:G6}) · 속성 {attrs.Count} · 대상 TAG '{req.TargetTag}' · provider(주장) {prov.ProviderClaimed} · 응답 datum {prov.Datum}/{prov.Unit} · 표시 자릿수 {req.Decimals}.");
        steps.Add("**블록 인스턴스·anchor 확인 후 필드/상수/중복/잠금 진단** — 갱신 가능한 TEXT TAG만 편집한다.");
        steps.Add("**raw/derived 보존 + 표시 반올림만** 적용하고, 다른 TAG·블록 위치는 건드리지 않는다.");

        if (!string.Equals(prov.ProviderClaimed, req.ExpectedProvider, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"PROVIDER_MISMATCH: 응답 '{prov.ProviderClaimed}' ≠ 기대 '{req.ExpectedProvider}' — 자동 대체 금지.");
            return Refused(errors);
        }

        var groups = attrs.Where(a2 => a2 != null).GroupBy(a2 => a2.Tag, StringComparer.Ordinal).ToList();
        int dupTags = groups.Count(g2 => g2.Count() > 1);
        foreach (var g2 in groups.Where(g2 => g2.Count() > 1))
            diags.Add(new VwbDiagnostic("TAG_DUPLICATE", g2.Key,
                $"동일 TAG {g2.Count()}건 — 모호성으로 갱신 보류(대상 특정 불가)"));

        var target = attrs.FirstOrDefault(a2 => a2 != null && a2.Tag == req.TargetTag);
        if (target == null)
        {
            diags.Add(new VwbDiagnostic("TAG_NOT_FOUND", req.TargetTag ?? "", "블록에 해당 TAG 없음"));
            residuals.Add(new VwbResidual("TAG_NOT_FOUND", req.TargetTag ?? "", "갱신 대상 없음 — 계획 없음"));
            losses.Add(new VwbLoss("BLOCK", "ATTRIBUTE_UNCHANGED", "속성·위치 불변"));
            return Finish(steps, errors, null, diags, residuals, losses, attrs.Count, dupTags, req,
                "NOT_APPLIED(plan only)", prov);
        }
        if (target.Kind == VwbAttrKind.CONSTANT)
            diags.Add(new VwbDiagnostic("TAG_CONSTANT", target.Tag, "상수 속성 — 편집 대상 아님"));
        if (target.Kind == VwbAttrKind.FIELD)
            diags.Add(new VwbDiagnostic("TAG_FIELD", target.Tag, "필드 속성 — 호스트가 평가, 직접 쓰기 금지"));
        if (target.Locked)
            diags.Add(new VwbDiagnostic("TAG_LOCKED", target.Tag, "잠금 속성 — 갱신 보류"));
        bool ambiguous = dupTags > 0 && groups.First(g2 => g2.Key == target.Tag).Count() > 1;

        bool datumOk = !string.IsNullOrWhiteSpace(prov.Datum)
            && string.Equals(prov.Datum, req.ExpectedDatum, StringComparison.OrdinalIgnoreCase);
        if (!datumOk)
            diags.Add(new VwbDiagnostic("DATUM_MISMATCH", target.Tag,
                $"응답 datum '{prov.Datum}' ≠ 기대 '{req.ExpectedDatum}' — 갱신 보류"));

        VwbTagPlan? plan = null;
        if (target.Kind != VwbAttrKind.TEXT || target.Locked || ambiguous || !datumOk || !prov.Elevation.HasValue)
        {
            string state = !prov.Elevation.HasValue ? "FAILED_VALUE_NULL"
                : !datumOk ? "DEFERRED_DATUM"
                : ambiguous ? "DEFERRED_AMBIGUOUS"
                : target.Locked ? "DEFERRED_LOCKED"
                : target.Kind == VwbAttrKind.CONSTANT ? "NOT_EDITABLE_CONSTANT"
                : "NOT_EDITABLE_FIELD";
            plan = new VwbTagPlan(target.Tag, target.Value,
                prov.Elevation.HasValue ? Math.Round(prov.Elevation.Value, 12) : null,
                null, target.Value, state,
                "기존 값 유지 — 위 사유로 갱신하지 않음");
            if (!prov.Elevation.HasValue)
                losses.Add(new VwbLoss("VALUE", "FAILED_NULL_PRESERVED", "공급자 값 없음 — 0 대체 없이 기존 값 유지"));
            if (!datumOk)
                losses.Add(new VwbLoss("VALUE", "DATUM_DEFER", "기준면 불일치로 영구 반영 보류"));
            if (ambiguous)
                losses.Add(new VwbLoss("VALUE", "AMBIGUOUS_TAG_DEFER", "중복 TAG로 대상 특정 불가"));
            if (target.Locked)
                losses.Add(new VwbLoss("VALUE", "LOCKED_DEFER", "잠금 속성 갱신 보류"));
        }
        else
        {
            double raw = prov.Elevation.Value;
            double derived = raw;
            string display = Math.Round(derived, req.Decimals).ToString(
                "F" + req.Decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            plan = new VwbTagPlan(target.Tag, target.Value, Math.Round(raw, 12), Math.Round(derived, 12),
                display, req.EditConsented ? "STORED_PLAN" : "DEFERRED_NO_CONSENT",
                req.EditConsented ? "TAG 갱신 계획(raw/derived 보존, 표시만 반올림)" : "동의 없음 — 계획만");
            if (!req.EditConsented)
                losses.Add(new VwbLoss("VALUE", "EDIT_NOT_CONSENTED", "편집 동의 없음 — 계획만 생성"));
        }

        residuals.Add(new VwbResidual("TAG_DIAGNOSTICS", "BLOCK",
            $"중복 TAG {dupTags} · 상수/필드/잠금 진단 {diags.Count}건"));
        residuals.Add(new VwbResidual("ROUNDING_DISPLAY_ONLY", "BLOCK",
            "표시 문자열만 지정 자릿수로 반올림 — raw/derived 수치는 그대로 보존"));
        residuals.Add(new VwbResidual("SCOPE_LIMIT", "BLOCK",
            "선택 TAG만 갱신 계획, 다른 TAG·블록 위치는 불변"));
        residuals.Add(new VwbResidual("REAL_CALL", "PROVIDER", "실제 공급자 호출 없음(응답 주입)"));

        steps.Add($"TAG '{target.Tag}' 상태 {plan?.State} · raw {plan?.RawValue?.ToString("G12", CultureInfo.InvariantCulture) ?? "NULL"} · display '{plan?.DisplayValue}' · 진단 {diags.Count}.");
        steps.Add("**TAG별 update plan만 생성** — 다른 속성/위치는 손대지 않는다.");

        return Finish(steps, errors, plan, diags, residuals, losses, attrs.Count, dupTags, req,
            plan?.State == "STORED_PLAN"
                ? "NOT_APPLIED(block attribute update plan; host write pending)"
                : "NOT_APPLIED(plan only)", prov);
    }

    private static VwbResult Finish(List<string> steps, List<string> errors, VwbTagPlan? plan,
        List<VwbDiagnostic> diags, List<VwbResidual> residuals, List<VwbLoss> losses,
        int attrCount, int dupTags, VwbRequest req, string commitState, VwbProviderValue prov)
    {
        losses.Add(new VwbLoss("PROVIDER", "NO_REAL_CALL", "실제 공급자 호출 없음 — 응답은 주입 인자"));
        losses.Add(new VwbLoss("BLOCK", "OTHER_TAGS_AND_POSITION_KEPT", "선택 TAG 외 다른 TAG·블록 위치 불변"));

        var provSb = new StringBuilder();
        provSb.AppendLine("[G-270 VWELEVBLOCK PROVENANCE]");
        provSb.AppendLine("tag_duplicate_constant_field_locked_diagnosed=TRUE");
        provSb.AppendLine("datum_mismatch_defers_update=TRUE");
        provSb.AppendLine("rounding_is_display_only=TRUE");
        provSb.AppendLine("raw_and_derived_preserved=TRUE");
        provSb.AppendLine("other_tags_and_block_position_unchanged=TRUE");
        provSb.AppendLine("real_provider_call_made=FALSE");
        provSb.AppendLine("write_scope=SELECTED_TAG_ONLY");
        provSb.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        provSb.AppendLine("reuse=TECH-VERTICAL-001|G06-T07|T-07|T-09|TER-T06");

        var manifest = "[VWELEVBLOCK MANIFEST]\nblock=" + req.BlockId + "@" + req.ActualRevision +
            "\nanchor=(" + req.AnchorX?.ToString("G9", CultureInfo.InvariantCulture) + "," +
            req.AnchorY?.ToString("G9", CultureInfo.InvariantCulture) + "," +
            req.AnchorZ?.ToString("G9", CultureInfo.InvariantCulture) + ")" +
            "\ntarget_tag=" + (req.TargetTag ?? "NONE") +
            "\nattributes=" + attrCount + "\nduplicate_tags=" + dupTags +
            "\nprovider_datum=" + prov.Datum + "\nexpected_datum=" + req.ExpectedDatum +
            "\nprovider_unit=" + prov.Unit + "\ndecimals=" + req.Decimals +
            "\nplan_state=" + (plan?.State ?? "NONE") +
            "\nraw=" + (plan?.RawValue?.ToString("G12", CultureInfo.InvariantCulture) ?? "NULL") +
            "\nderived=" + (plan?.DerivedValue?.ToString("G12", CultureInfo.InvariantCulture) ?? "NULL") +
            "\ndisplay=" + (plan?.DisplayValue ?? "NONE") +
            "\ndiagnostics=" + string.Join(";", diags.Select(d => d.Kind + ":" + d.Tag)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-270 VWELEVBLOCK RECEIPT]\nattributes=" + attrCount +
            "\nplan_state=" + (plan?.State ?? "NONE") +
            "\nraw=" + (plan?.RawValue?.ToString("G12", CultureInfo.InvariantCulture) ?? "NULL") +
            "\ndisplay=" + (plan?.DisplayValue ?? "NONE") +
            "\nblock_position_modified=FALSE\nother_tags_modified=FALSE" +
            "\nwrite_scope=SELECTED_TAG_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_ATTRIBUTE_AND_RESTORE_BY_RECEIPT";

        return new VwbResult(steps, errors, plan, diags, residuals, losses, attrCount, dupTags,
            true, true, true, true, true, true, false, commitState, manifest, provSb.ToString(), receipt);
    }

    private static VwbResult Refused(List<string> errors) =>
        new(new List<string>(), errors, null, new List<VwbDiagnostic>(), new List<VwbResidual>(),
            new List<VwbLoss>(), 0, 0, false, true, true, true, true, true, false,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}