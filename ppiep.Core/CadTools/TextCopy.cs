using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum TcMode { Unset, ContentLiteral, FieldExpression, DisplaySnapshot }
public enum TcLossPolicy { Unset, AcceptLoss, Reject }

public sealed record TcText(
    string Id,
    string Revision,
    string RawContent,
    string DisplayContent,
    bool HasField,
    string FieldExpression,
    int FormatRunCount);

public sealed record TcRequest(
    string SourceRevision,
    TcText? Source,
    IReadOnlyList<TcText> Targets,
    TcMode Mode,
    TcLossPolicy LossPolicy);

public sealed record TcChange(string TargetId, string OldContent, string NewContent, string Mode, IReadOnlyList<string> Losses);

public sealed record TcResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<TcChange> Changes,
    IReadOnlyList<string> LossLedger,
    IReadOnlyList<string> Skips,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class TextCopyEngine
{
    public static TcResult Run(TcRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var losses = new List<string>();
        var skips = new List<string>();
        var diag = new List<string>();

        if (req.Source == null) errors.Add("SOURCE_REQUIRED: 원본 TEXT 스냅샷 필수.");
        if (req.Targets == null || req.Targets.Count == 0) errors.Add("TARGET_REQUIRED: 대상 TEXT 목록 필수.");
        if (req.Mode == TcMode.Unset) errors.Add("MODE_REQUIRED: CONTENT_LITERAL/FIELD_EXPRESSION/DISPLAY_SNAPSHOT 명시.");
        if (req.Source != null && req.Source.Revision != req.SourceRevision) errors.Add("STALE_REVISION: 원본 revision 불일치 — 동결 필수.");
        if (errors.Count > 0) return Refused(steps, errors, losses, skips, diag);

        var src = req.Source!;
        var seen = new HashSet<string>();
        var changes = new List<TcChange>();
        foreach (var t in req.Targets!)
        {
            if (!seen.Add(t.Id)) { skips.Add($"{t.Id}: DUPLICATE_ID — 중복 대상 제거(최초 1건만)."); continue; }
            if (t.Id == src.Id) { skips.Add($"{t.Id}: SOURCE_EQUALS_TARGET — 무변경."); continue; }
            if (t.Revision != req.SourceRevision) { errors.Add($"{t.Id}: STALE_REVISION — 대상 revision 불일치."); continue; }

            var targetLosses = new List<string>();
            string newContent;
            if (req.Mode == TcMode.ContentLiteral)
            {
                newContent = src.RawContent;
                if (t.HasField) targetLosses.Add("FIELD_LOST: 대상 필드 expression 소실(리터럴 대체).");
                if (t.FormatRunCount > 0) targetLosses.Add($"FORMAT_RUNS_LOST: 서식 run {t.FormatRunCount}건 소실.");
                if (targetLosses.Count > 0)
                {
                    foreach (var l in targetLosses) losses.Add($"{t.Id}: {l}");
                    if (req.LossPolicy == TcLossPolicy.Unset) { errors.Add($"{t.Id}: LOSS_POLICY_REQUIRED — 손실 존재·AcceptLoss/Reject 명시 필수."); continue; }
                    if (req.LossPolicy == TcLossPolicy.Reject) { skips.Add($"{t.Id}: LOSS_REJECTED — 정책 거절·무변경."); continue; }
                    diag.Add($"{t.Id}: LOSS_ACCEPTED — 손실 기록 후 진행(명시 동의).");
                }
            }
            else if (req.Mode == TcMode.FieldExpression)
            {
                if (!src.HasField) { errors.Add($"{t.Id}: SOURCE_FIELD_MISSING — 원본에 필드식 없음(명시 모드 전제 불충족)."); continue; }
                newContent = src.FieldExpression;
                diag.Add($"{t.Id}: FIELD_EXPRESSION_COPY — 필드식 명시 복사(라이브 필드).");
            }
            else
            {
                newContent = src.DisplayContent;
                diag.Add($"{t.Id}: DISPLAY_SNAPSHOT_COPY — 표시 문자열 스냅샷(라이브 필드 아님·시점 고정).");
                if (t.HasField) losses.Add($"{t.Id}: FIELD_REPLACED_BY_SNAPSHOT — 대상 필드가 스냅샷 리터럴로 대체(명시).");
            }

            if (newContent == t.RawContent) { skips.Add($"{t.Id}: ALREADY_EQUAL — 무변경."); continue; }
            changes.Add(new TcChange(t.Id, t.RawContent, newContent, req.Mode.ToString(), targetLosses));
        }

        steps.Add($"문자열 변경 계획 {changes.Count}건 · 손실 원장 {losses.Count}건 · 건너뜀 {skips.Count}건 · 진단 {diag.Count}건");
        var sb = new StringBuilder();
        sb.AppendLine("[G-210 TextCopy PROVENANCE]");
        sb.AppendLine($"mode={req.Mode} loss_policy={req.LossPolicy} source={src.Id} targets={req.Targets.Count} changes={changes.Count}");
        sb.AppendLine("candidates_separated_literal_field_display=TRUE");
        sb.AppendLine("default_literal_only=TRUE");
        sb.AppendLine("field_display_copy_explicit=TRUE");
        sb.AppendLine("loss_ledger_and_policy_required=TRUE");
        sb.AppendLine("duplicate_target_ids_removed=TRUE");
        sb.AppendLine("source_equals_target_no_change=TRUE");
        sb.AppendLine("revision_frozen=TRUE");
        sb.AppendLine("target_string_span_only=TRUE");
        sb.AppendLine("target_geometry_style_preserved=TRUE");
        sb.AppendLine("source_unchanged=TRUE");
        var receipt = $"[G-210 TextCopy RECEIPT]\nchanges={changes.Count}\nlosses={losses.Count}\nsource_unchanged=TRUE\ngeometry_style_changes=0\nundo=SINGLE\ncommit_gate=MODE_LOSS_CONSENT_THEN_APPLY";
        return new TcResult(steps, errors, changes, losses, skips, diag, sb.ToString(), receipt);
    }

    private static TcResult Refused(List<string> steps, List<string> errors, List<string> losses, List<string> skips, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경·원본 불변.");
        return new TcResult(steps, errors, Array.Empty<TcChange>(), losses, skips, diag, "", "result=REFUSED no_change=TRUE source_unchanged=TRUE");
    }
}