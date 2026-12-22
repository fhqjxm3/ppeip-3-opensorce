using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public sealed record BiNumberPlan(int Start, int Increment, int Digits, bool PlanSet);

public sealed record BiSlot(string Tag, string Value);

public sealed record BiRequest(
    IReadOnlyList<string> SheetIds,
    string BorderDefId, string TitleDefId,
    string Prefix, string Suffix,
    BiNumberPlan NumberPlan,
    IReadOnlyList<BiSlot> Slots, string? NumberTag = null);

public sealed record BiSheet(string SheetId, string Number, string BorderInstanceRef, string TitleInstanceRef, IReadOnlyList<BiSlot> InstanceSlots);

public sealed record BiResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<BiSheet> Sheets,
    IReadOnlyList<string> SheetNumberMap,
    bool SharedDefinitionUnchanged,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class BorderInsertEngine
{
    public static BiResult Run(BiRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (!req.NumberPlan.PlanSet) errors.Add("NUMBER_PLAN_REQUIRED: 시작/증분/자리수 명시(자동 추정 금지).");
        if (req.SheetIds.Count == 0) errors.Add("EMPTY_SHEETS: 시트 부재 — 무변경.");
        if (req.NumberPlan.Digits < 1 || req.NumberPlan.Digits > 10)
            errors.Add("최소 자리수는 1에서 10까지 입력하세요.");
        long last = req.NumberPlan.Start + (long)(req.SheetIds.Count - 1) * req.NumberPlan.Increment;
        if (req.NumberPlan.Start < 0 || req.NumberPlan.Increment == 0 || last < 0 || last > int.MaxValue)
            errors.Add("시작 번호, 간격과 배치 수로 계산되는 번호가 허용 범위를 벗어납니다.");
        if (req.SheetIds.Any(string.IsNullOrWhiteSpace) ||
            req.SheetIds.Distinct(StringComparer.OrdinalIgnoreCase).Count() != req.SheetIds.Count)
            errors.Add("각 배치에는 서로 다른 이름이 필요합니다.");
        if (req.Prefix.Any(char.IsControl) || req.Suffix.Any(char.IsControl) ||
            req.Prefix.Contains("%") || req.Suffix.Contains("%") || req.Prefix.Contains("\\") || req.Suffix.Contains("\\"))
            errors.Add("번호의 앞뒤에는 일반 문자만 입력하세요.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        var tagCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in req.Slots)
            tagCount[s.Tag] = tagCount.TryGetValue(s.Tag, out int c) ? c + 1 : 1;
        foreach (var kv in tagCount)
            if (kv.Value > 1)
            {
                errors.Add($"TAG_COLLISION: tag '{kv.Key}' 다중 매핑 — no silent·무변경.");
                return Refused(steps, errors, diag);
            }

        if (req.NumberTag != null && !tagCount.ContainsKey(req.NumberTag))
        {
            errors.Add("선택한 번호 태그를 찾을 수 없습니다.");
            return Refused(steps, errors, diag);
        }

        var sheets = new List<BiSheet>();
        var map = new List<string>();
        for (int i = 0; i < req.SheetIds.Count; i++)
        {
            int middleVal = (int)(req.NumberPlan.Start + (long)i * req.NumberPlan.Increment);
            string middle = middleVal.ToString(CultureInfo.InvariantCulture).PadLeft(req.NumberPlan.Digits, '0');
            string number = req.Prefix + middle + req.Suffix;
            string borderRef = $"BRD_{req.SheetIds[i]}";
            string titleRef = $"TTL_{req.SheetIds[i]}";
            if (number.Length > 255)
            {
                errors.Add("도면 번호가 너무 깁니다.");
                return Refused(steps, errors, diag);
            }
            var instSlots = req.Slots.Select(slot => string.Equals(slot.Tag, req.NumberTag, StringComparison.OrdinalIgnoreCase)
                ? slot with { Value = number } : slot).ToArray();
            sheets.Add(new BiSheet(req.SheetIds[i], number, borderRef, titleRef, instSlots));
            map.Add($"{req.SheetIds[i]}→{number}");
            steps.Add($"시트 {req.SheetIds[i]} → 번호 {number}(middle {middle}) · border {borderRef}/title {titleRef} · per-instance 슬롯 {instSlots.Length}개.");
        }
        steps.Add($"논리 sheet_id/번호 map [{string.Join(", ", map)}] · 공유 정의({req.BorderDefId}/{req.TitleDefId}) 무변경.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-237 도곽삽입 PROVENANCE]");
        sb.AppendLine($"sheets={sheets.Count} border_def={req.BorderDefId} title_def={req.TitleDefId}");
        sb.AppendLine($"prefix={req.Prefix} suffix={req.Suffix} start={req.NumberPlan.Start} increment={req.NumberPlan.Increment} digits={req.NumberPlan.Digits}");
        sb.AppendLine("shared_definition_unchanged=TRUE");
        sb.AppendLine("per_instance_fields_only=TRUE");
        sb.AppendLine("tag_collision_rejected=TRUE");
        sb.AppendLine("logical_sheet_number_map=TRUE");
        sb.AppendLine("number_segments_explicit=TRUE");
        sb.AppendLine("reuse=TECH-BORDER-TITLE-SLOTS-001,TECH-DATA-001,TECH-HOST-001");
        var receipt = $"[G-237 도곽삽입 RECEIPT]\nsheets={sheets.Count}\nshared_definition_unchanged=TRUE\nundo=SINGLE\ncommit_gate=POLICY_CONSENT_THEN_INSERT";
        return new BiResult(steps, errors, sheets, map, true, diag, sb.ToString(), receipt);
    }

    private static BiResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(도곽 미삽입·공유 정의 무변경).");
        return new BiResult(steps, errors, Array.Empty<BiSheet>(), Array.Empty<string>(), true, diag, "", "result=REFUSED no_change=TRUE");
    }
}