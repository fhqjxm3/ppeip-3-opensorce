using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum NtpDiameterRole { HYDRAULIC_INNER, DN_NOMINAL, OD_OUTER, UNKNOWN }

public enum NtpRoughnessLaw { HAZEN_WILLIAMS_C, DARCY_WEISBACH_ROUGHNESS, MANNING_N, UNKNOWN }

public enum NtpPipeStatus { OPEN, CLOSED, CHECK_VALVE, UNKNOWN }

public sealed record NtpExistingLink(string LinkId, string Kind);

public sealed record NtpEndpoint(string NodeId, bool ExistsInModel);

public sealed record NtpRequest(
    string ModelId, string ExpectedRevision, string ActualRevision,
    string LinkId, string LinkUuid,
    string StartNodeId, string EndNodeId, IReadOnlyList<NtpEndpoint> Endpoints,
    bool EndpointCreationApproved,
    double Diameter, NtpDiameterRole DiameterRole, string DiameterUnit,
    double HydraulicLength, double DrawingLength, string LengthUnit,
    NtpRoughnessLaw RoughnessLaw, double Roughness, string RoughnessUnit,
    double? MinorLoss, NtpPipeStatus Status,
    double DisplayOffset, bool DisplayOffsetAsPhysicalQuantity,
    IReadOnlyList<NtpExistingLink> ExistingLinks,
    string PatchId, bool CreateConsented);

public sealed record NtpResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    string LinkId, string Payload, IReadOnlyList<string> MissingFields,
    string AppearancePlan, string ModelChangeset,
    bool DiameterRoleResolved, bool InnerDiameterSeparateFromNominal,
    bool LengthSeparatedFromDrawing, bool OffsetDisplayOnly, bool RoughnessTyped,
    bool EndpointsUnchanged, bool LinkIdUniqueAcrossKinds, bool NoNumericCoercion,
    bool SolveNotRun, string CommitState, string Manifest, string Provenance, string Receipt,
    IReadOnlyList<VwgResidual> Residuals, IReadOnlyList<VwgLoss> Losses);

