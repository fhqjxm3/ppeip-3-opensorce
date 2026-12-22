using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public sealed record XdpRequest(
    string ExpectedRevision, string ActualRevision, string EntityHandle, string SelectedAppId,
    IReadOnlyList<string> RegisteredApps, IReadOnlyList<XdtEntry> Existing, IReadOnlyList<XdtEdit> Edits,
    long CapacityBytes, IReadOnlyList<string> StructureTokens, bool ReadOnly);

public sealed record XdpProjection(string AppId, int Code, XdtType Type, int Address, string Value);

public sealed record XdpResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<XdpProjection> Projection,
    IReadOnlyList<XdtChange> Changes, IReadOnlyList<string> StructureTokens, long ResidualBytes, bool CapacityKnown,
    bool SingleEntityScope, bool SelectedAppOnly, bool NoAppAddition, bool PlanEffectSeparated,
    string Manifest, string ResultRevision, string Provenance, string Receipt);

public static class XDataPropertyEngine
{
    public static XdpResult Run(XdpRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var projection = new List<XdpProjection>();

        var apps = req.RegisteredApps ?? new List<string>();
        var existing = req.Existing ?? new List<XdtEntry>();
        var edits = req.Edits ?? new List<XdtEdit>();
        var tokens = req.StructureTokens ?? new List<string>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: expected '{req.ExpectedRevision}' actual '{req.ActualRevision}' — 재대조.");
        if (string.IsNullOrWhiteSpace(req.EntityHandle))
            errors.Add("UNSUPPORTED: 단일 객체 handle 없음 — PROPERTY-SCOPE 세션 불가.");
        if (string.IsNullOrWhiteSpace(req.SelectedAppId) || !apps.Contains(req.SelectedAppId))
            errors.Add("UNSUPPORTED: 선택 AppID가 등록 목록에 없음 — 앱 추가는 별도 독립 확장(이 명령 범위 밖).");
        if (req.ReadOnly && edits.Count > 0)
            errors.Add("UNSUPPORTED: 조회 모드(ReadOnly)에서 편집 요청 — 모드 분리.");

        foreach (var ed in edits)
        {
            if (!string.Equals(ed.AppId, req.SelectedAppId, StringComparison.Ordinal))
                errors.Add("UNSUPPORTED: 편집 대상 AppID '" + ed.AppId + "' ≠ 선택 '" + req.SelectedAppId + "' — 기존 편집 대상 고정 위반.");
        }

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(단일 객체·선택 AppID·모드·편집 대상 고정 확인).");
            return new XdpResult(steps, errors, projection, new List<XdtChange>(), tokens, -1, false,
                true, true, true, true, "", req.ActualRevision ?? "", "result=REFUSED no_change=TRUE", "");
        }

        foreach (var e in existing.Where(x => string.Equals(x.AppId, req.SelectedAppId, StringComparison.Ordinal))
                                  .OrderBy(x => x.Code).ThenBy(x => x.Address))
            projection.Add(new XdpProjection(e.AppId, e.Code, e.Type, e.Address, e.Value ?? ""));

        XdtResult? editPlan = null;
        if (!req.ReadOnly && edits.Count > 0)
        {
            editPlan = XDataEditEngine.Run(new XdtRequest(req.ExpectedRevision, req.ActualRevision, apps, existing, edits,
                req.CapacityBytes, tokens));
            errors.AddRange(editPlan.Errors);
            if (editPlan.Errors.Count > 0)
            {
                steps.Add("거절: 편집 계획 실패(XDataEditEngine) — 무변경.");
                return new XdpResult(steps, errors, projection, new List<XdtChange>(), tokens, editPlan.ResidualBytes,
                    editPlan.CapacityKnown, true, true, true, true, "", req.ActualRevision ?? "", "result=REFUSED no_change=TRUE", "");
            }
        }

        steps.Add($"XDataPropety({(req.ReadOnly ? "QUERY" : "QUERY;EDIT")}) · 객체 '{req.EntityHandle}' · 선택 AppID '{req.SelectedAppId}' — 단일 엔티티 범위.");
        steps.Add($"읽기 투영 {projection.Count}건 · 구조 토큰 {tokens.Count}개 별도 · 편집 계획 {(editPlan?.Changes.Count ?? 0)}건.");
        steps.Add(editPlan == null
            ? "편집 없음(조회 전용) — 계획과 실효과 분리, 원본 불변."
            : $"XDataEditEngine 재사용: 형식/용량 검사 통과, 잔여 {(editPlan.CapacityKnown ? editPlan.ResidualBytes + "B" : "UNKNOWN")} · 적용 효과 UNKNOWN.");
        steps.Add("앱 추가는 별도 독립 확장(이 명령은 선택 AppID만) · 호스트 XData 지원 범위 미확정.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-200 XDataPropety PROVENANCE]");
        sb.AppendLine("single_entity_selected_appid_only=TRUE");
        sb.AppendLine("existing_edit_target_fixed=TRUE");
        sb.AppendLine("no_app_addition_in_this_command=TRUE");
        sb.AppendLine("structure_tokens_separate=TRUE");
        sb.AppendLine("plan_and_effect_separated=TRUE");
        sb.AppendLine("reuse=TECH-XDATA-PROPERTY-SCOPE-001|TECH-XDATA-TYPED-EDITOR-001");

        var manifest = "[XDATAPROPERTY MANIFEST]\nentity=" + req.EntityHandle + "\nappid=" + req.SelectedAppId +
            "\nmode=" + (req.ReadOnly ? "QUERY" : "QUERY;EDIT") + "\nprojection=" + projection.Count +
            "\nedits=" + (editPlan?.Changes.Count ?? 0) + "\nstructure_tokens=" + tokens.Count +
            "\nresidual=" + (editPlan == null ? "N/A" : (editPlan.CapacityKnown ? editPlan.ResidualBytes.ToString(CultureInfo.InvariantCulture) : "UNKNOWN"));

        var receipt = "[G-200 XDataPropety RECEIPT]\nread_projection=" + projection.Count +
            "\nplanned_changes=" + (editPlan?.Changes.Count ?? 0) +
            "\nwrite_scope=SINGLE_ENTITY_SELECTED_APPID_ONLY\nother_apps_unchanged=TRUE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN" +
            "\nundo_scope=CHANGED_XDATA_ENTRIES_ONLY\nauto_retry=FALSE\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";

        return new XdpResult(steps, errors, projection, editPlan?.Changes ?? new List<XdtChange>(), tokens,
            editPlan?.ResidualBytes ?? -1, editPlan?.CapacityKnown ?? false,
            true, true, true, true, manifest, req.ActualRevision, sb.ToString(), receipt);
    }
}