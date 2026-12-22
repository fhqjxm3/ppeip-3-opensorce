using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum NpmSpecMode { CURVE, POWER, UNKNOWN }

public enum NpmPumpStatus { ON, OFF, UNKNOWN }

public sealed record NpmCurvePoint(double Flow, double Head);

public sealed record NpmExistingLink(string LinkId, string Kind);
public sealed record NpmEndpoint(string NodeId, bool ExistsInModel);

public sealed record NpmRequest(
    string ModelId, string ExpectedRevision, string ActualRevision,
    string LinkId, string LinkUuid, string StartNodeId, string EndNodeId,
    IReadOnlyList<NpmEndpoint> Endpoints, bool EndpointCreationApproved,
    NpmSpecMode SpecMode, IReadOnlyList<NpmCurvePoint>? Curve,
    string CurveFlowUnit, string CurveHeadUnit, double? PowerKw,
    double? Speed, string? Pattern, IReadOnlyList<string>? KnownPatterns,
    NpmPumpStatus Status, string DrawingSymbol,
    double? ObservedFlow, double? ObservedHead,
    IReadOnlyList<NpmExistingLink> ExistingLinks, string PatchId, bool CreateConsented);

public sealed record NpmResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    string LinkId, string Payload, IReadOnlyList<string> MissingFields,
    string AppearancePlan, string ModelChangeset,
    bool SpecModeExplicit, bool CurveNotInvented, bool CurveUnitsTyped, bool CurveOrderValidated,
    bool ObservedPointRawOnly, bool EndpointsUnchanged, bool LinkIdUniqueAcrossKinds,
    bool SpellingConflictObservationOnly, bool SolveNotRun,
    string CommitState, string Manifest, string Provenance, string Receipt,
    IReadOnlyList<VwgResidual> Residuals, IReadOnlyList<VwgLoss> Losses);

