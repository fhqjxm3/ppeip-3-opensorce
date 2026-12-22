using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum NbdBoundaryKind { RESERVOIR, TANK }
public enum NbdHeadRole { TOTAL_HEAD, GROUND_ELEVATION, TANK_LEVEL }
public sealed record NbdReadiness(string Field, bool Ready, string Detail);
public sealed record NbdOccurrence(string BlockName, double X, double Y, string Discriminator);

public sealed record NbdRequest(
    string ModelId, string ExpectedRevision, string ActualRevision, string NewNodeUuid,
    string ExternalId, NbdBoundaryKind Kind, double? X, double? Y,
    double? Head, NbdHeadRole HeadRole, string Datum, string LengthUnit, string Crs,
    string? Pattern, string? PatternClock, string EngineProfile,
    IReadOnlyList<NjcExistingNode> ExistingNodes, IReadOnlyList<string> KnownPatterns, bool CreateConsented);

public sealed record NbdResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<VwbDiagnostic> Diagnostics,
    IReadOnlyList<VwbResidual> Residuals, IReadOnlyList<VwbLoss> Losses,
    string DraftStatus, IReadOnlyList<string> MissingFields, IReadOnlyList<NbdReadiness> Readiness,
    NbdOccurrence? Occurrence, string ModelReceipt, string OccurrenceReceipt, string Manifest,
    string Provenance, string CommitState,
    bool HeadNotDerivedFromElevation, bool PatternSemanticsExplicit, bool PatternUnspecifiedAsConstant,
    bool IdNamespaceShared, bool BoundarySeparateFromFixed, bool TypeChangeSeparateChangeset,
    bool BlockNotProofOfSolveReady);

