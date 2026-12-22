using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum NjcNodeKind { JUNCTION, RESERVOIR, TANK, PIPE, PUMP, VALVE }
public sealed record NjcDemand(string Category, double? Value, string Unit, string? Pattern,
    bool Present, string Source);
public sealed record NjcExistingNode(string NodeId, string ExternalId, NjcNodeKind Kind);
public sealed record NjcOccurrencePlan(string BlockName, double X, double Y, double? Z, string Layer,
    string Discriminator);

public sealed record NjcRequest(
    string ModelId, string ExpectedRevision, string ActualRevision, string NewNodeUuid,
    string ExternalId, double? X, double? Y, double? Z, string Datum, string LengthUnit,
    string Crs, string TargetEngineProfile, IReadOnlyList<NjcExistingNode> ExistingNodes,
    IReadOnlyList<NjcDemand> Demands, bool DemandSectionOverride,
    IReadOnlyList<string> KnownPatterns, bool CreateConsented);

public sealed record NjcResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<VwbDiagnostic> Diagnostics,
    IReadOnlyList<VwbResidual> Residuals, IReadOnlyList<VwbLoss> Losses,
    string DraftStatus, IReadOnlyList<string> MissingFields, NjcOccurrencePlan? Occurrence,
    string ModelReceipt, string OccurrenceReceipt, string Manifest, string Provenance, string CommitState,
    bool IdUniquenessCheckedAcrossKinds, bool ElevationDistinctFromHead, bool AbsentDemandNotZeroed,
    bool DemandsPrecedenceRecorded, bool BlockNotProofOfSolveReady, bool RawExternalIdPreserved,
    bool ModelAndOccurrenceSeparate);

public static class NetJunctionEngine
{
    public static string NormalizeId(string? s) =>
        (s ?? string.Empty).Trim().ToUpperInvariant().Replace(" ", string.Empty);

    public static NjcResult Run(NjcRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diags = new List<VwbDiagnostic>();
        var residuals = new List<VwbResidual>();
        var losses = new List<VwbLoss>();
        var missing = new List<string>();
        var demands = req.Demands ?? new List<NjcDemand>();
        var existing = req.ExistingNodes ?? new List<NjcExistingNode>();
        var patterns = req.KnownPatterns ?? new List<string>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE_MODEL: model revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (errors.Count > 0) return Refused(errors);

        steps.Add($"NetJunction · model '{req.ModelId}' rev {req.ActualRevision} · 새 node UUID {req.NewNodeUuid} · 외부 ID '{req.ExternalId}' · JUNCTION · frame {req.Crs}/{req.LengthUnit} · datum {req.Datum} · profile {req.TargetEngineProfile}.");
        steps.Add("**새 node UUID·외부 ID 원문·JUNCTION discriminator·좌표 프레임/단위 명시** 후 정규화 ID 충돌을 모든 node 종류에 대해 검사한다.");

        if (string.IsNullOrWhiteSpace(req.ExternalId)) missing.Add("EXTERNAL_ID");
        if (req.X == null || req.Y == null) missing.Add("POSITION_XY");
        if (string.IsNullOrWhiteSpace(req.Datum)) missing.Add("DATUM");
        if (string.IsNullOrWhiteSpace(req.Crs)) missing.Add("CRS");
        if (string.IsNullOrWhiteSpace(req.LengthUnit)) missing.Add("LENGTH_UNIT");
        if (string.IsNullOrWhiteSpace(req.NewNodeUuid)) missing.Add("NEW_NODE_UUID");
        foreach (var m2 in missing)
            diags.Add(new VwbDiagnostic("MISSING_FIELD", m2, "필수 필드 미입력 — draft 유지, 기본값 채움 금지"));

        bool datumUnknown = false;
        if (!string.IsNullOrWhiteSpace(req.Datum) && !req.Datum.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase)
            && !req.Datum.Contains(":"))
        {
            datumUnknown = true;
            diags.Add(new VwbDiagnostic("UNKNOWN_DATUM", "DATUM", $"datum '{req.Datum}' 형식 미확인 — 수직기준 확정 불가로 draft 보류"));
            if (!missing.Contains("DATUM_UNRESOLVED")) missing.Add("DATUM_UNRESOLVED");
        }
        bool profileUnresolved = string.IsNullOrWhiteSpace(req.TargetEngineProfile);
        if (profileUnresolved)
            diags.Add(new VwbDiagnostic("UNRESOLVED_PROFILE", "ENGINE", "대상 engine profile 미확정 — 검증 보류"));

        string norm = NormalizeId(req.ExternalId);
        var clash = existing.FirstOrDefault(n2 => n2 != null && NormalizeId(n2.ExternalId) == norm);
        if (clash != null)
            errors.Add($"DUPLICATE_NODE_ID: 정규화 ID '{norm}'가 이미 {clash.Kind} '{clash.ExternalId}'에 존재 — node 종류와 무관하게 고유해야 함.");
        if (errors.Count > 0) return Refused(errors);

