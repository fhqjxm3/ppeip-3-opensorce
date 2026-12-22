using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum MprSeries { GROUND, INVERT, CROWN }

public enum MprSlopeConvention { FORWARD_RISE, DOWNSTREAM_FALL }

public sealed record MprLevel(
    double Station, double? RawGround, double? RawInvert, double? RawCrown,
    double? ProposedGround, double? ProposedInvert, string Provenance);

public sealed record MprSheet(string SheetId, string SchemaId, string Revision, IReadOnlyList<MprLevel> Levels);

public sealed record MprLayout(
    SpfMode Mode, double HorizontalScale, double VerticalScale, double PaperUnitMm,
    double OriginX, double OriginY, int Direction, double RefStation, double RefElevation,
    string NamespacePrefix, string FramePolicy, double? MinCover);

public sealed record MprRequest(
    string WorkbookId, IReadOnlyList<MprSheet> Sheets, string SettingsSnapshot, MprLayout Layout,
    string ChainId, string Datum, string Unit, MprSlopeConvention Convention, int MinSheetsRequired,
    string ExpectedRevision, string ActualRevision);

public sealed record MprSlope(
    string SheetId, double StationFrom, double StationTo, double SignedRatio,
    string SignedPercent, string Convention, string Kind);

public sealed record MprSheetOutcome(
    string SheetId, string Status, IReadOnlyList<string> Errors, IReadOnlyList<string> Diagnostics,
    int GroundPoints, int InvertPoints, int CrownPoints, int CoverKnown, int CoverUnknown, int Infeasible,
    IReadOnlyList<string> EntityIds, string Namespace, string FrameId);

public sealed record MprResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<MprSheetOutcome> SheetOutcomes,
    IReadOnlyList<MprSlope> Slopes, IReadOnlyList<string> CoverDiagnostics, string BatchStatus,
    int FrameCount, IReadOnlyList<string> EntityIds, string Manifest, string ResultRevision,
    IReadOnlyList<string> Diagnostics, bool RawProposedSeparated, bool GradeSignedIndependent,
    bool InvertCrownSeriesKeptDistinct, bool CoverUsesOuterCrownOnly, bool RouteRevisionFrozen,
    bool AutoAdjustmentNeverWritesRaw, string Provenance, string Receipt);