public static class NetBoundaryDraftEngine
{
    public static NbdResult Run(NbdRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diags = new List<VwbDiagnostic>();
        var residuals = new List<VwbResidual>();
        var losses = new List<VwbLoss>();
        var missing = new List<string>();
        var readiness = new List<NbdReadiness>();
        var existing = req.ExistingNodes ?? new List<NjcExistingNode>();
        var patterns = req.KnownPatterns ?? new List<string>();
        string kindName = req.Kind == NbdBoundaryKind.RESERVOIR ? "RESERVOIR" : "TANK";

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE_MODEL: model revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (errors.Count > 0) return Refused(errors);

        steps.Add($"Net{kindName} · model '{req.ModelId}' rev {req.ActualRevision} · 새 node UUID {req.NewNodeUuid} · 외부 ID '{req.ExternalId}' · head {(req.Head?.ToString("G9", CultureInfo.InvariantCulture) ?? "NULL")}{req.LengthUnit} (role {req.HeadRole}) · datum {req.Datum} · frame {req.Crs} · pattern {(req.Pattern ?? "NONE")}/{(req.PatternClock ?? "NONE")} · profile {req.EngineProfile}.");
        steps.Add("**total head·수직 datum·pattern 역할/시간 기준을 먼저 확인** — 지반고·탱크 level에서 수두를 자동 파생하지 않는다.");

        if (string.IsNullOrWhiteSpace(req.ExternalId)) missing.Add("EXTERNAL_ID");
        if (req.X == null || req.Y == null) missing.Add("POSITION_XY");
        if (req.Head == null) missing.Add("HEAD");
        if (string.IsNullOrWhiteSpace(req.Datum)) missing.Add("DATUM");
        if (string.IsNullOrWhiteSpace(req.Crs)) missing.Add("CRS");
        if (string.IsNullOrWhiteSpace(req.LengthUnit)) missing.Add("LENGTH_UNIT");
        if (string.IsNullOrWhiteSpace(req.NewNodeUuid)) missing.Add("NEW_NODE_UUID");
        foreach (var m2 in missing)
            diags.Add(new VwbDiagnostic("MISSING_FIELD", m2, "필수 필드 미입력 — draft 유지, 기본값·파생값 채움 금지"));
        if (req.Head == null)
            diags.Add(new VwbDiagnostic("MISSING_HEAD", "TOTAL_HEAD",
                "total head 미입력 — 지반고·탱크 level로 대체 계산하지 않음"));

        bool headRoleOk = req.HeadRole == NbdHeadRole.TOTAL_HEAD;
        if (!headRoleOk)
            errors.Add($"HEAD_ROLE_MISMATCH: 역할 '{req.HeadRole}'는 total head가 아님 — 지반고·탱크 level에서 수두를 자동 파생하지 않는다.");
        readiness.Add(new NbdReadiness("TOTAL_HEAD", req.Head != null && headRoleOk,
            req.Head == null ? "값 없음" : headRoleOk ? $"total head {req.Head.Value.ToString("G9", CultureInfo.InvariantCulture)} {req.LengthUnit}" : "역할 불일치"));
        readiness.Add(new NbdReadiness("VERTICAL_DATUM", !string.IsNullOrWhiteSpace(req.Datum),
            string.IsNullOrWhiteSpace(req.Datum) ? "미입력" : req.Datum));
        readiness.Add(new NbdReadiness("POSITION", req.X != null && req.Y != null, "XY 명시"));

        if (!string.IsNullOrWhiteSpace(req.Datum) && !req.Datum.StartsWith("EPSG:", StringComparison.OrdinalIgnoreCase)
            && !req.Datum.Contains(":"))
        {
            diags.Add(new VwbDiagnostic("UNKNOWN_DATUM", "DATUM", $"datum '{req.Datum}' 형식 미확인 — 수직기준 확정 불가로 draft 보류"));
            if (!missing.Contains("DATUM_UNRESOLVED")) missing.Add("DATUM_UNRESOLVED");
        }

        bool patternUnspecified = string.IsNullOrWhiteSpace(req.Pattern);
        bool patternUnknown = false, clockUnknown = false;
        if (!patternUnspecified)
        {
            if (!patterns.Any(p2 => string.Equals(p2, req.Pattern, StringComparison.OrdinalIgnoreCase)))
            {
                patternUnknown = true;
                diags.Add(new VwbDiagnostic("UNRESOLVED_PATTERN", "PATTERN", $"pattern '{req.Pattern}' 미확인 — multiplier 의미 확립 불가"));
            }
            if (string.IsNullOrWhiteSpace(req.PatternClock))
            {
                clockUnknown = true;
                diags.Add(new VwbDiagnostic("PATTERN_CLOCK_UNKNOWN", "PATTERN_CLOCK",
                    "시간 기준(clock) 미확인 — pattern만으로 multiplier 의미를 확립하지 않음"));
            }
        }
        else
        {
            residuals.Add(new VwbResidual("PATTERN_UNSPECIFIED_AS_CONSTANT", "BOUNDARY",
                "시간 패턴 미지정은 명시적 constant boundary로 기록(0 multiplier 아님)"));
        }
        readiness.Add(new NbdReadiness("PATTERN", !patternUnknown && !clockUnknown,
            patternUnspecified ? "미지정 → 명시적 constant"
                : patternUnknown ? "pattern 미확인" : clockUnknown ? "clock 미확인" : $"{req.Pattern}@{req.PatternClock}"));

        string norm = NetJunctionEngine.NormalizeId(req.ExternalId);
        var clash = existing.FirstOrDefault(n2 => n2 != null && NetJunctionEngine.NormalizeId(n2.ExternalId) == norm);
        if (clash != null)
            errors.Add($"DUPLICATE_NODE_ID: 정규화 ID '{norm}'가 이미 {clash.Kind} '{clash.ExternalId}'에 존재 — node 종류와 무관하게 고유해야 함.");
        if (errors.Count > 0) return Refused(errors);

        bool profileUnresolved = string.IsNullOrWhiteSpace(req.EngineProfile);
        if (profileUnresolved)
            diags.Add(new VwbDiagnostic("UNRESOLVED_PROFILE", "ENGINE", "대상 engine profile 미확정 — 검증 보류"));

        residuals.Add(new VwbResidual("FIXED_VS_VARYING_BOUNDARY", "BOUNDARY",
            "고정 head boundary와 가변(time-varying) head policy는 별도 표현 — 단일 값으로 병합하지 않음"));
        residuals.Add(new VwbResidual("TYPE_CHANGE_NEW_CHANGESET", "MODEL",
            "reservoir↔tank type 변경은 참조 영향 있는 새 changeset — 본 계획에서 형 변환 없음"));
        residuals.Add(new VwbResidual("ID_NAMESPACE", "MODEL",
            $"정규화 ID '{norm}'를 기존 node {existing.Count}건(모든 종류)과 대조 — 충돌 0"));
        losses.Add(new VwbLoss("BOUNDARY", "NO_ELEVATION_FALLBACK", "지반고·탱크 level로 수두를 대체하지 않음"));
        losses.Add(new VwbLoss("CAD", "BLOCK_IS_NOT_PROOF", "CAD 블록 존재 ≠ 해석 가능 입력"));

        string draftStatus = missing.Count == 0 && !patternUnknown && !clockUnknown
            ? "DRAFT_COMPLETE" : "DRAFT_INCOMPLETE";
        NbdOccurrence? occ = null;
        if (draftStatus == "DRAFT_COMPLETE" && !profileUnresolved)
            occ = new NbdOccurrence(kindName, req.X!.Value, req.Y!.Value, kindName);
        else if (draftStatus == "DRAFT_COMPLETE" && profileUnresolved)
            losses.Add(new VwbLoss("CAD", "VALIDATION_DEFERRED", "engine profile 미확정 — 검증·occurrence 계획 보류"));
        else
            losses.Add(new VwbLoss("CAD", "OCCURRENCE_DEFERRED", "draft 미완성 — occurrence 계획 생성 보류"));

        steps.Add($"draft {draftStatus} · 결손 field {missing.Count} · pattern {(patternUnspecified ? "constant(미지정)" : patternUnknown ? "미확인" : clockUnknown ? "clock 미확인" : "확정")} · occurrence {(occ == null ? "보류" : "계획")}.");
        steps.Add("**고정/가변 boundary는 별도 표현** — type 변경은 새 changeset, 본 계획은 형 변환 없음.");

        return Finish(req, kindName, steps, errors, diags, residuals, losses, missing, readiness, draftStatus, occ, norm);
    }

