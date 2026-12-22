using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum TnFramePolicy { Unset, None, WithFrame }
public enum TnDuplicatePolicy { Unset, Allow, Skip }
public enum TnCommitStatus { Committed, Skipped, Failed, Unknown }

public sealed record TnPoint(int Order, double X, double Y, bool BoundsResolved, TnCommitStatus Status);

public sealed record TnRequest(
    string Revision,
    string Prefix,
    long Start,
    long Step,
    int Width,
    int MaxDigits,
    IReadOnlyList<TnPoint> Points,
    TnFramePolicy FramePolicy,
    TnDuplicatePolicy DuplicatePolicy);

public sealed record TnPair(int Order, long Number, string Text, double X, double Y, bool HasFrame, string Outcome);

public sealed record TnResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<TnPair> Pairs,
    IReadOnlyList<string> Diagnostics,
    long NextN,
    string Provenance,
    string Receipt);

public static class TextNumberingEngine
{
    public static TnResult Run(TnRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: revision 동결 필수.");
        if (req.FramePolicy == TnFramePolicy.Unset) errors.Add("FRAME_POLICY_REQUIRED: NONE/WITH_FRAME 명시.");
        if (req.DuplicatePolicy == TnDuplicatePolicy.Unset) errors.Add("DUPLICATE_POLICY_REQUIRED: ALLOW/SKIP 명시(강제 재사용 금지).");
        if (req.Width < 0) errors.Add("WIDTH_INVALID: padding 폭 0 이상.");
        if (req.MaxDigits <= 0) errors.Add("MAX_DIGITS_REQUIRED: 최대 자릿수 양수 명시.");
        if (req.Points == null || req.Points.Count == 0) errors.Add("POINTS_REQUIRED: 선택점 순서 스냅샷 필수.");
        if (errors.Count > 0) return Refused(steps, errors, diag, 0);

        var ordered = req.Points!.OrderBy(p => p.Order).ToList();
        if (ordered.Select(p => p.Order).Distinct().Count() != ordered.Count)
            errors.Add("ORDER_DUPLICATE: 선택점 순서 중복 — 순서 고정 필수.");
        if (errors.Count > 0) return Refused(steps, errors, diag, 0);

        var pairs = new List<TnPair>();
        var used = new HashSet<long>();
        long n = 0;
        foreach (var p in ordered)
        {
            if (p.Status == TnCommitStatus.Skipped)
            {
                pairs.Add(new TnPair(p.Order, -1, "", p.X, p.Y, false, "SKIPPED_NO_CONSUME"));
                diag.Add($"order {p.Order}: SKIPPED — 번호 미소모(건너뜀 정책 별도).");
                continue;
            }
            if (p.Status == TnCommitStatus.Failed)
            {
                pairs.Add(new TnPair(p.Order, -1, "", p.X, p.Y, false, "FAILED_PAIR_ROLLBACK"));
                diag.Add($"order {p.Order}: FAILED — 해당 쌍 롤백·번호 미소모.");
                continue;
            }
            if (p.Status == TnCommitStatus.Unknown)
            {
                pairs.Add(new TnPair(p.Order, -1, "", p.X, p.Y, false, "UNKNOWN_NOT_SUCCESS"));
                diag.Add($"order {p.Order}: UNKNOWN — 성공 아님·기존 receipt 보존·미소모.");
                continue;
            }
            long number = req.Start + req.Step * n;
            string digits = Math.Abs(number).ToString();
            if (digits.Length > req.MaxDigits)
            {
                errors.Add($"order {p.Order}: OVERFLOW — 자릿수 {digits.Length} > 최대 {req.MaxDigits}(강제 재사용 금지).");
                pairs.Add(new TnPair(p.Order, number, "", p.X, p.Y, false, "OVERFLOW"));
                continue;
            }
            if (used.Contains(number))
            {
                if (req.DuplicatePolicy == TnDuplicatePolicy.Skip)
                {
                    pairs.Add(new TnPair(p.Order, number, "", p.X, p.Y, false, "DUPLICATE_SKIPPED"));
                    diag.Add($"order {p.Order}: DUPLICATE_SKIPPED — 번호 {number} 중복 건너뜀(미소모).");
                    continue;
                }
                diag.Add($"order {p.Order}: DUPLICATE_ALLOWED — 번호 {number} 중복 허용(명시 정책·기록).");
            }
            if (req.FramePolicy == TnFramePolicy.WithFrame && !p.BoundsResolved)
            {
                errors.Add($"order {p.Order}: BOUNDS_UNRESOLVED — 프레임 외곽 context 미해소(거절).");
                pairs.Add(new TnPair(p.Order, number, "", p.X, p.Y, false, "BOUNDS_UNRESOLVED"));
                continue;
            }
            string padded = digits.PadLeft(req.Width, '0');
            string text = req.Prefix + (number < 0 ? "-" : "") + padded;
            bool frame = req.FramePolicy == TnFramePolicy.WithFrame;
            pairs.Add(new TnPair(p.Order, number, text, p.X, p.Y, frame, "COMMITTED"));
            used.Add(number);
            n++;
            steps.Add($"order {p.Order}: '{text}' (번호 {number} = {req.Start}+{req.Step}×{n - 1}{(frame ? " · 프레임 쌍" : "")})");
        }

        var sb = new StringBuilder();
        sb.AppendLine("[G-215 TextNumbering PROVENANCE]");
        sb.AppendLine($"prefix={req.Prefix} start={req.Start} step={req.Step} width={req.Width} max_digits={req.MaxDigits}");
        sb.AppendLine($"frame={req.FramePolicy} duplicate={req.DuplicatePolicy} committed={n} next_n={n}");
        sb.AppendLine("sequence_advances_on_receipt_only=TRUE");
        sb.AppendLine("integer_exact=TRUE");
        sb.AppendLine("order_fixed=TRUE");
        sb.AppendLine("frame_failure_rolls_back_pair=TRUE");
        sb.AppendLine("unknown_commit_not_success=TRUE");
        sb.AppendLine("no_forced_number_reuse=TRUE");
        sb.AppendLine("undo_resume_by_receipt=TRUE");
        var receipt = $"[G-215 TextNumbering RECEIPT]\ncommitted={n}\nnext_n={n}\nnext_number={req.Start + req.Step * n}\nerrors={errors.Count}\nundo=SINGLE\ncommit_gate=POLICY_CONSENT_THEN_PAIR";
        return new TnResult(steps, errors, pairs, diag, n, sb.ToString(), receipt);
    }

    private static TnResult Refused(List<string> steps, List<string> errors, List<string> diag, long n)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(번호 미소모).");
        return new TnResult(steps, errors, Array.Empty<TnPair>(), diag, n, "", "result=REFUSED no_consume=TRUE");
    }
}