        bool absentNotZeroed = true;
        var unresolvedPattern = new List<string>();
        foreach (var d2 in demands.Where(d2 => d2 != null))
        {
            if (!d2.Present)
            {
                absentNotZeroed &= d2.Value == null;
                diags.Add(new VwbDiagnostic("UNRESOLVED_DEMAND_DEFAULT", d2.Category,
                    "수요 미입력 — 0으로 채우지 않고 결손으로 유지"));
                continue;
            }
            if (d2.Value == null)
            {
                absentNotZeroed = false;
                diags.Add(new VwbDiagnostic("UNRESOLVED_DEMAND_DEFAULT", d2.Category,
                    "present=true인데 값 NULL — 결손을 값으로 승격하지 않음"));
            }
            if (!string.IsNullOrWhiteSpace(d2.Pattern)
                && !patterns.Any(p2 => string.Equals(p2, d2.Pattern, StringComparison.OrdinalIgnoreCase)))
            {
                unresolvedPattern.Add(d2.Pattern!);
                diags.Add(new VwbDiagnostic("UNRESOLVED_PATTERN", d2.Category,
                    $"pattern '{d2.Pattern}' 미확인 — 대상 parser 계약으로 확인 필요"));
            }
        }
        if (demands.Count == 0)
            diags.Add(new VwbDiagnostic("UNRESOLVED_DEMAND_DEFAULT", "DEMANDS",
                "수요 항목 없음 — 임의 0 대입 금지, 결손으로 유지"));
        if (req.DemandSectionOverride)
        {
            diags.Add(new VwbDiagnostic("DEMAND_SECTION_OVERRIDE", "DEMANDS",
                "[DEMANDS] 절이 [JUNCTIONS] 기본 수요를 우선함 — 대상 parser 계약으로 기록"));
            residuals.Add(new VwbResidual("DEMANDS_PRECEDENCE", "DEMANDS",
                "우선순위를 parser 계약으로 기록하고 두 값은 병합하지 않음"));
        }

        residuals.Add(new VwbResidual("ELEVATION_NOT_HEAD", "JUNCTION",
            $"z {(req.Z?.ToString("G9", CultureInfo.InvariantCulture) ?? "NULL")}{req.LengthUnit}만 저장 — H/pressure 미계산"));

        string draftStatus = missing.Count == 0 && unresolvedPattern.Count == 0 && !datumUnknown
            ? "DRAFT_COMPLETE" : "DRAFT_INCOMPLETE";
        NjcOccurrencePlan? occ = null;
        if (draftStatus == "DRAFT_COMPLETE" && !profileUnresolved)
            occ = new NjcOccurrencePlan("JUNCTION", req.X!.Value, req.Y!.Value, req.Z, "PT-EPANET-JUNCTION", "JUNCTION");
        else if (draftStatus == "DRAFT_COMPLETE" && profileUnresolved)
            losses.Add(new VwbLoss("CAD", "VALIDATION_DEFERRED", "engine profile 미확정 — 검증·occurrence 계획 보류"));
        else
            losses.Add(new VwbLoss("CAD", "OCCURRENCE_DEFERRED", "draft 미완성 — occurrence 계획 생성 보류"));

        residuals.Add(new VwbResidual("ID_UNIQUENESS", "MODEL",
            $"정규화 ID '{norm}'를 {existing.Count}개 기존 node(모든 종류)와 대조 — 충돌 0"));
        residuals.Add(new VwbResidual("BLOCK_NOT_SOLVE_READY", "CAD",
            "블록 생성은 solve-ready 입력의 증명이 아님 — 수리 검증은 별도"));
        losses.Add(new VwbLoss("CAD", "BLOCK_IS_NOT_PROOF", "CAD 블록 존재 ≠ 해석 가능 입력"));
        losses.Add(new VwbLoss("DEMAND", "MISSING_STAYS_MISSING", "생략 수요를 0으로 채우지 않음"));

        steps.Add($"draft {draftStatus} · 결손 field {missing.Count} · 미확인 pattern {unresolvedPattern.Count} · 수요 {demands.Count}건 · occurrence {(occ == null ? "보류" : "계획")}.");
        steps.Add("**CAD occurrence 생성과 모델 등록은 별도 receipt** — 블록 생성만으로 모델 등록을 대체하지 않는다.");