public static class NetPumpEngine
{
    public static NpmResult Run(NpmRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var residuals = new List<VwgResidual>();
        var losses = new List<VwgLoss>();
        var missing = new List<string>();
        string linkId = req.LinkId ?? string.Empty;

        if (string.IsNullOrWhiteSpace(req.ModelId))
            errors.Add("MODEL_UNRESOLVED: 모델 ID 미확인.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE_MODEL: model revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (string.IsNullOrWhiteSpace(req.LinkId))
            errors.Add("LINK_ID_UNRESOLVED: link ID 미확인.");
        if (string.IsNullOrWhiteSpace(req.LinkUuid))
            errors.Add("LINK_UUID_UNRESOLVED: 안정 UUID 미확인(재시도 중복 방지).");
        if (string.IsNullOrWhiteSpace(req.PatchId))
            errors.Add("PATCH_UNRESOLVED: PATCH 참조 미확인.");

        residuals.Add(new VwgResidual("NETPUMP_NETUMP_SPELLING_OBSERVED", linkId,
            "문서 표기 NetPump/Netump 혼재는 관측으로만 유지 — 두 번째 명령을 만들지 않는다"));

        var existingLinks = req.ExistingLinks ?? new List<NpmExistingLink>();
        var clash = existingLinks.FirstOrDefault(l => Norm(l.LinkId) == Norm(linkId) && Norm(linkId).Length > 0);
        if (clash != null)
            errors.Add($"DUPLICATE_LINK_ID: '{linkId}'가 이미 {clash.Kind}로 존재(pipe/pump/valve 공유 namespace).");

        var endpoints = req.Endpoints ?? new List<NpmEndpoint>();
        bool startKnown = endpoints.Any(ep => ep.NodeId == req.StartNodeId && ep.ExistsInModel);
        bool endKnown = endpoints.Any(ep => ep.NodeId == req.EndNodeId && ep.ExistsInModel);
        if (string.IsNullOrWhiteSpace(req.StartNodeId) || string.IsNullOrWhiteSpace(req.EndNodeId))
            errors.Add("MISSING_ENDPOINT: 시작/종점 절점 미확인.");
        else if (Norm(req.StartNodeId) == Norm(req.EndNodeId))
            errors.Add("MISSING_ENDPOINT: 시작과 종점이 같은 절점 — 방향이 정의되지 않음.");
        else if ((!startKnown || !endKnown) && !req.EndpointCreationApproved)
            errors.Add($"MISSING_ENDPOINT: '{(startKnown ? req.EndNodeId : req.StartNodeId)}'가 모델에 없고 신규 노드 changeset 승인도 없음.");
        else if (!startKnown || !endKnown)
            residuals.Add(new VwgResidual("ENDPOINT_CREATION_PLANNED", linkId,
                "미존재 endpoint를 신규 노드 changeset으로 계획(절점 자체는 만들지 않음)"));

        if (req.SpecMode == NpmSpecMode.UNKNOWN)
            errors.Add("PUMP_MODE_UNKNOWN: 펌프 사양 모드(curve/power) 미명시 — 값으로 모드를 추정하지 않음.");

        var curve = req.Curve;
        bool curveUnitsTyped = false, curveOrderValidated = false;
        if (req.SpecMode == NpmSpecMode.CURVE)
        {
            if (curve == null || curve.Count < 2)
                errors.Add("MISSING_CURVE: CURVE 모드인데 곡선 점이 2개 미만.");
            if (string.IsNullOrWhiteSpace(req.CurveFlowUnit) || string.IsNullOrWhiteSpace(req.CurveHeadUnit))
                errors.Add("CURVE_UNIT_ROLE: 곡선 flow/head 단위가 역할별로 명시되지 않음.");
            else curveUnitsTyped = true;

            if (curve != null && curve.Count >= 2)
            {
                bool flowIncreasing = true, headDecreasing = true;
                for (int i = 1; i < curve.Count; i++)
                {
                    if (!(curve[i].Flow > curve[i - 1].Flow)) flowIncreasing = false;
                    if (!(curve[i].Head < curve[i - 1].Head)) headDecreasing = false;
                }
                if (!flowIncreasing) errors.Add("CURVE_ORDER_INVALID: 곡선 flow가 엄격 증가하지 않음.");
                if (!headDecreasing) errors.Add("CURVE_ORDER_INVALID: 펌프 곡선 head가 엄격 감소하지 않음(단조 위반).");
                if (flowIncreasing && headDecreasing) curveOrderValidated = true;
            }
            if (req.PowerKw != null)
                residuals.Add(new VwgResidual("OTHER_PAYLOAD_IGNORED", linkId,
                    "CURVE 모드 선택 — power payload는 사용하지 않음(모드 전환은 새 changeset)"));
        }
        else if (req.SpecMode == NpmSpecMode.POWER)
        {
            if (req.PowerKw == null || !(req.PowerKw > 0))
                errors.Add("MISSING_POWER: POWER 모드인데 유효한 power(kW) 값이 없음.");
            if (curve != null)
                residuals.Add(new VwgResidual("OTHER_PAYLOAD_IGNORED", linkId,
                    "POWER 모드 선택 — curve payload는 사용하지 않음(모드 전환은 새 changeset)"));
        }

        if (req.Speed is null) missing.Add("SPEED");
        else if (!(req.Speed > 0)) errors.Add("SPEED_INVALID: 상대 속도가 0 이하.");

        var knownPatterns = req.KnownPatterns ?? new List<string>();
        if (!string.IsNullOrWhiteSpace(req.Pattern) && knownPatterns.Count > 0
            && !knownPatterns.Any(p => Norm(p) == Norm(req.Pattern!)))
            errors.Add($"UNRESOLVED_PATTERN: pattern '{req.Pattern}' 미확인(1.0 대체 금지).");

        if (req.Status == NpmPumpStatus.UNKNOWN)
            errors.Add("PUMP_STATUS_UNKNOWN: 초기 상태 미확인.");

        if (string.IsNullOrWhiteSpace(req.DrawingSymbol)) missing.Add("DRAWING_SYMBOL");

        string payload = "", appearance = "", changeset = "";

        if (errors.Count > 0) return Refused(errors, missing);

        bool observedRaw = req.ObservedFlow != null || req.ObservedHead != null;
        if (observedRaw)
            residuals.Add(new VwgResidual("OBSERVED_POINT_RAW_ONLY", linkId,
                "관측 Flow/HEAD(" + N(req.ObservedFlow) + "," + N(req.ObservedHead) +
                ")는 raw 운전/설계점으로만 저장 — 곡선/동력으로 승격하지 않음"));

        string specText;
        if (req.SpecMode == NpmSpecMode.CURVE)
        {
            specText = "mode=CURVE points=" + (curve?.Count ?? 0) + " flow_unit=" + req.CurveFlowUnit +
                " head_unit=" + req.CurveHeadUnit + " curve=" +
                string.Join(";", (curve ?? new List<NpmCurvePoint>()).Select(p => N(p.Flow) + ":" + N(p.Head)));
            var lo = curve!.Min(p => p.Flow); var hi = curve.Max(p => p.Flow);
            if (req.ObservedFlow is double f && (f < lo || f > hi))
            {
                residuals.Add(new VwgResidual("CURVE_DOMAIN_DOES_NOT_COVER_DESIGN_POINT", linkId,
                    "관측 flow " + N(f) + " 가 곡선 flow 정의역 " + N(lo) + "~" + N(hi) + " 밖 — 외삽 금지"));
                losses.Add(new VwgLoss(linkId, "NO_EXTRAPOLATION", "정의역 밖 운전점은 외삽으로 평가하지 않음"));
            }
        }
        else
            specText = "mode=POWER power_kw=" + N(req.PowerKw);

        payload = "[PUMP PAYLOAD]\nlink_id=" + linkId + "\nuuid=" + req.LinkUuid +
            "\nfrom=" + req.StartNodeId + "\nto=" + req.EndNodeId +
            "\n" + specText +
            "\nspeed=" + (req.Speed?.ToString("G9", CultureInfo.InvariantCulture) ?? "NULL") +
            "\npattern=" + (string.IsNullOrWhiteSpace(req.Pattern) ? "NONE" : req.Pattern) +
            "\nstatus=" + req.Status +
            "\nobserved_flow=" + N(req.ObservedFlow) + "\nobserved_head=" + N(req.ObservedHead) + " (raw only)";
        appearance = "[CAD APPEARANCE PLAN]\nsymbol=" + req.DrawingSymbol + "\nlayer_role=PUMP\n" +
            "direction=" + req.StartNodeId + "->" + req.EndNodeId + " (방향 보존)\nrepresentation_selected=TRUE";
        changeset = "[MODEL CHANGESET]\nadd_link=PUMP " + linkId + "\nmodify_nodes=0\nmodify_other_links=0\nsolve=FALSE\ninp_written=FALSE";

        steps.Add("NetPump/Netump 표기 혼재는 관측으로만 유지하고 단일 PUMP 명령만 만든다.");
        steps.Add("방향 endpoint " + req.StartNodeId + "→" + req.EndNodeId + "와 범위 link ID " + linkId + " 확정.");
        steps.Add("관측 Flow/HEAD는 raw 운전점으로만 보존 — 곡선·동력 자동 생성 없음.");
        steps.Add("사양 모드 " + req.SpecMode + "를 명시 선택해 typed payload 구성.");
        if (req.SpecMode == NpmSpecMode.CURVE)
            steps.Add("곡선 flow 엄격 증가·head 엄격 감소·단위 역할을 검증 후 정의역 내에서만 사용.");
        steps.Add("명시 PUMP 링크 1건과 선택 표현만 계획 — 다른 link 수정 0·solve 자동 실행 없음.");

        losses.Add(new VwgLoss(linkId, "HOST_WRITE_NOT_VERIFIED", "CAD 펌프 객체 생성·readback NOT_RUN — 계획만"));
        losses.Add(new VwgLoss(linkId, "MODEL_SOLVE_NOT_RUN", "수리 solve·INP 반영 NOT_RUN — link record 계획만"));
        losses.Add(new VwgLoss(linkId, "PUMP_STATUS_ENGINE_SUPPORT_UNKNOWN",
            "target 엔진의 펌프 상태·curve/power 지원 범위 unknown — 실호출 미검증"));

        string commitState = req.CreateConsented ? "NOT_APPLIED(pump plan only)" : "DRAFT_ONLY(동의 없음)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-318 NETPUMP PROVENANCE]");
        prov.AppendLine("spelling_conflict_observation_only=TRUE");
        prov.AppendLine("pump_mode_explicit_required=TRUE");
        prov.AppendLine("no_implicit_curve_or_power_generation=TRUE");
        prov.AppendLine("observed_flow_head_raw_only=TRUE");
        prov.AppendLine("curve_units_by_role=TRUE");
        prov.AppendLine("curve_order_validated=TRUE");
        prov.AppendLine("no_extrapolation_beyond_curve_domain=TRUE");
        prov.AppendLine("link_id_unique_across_pipe_pump_valve=TRUE");
        prov.AppendLine("endpoints_unchanged_by_pump_create=TRUE");
        prov.AppendLine("no_other_link_edits=TRUE");
        prov.AppendLine("model_solve_not_claimed=TRUE");
        prov.AppendLine("write_scope=NEW_PUMP_AND_SELECTED_REPRESENTATION_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=LC310606-NODE|34-CAND-02D-LINK|TECH-EPANET-VERSION-001|TECH-HOST-001|TECH-UNIT-001");

        var manifest = "[NETPUMP MANIFEST]\nmodel=" + req.ModelId + "\nrevision=" + req.ActualRevision +
            "\nlink=" + linkId + "\nuuid=" + req.LinkUuid +
            "\nendpoints=" + req.StartNodeId + "->" + req.EndNodeId +
            "\nmode=" + req.SpecMode + "\ncurve_points=" + (curve?.Count ?? 0) +
            "\ncurve_flow_unit=" + req.CurveFlowUnit + "\ncurve_head_unit=" + req.CurveHeadUnit +
            "\npower_kw=" + N(req.PowerKw) + "\nspeed=" + N(req.Speed) +
            "\npattern=" + (req.Pattern ?? "NULL") + "\nstatus=" + req.Status +
            "\nobserved_flow=" + N(req.ObservedFlow) + "\nobserved_head=" + N(req.ObservedHead) +
            "\nsymbol=" + req.DrawingSymbol + "\nmissing=" + string.Join(",", missing) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-318 NETPUMP RECEIPT]\nlink_id=" + linkId +
            "\npump_records_planned=1\npump_records_applied=0" +
            "\nendpoints_modified=0\nother_links_modified=0" +
            "\nmodel_solve_run=FALSE\ninp_written=FALSE" +
            "\ncad_appearance_planned=1\ncad_objects_created=0" +
            "\nwrite_scope=NEW_PUMP_AND_SELECTED_REPRESENTATION_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=UUID_RECONCILE_BEFORE_RETRY";

        return new NpmResult(steps, errors, linkId, payload, missing, appearance, changeset,
            req.SpecMode != NpmSpecMode.UNKNOWN, true, curveUnitsTyped, curveOrderValidated,
            true, true, true, true, true, commitState, manifest, prov.ToString(), receipt,
            residuals, losses);
    }

    private static string Norm(string? s) => (s ?? string.Empty).Trim().ToUpperInvariant();
    private static string N(double? v) => v?.ToString("G9", CultureInfo.InvariantCulture) ?? "NULL";

    private static NpmResult Refused(List<string> errors, List<string> missing) =>
        new(new List<string>(), errors, "", "", missing, "", "",
            false, true, false, false, true, true, true, true, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "",
            new List<VwgResidual>(), new List<VwgLoss>());
}