    private static NbdResult Finish(NbdRequest req, string kindName, List<string> steps, List<string> errors,
        List<VwbDiagnostic> diags, List<VwbResidual> residuals, List<VwbLoss> losses,
        List<string> missing, List<NbdReadiness> readiness, string draftStatus, NbdOccurrence? occ, string norm)
    {
        var prov = new StringBuilder();
        prov.AppendLine($"[{req.Kind} PROVENANCE]");
        prov.AppendLine("total_head_with_declared_datum_and_unit=TRUE");
        prov.AppendLine("head_not_derived_from_ground_elevation_or_tank_level=TRUE");
        prov.AppendLine("fixed_boundary_distinct_from_time_varying_policy=TRUE");
        prov.AppendLine("pattern_unspecified_distinct_from_explicit_constant=TRUE");
        prov.AppendLine("pattern_alone_does_not_establish_multiplier_semantics=TRUE");
        prov.AppendLine("shared_node_id_namespace_across_kinds=TRUE");
        prov.AppendLine("type_change_requires_new_changeset=TRUE");
        prov.AppendLine("block_creation_not_proof_of_solve_ready=TRUE");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=LC310606-NODE|E14-T01|E14-T06|E14-T07|H13-T09");

        var manifest = new StringBuilder();
        manifest.AppendLine($"[{kindName} MANIFEST]");
        manifest.AppendLine("model=" + req.ModelId + "@" + req.ActualRevision);
        manifest.AppendLine("node_uuid=" + req.NewNodeUuid);
        manifest.AppendLine("external_id_raw=" + req.ExternalId + " normalized=" + norm);
        manifest.AppendLine("kind=" + req.Kind);
        manifest.AppendLine("position=" + (req.X?.ToString("G9", CultureInfo.InvariantCulture) ?? "NULL") + "," +
            (req.Y?.ToString("G9", CultureInfo.InvariantCulture) ?? "NULL") + " " + req.LengthUnit + " @ " + req.Crs);
        manifest.AppendLine("total_head=" + (req.Head?.ToString("G9", CultureInfo.InvariantCulture) ?? "NULL") + " " + req.LengthUnit);
        manifest.AppendLine("head_role=" + req.HeadRole);
        manifest.AppendLine("datum=" + req.Datum);
        manifest.AppendLine("pattern=" + (req.Pattern ?? "NONE") + " clock=" + (req.PatternClock ?? "NONE"));
        manifest.AppendLine("engine_profile=" + req.EngineProfile);
        manifest.AppendLine("draft_status=" + draftStatus);
        manifest.AppendLine("missing_fields=" + string.Join(";", missing));
        foreach (var r2 in readiness) manifest.AppendLine($"ready {r2.Field}={(r2.Ready ? "TRUE" : "FALSE")} — {r2.Detail}");
        foreach (var d2 in diags) manifest.AppendLine("diag " + d2.Kind + ":" + d2.Tag);
        manifest.AppendLine("occurrence=" + (occ == null ? "NONE" : occ.BlockName + "@" + occ.X.ToString("G9", CultureInfo.InvariantCulture) + "," + occ.Y.ToString("G9", CultureInfo.InvariantCulture)));
        manifest.AppendLine("commit_state=" + StateOf(draftStatus, req, occ));

        var modelReceipt = $"[{req.Kind} MODEL RECEIPT]\nmodel=" + req.ModelId + "@" + req.ActualRevision
            + "\nnode_uuid=" + req.NewNodeUuid + "\nexternal_id=" + req.ExternalId + "\nkind=" + req.Kind
            + "\ntotal_head=" + (req.Head?.ToString("G9", CultureInfo.InvariantCulture) ?? "NULL")
            + "\ndatum=" + req.Datum + "\npattern=" + (req.Pattern ?? "NONE")
            + "\ndraft_status=" + draftStatus + "\nmissing=" + string.Join(";", missing)
            + $"\nwrite_scope=TYPED_{req.Kind}_DRAFT_ONLY\nauto_derived_head=FALSE"
            + "\nregistered_to_model=" + (draftStatus == "DRAFT_COMPLETE" && req.CreateConsented ? "PENDING_HOST" : "FALSE");

        var occReceipt = $"[{req.Kind} CAD OCCURRENCE RECEIPT]\nblock=" + (occ?.BlockName ?? "NONE")
            + "\nposition=" + (occ == null ? "NONE" : occ.X.ToString("G9", CultureInfo.InvariantCulture) + "," + occ.Y.ToString("G9", CultureInfo.InvariantCulture))
            + $"\nwrite_scope={req.Kind}_BLOCK_OCCURRENCE_ONLY\nmodel_write=FALSE\nsolve_ready_proof=FALSE\nhost_effect=UNKNOWN";

        return new NbdResult(steps, errors, diags, residuals, losses, draftStatus, missing, readiness, occ,
            modelReceipt, occReceipt, manifest.ToString(), prov.ToString(), StateOf(draftStatus, req, occ),
            true, true, string.IsNullOrWhiteSpace(req.Pattern), true, true, true, true);
    }

    private static string StateOf(string draftStatus, NbdRequest req, NbdOccurrence? occ) =>
        draftStatus != "DRAFT_COMPLETE" ? "DRAFT_ONLY(필수 필드·pattern 결손)"
            : !req.CreateConsented ? "DRAFT_ONLY(생성 미동의)"
            : occ == null ? "DRAFT_ONLY(engine profile 미확정 — 검증·occurrence 보류)"
            : "NOT_APPLIED(draft+occurrence plans; host write pending)";

    private static NbdResult Refused(List<string> errors) =>
        new(new List<string>(), errors, new List<VwbDiagnostic>(), new List<VwbResidual>(), new List<VwbLoss>(),
            "REFUSED", new List<string>(), new List<NbdReadiness>(), null, "", "", "result=REFUSED no_change=TRUE",
            "refused=TRUE", "REFUSED", false, true, true, true, true, true, true);
}