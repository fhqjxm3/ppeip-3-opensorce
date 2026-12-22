using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum NvvValveKind { PRV, PSV, PBV, FCV, TCV, GPV, UNKNOWN }

public enum NvvSettingRole { PRESSURE, HEAD, FLOW, LOSS_COEFFICIENT, CURVE, NONE }

public enum NvvValveStatus { ACTIVE, CLOSED, UNKNOWN }

public enum NvvNodeKind { JUNCTION, RESERVOIR, TANK, UNKNOWN }

public sealed record NvvEndpoint(string NodeId, bool ExistsInModel, NvvNodeKind Kind);
public sealed record NvvExistingLink(string LinkId, string Kind);

public sealed record NvvRequest(
    string ModelId, string ExpectedRevision, string ActualRevision,
    string LinkId, string LinkUuid, string StartNodeId, string EndNodeId,
    IReadOnlyList<NvvEndpoint> Endpoints, bool EndpointCreationApproved,
    NvvValveKind Kind, double Diameter, NtpDiameterRole DiameterRole, string DiameterUnit,
    double? SettingValue, NvvSettingRole SettingRole, string SettingUnit,
    string? CurveRef, IReadOnlyList<string>? KnownCurves,
    IReadOnlyList<(NvvNodeKind From, NvvNodeKind To)>? SupportedConnections,
    NvvValveStatus Status, string DrawingSymbol,
    IReadOnlyList<NvvExistingLink> ExistingLinks, string PatchId, bool CreateConsented);

public sealed record NvvResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    string LinkId, string Payload, IReadOnlyList<string> MissingFields,
    string AppearancePlan, string ClosureReport, string ModelChangeset,
    bool KindExplicit, bool SettingRoleBound, bool CurveResolvedOrNotRequired,
    bool DiameterRoleResolved, bool ValveDiaTextConflictPreserved,
    bool ConnectionsChecked, bool EndpointsUnchanged, bool LinkIdUniqueAcrossKinds, bool SolveNotRun,
    string CommitState, string Manifest, string Provenance, string Receipt,
    IReadOnlyList<VwgResidual> Residuals, IReadOnlyList<VwgLoss> Losses);

