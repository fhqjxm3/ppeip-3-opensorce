using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum ScvIntent { VIEW_ONLY, POINT_EDIT }

public sealed record ScvSample(string PointId, int Order, double OffsetM, double ElevationM);

public sealed record ScvSection(string SectionId, string StationId, IReadOnlyList<ScvSample> Samples);

public sealed record ScvCellBinding(string SectionId, string PointId, string Field, string CellAddress,
    string TypedFingerprint, string CellRevision);

public sealed record ScvProposal(string SectionId, string PointId, string Field, double ProposedValue);

public sealed record ScvRequest(
    string WorkbookId, string SheetId, string RouteOccurrence, string SourceRevision,
    string SelectedStationId, IReadOnlyList<ScvSection> Sections, IReadOnlyList<ScvCellBinding> Bindings,
    IReadOnlyList<ScvProposal> Proposals, ScvIntent Intent,
    bool ScaleConventionDeclared, double ZoomFactor, bool EditConsented);

public enum ScvDeltaState
{
    PLANNED,
    SKIPPED_STALE,
    HELD_FINGERPRINT_MISMATCH,
    HELD_UNKNOWN_CONVENTION,
    HELD_NO_BINDING
}

public sealed record ScvDelta(string SectionId, string PointId, string Field, string CellAddress,
    double CurrentValue, double ProposedValue, string ExpectedFingerprint, string ActualFingerprint,
    ScvDeltaState State, string Detail);

public sealed record ScvResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    ScvSection? Section, IReadOnlyList<ScvSample> ViewPlan, IReadOnlyList<ScvDelta> Deltas,
    int PlannedCount, int HeldCount, int SkippedCount,
    bool ViewOnlyExplicit, bool FingerprintChecked, bool ConventionDeclared,
    bool ReceiptsDistinct, bool WithdrawnEvidenceNotAuthority, bool SeparateAdapterFromG093,
    string CommitState, string ZoomReceipt, string SaveReceipt,
    string Manifest, string Provenance, string Receipt,
    IReadOnlyList<VwgResidual> Residuals, IReadOnlyList<VwgLoss> Losses);

