using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum CstMode { QUERY, EDIT }
public enum CstFieldKind { DISPLAY_NAME, PHYSICAL_S, COORDINATE, ROUTE_ID, OTHER }

public sealed record CstField(string Name, string RawValue, bool Editable, CstFieldKind Kind);
public sealed record CstChain(string ChainId, string OccurrenceId, string RouteId, bool IsLocked, bool IsXref,
    IReadOnlyList<CstField> Fields);
public sealed record CstEdit(string ChainId, string FieldName, string ExpectedOldValue, string NewValue);
public sealed record CstConsumer(string ConsumerId, string Kind, string ChainId, string FieldName);

public sealed record CstChangePlan(string ChainId, string FieldName, string OldValue, string NewValue,
    string RouteIdBefore, string RouteIdAfter, bool RouteIdUnchanged, int ConsumerCount, string Detail);
public sealed record CstLoss(string Target, string Kind, string Detail);

public sealed record CstRequest(
    string ExpectedRevision, string RouteRevision, string RouteId,
    IReadOnlyList<CstChain> Chains, IReadOnlyList<CstEdit> Edits, IReadOnlyList<CstConsumer> Consumers,
    IReadOnlyList<string> ExistingDisplayNames, CstMode Mode, bool EditConsented);

public sealed record CstResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<CstChangePlan> Plans,
    IReadOnlyList<CstLoss> Losses, int ConsumersAffected, bool RouteIdUnchangedByNameEdit,
    bool PhysicalSeparateFromName, bool LockAndXrefPreserved, bool OthersNotAutoRefreshed,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class ChainStationExplorerEngine
{
    public static CstResult Run(CstRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var plans = new List<CstChangePlan>();
        var losses = new List<CstLoss>();
        var chains = req.Chains ?? new List<CstChain>();
        var edits = req.Edits ?? new List<CstEdit>();
        var consumers = req.Consumers ?? new List<CstConsumer>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.RouteRevision != req.ExpectedRevision)
            errors.Add($"STALE_REVISION: 노선 revision '{req.RouteRevision}' ≠ '{req.ExpectedRevision}' — 대상 제외(다른 Chain 자동 갱신 금지).");
        if (string.IsNullOrWhiteSpace(req.RouteId)) errors.Add("UNSUPPORTED: 노선 ID 미지정.");
        if (chains.Count == 0) errors.Add("UNSUPPORTED: 선택 Chain 인스턴스 없음.");
        if (req.Mode == CstMode.EDIT && !req.EditConsented)
            errors.Add("EDIT_CONSENT_REQUIRED: 측점 속성 편집은 명시 동의 필요.");

        if (errors.Count > 0) return Refused(steps, errors, losses);

        int consumersAffected = 0;

        foreach (var e in edits)
        {
            if (e == null) continue;
            string eChain = e.ChainId ?? "";
            string eField = e.FieldName ?? "";
            string target = eChain + "/" + eField;
            var chain = chains.FirstOrDefault(c => c != null && c.ChainId == eChain);
            if (chain == null) { losses.Add(new CstLoss(target, "UNSUPPORTED", "선택 Chain에 없는 인스턴스 — 대상 제외")); continue; }
            if (chain.IsLocked) { losses.Add(new CstLoss(target, "LOCKED_EXCLUDED", "잠금 Chain — 편집 대상 제외(다른 Chain 자동 갱신 금지)")); continue; }
            if (chain.IsXref) { losses.Add(new CstLoss(target, "XREF_EXCLUDED", "외부참조 Chain — 편집 대상 제외")); continue; }

            var field = (chain.Fields ?? new List<CstField>()).FirstOrDefault(f => f != null && f.Name == eField);
            if (field == null) { losses.Add(new CstLoss(target, "FIELD_NOT_EDITABLE", "해당 필드 없음 — 허용 속성/명시 라벨만 편집")); continue; }
            if (!field.Editable || field.Kind == CstFieldKind.PHYSICAL_S || field.Kind == CstFieldKind.COORDINATE)
            {
                losses.Add(new CstLoss(target, "FIELD_NOT_EDITABLE",
                    field.Kind == CstFieldKind.PHYSICAL_S || field.Kind == CstFieldKind.COORDINATE
                        ? "물리 s/좌표 변경은 이름·표시속성 편집과 별도 연산"
                        : "편집 불가 필드(허용 속성 아님)"));
                continue;
            }
            if (field.Kind == CstFieldKind.ROUTE_ID)
            {
                losses.Add(new CstLoss(target, "FIELD_NOT_EDITABLE", "route ID는 표시명 편집으로 바꾸지 않음(stable ID)"));
                continue;
            }
            if (!string.Equals(field.RawValue, e.ExpectedOldValue, StringComparison.Ordinal))
            {
                losses.Add(new CstLoss(target, "OLD_VALUE_MISMATCH",
                    $"예상 old '{e.ExpectedOldValue}' ≠ 실제 '{field.RawValue}' — 대상 제외"));
                continue;
            }

            if (field.Kind == CstFieldKind.DISPLAY_NAME)
            {
                var dup = (req.ExistingDisplayNames ?? new List<string>())
                    .Any(n => string.Equals(n, e.NewValue, StringComparison.Ordinal))
                    || chains.Any(c => c != null && c.ChainId != chain.ChainId &&
                        (c.Fields ?? new List<CstField>()).Any(f => f != null && f.Kind == CstFieldKind.DISPLAY_NAME &&
                            string.Equals(f.RawValue, e.NewValue, StringComparison.Ordinal)));
                if (dup)
                {
                    losses.Add(new CstLoss(target, "NAME_DUPLICATE",
                        $"표시명 '{e.NewValue}' 중복 — 이름 중복 처리는 명시 정책 필요(자동 개명 금지)"));
                    continue;
                }
            }

            var related = consumers.Where(c => c != null && c.ChainId == chain.ChainId &&
                (c.FieldName == eField || c.FieldName == "*")).ToList();
            consumersAffected += related.Count;

            plans.Add(new CstChangePlan(chain.ChainId, eField, field.RawValue ?? "", e.NewValue ?? "",
                chain.RouteId ?? "", chain.RouteId ?? "", true, related.Count,
                field.Kind == CstFieldKind.DISPLAY_NAME
                    ? "표시명만 변경 — stable ID/route ID 불변"
                    : "표시속성 변경 — 물리 s/좌표 연산과 분리"));
        }


        steps.Add($"측점탐색기({req.Mode}) · 노선 '{req.RouteId}' rev {req.RouteRevision} · Chain {chains.Count} · 편집 {edits.Count}.");
        steps.Add("이름/표시속성 편집과 **물리 s/좌표 편집을 분리** — 물리 변경 요청은 별도 연산으로 거절.");
        steps.Add("변경 필드별 **예상 old value를 검증**하고 **종횡단 소비자 목록**을 계획에 기록.");
        steps.Add("표시명 수정은 **route ID/stable ID를 바꾸지 않음** · 잠금/xref/중복은 대상 제외(다른 Chain 자동 갱신 금지).");
        steps.Add($"변경 계획 {plans.Count}건 · 영향 소비자 {consumersAffected}건 · 제외/진단 {losses.Count}건.");

        string commitState = req.Mode == CstMode.QUERY ? "READ_ONLY(query)"
            : plans.Count > 0 ? "NOT_APPLIED(edit plan only)" : "NOTHING_TO_EDIT";

        var prov = new StringBuilder();
        prov.AppendLine("[G-055 측점탐색기 PROVENANCE]");
        prov.AppendLine("name_edit_does_not_change_route_id=TRUE");
        prov.AppendLine("physical_distance_or_coordinate_edit_is_separate_operation=TRUE");
        prov.AppendLine("lock_and_xref_preserved=TRUE");
        prov.AppendLine("other_chains_not_auto_refreshed=TRUE");
        prov.AppendLine("editable_fields_and_explicit_labels_only=TRUE");
        prov.AppendLine("name_duplicate_requires_explicit_policy=TRUE");
        prov.AppendLine("write_scope=SELECTED_CHAIN_ALLOWED_ATTRIBUTES_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-CAD-001|TECH-DATA-002|TECH-PROFILE-003");

        var manifest = "[STATIONEXPLORER MANIFEST]\nmode=" + req.Mode +
            "\nroute=" + req.RouteId + "\nroute_rev=" + req.RouteRevision +
            "\nchains=" + chains.Count + "\nedits=" + edits.Count +
            "\nplans=" + string.Join(";", plans.Select(p => p.ChainId + "/" + p.FieldName + ":" + p.OldValue + "->" + p.NewValue)) +
            "\nconsumers_affected=" + consumersAffected +
            "\nlosses=" + string.Join(";", losses.Select(l => l.Target + ":" + l.Kind)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-055 측점탐색기 RECEIPT]\nplans=" + plans.Count +
            "\nchains_written=" + (req.Mode == CstMode.EDIT ? plans.Select(p => p.ChainId).Distinct().Count() : 0) +
            "\nroute_id_modifications=0" +
            "\nphysical_s_or_coordinate_modifications=0" +
            "\nother_chains_modified=0" +
            "\nwrite_scope=SELECTED_CHAIN_ALLOWED_ATTRIBUTES_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_RESTORE_PREVIOUS_FIELD_VALUES_BY_RECEIPT";

        return new CstResult(steps, errors, plans, losses, consumersAffected, true, true, true, true,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static CstResult Refused(List<string> steps, List<string> errors, List<CstLoss> losses) =>
        new(steps, errors, new List<CstChangePlan>(), losses, 0, true, true, true, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}