public static class NetValveEngine
{
    public static NvvResult Run(NvvRequest req)
    {
        if (IsAsciiCubicFlowUnit(req.SettingUnit))
            req = req with { SettingUnit = "m³/s" };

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

        residuals.Add(new VwgResidual("VALVE_DIA_TEXT_CONFLICT_OBSERVED", linkId,
            "문서의 'Vlave Dia' 표기 충돌은 보존 — 이 값을 pump discharge나 다른 물리량으로 해석하지 않음"));

        var existingLinks = req.ExistingLinks ?? new List<NvvExistingLink>();
        var clash = existingLinks.FirstOrDefault(l => Norm(l.LinkId) == Norm(linkId) && Norm(linkId).Length > 0);
        if (clash != null)
            errors.Add($"DUPLICATE_LINK_ID: '{linkId}'가 이미 {clash.Kind}로 존재(pipe/pump/valve 공유 namespace).");

        var endpoints = req.Endpoints ?? new List<NvvEndpoint>();
        var startEp = endpoints.FirstOrDefault(ep => Norm(ep.NodeId) == Norm(req.StartNodeId));
        var endEp = endpoints.FirstOrDefault(ep => Norm(ep.NodeId) == Norm(req.EndNodeId));
        bool startKnown = startEp?.ExistsInModel == true;
        bool endKnown = endEp?.ExistsInModel == true;
        if (string.IsNullOrWhiteSpace(req.StartNodeId) || string.IsNullOrWhiteSpace(req.EndNodeId))
            errors.Add("MISSING_ENDPOINT: 시작/종점 절점 미확인.");
        else if (Norm(req.StartNodeId) == Norm(req.EndNodeId))
            errors.Add("MISSING_ENDPOINT: 시작과 종점이 같은 절점 — 밸브 연결이 아님.");
        else if ((!startKnown || !endKnown) && !req.EndpointCreationApproved)
            errors.Add($"MISSING_ENDPOINT: '{(startKnown ? req.EndNodeId : req.StartNodeId)}'가 모델에 없고 신규 노드 changeset 승인도 없음.");
        else if (!startKnown || !endKnown)
            residuals.Add(new VwgResidual("ENDPOINT_CREATION_PLANNED", linkId,
                "미존재 endpoint를 신규 노드 changeset으로 계획(절점 자체는 만들지 않음)"));

        if (req.Kind == NvvValveKind.UNKNOWN)
            errors.Add("VALVE_KIND_UNKNOWN: 밸브 종류 미확인 — PRV 등으로 추정하지 않음.");

        bool settingRoleBound = false;
        if (req.Kind != NvvValveKind.UNKNOWN)
        {
            var allowed = AllowedRoles(req.Kind);
            if (!allowed.Contains(req.SettingRole))
                errors.Add($"SETTING_ROLE_MISMATCH: {req.Kind}의 setting 역할로 {req.SettingRole}은 허용되지 않음(허용 {string.Join("/", allowed)}).");
            else settingRoleBound = true;

            if (req.SettingRole == NvvSettingRole.NONE)
                missing.Add("SETTING_VALUE");

            if (req.SettingRole != NvvSettingRole.CURVE && req.SettingValue is null)
                missing.Add("SETTING_VALUE");
        }

        bool curveResolvedOrNotRequired = true;
        if (req.Kind == NvvValveKind.GPV)
        {
            if (string.IsNullOrWhiteSpace(req.CurveRef))
            {
                curveResolvedOrNotRequired = false;
                errors.Add("CURVE_UNRESOLVED: GPV인데 curve 참조가 없음 — 곡선을 만들지 않는다.");
            }
            else if (req.KnownCurves != null && req.KnownCurves.Count > 0
                && !req.KnownCurves.Any(c => Norm(c) == Norm(req.CurveRef)))
            {
                curveResolvedOrNotRequired = false;
                errors.Add($"CURVE_UNRESOLVED: curve '{req.CurveRef}' 미확인 — 곡선을 대체 생성하지 않음.");
            }
        }
        else if (!string.IsNullOrWhiteSpace(req.CurveRef))
            residuals.Add(new VwgResidual("OTHER_CURVE_IGNORED", linkId,
                $"{req.Kind}에는 curve 참조를 적용하지 않음(curve는 GPV 전용)"));

        bool diameterRoleResolved = req.DiameterRole == NtpDiameterRole.HYDRAULIC_INNER;
        if (!diameterRoleResolved)
            errors.Add($"DIAMETER_ROLE_UNKNOWN: 관경 역할 {req.DiameterRole} — 내경이 아니면 수력 관경으로 쓰지 않음.");
        if (!(req.Diameter > 0)) errors.Add("NONPOSITIVE_DIAMETER: 관경이 0 이하.");
        if (string.IsNullOrWhiteSpace(req.DiameterUnit)) errors.Add("UNIT_UNSPECIFIED: 관경 단위 미명시.");

        if (settingRoleBound && req.SettingRole != NvvSettingRole.CURVE)
        {
            var units = AllowedUnits(req.SettingRole);
            if (req.SettingRole == NvvSettingRole.NONE) {  }
            else if (string.IsNullOrWhiteSpace(req.SettingUnit) || !units.Contains(req.SettingUnit, StringComparer.OrdinalIgnoreCase))
                errors.Add($"SETTING_UNIT_UNSPECIFIED: {req.SettingRole}의 단위 '{req.SettingUnit}'가 허용 목록({string.Join("/", units)})에 없음.");
        }

        bool connectionsChecked = false;
        if (req.SupportedConnections != null && req.SupportedConnections.Count > 0
            && startEp != null && endEp != null && startKnown && endKnown)
        {
            bool ok = req.SupportedConnections.Any(pair =>
                (pair.From == startEp.Kind && pair.To == endEp.Kind) ||
                (pair.From == endEp.Kind && pair.To == startEp.Kind));
            if (!ok)
                errors.Add($"UNSUPPORTED_CONNECTION: {startEp.Kind}↔{endEp.Kind} 연결은 선언된 지원 목록에 없음.");
            else connectionsChecked = true;
        }
        else
            residuals.Add(new VwgResidual("CONNECTION_CAPABILITY_UNKNOWN", linkId,
                "대상 profile의 밸브 연결 제한 미확인 — 지원으로 가정하지 않음"));

        if (req.Status == NvvValveStatus.UNKNOWN)
            errors.Add("VALVE_STATUS_UNKNOWN: 초기 상태 미확인.");
        if (string.IsNullOrWhiteSpace(req.DrawingSymbol)) missing.Add("DRAWING_SYMBOL");


        if (errors.Count > 0) return Refused(errors, missing);

        string settingText = req.SettingRole == NvvSettingRole.CURVE
            ? "curve_ref=" + req.CurveRef
            : "value=" + N(req.SettingValue) + " " + req.SettingUnit + " role=" + req.SettingRole;
        string payload = "[VALVE PAYLOAD]\nlink_id=" + linkId + "\nuuid=" + req.LinkUuid +
            "\nfrom=" + req.StartNodeId + "\nto=" + req.EndNodeId +
            "\nkind=" + req.Kind + "\ndiameter=" + G(req.Diameter) + " " + req.DiameterUnit +
            " role=" + req.DiameterRole + "\n" + settingText + "\nstatus=" + req.Status;
        string appearance = "[CAD APPEARANCE PLAN]\nsymbol=" + req.DrawingSymbol + "\nlayer_role=VALVE\n" +
            "connection=" + req.StartNodeId + "->" + req.EndNodeId + "\nrepresentation_selected=TRUE";
        string closure = "[VALVE CLOSURE REPORT]\nkind=" + req.Kind + "\nsetting_role=" + req.SettingRole +
            "\nsetting=" + (req.SettingRole == NvvSettingRole.CURVE ? (req.CurveRef ?? "NULL") : N(req.SettingValue) + " " + req.SettingUnit) +
            "\nstatus=" + req.Status + "\nadjacent_nodes_modified=0\nadjacent_controls_modified=0" +
            "\nhydraulic_closure_evaluated=FALSE (엔진 solve NOT_RUN — 값 판정 주장 금지)";
        string changeset = "[MODEL CHANGESET]\nadd_link=VALVE " + linkId + " kind=" + req.Kind +
            "\nmodify_nodes=0\nmodify_adjacent_controls=0\nsolve=FALSE\ninp_written=FALSE";

        steps.Add("문서의 'Vlave Dia' 표기 충돌을 보존하고 관경을 pump discharge로 해석하지 않는다.");
        steps.Add("link ID " + linkId + "를 공유 namespace에서 대조하고 endpoint " + req.StartNodeId + "→" + req.EndNodeId + " 검증.");
        steps.Add("밸브 종류 " + req.Kind + "와 setting 역할 " + req.SettingRole + "를 결속해 kind별 의미를 분리.");
        if (req.Kind == NvvValveKind.GPV)
            steps.Add("GPV는 확인된 curve 참조 " + req.CurveRef + "만 사용(곡선 생성 없음).");
        steps.Add("관경은 내경 역할만 수력 값으로 사용하고 단위를 명시.");
        steps.Add("typed VALVE 1건과 선택 표현만 계획 — 인접 노드·제어 불변·solve 자동 실행 없음.");

        losses.Add(new VwgLoss(linkId, "HOST_WRITE_NOT_VERIFIED", "CAD 밸브 객체 생성·readback NOT_RUN — 계획만"));
        losses.Add(new VwgLoss(linkId, "MODEL_SOLVE_NOT_RUN", "수리 solve·INP 반영 NOT_RUN — link record 계획만"));
        losses.Add(new VwgLoss(linkId, "VALVE_KIND_PROFILE_UNKNOWN",
            "target valve-kind 능력·연결 제한·압력 단위 매핑 unknown — 실호출 미검증"));

        string commitState = req.CreateConsented ? "NOT_APPLIED(valve plan only)" : "DRAFT_ONLY(동의 없음)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-319 NETVALVE PROVENANCE]");
        prov.AppendLine("valve_dia_text_conflict_preserved=TRUE");
        prov.AppendLine("valve_kind_explicit_required=TRUE");
        prov.AppendLine("setting_role_tagged_by_kind=TRUE");
        prov.AppendLine("curve_reference_only_for_gpv=TRUE");
        prov.AppendLine("no_implicit_curve_generation=TRUE");
        prov.AppendLine("inner_hydraulic_diameter_separate_from_dn_od=TRUE");
        prov.AppendLine("connection_limits_only_when_declared=TRUE");
        prov.AppendLine("adjacent_nodes_and_controls_unchanged=TRUE");
        prov.AppendLine("model_and_cad_plans_separate=TRUE");
        prov.AppendLine("model_solve_not_claimed=TRUE");
        prov.AppendLine("write_scope=TYPED_VALVE_AND_SCOPED_OCCURRENCE_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=LC310606-NODE|34-CAND-02D-LINK|TECH-EPANET-VERSION-001|TECH-HOST-001|TECH-UNIT-001");

