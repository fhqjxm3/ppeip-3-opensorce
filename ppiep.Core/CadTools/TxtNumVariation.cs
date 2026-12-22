using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum TvLocale { Unset, Invariant, DotDecimal, CommaDecimal }
public enum TvRounding { Unset, HalfUp, HalfEven, Floor, Ceiling }
public enum TvSignPolicy { Unset, Keep, AlwaysPlus, NegativeOnly }
public enum TvZeroPolicy { Unset, PositiveZero, NegativeZero }
public enum TvPadding { Unset, KeepWidth, None }

public sealed record TvText(string Id, string RawContent, int SpanStart, int SpanEnd, bool HasField);

public sealed record TvRequest(
    string Revision,
    IReadOnlyList<TvText> Texts,
    decimal Delta,
    int Precision,
    TvRounding Rounding,
    TvLocale Locale,
    TvSignPolicy SignPolicy,
    TvZeroPolicy ZeroPolicy,
    TvPadding PaddingPolicy);

public sealed record TvChange(string TextId, string OldSpan, string NewSpan, decimal ExactResult, string NewContent, string Outcome);

public sealed record TvResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<TvChange> Changes,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class TxtNumVariationEngine
{
    public static TvResult Run(TvRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: revision 동결 필수.");
        if (req.Locale == TvLocale.Unset) errors.Add("LOCALE_REQUIRED: INVARIANT/DOT_DECIMAL/COMMA_DECIMAL 명시.");
        if (req.Rounding == TvRounding.Unset) errors.Add("ROUNDING_REQUIRED: HALF_UP/HALF_EVEN/FLOOR/CEILING 명시.");
        if (req.SignPolicy == TvSignPolicy.Unset) errors.Add("SIGN_POLICY_REQUIRED: KEEP/ALWAYS_PLUS/NEGATIVE_ONLY 명시.");
        if (req.ZeroPolicy == TvZeroPolicy.Unset) errors.Add("ZERO_POLICY_REQUIRED: POSITIVE_ZERO/NEGATIVE_ZERO 명시.");
        if (req.PaddingPolicy == TvPadding.Unset) errors.Add("PADDING_POLICY_REQUIRED: KEEP_WIDTH/NONE 명시.");
        if (req.Precision < 0 || req.Precision > 28) errors.Add("PRECISION_INVALID: 0~28.");
        if (req.Texts == null || req.Texts.Count == 0) errors.Add("TEXT_REQUIRED: 선택 문자 스냅샷 필수.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        var changes = new List<TvChange>();
        foreach (var t in req.Texts!)
        {
            if (t.HasField)
            {
                diag.Add($"{t.Id}: FIELD_EXCLUDED — field 원문 비변경 기본(보존).");
                changes.Add(new TvChange(t.Id, "", "", 0, t.RawContent, "FIELD_EXCLUDED"));
                continue;
            }
            int s = t.SpanStart, e = t.SpanEnd;
            if (s < 0 || e > t.RawContent.Length || s >= e)
            {
                errors.Add($"{t.Id}: SPAN_INVALID — 숫자 span 범위 오류(무변경).");
                continue;
            }
            string token = t.RawContent.Substring(s, e - s);
            if (token.Contains("e") || token.Contains("E"))
            {
                errors.Add($"{t.Id}: EXPONENT_NOT_SUPPORTED — 지수 표기 별도 정책(거절·무변경).");
                continue;
            }
            bool hasDot = token.Contains('.');
            bool hasComma = token.Contains(',');
            if (hasDot && hasComma)
            {
                errors.Add($"{t.Id}: LOCALE_AMBIGUOUS — '.'/',' 혼재 구분자 모호(진단·무변경).");
                continue;
            }
            string normalized = req.Locale == TvLocale.CommaDecimal ? token.Replace(',', '.') : token.Replace(",", "");
            if (req.Locale == TvLocale.DotDecimal && hasComma)
            {
                errors.Add($"{t.Id}: LOCALE_MISMATCH — DOT_DECIMAL에 ',' 부재 정책(무변경).");
                continue;
            }
            if (!decimal.TryParse(normalized, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal exact))
            {
                errors.Add($"{t.Id}: INVALID_TOKEN — 숫자 파싱 실패(무변경·no delta).");
                continue;
            }
            decimal sum;
            try { sum = exact + req.Delta; }
            catch (OverflowException)
            {
                errors.Add($"{t.Id}: OVERFLOW — decimal 범위 초과(무변경·no delta).");
                continue;
            }
            decimal quant = Quantize(sum, req.Precision, req.Rounding);
            bool negative = quant < 0 || (quant == 0 && sum < 0 && req.ZeroPolicy == TvZeroPolicy.NegativeZero);
            decimal abs = Math.Abs(quant);
            string digits = abs.ToString("F" + req.Precision, CultureInfo.InvariantCulture);
            if (req.PaddingPolicy == TvPadding.KeepWidth)
            {
                int intWidth = token.TrimStart('+', '-').Split('.')[0].Length;
                string[] parts = digits.Split('.');
                if (parts[0].Length < intWidth) parts[0] = parts[0].PadLeft(intWidth, '0');
                digits = string.Join(".", parts);
            }
            string sign = negative ? "-" : (req.SignPolicy == TvSignPolicy.AlwaysPlus ? "+" : "");
            if (req.SignPolicy == TvSignPolicy.NegativeOnly && !negative) sign = "";
            string newSpan = sign + digits;
            if (req.Locale == TvLocale.CommaDecimal) newSpan = newSpan.Replace('.', ',');
            string newContent = t.RawContent.Substring(0, s) + newSpan + t.RawContent.Substring(e);
            changes.Add(new TvChange(t.Id, token, newSpan, quant, newContent, "ADJUSTED"));
            steps.Add($"{t.Id}: '{token}' → '{newSpan}' (정확 {quant} · delta {req.Delta} · precision {req.Precision} {req.Rounding} 1회)");
        }
        if (errors.Count > 0) return Refused(steps, errors, diag);
        diag.Add("BUSINESS_ROUNDING_LOCALE_PRIORITY=UNRESOLVED: 업무 반올림/locale 우선순위 미확정(명시 옵션 양립).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-218 TxtNumVariation PROVENANCE]");
        sb.AppendLine($"delta={req.Delta} precision={req.Precision} rounding={req.Rounding} locale={req.Locale} sign={req.SignPolicy} zero={req.ZeroPolicy} padding={req.PaddingPolicy}");
        sb.AppendLine("exact_decimal_sum=TRUE");
        sb.AppendLine("quantize_once_at_end=TRUE");
        sb.AppendLine("locale_explicit_ambiguous_rejected=TRUE");
        sb.AppendLine("sign_padding_negative_zero_separate=TRUE");
        sb.AppendLine("numeric_span_only_field_control_preserved=TRUE");
        sb.AppendLine("invalid_overflow_no_delta=TRUE");
        sb.AppendLine("business_rounding_locale_priority=UNRESOLVED");
        var receipt = $"[G-218 TxtNumVariation RECEIPT]\nadjusted={changes.Count(c => c.Outcome == "ADJUSTED")}\nfield_excluded={changes.Count(c => c.Outcome == "FIELD_EXCLUDED")}\nundo=SINGLE\ncommit_gate=POLICY_CONSENT_THEN_SPAN";
        return new TvResult(steps, errors, changes, diag, sb.ToString(), receipt);
    }

    private static decimal Quantize(decimal value, int precision, TvRounding rounding)
    {
        decimal factor = 1m;
        for (int i = 0; i < precision; i++) factor *= 10m;
        decimal scaled = value * factor;
        decimal r = rounding switch
        {
            TvRounding.HalfUp => Math.Round(scaled, MidpointRounding.AwayFromZero),
            TvRounding.HalfEven => Math.Round(scaled, MidpointRounding.ToEven),
            TvRounding.Floor => Math.Floor(scaled),
            TvRounding.Ceiling => Math.Ceiling(scaled),
            _ => scaled
        };
        return r / factor;
    }

    private static TvResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(no delta).");
        return new TvResult(steps, errors, Array.Empty<TvChange>(), diag, "", "result=REFUSED no_delta=TRUE");
    }
}