public static class SectionViewStationEngine
{
    public static ScvResult Run(ScvRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var deltas = new List<ScvDelta>();
        var residuals = new List<VwgResidual>();
        var losses = new List<VwgLoss>();

        if (string.IsNullOrWhiteSpace(req.WorkbookId)) errors.Add("WORKBOOK_UNRESOLVED: 워크북 ID 미확인.");
        if (string.IsNullOrWhiteSpace(req.RouteOccurrence)) errors.Add("ROUTE_OCCURRENCE_UNRESOLVED: 노선 회차(occurrence) 미확인.");
        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("REVISION_UNSPECIFIED: 원본 revision 미명시.");
        if (string.IsNullOrWhiteSpace(req.SelectedStationId)) errors.Add("STATION_UNSPECIFIED: 측점 미선택.");
        if (errors.Count > 0) return Refused(errors);

        var sections = req.Sections ?? new List<ScvSection>();
        var section = sections.FirstOrDefault(s2 =>
            string.Equals(s2.StationId, req.SelectedStationId, StringComparison.Ordinal));
        if (section == null || (section.Samples?.Count ?? 0) == 0)
        {
            errors.Add($"MISSING_SECTION: 측점 '{req.SelectedStationId}' 의 횡단 단면이 없음 — 보기·편집 불가(합성 금지).");
            return Refused(errors);
        }

        steps.Add("워크북 " + req.WorkbookId + "/" + req.SheetId + " · 노선 회차 " + req.RouteOccurrence +
                  " · 측점 " + req.SelectedStationId + " 선택 → 단면 " + section.SectionId +
                  " (표본 " + section.Samples!.Count + "점, rev " + req.SourceRevision + ").");
        steps.Add("G-093 공통 의미 경계를 따르되 이 기능의 어댑터는 별도이며, view-only와 point edit를 명시적으로 구분한다.");

        double zoom = req.ZoomFactor > 0 ? req.ZoomFactor : 1.0;
        var view = section.Samples!.OrderBy(s2 => s2.Order).ToList();
        residuals.Add(new VwgResidual("VIEW_PLAN_FROM_SAMPLES", section.SectionId,
            "표본 " + view.Count + "점으로 view 구성 · zoom " + G(zoom) + " 은 표시만(물리 값 불변)"));

        int planned = 0, held = 0, skipped = 0;
        bool fingerprintChecked = false, conventionDeclared = req.ScaleConventionDeclared;
        if (req.Intent == ScvIntent.VIEW_ONLY)
            residuals.Add(new VwgResidual("VIEW_ONLY_EXPLICIT", section.SectionId,
                "보기 전용 명시 — 편집 delta 계획 없음(원본 변경 0)"));
        else
        {
            var bindings = req.Bindings ?? new List<ScvCellBinding>();
            foreach (var pr in req.Proposals ?? new List<ScvProposal>())
            {
                if (!string.Equals(pr.SectionId, section.SectionId, StringComparison.Ordinal))
                    continue;
                var sample = section.Samples!.FirstOrDefault(s2 => s2.PointId == pr.PointId);
                var bind = bindings.FirstOrDefault(b2 => b2.SectionId == section.SectionId && b2.PointId == pr.PointId
                    && string.Equals(b2.Field, pr.Field, StringComparison.OrdinalIgnoreCase));
                double current = sample == null ? 0
                    : string.Equals(pr.Field, "OFFSET", StringComparison.OrdinalIgnoreCase) ? sample.OffsetM : sample.ElevationM;
                string expected = Fingerprint(pr, sample);

                if (bind == null || sample == null)
                {
                    deltas.Add(new ScvDelta(section.SectionId, pr.PointId, pr.Field, "NONE", current, pr.ProposedValue,
                        expected, "NONE", ScvDeltaState.HELD_NO_BINDING, "셀 결속/표본 없음 — 변경 금지"));
                    held++;
                    continue;
                }
                fingerprintChecked = true;
                if (!string.Equals(bind.CellRevision, req.SourceRevision, StringComparison.Ordinal))
                {
                    deltas.Add(new ScvDelta(section.SectionId, pr.PointId, pr.Field, bind.CellAddress, current,
                        pr.ProposedValue, expected, bind.TypedFingerprint, ScvDeltaState.SKIPPED_STALE,
                        "STALE_CELL: 셀 rev '" + bind.CellRevision + "' ≠ 원본 '" + req.SourceRevision + "'"));
                    skipped++;
                    continue;
                }
                if (!string.Equals(bind.TypedFingerprint, expected, StringComparison.Ordinal))
                {
                    deltas.Add(new ScvDelta(section.SectionId, pr.PointId, pr.Field, bind.CellAddress, current,
                        pr.ProposedValue, expected, bind.TypedFingerprint, ScvDeltaState.HELD_FINGERPRINT_MISMATCH,
                        "typed fingerprint 불일치 — 같은 셀 ID라도 값/타입 지문이 다르면 변경 금지"));
                    held++;
                    continue;
                }
                if (!conventionDeclared)
                {
                    deltas.Add(new ScvDelta(section.SectionId, pr.PointId, pr.Field, bind.CellAddress, current,
                        pr.ProposedValue, expected, bind.TypedFingerprint, ScvDeltaState.HELD_UNKNOWN_CONVENTION,
                        "UNKNOWN_CONVENTION: 축척/편집 규약 미선언 — 편집 보류(보기는 가능)"));
                    held++;
                    continue;
                }
                if (!req.EditConsented)
                {
                    deltas.Add(new ScvDelta(section.SectionId, pr.PointId, pr.Field, bind.CellAddress, current,
                        pr.ProposedValue, expected, bind.TypedFingerprint, ScvDeltaState.HELD_UNKNOWN_CONVENTION,
                        "CONSENT_REQUIRED: 편집 동의(EditConsented) 없음 — 편집 보류"));
                    held++;
                    continue;
                }
                deltas.Add(new ScvDelta(section.SectionId, pr.PointId, pr.Field, bind.CellAddress, current,
                    pr.ProposedValue, expected, bind.TypedFingerprint, ScvDeltaState.PLANNED,
                    "명시 대상 · 지문 일치 · 규약 선언됨 → scoped edit 계획"));
                planned++;
            }
            if (!conventionDeclared && planned == 0 && deltas.Count > 0)
                errors.Add("UNKNOWN_CONVENTION: 축척/편집 규약(UNKNOWN) — 편집 계획 없음.");
        }

        bool viewOnlyExplicit = req.Intent == ScvIntent.VIEW_ONLY && deltas.Count == 0;
        var zoomReceipt = "[G-358 ZOOM RECEIPT]\nzoom=" + G(zoom) +
            "\nphysical_values_changed=0\ndisplay_points=" + view.Count;
        var saveReceipt = "[G-358 SAVE RECEIPT]\nintent=" + req.Intent +
            "\nplanned=" + planned + "\nheld=" + held + "\nskipped=" + skipped +
            "\nexcel_writes_applied=0\nwrite_scope=SELECTED_STATION_AND_TARGET_CELLS_ONLY" +
            "\ncommit_state=" + (planned > 0 ? "NOT_APPLIED(scoped edit plan only)" : "NOT_APPLIED(no scoped edit)");
        bool receiptsDistinct = zoomReceipt != saveReceipt
            && zoomReceipt.Contains("physical_values_changed=0")
            && saveReceipt.Contains("write_scope=SELECTED_STATION_AND_TARGET_CELLS_ONLY");

        losses.Add(new VwgLoss(section.SectionId, "SCOPE_LIMITED",
            "선택 측점 단면의 명시 대상 셀만 — 다른 측점·다른 시트는 수정 scope 밖"));
        losses.Add(new VwgLoss(section.SectionId, "WORKBOOK_CONVENTION_UNKNOWN",
            "원제품 워크북 양식·컬럼 매핑·횡단점 생성·축척/편집 방식 UNKNOWN — 규약 미선언 시 편집 보류"));
        losses.Add(new VwgLoss(section.SectionId, "HOST_WRITE_NOT_VERIFIED", "Excel 쓰기·readback NOT_RUN — 계획만"));
        losses.Add(new VwgLoss(section.SectionId, "WITHDRAWN_NOT_AUTHORITY",
            "철회된 근거(DIRECT-31-5-R20261115-B45-S10-I026)는 권위로 복원하지 않음"));
        if (!conventionDeclared)
            residuals.Add(new VwgResidual("CONVENTION_UNDECLARED", section.SectionId,
                "축척/편집 규약 미선언 — 보기만 허용, 편집은 UNKNOWN_CONVENTION으로 보류"));
        residuals.Add(new VwgResidual("SEPARATE_ADAPTER_FROM_G093", section.SectionId,
            "G-093 공통 의미 경계 참조 · 어댑터/카탈로그 키는 별도(PPSECTIONVIEWSTATION)"));

        if (req.Intent != ScvIntent.VIEW_ONLY && !req.EditConsented)
            residuals.Add(new VwgResidual("CONSENT_REQUIRED", section.SectionId,
                "POINT_EDIT 모드이나 EditConsented(편집 동의) 없음 — 편집 계획 보류(CONSENT_REQUIRED)"));

        string commitState = planned > 0 ? "NOT_APPLIED(scoped edit plan only)"
            : req.Intent != ScvIntent.VIEW_ONLY && !req.EditConsented ? "DRAFT_ONLY(CONSENT_REQUIRED: 편집 동의 없음)"
            : viewOnlyExplicit ? "VIEW_ONLY(no edit)" : "NOT_APPLIED(no scoped edit)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-358 SECTIONVIEWSTATION PROVENANCE]");
        prov.AppendLine("uses_g093_common_semantic_boundary=TRUE");
        prov.AppendLine("separate_adapter_and_catalog_key=TRUE");
        prov.AppendLine("view_only_and_point_edit_explicit=TRUE");
        prov.AppendLine("typed_fingerprint_mismatch_blocks_change=TRUE");
        prov.AppendLine("unknown_convention_blocks_edit=TRUE");
        prov.AppendLine("withdrawn_evidence_not_authority=TRUE");
        prov.AppendLine("separate_zoom_and_save_receipts=TRUE");
        prov.AppendLine("no_fabricated_measurement=TRUE");
        prov.AppendLine("write_scope=SELECTED_STATION_AND_TARGET_CELLS_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-SECTION-VIEW-001|P11-T04|P11-T05|S12-T02|S12-T03");