        var manifest = "[NETVALVE MANIFEST]\nmodel=" + req.ModelId + "\nrevision=" + req.ActualRevision +
            "\nlink=" + linkId + "\nuuid=" + req.LinkUuid +
            "\nendpoints=" + req.StartNodeId + "->" + req.EndNodeId +
            "\nkind=" + req.Kind + "\ndiameter=" + G(req.Diameter) + " " + req.DiameterUnit + "(" + req.DiameterRole + ")" +
            "\nsetting_role=" + req.SettingRole + "\nsetting_value=" + N(req.SettingValue) +
            "\nsetting_unit=" + req.SettingUnit + "\ncurve_ref=" + (req.CurveRef ?? "NULL") +
            "\nstatus=" + req.Status + "\nsymbol=" + req.DrawingSymbol +
            "\nmissing=" + string.Join(",", missing) + "\ncommit_state=" + commitState;

        var receipt = "[G-319 NETVALVE RECEIPT]\nlink_id=" + linkId +
            "\nvalve_records_planned=1\nvalve_records_applied=0" +
            "\nadjacent_nodes_modified=0\nadjacent_controls_modified=0" +
            "\nmodel_solve_run=FALSE\ninp_written=FALSE" +
            "\ncad_appearance_planned=1\ncad_objects_created=0" +
            "\nwrite_scope=TYPED_VALVE_AND_SCOPED_OCCURRENCE_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=UUID_RECONCILE_BEFORE_RETRY";

