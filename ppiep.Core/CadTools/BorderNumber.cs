using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum DnKind { Attribute, Text, Mtext }
public enum DnDirection { Unset, Increment, Decrement }
public enum DnFormat { Unset, Keep, Pad }

public sealed record DnTarget(string Id, DnKind Kind, string Raw, int SlotStart, int SlotLen,
    int NumericValue, bool ReadOnly, bool HasField, string Revision, bool IsRichText = false);

public sealed record DnSlot(int Start, int Length, int Value);

public sealed record DnRequest(
    IReadOnlyList<DnTarget> Targets,
    DnDirection Direction, int Start, int Step,
    DnFormat Format, int Digits);

public sealed record DnChange(string Id, DnKind Kind, string Before, string After, int OldValue, int NewValue, int SlotStart, int SlotLen);

public sealed record DnResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<DnChange> Changes,
    IReadOnlyList<string> TokenMap,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class BorderNumberEngine
{
    public static DnResult Run(DnRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (req.Direction != DnDirection.Increment && req.Direction != DnDirection.Decrement) errors.Add("DIRECTION_REQUIRED: INCREMENT/DECREMENT 명시.");
        if (req.Format != DnFormat.Keep && req.Format != DnFormat.Pad) errors.Add("FORMAT_REQUIRED: KEEP/PAD 명시.");
        if (req.Start < 0 || req.Step <= 0) errors.Add("시작 번호는 0 이상, 증감 간격은 1 이상이어야 합니다.");
        if (req.Format == DnFormat.Pad && (req.Digits < 1 || req.Digits > 10))
            errors.Add("최소 자리수는 1에서 10까지 입력하세요.");
        if (req.Targets.Count == 0) errors.Add("EMPTY_TARGETS: 대상 부재 — 무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        var ids = new Dictionary<string, int>();
        foreach (var t in req.Targets)
            ids[t.Id] = ids.TryGetValue(t.Id, out int c) ? c + 1 : 1;
        foreach (var kv in ids)
            if (kv.Value > 1)
            {
                errors.Add($"DUPLICATE_TARGET: id '{kv.Key}' 중복 — no silent·무변경.");
                return Refused(steps, errors, diag);
            }

        foreach (var t in req.Targets)
        {
            if (t.ReadOnly) { errors.Add($"READONLY: {t.Id} 읽기전용 — 무변경."); return Refused(steps, errors, diag); }
            if (t.HasField || t.Raw.Contains("%<")) { errors.Add($"FIELD_READONLY: {t.Id} MTEXT field 보존 — 무변경."); return Refused(steps, errors, diag); }
            bool slotMatches = FindSlots(t.Raw, t.Kind == DnKind.Mtext || t.IsRichText)
                .Any(slot => slot.Start == t.SlotStart && slot.Length == t.SlotLen && slot.Value == t.NumericValue);
            if (!slotMatches)
            {
                errors.Add($"SLOT_REQUIRED: {t.Id}의 변경할 숫자 위치를 확인하세요.");
                return Refused(steps, errors, diag);
            }
        }

        var changes = new List<DnChange>();
        var tokenMap = new List<string>();
        long signedStep = req.Direction == DnDirection.Increment ? req.Step : -(long)req.Step;
        long last = req.Start + signedStep * (req.Targets.Count - 1);
        if (last < 0 || last > int.MaxValue)
        {
            errors.Add("선택한 개수와 간격으로 계산되는 번호가 허용 범위를 벗어납니다.");
            return Refused(steps, errors, diag);
        }
        for (int i = 0; i < req.Targets.Count; i++)
        {
            var t = req.Targets[i];
            int newVal = (int)(req.Start + signedStep * i);
            int width = req.Format == DnFormat.Pad ? req.Digits : t.SlotLen;
            string newToken = newVal.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0');
            string after = t.Raw.Substring(0, t.SlotStart) + newToken + t.Raw.Substring(t.SlotStart + t.SlotLen);
            changes.Add(new DnChange(t.Id, t.Kind, t.Raw, after, t.NumericValue, newVal, t.SlotStart, t.SlotLen));
            tokenMap.Add($"{t.Id}:{t.NumericValue}→{newVal}");
            steps.Add($"순서 {i + 1} {t.Id}({t.Kind}) slot[{t.SlotStart},{t.SlotStart + t.SlotLen}) {t.NumericValue}→{newVal} · '{t.Raw}'→'{after}'(slot만·무관 보존).");
        }
        steps.Add($"numeric token map [{string.Join(", ", tokenMap)}] · ChangeReceipt · 전역 regex 미사용.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-238 도곽번호증감 PROVENANCE]");
        sb.AppendLine($"targets={req.Targets.Count} direction={req.Direction} start={req.Start} step={req.Step} format={req.Format} digits={req.Digits}");
        sb.AppendLine("numeric_slot_only=TRUE");
        sb.AppendLine("raw_format_kept=TRUE");
        sb.AppendLine("unrelated_digits_kept=TRUE");
        sb.AppendLine("no_global_regex=TRUE");
        sb.AppendLine("mtext_field_preserved=TRUE");
        sb.AppendLine("readonly_duplicate_rejected=TRUE");
        sb.AppendLine("reuse=TECH-BORDER-TITLE-SLOTS-001(numbering kernel),TECH-DATA-001,TECH-HOST-001");
        var receipt = $"[G-238 도곽번호증감 RECEIPT]\nchanges={changes.Count}\nslot_only=TRUE\nundo=SINGLE\ncommit_gate=POLICY_CONSENT_THEN_APPLY";
        return new DnResult(steps, errors, changes, tokenMap, diag, sb.ToString(), receipt);
    }

        public static IReadOnlyList<DnSlot> FindSlots(string raw, bool richText)
    {
        var slots = new List<DnSlot>();
        if (raw.Contains("%<")) return slots;
        for (int i = 0; i < raw.Length;)
        {
            if (raw[i] == '\\' && i + 2 < raw.Length && raw[i + 1] == 'U' && raw[i + 2] == '+')
            {
                if (i + 6 >= raw.Length || !raw.Skip(i + 3).Take(4).All(Uri.IsHexDigit))
                    return Array.Empty<DnSlot>();
                i += 7;
                continue;
            }
            if (richText && raw[i] == '\\')
            {
                if (++i >= raw.Length) return Array.Empty<DnSlot>();
                char code = raw[i++];
                if ("AaCcFfHhQqTtWwSp".IndexOf(code) >= 0)
                {
                    int end = raw.IndexOf(';', i);
                    if (end < 0) return Array.Empty<DnSlot>();
                    i = end + 1;
                }
                else if ("LlOoKkPXN~{}\\".IndexOf(code) < 0)
                    return Array.Empty<DnSlot>();
                continue;
            }
            if (i + 4 < raw.Length && raw[i] == '%' && raw[i + 1] == '%' &&
                Digit(raw[i + 2]) && Digit(raw[i + 3]) && Digit(raw[i + 4]))
            {
                i += 5;
                continue;
            }
            if (!Digit(raw[i]))
            {
                i++;
                continue;
            }
            int start = i++;
            while (i < raw.Length && Digit(raw[i])) i++;
            if (int.TryParse(raw.Substring(start, i - start), NumberStyles.None, CultureInfo.InvariantCulture, out int value))
                slots.Add(new DnSlot(start, i - start, value));
        }
        return slots;
    }

    private static bool Digit(char c) => c >= '0' && c <= '9';

    private static DnResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(slot 미적용).");
        return new DnResult(steps, errors, Array.Empty<DnChange>(), Array.Empty<string>(), diag, "", "result=REFUSED no_change=TRUE");
    }
}