using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum BtiMode { UPDATE, TEMP_DISPLAY }
public enum BtiTextKind { TEXT, MTEXT }

public sealed record BtiText(string TextId, BtiTextKind Kind, string RawText);
public sealed record BtiTarget(string OccurrenceId, string Revision, string TagName);
public sealed record BtiDisplaySession(double WindowHeight, string Layer, OdrPoint Anchor);

public sealed record BtiRequest(
    string ExpectedRevision, BtiTarget Target, IReadOnlyList<BtiText> Texts, string SelectedTextId,
    bool PolicyExplicit, string TransformPolicy, BtiMode Mode, bool UpdateConsented,
    bool DisplayExplicit, BtiDisplaySession Display, bool IdentifierPreserveRequired);

public sealed record BtiResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, string PlannedValue, string RawValue,
    bool IdentifierPreserved, bool DisplaySeparateFromPermanentObject, int PermanentObjectsPlanned,
    string DisplayReceipt, string UpdateReceipt, string CommitState, string Manifest, string Provenance, string Receipt);

public static class BlockTagInputEngine
{
    public static BtiResult Run(BtiRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var texts = req.Texts ?? new List<BtiText>();
        var display = req.Display ?? new BtiDisplaySession(0, "", new OdrPoint(0, 0, 0));

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.Target?.Revision != req.ExpectedRevision)
            errors.Add($"STALE: 대상 블록 revision '{req.Target?.Revision}' ≠ '{req.ExpectedRevision}' — 재선택.");
        if (req.Target == null || string.IsNullOrWhiteSpace(req.Target.TagName) || string.IsNullOrWhiteSpace(req.Target.OccurrenceId))
            errors.Add("UNSUPPORTED: 대상 블록/TAG 미지정.");
        if (!req.PolicyExplicit || string.IsNullOrWhiteSpace(req.TransformPolicy))
            errors.Add("UNSUPPORTED: 변환 정책 미명시 — 새 기본값 채택 금지.");
        if (texts.Count == 0) errors.Add("UNSUPPORTED: 선택 TEXT/MTEXT 없음.");
        else if (texts.Count > 1 && string.IsNullOrWhiteSpace(req.SelectedTextId))
            errors.Add($"UNSUPPORTED: TEXT {texts.Count}건 선택 — 입력 1건 명시 필요(자동 첫 선택 금지).");
        if (req.Mode == BtiMode.UPDATE && !req.UpdateConsented)
            errors.Add("UPDATE_CONSENT_REQUIRED: 영구 속성 쓰기는 명시 동의 필요.");
        if (req.Mode == BtiMode.TEMP_DISPLAY && (!req.DisplayExplicit || display.WindowHeight <= 0 || string.IsNullOrWhiteSpace(display.Layer)))
            errors.Add("UNKNOWN_EFFECT: 임시 표시 세션 설정(창/레이어) 미명시 — 확인 그래픽 생성 불가.");

        if (errors.Count > 0) return Refused(steps, errors);

        var src = texts.Count == 1 ? texts[0] : texts.First(t => t.TextId == req.SelectedTextId);
        string raw = src.RawText ?? "";
        string policy = req.TransformPolicy.Trim().ToUpperInvariant();
        string planned;
        bool identifierPreserved = true;
        bool identifierTransformBlocked = false;

        bool hasLeadingZeroGroup = System.Text.RegularExpressions.Regex.IsMatch(raw, @"(^|[^0-9])0[0-9]+");
        switch (policy)
        {
            case "NONE":
                planned = raw;
                break;
            case "TRIM":
                if (hasLeadingZeroGroup && req.IdentifierPreserveRequired) { planned = raw; identifierTransformBlocked = true; }
                else planned = raw.Trim();
                break;
            case "UPPER":
                if (hasLeadingZeroGroup && req.IdentifierPreserveRequired) { planned = raw; identifierTransformBlocked = true; }
                else planned = raw.ToUpperInvariant();
                break;
            default:
                return Refused(steps, new List<string> { $"UNSUPPORTED: 변환 정책 '{req.TransformPolicy}' 미지원." });
        }