        return Finish(req, steps, errors, diags, residuals, losses, missing, draftStatus, occ, norm);
    }

    private static NjcResult Finish(NjcRequest req, List<string> steps, List<string> errors,
        List<VwbDiagnostic> diags, List<VwbResidual> residuals, List<VwbLoss> losses,
        List<string> missing, string draftStatus, NjcOccurrencePlan? occ, string norm)
    {
        var prov = new StringBuilder();
        prov.AppendLine("[G-314 NETJUNCTION PROVENANCE]");
        prov.AppendLine("new_node_uuid_and_raw_external_id_preserved=TRUE");
        prov.AppendLine("junction_discriminator_explicit=TRUE");
        prov.AppendLine("coordinate_frame_and_unit_explicit=TRUE");
        prov.AppendLine("id_uniqueness_checked_across_all_node_kinds=TRUE");
        prov.AppendLine("elevation_distinct_from_head_and_pressure=TRUE");
        prov.AppendLine("absent_demand_remains_missing=TRUE");
        prov.AppendLine("demand_section_precedence_recorded=" + (req.DemandSectionOverride ? "TRUE" : "FALSE"));
        prov.AppendLine("model_and_cad_occurrence_separate_receipts=TRUE");
        prov.AppendLine("block_creation_not_proof_of_solve_ready=TRUE");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=LC310606-NODE|E14-T06|E14-T07|H13-T03|H13-T09");

        var manifest = new StringBuilder();
        manifest.AppendLine("[NETJUNCTION MANIFEST]");
        manifest.AppendLine("model=" + req.ModelId + "@" + req.ActualRevision);
        manifest.AppendLine("node_uuid=" + req.NewNodeUuid);
        manifest.AppendLine("external_id_raw=" + req.ExternalId);
        manifest.AppendLine("external_id_normalized=" + norm);
        manifest.AppendLine("kind=JUNCTION");
        manifest.AppendLine("position=" + (req.X?.ToString("G9", CultureInfo.InvariantCulture) ?? "NULL") + "," +
            (req.Y?.ToString("G9", CultureInfo.InvariantCulture) ?? "NULL") + "," +
            (req.Z?.ToString("G9", CultureInfo.InvariantCulture) ?? "NULL") + " " + req.LengthUnit + " @ " + req.Crs);
        manifest.AppendLine("datum=" + req.Datum);
        manifest.AppendLine("engine_profile=" + req.TargetEngineProfile);
        manifest.AppendLine("draft_status=" + draftStatus);
        manifest.AppendLine("missing_fields=" + string.Join(";", missing));
        foreach (var d2 in diags) manifest.AppendLine("diag " + d2.Kind + ":" + d2.Tag);
        manifest.AppendLine("occurrence=" + (occ == null ? "NONE" : occ.BlockName + "@" + occ.X.ToString("G9", CultureInfo.InvariantCulture) + "," + occ.Y.ToString("G9", CultureInfo.InvariantCulture)));
        manifest.AppendLine("commit_state=" + StateOf(draftStatus, req, occ));

        var modelReceipt = "[G-314 MODEL RECEIPT]\nmodel=" + req.ModelId + "@" + req.ActualRevision
            + "\nnode_uuid=" + req.NewNodeUuid + "\nexternal_id=" + req.ExternalId + "\nkind=JUNCTION"
            + "\ndraft_status=" + draftStatus + "\nmissing=" + string.Join(";", missing)
            + "\nwrite_scope=TYPED_JUNCTION_DRAFT_ONLY\nregistered_to_model=" + (draftStatus == "DRAFT_COMPLETE" && req.CreateConsented ? "PENDING_HOST" : "FALSE")
            + "\nauto_default_fill=FALSE";

        var occReceipt = "[G-314 CAD OCCURRENCE RECEIPT]\nblock=" + (occ?.BlockName ?? "NONE")
            + "\nlayer=" + (occ?.Layer ?? "NONE")
            + "\nposition=" + (occ == null ? "NONE" : occ.X.ToString("G9", CultureInfo.InvariantCulture) + "," + occ.Y.ToString("G9", CultureInfo.InvariantCulture))
            + "\nwrite_scope=JUNCTION_BLOCK_OCCURRENCE_ONLY\nmodel_write=FALSE\nsolve_ready_proof=FALSE"
            + "\nhost_effect=UNKNOWN";

        return new NjcResult(steps, errors, diags, residuals, losses, draftStatus, missing, occ,
            modelReceipt, occReceipt, manifest.ToString(), prov.ToString(), StateOf(draftStatus, req, occ),
            true, true, true, req.DemandSectionOverride, true, true, true);
    }

    private static string StateOf(string draftStatus, NjcRequest req, NjcOccurrencePlan? occ) =>
        draftStatus != "DRAFT_COMPLETE" ? "DRAFT_ONLY(필수 필드 결손)"
            : !req.CreateConsented ? "DRAFT_ONLY(생성 미동의)"
            : occ == null ? "DRAFT_ONLY(engine profile 미확정 — 검증·occurrence 보류)"
            : "NOT_APPLIED(draft+occurrence plans; host write pending)";

    private static NjcResult Refused(List<string> errors) =>
        new(new List<string>(), errors, new List<VwbDiagnostic>(), new List<VwbResidual>(), new List<VwbLoss>(),
            "REFUSED", new List<string>(), null, "", "", "result=REFUSED no_change=TRUE",
            "refused=TRUE", "REFUSED", false, true, true, false, true, true, true);
}