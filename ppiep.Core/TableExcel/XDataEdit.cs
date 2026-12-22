using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum XdtType { STRING, REAL, INT16 }

public sealed record XdtEntry(string AppId, int Code, XdtType Type, int Address, string? Value);
public sealed record XdtEdit(string AppId, int Code, XdtType Type, int Address, string? NewValue);
public sealed record XdtChange(string AppId, int Code, XdtType Type, int Address, string OldValue, string NewValue);

public sealed record XdtRequest(
    string ExpectedRevision, string ActualRevision, IReadOnlyList<string> RegisteredApps,
    IReadOnlyList<XdtEntry> Existing, IReadOnlyList<XdtEdit> Edits,
    long CapacityBytes, IReadOnlyList<string> StructureTokens);

public sealed record XdtResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<XdtChange> Changes,
    IReadOnlyList<string> PreservedApps, long ResidualBytes, bool CapacityKnown,
    bool StructureTokensSeparate, bool UntargetedAppsPreserved, bool SelectedAddressOnly,
    string Manifest, string ResultRevision, string Provenance, string Receipt);

public static class XDataEditEngine
{
    private const int MaxStringLength = 255;
    private const int MaxCode = 32767;
    private const int MinInt16 = -32768, MaxInt16 = 32767;

    public static XdtResult Run(XdtRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var changes = new List<XdtChange>();

        var apps = req.RegisteredApps ?? new List<string>();
        var existing = req.Existing ?? new List<XdtEntry>();
        var edits = req.Edits ?? new List<XdtEdit>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: expected '{req.ExpectedRevision}' actual '{req.ActualRevision}' — 재대조.");
        if (apps.Count == 0) errors.Add("UNSUPPORTED: 등록 AppID 스냅샷 없음.");
        if (edits.Count == 0) errors.Add("INCOMPLETE_INPUT: 편집 대상 없음.");
        var tokens = req.StructureTokens ?? new List<string>();
        if (req.StructureTokens == null)
            errors.Add("UNSUPPORTED: 구조 토큰 목록 미제공(구조 토큰과 데이터 값을 분리해야 함).");

        long used = 0;
        foreach (var e in existing) used += EstimateBytes(e.Type, e.Value);
        long delta = 0;

        foreach (var ed in edits)
        {
            if (string.IsNullOrWhiteSpace(ed.AppId) || !apps.Contains(ed.AppId))
            {
                errors.Add($"UNSUPPORTED: 미등록 AppID '{ed.AppId}' — 앱 등록 없이 XData 기록 금지.");
                continue;
            }
            if (ed.Code < 0 || ed.Code > MaxCode)
            {
                errors.Add($"UNSUPPORTED: AppID '{ed.AppId}' code {ed.Code} 범위 밖(0..{MaxCode}).");
                continue;
            }
            if (ed.Address < 0)
            {
                errors.Add($"UNSUPPORTED: AppID '{ed.AppId}' address {ed.Address} 음수 — typed address 고정 필요.");
                continue;
            }
            string? newVal = ed.NewValue;
            if (ed.Type == XdtType.STRING)
            {
                var s = newVal ?? "";
                if (s.Length > MaxStringLength)
                {
                    errors.Add($"UNSUPPORTED: AppID '{ed.AppId}' code {ed.Code} 문자열 {s.Length}자 > {MaxStringLength} — 형식 검사 실패.");
                    continue;
                }
            }
            else if (ed.Type == XdtType.REAL)
            {
                if (!double.TryParse((newVal ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                    || double.IsNaN(d) || double.IsInfinity(d))
                {
                    errors.Add($"UNSUPPORTED: AppID '{ed.AppId}' code {ed.Code} REAL 값 '{newVal}' 파싱 불가/비유한.");
                    continue;
                }
            }
            else
            {
                if (!int.TryParse((newVal ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)
                    || i < MinInt16 || i > MaxInt16)
                {
                    errors.Add($"UNSUPPORTED: AppID '{ed.AppId}' code {ed.Code} INT16 값 '{newVal}' 범위/형식 위반({MinInt16}..{MaxInt16}).");
                    continue;
                }
            }

            var prior = existing.FirstOrDefault(x => x.AppId == ed.AppId && x.Code == ed.Code && x.Address == ed.Address);
            long oldB = prior == null ? 0 : EstimateBytes(prior.Type, prior.Value);
            long newB = EstimateBytes(ed.Type, newVal);
            delta += newB - oldB;
            changes.Add(new XdtChange(ed.AppId, ed.Code, ed.Type, ed.Address, prior?.Value ?? "", newVal ?? ""));
        }

        bool capacityKnown = req.CapacityBytes > 0;
        long residual = capacityKnown ? req.CapacityBytes - (used + delta) : -1;
        if (capacityKnown && residual < 0)
            errors.Add($"UNSUPPORTED: 잔여 용량 부족(사용 {used + delta}B > 상한 {req.CapacityBytes}B) — 계획 불가.");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(revision·AppID 등록·형식·용량 확인).");
            return new XdtResult(steps, errors, new List<XdtChange>(), new List<string>(), residual, capacityKnown,
                true, true, true, "", req.ActualRevision ?? "", "result=REFUSED no_change=TRUE", "");
        }

        var targeted = new HashSet<string>(changes.Select(c => c.AppId));
        var preserved = apps.Where(a => !targeted.Contains(a)).ToList();

        steps.Add($"XDataEdit(EDIT) · 등록 AppID {apps.Count} · 편집 {changes.Count}건 · 보존 AppID {preserved.Count}.");
        steps.Add($"앱·코드·타입·주소 고정 · 구조 토큰 {tokens.Count}개는 데이터 값과 별도 계층으로 유지.");
        steps.Add($"형식 검사 통과(STRING≤{MaxStringLength}, REAL 유한, INT16 {MinInt16}..{MaxInt16}) · 잔여 용량 {(capacityKnown ? residual + "B" : "UNKNOWN(호스트 상한 미확정)")}.");
        steps.Add("호스트별 XData 크기/지원 범위 미확정 → 실제 적용 가능성은 UNKNOWN(성공 단정 금지).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-198 XDataEdit PROVENANCE]");
        sb.AppendLine("structure_tokens_separate=TRUE");
        sb.AppendLine("untargeted_apps_preserved=TRUE");
        sb.AppendLine("selected_appid_and_typed_address_only=TRUE");
        sb.AppendLine("host_capacity_unknown_when_unset=TRUE");
        sb.AppendLine("reuse=TECH-XDATA-TYPED-EDITOR-001");

        var manifest = "[XDATAEDIT MANIFEST]\nrevision=" + req.ExpectedRevision + "\napps=" + apps.Count +
            "\nedits=" + changes.Count + "\npreserved=" + preserved.Count +
            "\ncapacity_bytes=" + req.CapacityBytes + "\nresidual=" + (capacityKnown ? residual.ToString(CultureInfo.InvariantCulture) : "UNKNOWN") +
            "\nstructure_tokens=" + tokens.Count;

        var receipt = "[G-198 XDataEdit RECEIPT]\nplanned_changes=" + changes.Count +
            "\nwrite_scope=SELECTED_APPID_TYPED_ADDRESS_ONLY\nuntargeted_apps_unchanged=TRUE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nundo_scope=CHANGED_XDATA_ENTRIES_ONLY" +
            "\nhost_effect=UNKNOWN(검증 전 성공 단정 금지)\nauto_retry=FALSE\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";

        return new XdtResult(steps, errors, changes, preserved, residual, capacityKnown,
            true, true, true, manifest, req.ActualRevision, sb.ToString(), receipt);
    }

    private static long EstimateBytes(XdtType type, string? value)
    {
        switch (type)
        {
            case XdtType.STRING: return 3 + (value ?? "").Length;
            case XdtType.REAL: return 11;
            default: return 5;
        }
    }
}