public static class NetPipeEngine
{
    public static NtpResult Run(NtpRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var residuals = new List<VwgResidual>();
        var losses = new List<VwgLoss>();
        var missing = new List<string>();

        if (string.IsNullOrWhiteSpace(req.ModelId))
            errors.Add("MODEL_UNRESOLVED: 모델 ID 미확인 — link를 만들 대상이 없음.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE_MODEL: model revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (string.IsNullOrWhiteSpace(req.LinkId))
            errors.Add("LINK_ID_UNRESOLVED: 외부 link ID 미확인.");
        if (string.IsNullOrWhiteSpace(req.LinkUuid))
            errors.Add("LINK_UUID_UNRESOLVED: 안정 UUID 미확인(재시도 중복 방지에 필요).");
        if (string.IsNullOrWhiteSpace(req.PatchId))
            errors.Add("PATCH_UNRESOLVED: PATCH 참조 미확인.");

        var existingLinks = req.ExistingLinks ?? new List<NtpExistingLink>();
        string norm = Norm(req.LinkId ?? string.Empty);
        var clash = norm.Length == 0 ? null
            : existingLinks.FirstOrDefault(l => Norm(l.LinkId) == norm);
        if (clash != null)
            errors.Add($"DUPLICATE_LINK_ID: '{req.LinkId}'가 이미 {clash.Kind}로 존재(pipe/pump/valve 공유 namespace).");

        var endpoints = req.Endpoints ?? new List<NtpEndpoint>();
        bool startKnown = endpoints.Any(ep => ep.NodeId == req.StartNodeId && ep.ExistsInModel);
        bool endKnown = endpoints.Any(ep => ep.NodeId == req.EndNodeId && ep.ExistsInModel);
        if (string.IsNullOrWhiteSpace(req.StartNodeId) || string.IsNullOrWhiteSpace(req.EndNodeId))
            errors.Add("MISSING_ENDPOINT: 시작/종점 절점 미확인.");
        else if (Norm(req.StartNodeId) == Norm(req.EndNodeId))
            errors.Add("MISSING_ENDPOINT: 시작과 종점이 같은 절점 — self loop는 pipe가 아님.");
        else if ((!startKnown || !endKnown) && !req.EndpointCreationApproved)
            errors.Add($"MISSING_ENDPOINT: '{(startKnown ? req.EndNodeId : req.StartNodeId)}'가 모델에 없고 신규 노드 changeset 승인도 없음.");
        else if (!startKnown || !endKnown)
            residuals.Add(new VwgResidual("ENDPOINT_CREATION_PLANNED", req.LinkId ?? string.Empty,
                "미존재 endpoint를 신규 노드 changeset으로 계획(절점 자체는 이 작업이 만들지 않음)"));

        bool diameterRoleResolved = req.DiameterRole == NtpDiameterRole.HYDRAULIC_INNER;
        if (!diameterRoleResolved)
            errors.Add($"DIAMETER_ROLE_UNKNOWN: 관경 역할 {req.DiameterRole} — 내경(HYDRAULIC_INNER)이 아니면 수력 관경으로 쓰지 않음(DN/OD 대체 금지).");
        if (!(req.Diameter > 0)) errors.Add("NONPOSITIVE_DIAMETER: 관경이 0 이하.");
        if (string.IsNullOrWhiteSpace(req.DiameterUnit)) errors.Add("UNIT_UNSPECIFIED: 관경 단위 미명시(TECH-UNIT-001).");

        if (!(req.HydraulicLength > 0)) errors.Add("NONPOSITIVE_LENGTH: 수력 연장이 0 이하.");
        if (req.DrawingLength < 0) errors.Add("NEGATIVE_DRAWING_LENGTH: 도면 길이가 음수.");
        if (string.IsNullOrWhiteSpace(req.LengthUnit)) errors.Add("UNIT_UNSPECIFIED: 길이 단위 미명시(TECH-UNIT-001).");

        string roughUnit = (req.RoughnessUnit ?? string.Empty).Trim();
        bool roughnessTyped = req.RoughnessLaw != NtpRoughnessLaw.UNKNOWN;
        if (!roughnessTyped)
            errors.Add("ROUGHNESS_LAW_CONFLICT: 조도 법칙 미명시 — 값만으로 법칙을 추정하지 않음.");
        else
        {
            var allowed = req.RoughnessLaw switch
            {
                NtpRoughnessLaw.HAZEN_WILLIAMS_C => new[] { "-", "dimensionless", "무차원" },
                NtpRoughnessLaw.DARCY_WEISBACH_ROUGHNESS => new[] { "mm", "m", "ft" },
                NtpRoughnessLaw.MANNING_N => new[] { "s/m^(1/3)", "s/ft^(1/3)", "n" },
                _ => Array.Empty<string>(),
            };
            if (string.IsNullOrWhiteSpace(roughUnit) || !allowed.Contains(roughUnit, StringComparer.OrdinalIgnoreCase))
                errors.Add($"ROUGHNESS_LAW_CONFLICT: {req.RoughnessLaw}에 단위 '{roughUnit}'는 맞지 않음(허용 {string.Join("/", allowed)}).");
            if (!(req.Roughness > 0)) errors.Add("ROUGHNESS_INVALID: 조도 값이 0 이하.");
            if (double.IsNaN(req.Roughness) || double.IsInfinity(req.Roughness))
                errors.Add("ROUGHNESS_INVALID: 조도 값이 유한수가 아님.");
        }

        if (req.Status == NtpPipeStatus.UNKNOWN)
            errors.Add("UNSUPPORTED_STATUS: 초기 상태 미확인.");
        else if (req.Status == NtpPipeStatus.CHECK_VALVE)
            errors.Add("UNSUPPORTED_STATUS: CHECK_VALVE는 관(pipe) 상태가 아님 — valve 링크로만 생성.");

        if (req.MinorLoss is null) missing.Add("MINOR_LOSS");
        else if (req.MinorLoss < 0) errors.Add("MINOR_LOSS_INVALID: 부차손실 계수가 음수.");

        if (req.DisplayOffsetAsPhysicalQuantity)
            errors.Add("OFFSET_ROLE_MISMATCH: 표시 offset을 물리량으로 요청 — 표시 좌표에만 적용.");

        string payload = "";
        string appearance = "";
        string changeset = "";

        if (errors.Count > 0) return Refused(errors, missing);

        payload = "[PIPE PAYLOAD]\nlink_id=" + req.LinkId + "\nuuid=" + req.LinkUuid +
            "\nfrom=" + req.StartNodeId + "\nto=" + req.EndNodeId +
            "\ndiameter=" + G(req.Diameter) + " " + req.DiameterUnit + " role=" + req.DiameterRole +
            "\nhydraulic_length=" + G(req.HydraulicLength) + " " + req.LengthUnit +
            "\nroughness=" + G(req.Roughness) + " " + req.RoughnessUnit + " law=" + req.RoughnessLaw +
            "\nminor_loss=" + (req.MinorLoss?.ToString("G9", CultureInfo.InvariantCulture) ?? "NULL") +
            "\nstatus=" + req.Status;
        appearance = "[CAD APPEARANCE PLAN]\nlayer_role=PIPE\ndrawing_length=" + G(req.DrawingLength) +
            " " + req.LengthUnit + " (표시 전용·수력 길이 대체 금지)\ndisplay_offset=" + G(req.DisplayOffset) +
            " (표시 좌표 이동이며 물리량 아님)\nrepresentation_selected=TRUE";
        changeset = "[MODEL CHANGESET]\nadd_link=PIPE " + req.LinkId + "\nmodify_nodes=0" +
            "\nsolve=FALSE\ninp_written=FALSE";

        steps.Add("PATCH 우선 규약으로 link ID를 pipe/pump/valve 공유 namespace에서 대조하고 profile별 비교만 수행(숫자 강제 변환 없음).");
        steps.Add("내경 " + G(req.Diameter) + " " + req.DiameterUnit + "와 DN/OD를 분리해 수력 관경으로만 사용 — DN/OD로의 대체 없음.");
        steps.Add("수력 연장 " + G(req.HydraulicLength) + " " + req.LengthUnit + "와 도면 길이 " + G(req.DrawingLength) +
            " " + req.LengthUnit + "를 분리(도면 길이는 표현 전용).");
        steps.Add("조도 " + req.RoughnessLaw + " " + G(req.Roughness) + " " + req.RoughnessUnit + "를 typed로 기록.");
        steps.Add("표시 offset " + G(req.DisplayOffset) + "은 표시 좌표에만 적용하고 물리량으로 승격하지 않는다.");
        steps.Add("신규 PIPE 레코드와 선택 표현만 계획 — endpoint 수정 0·solve 자동 실행 없음.");

        residuals.Add(new VwgResidual("MODEL_LENGTH_AND_DRAWING_LENGTH_SEPARATE", req.LinkId ?? string.Empty,
            "수력 길이 " + G(req.HydraulicLength) + " ≠ 도면 길이 " + G(req.DrawingLength) + " (대체 금지)"));
        residuals.Add(new VwgResidual("DISPLAY_OFFSET_NOT_PHYSICAL", req.LinkId ?? string.Empty,
            "offset " + G(req.DisplayOffset) + "은 표현 좌표 이동이며 관 물리량 아님"));
        if (req.MinorLoss is null)
            residuals.Add(new VwgResidual("MINOR_LOSS_ABSENT_KEPT_MISSING", req.LinkId ?? string.Empty,
                "부차손실 미입력 — 0으로 채우지 않고 결손 유지"));

        losses.Add(new VwgLoss(req.LinkId ?? string.Empty, "HOST_WRITE_NOT_VERIFIED",
            "CAD 관 객체 생성·readback NOT_RUN — 계획만(성공 단정 금지)"));
        losses.Add(new VwgLoss(req.LinkId ?? string.Empty, "MODEL_SOLVE_NOT_RUN",
            "수리 solve·INP 반영 NOT_RUN — link record 계획만"));
        losses.Add(new VwgLoss(req.LinkId ?? string.Empty, "FIELD_MAPPING_UNKNOWN",
            "호스트 layer·정확한 필드 매핑 unknown — 원제품 내부 OUT_OF_SCOPE"));

        string commitState = req.CreateConsented ? "NOT_APPLIED(pipe plan only)" : "DRAFT_ONLY(동의 없음)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-317 NETPIPE PROVENANCE]");
        prov.AppendLine("link_id_unique_across_pipe_pump_valve=TRUE");
        prov.AppendLine("inner_hydraulic_diameter_separate_from_dn_od=TRUE");
        prov.AppendLine("model_length_and_drawing_length_separate=TRUE");
        prov.AppendLine("display_offset_not_physical_quantity=TRUE");
        prov.AppendLine("roughness_typed_by_target_profile=TRUE");
        prov.AppendLine("no_numeric_coercion=TRUE");
        prov.AppendLine("endpoints_unchanged_by_pipe_create=TRUE");
        prov.AppendLine("no_automatic_solve=TRUE");
        prov.AppendLine("model_and_cad_changesets_separate=TRUE");
        prov.AppendLine("model_solve_not_claimed=TRUE");
        prov.AppendLine("write_scope=NEW_PIPE_AND_SELECTED_REPRESENTATION_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=LC310606-NODE|TECH-EPANET-VERSION-001|TECH-HOST-001|TECH-UNIT-001");

        var manifest = "[NETPIPE MANIFEST]\nmodel=" + req.ModelId + "\nrevision=" + req.ActualRevision +
            "\nlink=" + req.LinkId + "\nuuid=" + req.LinkUuid +
            "\nendpoints=" + req.StartNodeId + "->" + req.EndNodeId +
            "\ndiameter=" + G(req.Diameter) + " " + req.DiameterUnit + "(" + req.DiameterRole + ")" +
            "\nhydraulic_length=" + G(req.HydraulicLength) + " " + req.LengthUnit +
            "\ndrawing_length=" + G(req.DrawingLength) + " " + req.LengthUnit +
            "\nroughness=" + G(req.Roughness) + " " + req.RoughnessUnit + "(" + req.RoughnessLaw + ")" +
            "\nminor_loss=" + (req.MinorLoss?.ToString("G9", CultureInfo.InvariantCulture) ?? "NULL") +
            "\nstatus=" + req.Status + "\ndisplay_offset=" + G(req.DisplayOffset) +
            "\nmissing=" + string.Join(",", missing) + "\ncommit_state=" + commitState;

        var receipt = "[G-317 NETPIPE RECEIPT]\nlink_id=" + req.LinkId +
            "\npipe_records_planned=1\npipe_records_applied=0" +
            "\nendpoints_modified=0\nmodel_solve_run=FALSE\ninp_written=FALSE" +
            "\ncad_appearance_planned=1\ncad_objects_created=0" +
            "\nwrite_scope=NEW_PIPE_AND_SELECTED_REPRESENTATION_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=UUID_RECONCILE_BEFORE_RETRY";

        return new NtpResult(steps, errors, req.LinkId ?? string.Empty, payload, missing, appearance, changeset,
            diameterRoleResolved, true, true, true, true, true, true, true, true,
            commitState, manifest, prov.ToString(), receipt, residuals, losses);
    }

    private static string Norm(string s) => (s ?? string.Empty).Trim().ToUpperInvariant();
    private static string G(double v) => v.ToString("G9", CultureInfo.InvariantCulture);

    private static NtpResult Refused(List<string> errors, List<string> missing) =>
        new(new List<string>(), errors, "", "", missing, "", "",
            false, true, true, true, false, true, true, true, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "",
            new List<VwgResidual>(), new List<VwgLoss>());
}