public static class MultiProfileEngine
{
    public static MprResult Run(MprRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var outcomes = new List<MprSheetOutcome>();
        var slopes = new List<MprSlope>();
        var coverDiag = new List<string>();
        var allIds = new List<string>();

        var layoutIn = req.Layout;
        var lay = layoutIn ?? new MprLayout(SpfMode.STANDARD, 0, 0, 0, 0, 0, 1, 0, 0, "", "", null);
        var sheets = req.Sheets ?? new List<MprSheet>();

        if (string.IsNullOrWhiteSpace(req.WorkbookId)) errors.Add("WORKBOOK_ID_REQUIRED: 활성 통합문서 명시.");
        if (string.IsNullOrWhiteSpace(req.SettingsSnapshot)) errors.Add("SETTINGS_SNAPSHOT_REQUIRED: 설정 스냅샷 명시.");
        if (string.IsNullOrWhiteSpace(req.ChainId)) errors.Add("CHAIN_REQUIRED: 노선 binding 명시.");
        if (string.IsNullOrWhiteSpace(req.Datum)) errors.Add("DATUM_UNKNOWN: 표고 기준면 명시 없이는 계산 경로 없음.");
        if (string.IsNullOrWhiteSpace(req.Unit)) errors.Add("UNIT_UNKNOWN: 단위 명시 없이는 계산 경로 없음.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"REVISION_CONFLICT: expected '{req.ExpectedRevision}' actual '{req.ActualRevision}' — 재대조.");
        if (layoutIn == null) errors.Add("SETTINGS_REQUIRED: layout 객체 없음(축척·삽입점·방향·기준점·도곽 정책).");
        if (lay.HorizontalScale <= 0 || lay.VerticalScale <= 0) errors.Add("INVALID_SCALE: H/V 축척 분모는 양수(0/음수 거부).");
        if (lay.Direction != 1 && lay.Direction != -1) errors.Add("INVALID_DIRECTION: 삽입 방향은 +1/-1만(추정 금지).");
        if (lay.PaperUnitMm <= 0) errors.Add("PAPER_UNIT_REQUIRED: 용지 단위 환산계수 q 양수 명시.");

        bool framePerSheet = lay.FramePolicy == "PER_SHEET";
        if (!framePerSheet && lay.FramePolicy != "NONE")
            errors.Add("POLICY_UNSET: 도곽(FramePolicy)은 PER_SHEET 또는 NONE을 명시해야 한다.");

        if (req.MinSheetsRequired < 1)
            errors.Add("CARDINALITY_POLICY_UNSET: MULTI 최소 시트 수(MinSheetsRequired)를 명시해야 한다(1 이상).");
        else if (sheets.Count < req.MinSheetsRequired)
            errors.Add($"WRONG_CARDINALITY: MULTI 최소 {req.MinSheetsRequired}시트 필요(현재 {sheets.Count}). SINGLE은 별도 명령.");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(다중 시트·layout·revision·도곽 정책 확인).");
            return new MprResult(steps, errors, outcomes, slopes, coverDiag, "FAILED", 0, allIds, "",
                req.ActualRevision ?? "", diag, true, true, true, true, false, true, "", "result=REFUSED no_change=TRUE");
        }

        string prefix = string.IsNullOrWhiteSpace(lay.NamespacePrefix)
            ? req.WorkbookId + "/MULTI" : lay.NamespacePrefix;
        bool coveredKnown = false, coveredUnknown = false, infeasible = false, partial = false, failed = false;

        for (int si = 0; si < sheets.Count; si++)
        {
            var sheet = sheets[si];
            var sheetErrors = new List<string>();
            var sheetDiag = new List<string>();
            var frameId = framePerSheet ? prefix + ":FRAME:" + si.ToString("D2", CultureInfo.InvariantCulture) : "";
            var ns = prefix + ":" + sheet.SheetId;

            if (string.IsNullOrWhiteSpace(sheet.SheetId) || string.IsNullOrWhiteSpace(sheet.SchemaId))
                sheetErrors.Add("SCHEMA_MISMATCH: 시트 schema/ID 미확정.");
            if (!string.IsNullOrWhiteSpace(sheet.Revision) && !string.IsNullOrWhiteSpace(req.ExpectedRevision)
                && sheet.Revision != req.ExpectedRevision)
                sheetErrors.Add($"REVISION_CONFLICT: 시트 '{sheet.SheetId}' revision '{sheet.Revision}' ≠ expected '{req.ExpectedRevision}'.");

            var levels = sheet.Levels ?? new List<MprLevel>();
            if (levels.Count == 0) sheetErrors.Add("MISSING_SAMPLE: 시트 종단 측점 없음.");

            int gPts = 0, iPts = 0, cPts = 0, covKnown = 0, covUnknown = 0, infeas = 0;
            var ids = new List<string>();

            if (sheetErrors.Count == 0)
            {
                var settings = new SpfSettings(lay.Mode, lay.HorizontalScale, lay.VerticalScale, lay.PaperUnitMm,
                    lay.OriginX, lay.OriginY, lay.Direction, lay.RefStation, lay.RefElevation, ns);

                SpfResult SeriesPlan(MprSeries which, Func<MprLevel, double?> pick)
                {
                    var smp = levels.Select(l => new SpfSample(l.Station, pick(l), which.ToString())).ToList();
                    return SingleProfileEngine.Run(new SpfRequest(req.WorkbookId, new List<SpfSheet> { new SpfSheet(sheet.SheetId, sheet.SchemaId, sheet.Revision ?? "") },
                        req.SettingsSnapshot, settings, smp, req.ChainId, req.Datum, req.Unit, req.ExpectedRevision, req.ActualRevision));
                }

                var gPlan = SeriesPlan(MprSeries.GROUND, l => l.RawGround);
                var iPlan = SeriesPlan(MprSeries.INVERT, l => l.RawInvert);
                var cPlan = SeriesPlan(MprSeries.CROWN, l => l.RawCrown);
                gPts = gPlan.Points.Count; iPts = iPlan.Points.Count; cPts = cPlan.Points.Count;
                if (gPlan.Errors.Count > 0 || iPlan.Errors.Count > 0 || cPlan.Errors.Count > 0)
                {
                    foreach (var er in gPlan.Errors.Concat(iPlan.Errors).Concat(cPlan.Errors).Distinct())
                        sheetErrors.Add("SERIES_PLAN_REFUSED: " + er);
                }
                else
                {
                    ids.AddRange(gPlan.EntityIds); ids.AddRange(iPlan.EntityIds); ids.AddRange(cPlan.EntityIds);
                    if (ids.Count == 0) ids.Add(ns + ":SPF:NONE");
                }

                foreach (var l in levels.OrderBy(x => x.Station))
                {
                    if (!l.RawGround.HasValue || !l.RawCrown.HasValue)
                    {
                        if (l.RawGround.HasValue && !l.RawCrown.HasValue)
                        {
                            covUnknown++;
                            coverDiag.Add($"COVER_UNKNOWN: 시트 '{sheet.SheetId}' station {l.Station:F3} 외관 제원 불명 — 피복 null(값 생성 금지).");
                        }
                        continue;
                    }
                    covKnown++;
                    double cover = l.RawGround.Value - l.RawCrown.Value;
                    if (lay.MinCover.HasValue && cover < lay.MinCover.Value)
                    {
                        infeas++;
                        coverDiag.Add($"CONSTRAINT_INFEASIBLE: 시트 '{sheet.SheetId}' station {l.Station:F3} 피복 {cover:F3} < 최소 {lay.MinCover.Value:F3}.");
                    }
                }

                var invertValid = levels.Where(l => l.RawInvert.HasValue).OrderBy(l => l.Station).ToList();
                for (int k = 1; k < invertValid.Count; k++)
                {
                    double d0 = invertValid[k - 1].Station, d1 = invertValid[k].Station;
                    double len = Math.Abs(d1 - d0);
                    if (len <= 0) { sheetDiag.Add($"ZERO_DISTANCE: 시트 '{sheet.SheetId}' station {d0:F3} 구간 길이 0 — 구배 미산출."); continue; }
                    double rise = (invertValid[k].RawInvert!.Value - invertValid[k - 1].RawInvert!.Value) / (d1 - d0);
                    double signed = req.Convention == MprSlopeConvention.FORWARD_RISE ? rise : -rise;
                    slopes.Add(new MprSlope(sheet.SheetId, d0, d1, signed,
                        (signed * 100).ToString("F3", CultureInfo.InvariantCulture) + "%",
                        req.Convention.ToString(), "INVERT"));
                }

                foreach (var l in levels)
                {
                    bool adj = (l.ProposedGround.HasValue && l.RawGround.HasValue && Math.Abs(l.ProposedGround.Value - l.RawGround.Value) > 1e-12)
                            || (l.ProposedInvert.HasValue && l.RawInvert.HasValue && Math.Abs(l.ProposedInvert.Value - l.RawInvert.Value) > 1e-12);
                    if (adj) sheetDiag.Add($"DRAFT_ADJUSTMENT: 시트 '{sheet.SheetId}' station {l.Station:F3} 보정값 draft — raw 직접 변경 금지.");
                }
                if (!levels.Any(l => l.RawCrown.HasValue)) sheetDiag.Add("CENTER_NOT_PROVIDED: center 계열 미제공 — crown/invert만 분리 보고.");
            }

            bool sheetFailed = sheetErrors.Count > 0;
            bool sheetPartial = !sheetFailed && infeas > 0;
            string status = sheetFailed ? "FAILED" : (sheetPartial ? "PARTIAL" : "ALL_SUCCESS");
            if (sheetFailed) failed = true;
            else if (sheetPartial) partial = true;
            if (covKnown > 0) coveredKnown = true;
            if (covUnknown > 0) coveredUnknown = true;
            if (infeas > 0) infeasible = true;
            allIds.AddRange(ids);

            outcomes.Add(new MprSheetOutcome(sheet.SheetId, status, sheetErrors, sheetDiag,
                gPts, iPts, cPts, covKnown, covUnknown, infeas, ids, ns, frameId));
        }

        string batch = failed && outcomes.All(o => o.Status == "FAILED") ? "FAILED"
                     : (failed || partial) ? "PARTIAL" : "ALL_SUCCESS";
        int frameCount = framePerSheet ? sheets.Count : 0;

        steps.Add($"멀티종단(CREATE·{lay.Mode}) · 통합문서 '{req.WorkbookId}' · 노선 '{req.ChainId}' · 시트 {sheets.Count}건(최소 {req.MinSheetsRequired}) — 시트별 결과 분리.");
        steps.Add($"공통 layout: q={lay.PaperUnitMm:F3}mm/unit · H1:{lay.HorizontalScale:F3} · V1:{lay.VerticalScale:F3} · 방향 {lay.Direction:+0;-0} · 삽입점({lay.OriginX:F3},{lay.OriginY:F3}) · 도곽 {(framePerSheet ? $"PER_SHEET({frameCount})" : "NONE")}.");
        steps.Add($"ground/invert/crown 분리 계열 · 물리 구배 부호 기준 {req.Convention} · 구배 {slopes.Count}건(표시 축척과 독립).");
        steps.Add($"피복 계산 {coveredKnown}시트·불명 {coveredUnknown}시트(값 생성 금지) · 제약 위반 {infeasible} · raw/proposed 분리(draft 표기) · 원본 셀 변경 없음.");
        steps.Add("batch 상태는 시트별 귀속(부분 결과 명시) · cross-sheet 암묵 fallback 없음 · 원제품 하향구배 표기·우선순위 UNKNOWN(추정 금지).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-076 멀티종단 PROVENANCE]");
        sb.AppendLine("raw_proposed_levels_separated=TRUE");
        sb.AppendLine("grade_signed_independent_of_display=TRUE");
        sb.AppendLine("invert_crown_series_kept_distinct=TRUE");
        sb.AppendLine("cover_uses_outer_crown_only=TRUE");
        sb.AppendLine("cover_null_when_geometry_unknown=TRUE");
        sb.AppendLine("route_revision_frozen=TRUE");
        sb.AppendLine("auto_adjustment_never_writes_raw=TRUE");
        sb.AppendLine("no_cross_sheet_implicit_fallback=TRUE");
        sb.AppendLine("partial_results_per_sheet=TRUE");
        sb.AppendLine("reuse=TECH-DATA-002|TECH-PROFILE-002|TECH-PROFILE-006|TECH-UNIT-001");

        var manifest = new StringBuilder("[MULTIPROFILE MANIFEST]");
        manifest.Append("\nworkbook=").Append(req.WorkbookId).Append("\nchain=").Append(req.ChainId)
            .Append("\nmode=").Append(lay.Mode).Append("\nsheets=").Append(sheets.Count)
            .Append("\nframes=").Append(frameCount).Append("\nbatch=").Append(batch)
            .Append("\nslopes=").Append(slopes.Count).Append("\ncover_known_sheets=").Append(coveredKnown ? "TRUE" : "FALSE")
            .Append("\ncover_unknown_sheets=").Append(coveredUnknown ? "TRUE" : "FALSE");
        foreach (var o in outcomes)
            manifest.Append("\n[").Append(o.SheetId).Append("] status=").Append(o.Status)
                .Append(" g=").Append(o.GroundPoints).Append(" i=").Append(o.InvertPoints).Append(" c=").Append(o.CrownPoints)
                .Append(" cover_known=").Append(o.CoverKnown).Append(" cover_unknown=").Append(o.CoverUnknown)
                .Append(" infeasible=").Append(o.Infeasible);

        var receipt = "[G-076 멀티종단 RECEIPT]\nsheets=" + sheets.Count + "\nframes=" + frameCount +
            "\nbatch_status=" + batch + "\ncommit_state=NOT_APPLIED(memory plan only)\nworkbook_revision=" + req.ActualRevision +
            "\ndisk_revision=UNREAD\ncad_effect=NONE(raw=CAD_CANDIDATE)\nraw_cells_unchanged=TRUE" +
            "\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";

        return new MprResult(steps, errors, outcomes, slopes, coverDiag, batch, frameCount, allIds,
            manifest.ToString(), req.ActualRevision, diag, true, true, true, true, true, true,
            sb.ToString(), receipt);
    }
}