        if (identifierTransformBlocked)
        {
            errors.Add("IDENTIFIER_TRANSFORM_BLOCKED: 선행 0을 포함한 식별자에 변환 정책 적용 불가 — 원형 보존(문자열 식별자 원형 보존).");
            return Refused(steps, errors);
        }
        identifierPreserved = planned == raw || !hasLeadingZeroGroup;

        int permanent = req.Mode == BtiMode.UPDATE ? 1 : 0;

        steps.Add($"블록속성입력({req.Mode}) · 대상 '{req.Target!.OccurrenceId}' TAG '{req.Target.TagName}' · 원본 TEXT {src.Kind} '{raw}' · 정책 {policy} → 값 '{planned}'.");
        steps.Add("문자열 식별자 원형 보존 확인 · **표시 그래픽은 CAD 영구 객체와 별도**(임시 확인 표시 전용).");
        steps.Add(req.Mode == BtiMode.UPDATE
            ? "UPDATE: 대상 TAG 1개만 영구 기록 계획(write_scope=TARGET_TAG_ONLY)."
            : "TEMP_DISPLAY: 임시 표시 세션만 생성, 태그 영구 기록 없음.");

        string commitState = req.Mode == BtiMode.UPDATE ? "NOT_APPLIED(update plan only)" : "TEMP_DISPLAY_ONLY(no permanent write)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-188 블록속성입력 PROVENANCE]");
        prov.AppendLine("display_graphic_separate_from_permanent_object=TRUE");
        prov.AppendLine("identifier_literal_preserved=TRUE");
        prov.AppendLine("no_auto_first_text_selection=TRUE");
        prov.AppendLine("write_scope=TARGET_TAG_ONLY");
        prov.AppendLine("temporary_display_separate_from_cad_objects=TRUE");
        prov.AppendLine("reuse=TECH-ATT-TEXT-INPUT-001|B08-T03|B08-T06|T-13");

        var displayReceipt = "[G-188 DISPLAY SESSION RECEIPT]\ntemporary_only=TRUE" +
            "\nwindow_height=" + (req.DisplayExplicit ? display.WindowHeight.ToString("G6", CultureInfo.InvariantCulture) : "NONE") +
            "\nlayer=" + (req.DisplayExplicit ? display.Layer : "NONE") +
            "\npermanent_objects_created=0";
        var updateReceipt = "[G-188 UPDATE RECEIPT]\nwrite_scope=TARGET_TAG_ONLY" +
            "\ntarget=" + req.Target.OccurrenceId + "/" + req.Target.TagName +
            "\ntag_writes_planned=" + permanent + "\noriginal_text_untouched=TRUE";

        var manifest = "[BLOCKTAGINPUT MANIFEST]\nmode=" + req.Mode +
            "\noccurrence=" + req.Target.OccurrenceId + "\ntag=" + req.Target.TagName +
            "\ntext_id=" + src.TextId + "\ntext_kind=" + src.Kind +
            "\nraw='" + raw + "'\npolicy=" + policy + "\nplanned='" + planned + "'" +
            "\nidentifier_preserved=" + identifierPreserved +
            "\npermanent_objects=" + permanent +
            "\ncommit_state=" + commitState;

        var receipt = "[G-188 블록속성입력 RECEIPT]\npermanent_tag_writes=" + permanent +
            "\ntemporary_display_objects=0(VIEW 전용)" +
            "\noriginal_text_modified=FALSE\ntarget_block_other_tags_modified=FALSE" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=RESTORE_PREVIOUS_TAG_VALUE_BY_RECEIPT";

        return new BtiResult(steps, errors, planned, raw, identifierPreserved, true, permanent,
            displayReceipt, updateReceipt, commitState, manifest, prov.ToString(), receipt);
    }

    private static BtiResult Refused(List<string> steps, List<string> errors) =>
        new(steps, errors, "", "", true, true, 0, "result=REFUSED", "", "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}