        return new NvvResult(steps, errors, linkId, payload, missing, appearance, closure, changeset,
            req.Kind != NvvValveKind.UNKNOWN, settingRoleBound, curveResolvedOrNotRequired,
            diameterRoleResolved, true, connectionsChecked, true, true, true,
            commitState, manifest, prov.ToString(), receipt, residuals, losses);
    }

    private static NvvSettingRole[] AllowedRoles(NvvValveKind kind) => kind switch
    {
        NvvValveKind.PRV => new[] { NvvSettingRole.PRESSURE, NvvSettingRole.HEAD },
        NvvValveKind.PSV => new[] { NvvSettingRole.PRESSURE, NvvSettingRole.HEAD },
        NvvValveKind.PBV => new[] { NvvSettingRole.PRESSURE, NvvSettingRole.HEAD },
        NvvValveKind.FCV => new[] { NvvSettingRole.FLOW },
        NvvValveKind.TCV => new[] { NvvSettingRole.LOSS_COEFFICIENT },
        NvvValveKind.GPV => new[] { NvvSettingRole.CURVE },
        _ => new[] { NvvSettingRole.NONE },
    };

    private static string[] AllowedUnits(NvvSettingRole role) => role switch
    {
        NvvSettingRole.PRESSURE => new[] { "m", "psi", "bar", "kPa" },
        NvvSettingRole.HEAD => new[] { "m", "ft" },
        NvvSettingRole.FLOW => new[] { "L/s", "m³/s", "gpm" },
        NvvSettingRole.LOSS_COEFFICIENT => new[] { "-", "dimensionless", "무차원" },
        NvvSettingRole.CURVE => new[] { "-" },
        _ => Array.Empty<string>(),
    };

    private static string Norm(string? s) => (s ?? string.Empty).Trim().ToUpperInvariant();
    private static bool IsAsciiCubicFlowUnit(string? unit) => unit != null && unit.Length == 4
        && char.ToLowerInvariant(unit[0]) == 'm' && unit[1] == '3' && unit[2] == '/'
        && char.ToLowerInvariant(unit[3]) == 's';
    private static string G(double v) => v.ToString("G9", CultureInfo.InvariantCulture);
    private static string N(double? v) => v?.ToString("G9", CultureInfo.InvariantCulture) ?? "NULL";

    private static NvvResult Refused(List<string> errors, List<string> missing) =>
        new(new List<string>(), errors, "", "", missing, "", "", "",
            false, false, false, true, true, false, true, true, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "",
            new List<VwgResidual>(), new List<VwgLoss>());
}
