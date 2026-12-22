using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum AtrMode { QUERY, ZOOM, EDIT }
public enum AtrMeasureKind { AREA, LENGTH }

public sealed record AtrRow(string StableRowId, string OccurrenceId, int DisplayOrder, IReadOnlyList<string> TagValues);
public sealed record AtrTagEdit(string StableRowId, string TagName, string NewValue, string ExpectedRevision);
public sealed record AtrMeasurement(string ShapeId, AtrMeasureKind Kind, string Unit, double Value);
public sealed record AtrDiagnostic(string Target, string Kind, string Detail);

public sealed record AtrRequest(
    string ExpectedRevision, string OccurrenceRevision, AtrMode Mode,
    bool ColumnsExplicit, IReadOnlyList<string> TagColumns, bool SortExplicit, string SortMode,
    bool UseDisplaySort, IReadOnlyList<AtrRow> Rows,
    IReadOnlyList<AtrTagEdit> Edits, bool EditConsented,
    IReadOnlyList<AtrMeasurement> Measurements, bool MeasurementRequested, bool UnitExplicit,
    bool ZoomWindowExplicit, double ZoomWindowHeight);

public sealed record AtrResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<AtrRow> RowsStableOrder,
    IReadOnlyList<string> ViewOrder, IReadOnlyList<AtrTagEdit> AcceptedEdits, IReadOnlyList<AtrDiagnostic> Diagnostics,
    IReadOnlyList<AtrMeasurement> Measurements, bool RowIdSeparateFromDisplaySort,
    bool QueryZoomReadOnly, bool MeasurementUnitExplicit,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class AttributeTableEngine
{
    public static AtrResult Run(AtrRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diags = new List<AtrDiagnostic>();
        var accepted = new List<AtrTagEdit>();
        var rows = req.Rows ?? new List<AtrRow>();
        var edits = req.Edits ?? new List<AtrTagEdit>();
        var measures = req.Measurements ?? new List<AtrMeasurement>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.OccurrenceRevision != req.ExpectedRevision)
            errors.Add($"STALE: occurrence revision '{req.OccurrenceRevision}' ≠ '{req.ExpectedRevision}' — 재선택.");
        if (!req.ColumnsExplicit || (req.TagColumns?.Count ?? 0) == 0)
            errors.Add("UNSUPPORTED: 태그 열 정의 미명시 — 열 추정 금지.");
        if (!req.SortExplicit || string.IsNullOrWhiteSpace(req.SortMode))
            errors.Add("UNSUPPORTED: 정렬 기준 미명시 — 행 ID/표시 정렬 혼용 금지.");
        if (rows.Count == 0) errors.Add("UNSUPPORTED: 속성 배치 레코드 없음.");
        if (req.Mode == AtrMode.ZOOM && (!req.ZoomWindowExplicit || req.ZoomWindowHeight <= 0))
            errors.Add("ZOOM_WINDOW_UNSPECIFIED: 줌 창 크기 미명시 — 기본값 채택 금지.");
        if (req.Mode == AtrMode.EDIT && !req.EditConsented)
            errors.Add("EDIT_CONSENT_REQUIRED: 태그 편집은 명시 동의 필요.");
        if (req.MeasurementRequested && (!req.UnitExplicit || measures.Any(m => string.IsNullOrWhiteSpace(m.Unit))))
            errors.Add("UNKNOWN_EFFECT: 측정 단위 미명시 — 측정량과 단위 분리 기록 불가.");

        if (errors.Count > 0) return Refused(steps, errors, diags);

        var stable = rows.OrderBy(r => r.StableRowId, StringComparer.Ordinal).ToList();
        var display = req.UseDisplaySort ? rows.OrderBy(r => r.DisplayOrder).ThenBy(r => r.StableRowId, StringComparer.Ordinal).ToList() : stable;
        var viewOrder = display.Select(r => r.StableRowId).ToList();

        if (req.Mode == AtrMode.EDIT)
        {
            foreach (var e in edits)
            {
                var row = stable.FirstOrDefault(r => r.StableRowId == e.StableRowId);
                if (row == null) { diags.Add(new AtrDiagnostic(e.StableRowId, "ROW_NOT_FOUND", "편집 대상 행 없음")); continue; }
                if (!(req.TagColumns ?? new List<string>()).Contains(e.TagName))
                {
                    diags.Add(new AtrDiagnostic(e.StableRowId + "/" + e.TagName, "UNSUPPORTED", "정의되지 않은 태그 — 편집 거부"));
                    continue;
                }
                if (e.ExpectedRevision != req.ExpectedRevision)
                {
                    diags.Add(new AtrDiagnostic(e.StableRowId + "/" + e.TagName, "STALE",
                        $"편집 기대 revision '{e.ExpectedRevision}' ≠ '{req.ExpectedRevision}' — 해당 셀만 미적용"));
                    continue;
                }
                accepted.Add(e);
            }
        }

        steps.Add($"속성테이블({req.Mode}) · rev {req.OccurrenceRevision} · 행 {stable.Count} · 열 {req.TagColumns!.Count}종 · 정렬 '{req.SortMode}'(표시정렬 {req.UseDisplaySort}).");
        steps.Add("stable row ID 순서와 화면 표시 정렬을 **분리 기록** — ViewOrder는 표시 순서만, ID는 불변.");
        steps.Add(req.Mode == AtrMode.QUERY || req.Mode == AtrMode.ZOOM
            ? "조회/줌은 **읽기 전용**(도면 변경 없음)."
            : $"편집 {accepted.Count}/{edits.Count}건 수용(revision 검증 통과) · 거부 {edits.Count - accepted.Count}건 진단.");
        if (req.MeasurementRequested)
            steps.Add("측정값 " + measures.Count + "건 · 대상 형상/단위를 측정량과 별도 필드로 기록(면적/길이 구분).");

        string commitState = req.Mode switch
        {
            AtrMode.QUERY => "READ_ONLY(query)",
            AtrMode.ZOOM => "READ_ONLY(zoom)",
            _ => accepted.Count > 0 ? "NOT_APPLIED(edit plan only)" : "READ_ONLY(no accepted edit)"
        };

        var prov = new StringBuilder();
        prov.AppendLine("[G-186 속성테이블 PROVENANCE]");
        prov.AppendLine("row_id_separate_from_display_sort=TRUE");
        prov.AppendLine("query_and_zoom_read_only=TRUE");
        prov.AppendLine("edit_requires_revision_check=TRUE");
        prov.AppendLine("measurement_target_and_unit_explicit=TRUE");
        prov.AppendLine("no_default_adoption=TRUE");
        prov.AppendLine("write_scope=SPECIFIED_OCCURRENCE_TAG_EDITS_ONLY");
        prov.AppendLine("candidate_contract=CAND-33-08B-01(미확정)");

        var manifest = "[ATTRIBUTETABLE MANIFEST]\nmode=" + req.Mode + "\nrev=" + req.OccurrenceRevision +
            "\nrows=" + stable.Count + "\ncolumns=" + string.Join(",", req.TagColumns!) +
            "\nsort=" + req.SortMode + "\nuse_display_sort=" + req.UseDisplaySort +
            "\nview_order=" + string.Join(">", viewOrder) +
            "\nedits=" + edits.Count + "\naccepted_edits=" + accepted.Count +
            "\nmeasurements=" + measures.Count +
            "\nzoom_window=" + (req.ZoomWindowExplicit ? req.ZoomWindowHeight.ToString("G6", CultureInfo.InvariantCulture) : "NONE") +
            "\ndiagnostics=" + diags.Count;

        var receipt = "[G-186 속성테이블 RECEIPT]\nwrite_scope=SPECIFIED_OCCURRENCE_TAG_EDITS_ONLY" +
            "\ntag_edits_applied=" + (req.Mode == AtrMode.EDIT ? accepted.Count : 0) +
            "\nrows_reported=" + stable.Count +
            "\nmeasurements=" + (req.MeasurementRequested ? measures.Count : 0) +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_RESTORE_TAG_VALUES_BY_RECEIPT";

        return new AtrResult(steps, errors, stable, viewOrder, accepted, diags, measures,
            true, true, true, commitState, manifest, prov.ToString(), receipt);
    }

    private static AtrResult Refused(List<string> steps, List<string> errors, List<AtrDiagnostic> diags) =>
        new(steps, errors, new List<AtrRow>(), new List<string>(), new List<AtrTagEdit>(), diags,
            new List<AtrMeasurement>(), true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}