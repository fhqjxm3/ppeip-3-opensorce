using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum NbwNodeKind { JUNCTION, RESERVOIR, TANK, PIPE, PUMP, VALVE }
public enum NbwFieldRole { MODEL_VALUE, DISPLAY_ONLY, LABEL_TEXT, UNIT_ROLE_UNKNOWN }

public sealed record NbwField(string Name, string Raw, bool Present, string Unit, NbwFieldRole Role, string Source);
public sealed record NbwEdit(string Field, string InputValue, string InputUnit);
public sealed record NbwUnitProfile(string ModelFlowUnit, string DisplayFlowUnit, double DisplayFactor);
public sealed record NbwFieldProjection(string Name, string Raw, bool Present, string CanonicalUnit,
    string? CanonicalValue, string? DisplayValue, string? DisplayUnit, string Role);

public sealed record NbwRequest(
    IReadOnlyList<string> BindingCandidates, string ExpectedRevision, string ActualRevision,
    string EntityOccurrence, NbwNodeKind Kind,
    IReadOnlyList<NbwField> Fields, NbwUnitProfile? Display, IReadOnlyList<NbwEdit> Edits,
    IReadOnlyList<string> LabelScope, string TargetEngineProfile, bool EditConsented);

public sealed record NbwModelChangeSet(IReadOnlyList<string> Fields, IReadOnlyList<string> CanonicalValues,
    bool ConvertedOnce, string RevisionAfter, string Journal);
public sealed record NbwLabelChangeSet(IReadOnlyList<string> Labels, string Journal, bool WritesModel);

public sealed record NbwResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, string? ModelId,
    IReadOnlyList<NbwFieldProjection> Projection, NbwModelChangeSet? ModelChanges, NbwLabelChangeSet? LabelChanges,
    IReadOnlyList<VwbDiagnostic> Diagnostics, IReadOnlyList<VwbResidual> Residuals, IReadOnlyList<VwbLoss> Losses,
    bool RawUnitPresencePreserved, bool DisplayConversionProjectionOnly, bool UnitConvertedExactlyOnce,
    bool LabelSelectionWritesModel, bool ModelAndLabelSeparateReceipts, bool HydraulicResultsStale,
    bool OriginalPreserved, string ModelReceipt, string LabelReceipt, string Manifest,
    string Provenance, string CommitState);