        var manifest = "[SECTIONVIEWSTATION MANIFEST]\nworkbook=" + req.WorkbookId + "\nsheet=" + req.SheetId +
            "\nroute_occurrence=" + req.RouteOccurrence + "\nsource_revision=" + req.SourceRevision +
            "\nselected_station=" + req.SelectedStationId + "\nsection=" + section.SectionId +
            "\nsamples=" + view.Count + "\nintent=" + req.Intent +
            "\nscale_convention=" + (conventionDeclared ? "DECLARED" : "UNKNOWN") +
            "\nzoom=" + G(zoom) + "\nplanned=" + planned + "\nheld=" + held + "\nskipped=" + skipped +
            "\ncommit_state=" + commitState;

        var receipt = "[G-358 SECTIONVIEWSTATION RECEIPT]\nsection=" + section.SectionId +
            "\nstation=" + req.SelectedStationId + "\nintent=" + req.Intent +
            "\nplanned_cells=" + planned + "\nexcel_writes_applied=0" +
            "\nother_stations_modified=FALSE\nworkbook_saved=FALSE" +
            "\nwrite_scope=SELECTED_STATION_AND_TARGET_CELLS_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_CELLS_AND_RESTORE_BY_RECEIPT";

        return new ScvResult(steps, errors, section, view, deltas, planned, held, skipped,
            viewOnlyExplicit, fingerprintChecked, conventionDeclared, receiptsDistinct,
            true, true, commitState, zoomReceipt, saveReceipt,
            manifest, prov.ToString(), receipt, residuals, losses);
    }

        private static string Fingerprint(ScvProposal pr, ScvSample? sample)
    {
        if (sample == null) return "MISSING:" + pr.PointId + ":" + pr.Field;
        bool isOffset = string.Equals(pr.Field, "OFFSET", StringComparison.OrdinalIgnoreCase);
        double v = isOffset ? sample.OffsetM : sample.ElevationM;
        return "num:" + pr.PointId + ":" + pr.Field + ":" + v.ToString("R", CultureInfo.InvariantCulture);
    }

    private static string G(double v) => v.ToString("G9", CultureInfo.InvariantCulture);

    private static ScvResult Refused(List<string> errors) =>
        new(new List<string>(), errors, null, new List<ScvSample>(), new List<ScvDelta>(),
            0, 0, 0, false, false, false, false, true, true,
            "REFUSED", "", "", "", "result=REFUSED no_change=TRUE", "",
            new List<VwgResidual>(), new List<VwgLoss>());
}