public static class NetBrowserEngine
{
    public static NbwResult Run(NbwRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diags = new List<VwbDiagnostic>();
        var residuals = new List<VwbResidual>();
        var losses = new List<VwbLoss>();
        var fields = req.Fields ?? new List<NbwField>();
        var edits = req.Edits ?? new List<NbwEdit>();
        var labels = req.LabelScope ?? new List<string>();
        var cands = (req.BindingCandidates ?? new List<string>()).Where(c2 => !string.IsNullOrWhiteSpace(c2)).ToList();

        if (cands.Count == 0)
            errors.Add("MISSING_BINDING: model binding 후보 없음 — 안정 ID 확정 불가.");
        else if (cands.Count > 1)
            errors.Add($"AMBIGUOUS_BINDING: model binding 후보 {cands.Count}건 — 임의 선택 금지, 사용자 확정 필요.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE_MODEL: model revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (fields.Count == 0) errors.Add("INVALID_PAYLOAD: typed field 없음 — kind별 projection 불가.");
        if (string.IsNullOrWhiteSpace(req.TargetEngineProfile))
            errors.Add("UNRESOLVED_PROFILE: 대상 engine profile 미확인 — 검증·기록 보류.");
        if (errors.Count > 0) return Refused(errors);

        string modelId = cands[0];
        steps.Add($"NetBrowser · model '{modelId}' rev {req.ActualRevision} · {req.Kind} @ '{req.EntityOccurrence}' · field {fields.Count} · 표시단위 {req.Display?.ModelFlowUnit}→{req.Display?.DisplayFlowUnit}(×{req.Display?.DisplayFactor}) · 편집 {edits.Count} · 라벨 {labels.Count} · profile {req.TargetEngineProfile}.");
        steps.Add("**binding 확정 → kind별 field의 raw/unit/presence 보존** — 표시 변환은 projection만 바꾼다.");
        steps.Add("**편집은 명시 입력 단위에서 canonical로 1회 변환**, 라벨 선택은 수리 모델을 쓰지 않는다(별도 receipt).");

        var proj = new List<NbwFieldProjection>();
        foreach (var f in fields.Where(f => f != null))
        {
            string role = f.Role switch
            {
                NbwFieldRole.MODEL_VALUE => "MODEL_VALUE",
                NbwFieldRole.DISPLAY_ONLY => "DISPLAY_ONLY",
                NbwFieldRole.LABEL_TEXT => "LABEL_TEXT",
                _ => "UNIT_ROLE_UNKNOWN",
            };
            if (f.Role == NbwFieldRole.UNIT_ROLE_UNKNOWN)
                diags.Add(new VwbDiagnostic("UNIT_ROLE_UNKNOWN", f.Name,
                    "field 단위 역할 미확정 — canonical 확정 불가, 해당 field 기록 보류"));
            string? canonical = f.Present ? f.Raw : null;
            string? display = null, dispUnit = null;
            if (f.Present && f.Role == NbwFieldRole.MODEL_VALUE && req.Display != null
                && string.Equals(f.Unit, req.Display.ModelFlowUnit, StringComparison.OrdinalIgnoreCase)
                && double.TryParse(f.Raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var dv))
            {
                display = (dv * req.Display.DisplayFactor).ToString("G12", CultureInfo.InvariantCulture);
                dispUnit = req.Display.DisplayFlowUnit;
            }
            proj.Add(new NbwFieldProjection(f.Name, f.Raw, f.Present, f.Unit, canonical, display, dispUnit, role));
        }

        bool convertedOnce = true;
        var modelFields = new List<string>();
        var modelVals = new List<string>();
        foreach (var ed in edits.Where(ed => ed != null))
        {
            var baseField = fields.FirstOrDefault(f => f != null && f.Name == ed.Field);
            if (baseField == null)
            {
                errors.Add($"INVALID_PAYLOAD: 편집 대상 field '{ed.Field}'가 이 {req.Kind}에 없음.");
                continue;
            }
            if (baseField.Role != NbwFieldRole.MODEL_VALUE)
            {
                errors.Add($"INVALID_TARGET: '{ed.Field}'는 {baseField.Role} — 모델 값 편집 대상 아님(라벨은 별도 계획).");
                continue;
            }
            if (baseField.Role == NbwFieldRole.UNIT_ROLE_UNKNOWN ||
                string.IsNullOrWhiteSpace(ed.InputUnit))
            {
                errors.Add($"UNIT_ROLE_UNKNOWN: '{ed.Field}' 입력 단위 미명시 — 변환 금지.");
                continue;
            }
            if (!double.TryParse(ed.InputValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
            {
                errors.Add($"INVALID_PAYLOAD: '{ed.Field}' 값 '{ed.InputValue}' 파싱 불가.");
                continue;
            }
            double canon;
            if (string.Equals(ed.InputUnit, baseField.Unit, StringComparison.OrdinalIgnoreCase)) canon = v;
            else if (req.Display != null && string.Equals(ed.InputUnit, req.Display.DisplayFlowUnit, StringComparison.OrdinalIgnoreCase)
                     && string.Equals(baseField.Unit, req.Display.ModelFlowUnit, StringComparison.OrdinalIgnoreCase))
                canon = v / req.Display.DisplayFactor;
            else
            {
                errors.Add($"UNIT_ROLE_UNKNOWN: '{ed.Field}' 입력 단위 '{ed.InputUnit}' ↔ 모델 단위 '{baseField.Unit}' 변환 근거 없음.");
                continue;
            }
            modelFields.Add(ed.Field);
            modelVals.Add(canon.ToString("G12", CultureInfo.InvariantCulture));
        }

        if (edits.Count > 0 && !req.EditConsented)
        {
            losses.Add(new VwbLoss("MODEL", "EDIT_NOT_CONSENTED", "편집 동의 없음 — 계획만"));
        }

        var labelChanges = new NbwLabelChangeSet(labels, labels.Count == 0 ? "NONE" : "LABEL_JOURNAL_SEPARATE", false);
        if (labels.Count > 0)
            residuals.Add(new VwbResidual("SELECTION_IS_NOT_WRITE", "LABEL",
                "라벨 선택·갱신은 CAD 표현 변경이며 수리 모델을 쓰지 않는다"));

        bool willWrite = modelFields.Count > 0 && req.EditConsented;
        var modelChanges = new NbwModelChangeSet(modelFields, modelVals, convertedOnce,
            willWrite ? req.ExpectedRevision + "+1" : req.ExpectedRevision, "MODEL_JOURNAL_SEPARATE");
        bool stale = willWrite;

        residuals.Add(new VwbResidual("FIELD_PROJECTION", "MODEL",
            $"field {proj.Count}건 — raw/unit/presence 보존, UNIT_ROLE_UNKNOWN {diags.Count(d2 => d2.Kind == "UNIT_ROLE_UNKNOWN")}건"));
        if (req.Display != null)
            residuals.Add(new VwbResidual("DISPLAY_UNIT_ONLY", "MODEL",
                $"표시 변환 {req.Display.ModelFlowUnit}→{req.Display.DisplayFlowUnit} ×{req.Display.DisplayFactor}는 projection에만 적용"));
        residuals.Add(new VwbResidual("MODEL_LABEL_SEPARATE", "MODEL",
            "model 변경과 라벨 변경은 별도 저널·별도 receipt"));
        if (stale)
            residuals.Add(new VwbResidual("RESULTS_STALE", "MODEL",
                "수리 결과는 불변이며 수정 revision에 대해 stale — 자동 재계산 금지"));

        losses.Add(new VwbLoss("MODEL", "ORIGINAL_BEFORE_IMAGE_KEPT", "편집 전 원본 field·라벨 before-image 보존"));
        losses.Add(new VwbLoss("MODEL", "NO_AUTO_RECALC", "수정 후 수리 결과 자동 재계산 없음(외부 solver 계약)"));

        steps.Add($"projection {proj.Count}건 · 편집 대상 {modelFields.Count}건(1회 변환 {convertedOnce}) · 라벨 {labels.Count}건 · 결과 stale {stale}.");

        return Finish(req, steps, errors, modelId, proj, modelChanges, labelChanges, diags, residuals, losses,
            convertedOnce, stale);
    }

    private static NbwResult Finish(NbwRequest req, List<string> steps, List<string> errors, string modelId,
        List<NbwFieldProjection> proj, NbwModelChangeSet? modelChanges, NbwLabelChangeSet? labelChanges,
        List<VwbDiagnostic> diags, List<VwbResidual> residuals, List<VwbLoss> losses,
        bool convertedOnce, bool stale)
    {
        var prov = new StringBuilder();
        prov.AppendLine("[G-307 NETBROWSER PROVENANCE]");
        prov.AppendLine("binding_resolved_or_explicit=TRUE");
        prov.AppendLine("typed_field_projection_raw_unit_presence_preserved=TRUE");
        prov.AppendLine("display_conversion_is_projection_only=TRUE");
        prov.AppendLine("model_unit_distinct_from_display_unit=TRUE");
        prov.AppendLine("edit_unit_converted_to_canonical_once=" + (convertedOnce ? "TRUE" : "FALSE"));
        prov.AppendLine("label_selection_writes_model=FALSE");
        prov.AppendLine("model_and_label_changed_separately_journaled=TRUE");
        prov.AppendLine("hydraulic_results_immutable_and_stale=" + (stale ? "TRUE" : "FALSE"));
        prov.AppendLine("original_preserved_until_scoped_write=TRUE");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=LC310606-NODE|TECH-EPANET-VERSION-001|TECH-HOST-001|TECH-UNIT-001|E14-T01|E14-T06|E14-T07|H13-T03|H13-T05");

        var manifest = new StringBuilder();
        manifest.AppendLine("[NETBROWSER MANIFEST]");
        manifest.AppendLine("model=" + modelId + "@" + req.ExpectedRevision);
        manifest.AppendLine("kind=" + req.Kind);
        manifest.AppendLine("occurrence=" + req.EntityOccurrence);
        manifest.AppendLine("engine_profile=" + req.TargetEngineProfile);
        manifest.AppendLine("fields=" + proj.Count + " edits=" + (modelChanges?.Fields.Count ?? 0) + " labels=" + (labelChanges?.Labels.Count ?? 0));
        manifest.AppendLine("revision_after=" + (modelChanges?.RevisionAfter ?? "NONE"));
        manifest.AppendLine("display_profile=" + (req.Display == null ? "NONE" :
            req.Display.ModelFlowUnit + "->" + req.Display.DisplayFlowUnit + "x" + req.Display.DisplayFactor.ToString("G6", CultureInfo.InvariantCulture)));
        foreach (var pr in proj)
            manifest.AppendLine($"proj {pr.Name} raw='{pr.Raw}' present={pr.Present} unit={pr.CanonicalUnit} canonical={pr.CanonicalValue ?? "NULL"} display={pr.DisplayValue ?? "NULL"}{(pr.DisplayUnit == null ? "" : " " + pr.DisplayUnit)} role={pr.Role}");
        foreach (var d2 in diags) manifest.AppendLine("diag " + d2.Kind + ":" + d2.Tag);
        manifest.AppendLine("commit_state=" + CommitStateOf(modelChanges, req));

        var modelReceipt = "[G-307 MODEL RECEIPT]\nmodel=" + modelId + "@" + (modelChanges?.RevisionAfter ?? "NONE")
            + "\nfields=" + string.Join(";", modelChanges?.Fields ?? new List<string>())
            + "\nvalues=" + string.Join(";", modelChanges?.CanonicalValues ?? new List<string>())
            + "\nconverted_once=" + ((modelChanges?.ConvertedOnce ?? true) ? "TRUE" : "FALSE")
            + "\nwrite_scope=SELECTED_MODEL_FIELDS_ONLY\nresult_stale_after_edit=" + (stale ? "TRUE" : "FALSE")
            + "\nauto_recalc=FALSE\nrecovery=READBACK_MODEL_AND_COMPARE_RECEIPT_BEFORE_RETRY";

        var labelReceipt = "[G-307 LABEL RECEIPT]\nlabels=" + string.Join(";", labelChanges?.Labels ?? new List<string>())
            + "\nwrites_model=FALSE\nwrite_scope=SELECTED_LABELS_ONLY\njournal=LABEL_JOURNAL_SEPARATE"
            + "\nhost_effect=UNKNOWN";

        return new NbwResult(steps, errors, modelId, proj, modelChanges, labelChanges, diags, residuals, losses,
            true, true, convertedOnce, false, true, stale, true, modelReceipt, labelReceipt, manifest.ToString(),
            prov.ToString(), CommitStateOf(modelChanges, req));
    }

    private static string CommitStateOf(NbwModelChangeSet? m, NbwRequest req)
    {
        if (m == null || m.Fields.Count == 0) return "QUERIED(no edit)";
        return req.EditConsented
            ? "NOT_APPLIED(model+label plans; host write pending)"
            : "NOT_APPLIED(plan only; edit not consented)";
    }

    private static NbwResult Refused(List<string> errors) =>
        new(new List<string>(), errors, null, new List<NbwFieldProjection>(), null, null,
            new List<VwbDiagnostic>(), new List<VwbResidual>(), new List<VwbLoss>(),
            true, true, true, false, true, false, true, "", "", "result=REFUSED no_change=TRUE",
            "binding_or_payload_refused=TRUE", "REFUSED");
}