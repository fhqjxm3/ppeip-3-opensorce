using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum XtbMode { QUERY, ZOOM, EDIT, LAYER }
public enum XtbSortMode { ORDINAL, VALUE }

public sealed record XtbItem(int Ordinal, int TagCode, string Value);
public sealed record XtbProjection(string Separator, bool Reversible);
public sealed record XtbRow(int OriginalOrdinal, int TagCode, string Value, string DisplayText);

public sealed record XtbRequest(
    string ExpectedRevision, string ObjectId, string ObjectRevision,
    bool AppIdExplicit, string AppId, IReadOnlyList<XtbItem> Items,
    bool ProjectionExplicit, XtbProjection Projection,
    bool SortExplicit, XtbSortMode SortMode,
    XtbMode Mode, bool EditPathExplicit, int EditTagCode, string NewValue, bool EditConsented,
    bool LayerTargetExplicit, string TargetLayer,
    bool MeasurementRequested, string MeasureUnit);

public sealed record XtbResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<XtbRow> RowsSorted,
    IReadOnlyList<int> OriginalOrdinals, bool OriginalOrdinalPreserved, bool ProjectionReversible,
    bool ZoomReadOnly, bool LayerChangeSeparateFromXDataEdit,
    string ZoomReceipt, string LayerReceipt, string EditReceipt, string MeasureReceipt,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class XDataTableEngine
{
    public static XtbResult Run(XtbRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var items = req.Items ?? new List<XtbItem>();
        var proj = req.Projection ?? new XtbProjection("", false);

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ObjectRevision != req.ExpectedRevision)
            errors.Add($"STALE: 객체 revision '{req.ObjectRevision}' ≠ '{req.ExpectedRevision}' — 재선택.");
        if (!req.AppIdExplicit || string.IsNullOrWhiteSpace(req.AppId))
            errors.Add("UNSUPPORTED: AppID snapshot 미명시 — AppName별 XData 식별 불가.");
        if (items.Count == 0) errors.Add("UNSUPPORTED: 순서형 XData 항목 없음.");
        if (!req.ProjectionExplicit || string.IsNullOrWhiteSpace(proj.Separator))
            errors.Add("UNSUPPORTED: 표 투영 프로필(구분자) 미명시 — 기본값 채택 금지.");
        else if (!proj.Reversible)
            errors.Add("NON_REVERSIBLE_PROJECTION: 구분자 투영이 비가역 — 역변환 불가한 매핑은 금지.");
        if (!req.SortExplicit) errors.Add("UNSUPPORTED: 정렬 기준 미명시 — 원본 ordinal/정렬 혼동 금지.");
        if (req.Mode == XtbMode.EDIT && (!req.EditPathExplicit || req.EditTagCode < 0))
            errors.Add("UNSUPPORTED: 편집 대상 XData path(tag) 미명시 — 경로 추정 금지.");
        if (req.Mode == XtbMode.EDIT && !req.EditConsented)
            errors.Add("EDIT_CONSENT_REQUIRED: XData 편집은 명시 동의 필요.");
        if (req.Mode == XtbMode.LAYER && (!req.LayerTargetExplicit || string.IsNullOrWhiteSpace(req.TargetLayer)))
            errors.Add("UNSUPPORTED: 대상 레이어 미명시.");
        if (req.MeasurementRequested && string.IsNullOrWhiteSpace(req.MeasureUnit))
            errors.Add("UNKNOWN_EFFECT: 면적 측정 단위 미명시.");

        if (errors.Count > 0) return Refused(steps, errors);

        var sorted = req.SortMode == XtbSortMode.VALUE
            ? items.OrderBy(i => i.Value, StringComparer.Ordinal).ToList()
            : items.OrderBy(i => i.Ordinal).ToList();

        var rows = sorted.Select(i => new XtbRow(i.Ordinal, i.TagCode, i.Value,
            i.Ordinal.ToString(CultureInfo.InvariantCulture) + ":" +
            i.TagCode.ToString(CultureInfo.InvariantCulture) + "=" + i.Value)).ToList();

        var src = items.Select(i => i.Ordinal).OrderBy(x => x).ToList();
        var outOrd = rows.Select(r => r.OriginalOrdinal).OrderBy(x => x).ToList();
        bool ordinalPreserved = src.SequenceEqual(outOrd);

        string editPlan = "NONE";
        if (req.Mode == XtbMode.EDIT)
            editPlan = "EDIT tag " + req.EditTagCode + " → '" + (req.NewValue ?? "") + "' (explicit XData path)";

        steps.Add($"XData테이블({req.Mode}) · 객체 '{req.ObjectId}' rev {req.ObjectRevision} · AppID '{req.AppId}' · 항목 {items.Count} · 정렬 {req.SortMode}.");
        steps.Add("정렬 후에도 **원본 ordinal 보존**(행에 OriginalOrdinal 기록) · 투영은 **가역 매핑만** 허용.");
        steps.Add("zoom/레이어/면적은 **독립 선택**이며 각각 별도 receipt로 기록.");
        steps.Add(req.Mode == XtbMode.QUERY ? "조회 전용 — 도면 변경 없음."
            : req.Mode == XtbMode.ZOOM ? "줌은 읽기 전용(도면 데이터 불변)."
            : req.Mode == XtbMode.EDIT ? "편집 계획: " + editPlan + " · 레이어 변경과 분리."
            : "인스턴스 레이어 변경 계획(별도 receipt) · XData 편집과 분리.");

        string commitState = req.Mode switch
        {
            XtbMode.QUERY => "READ_ONLY(query)",
            XtbMode.ZOOM => "READ_ONLY(zoom)",
            XtbMode.EDIT => "NOT_APPLIED(edit plan only)",
            _ => "NOT_APPLIED(layer plan only)"
        };

        var prov = new StringBuilder();
        prov.AppendLine("[G-197 XData테이블 PROVENANCE]");
        prov.AppendLine("original_ordinal_preserved_after_sort=TRUE");
        prov.AppendLine("projection_must_be_reversible=TRUE");
        prov.AppendLine("zoom_export_readonly=TRUE");
        prov.AppendLine("layer_change_separate_from_xdata_edit=TRUE");
        prov.AppendLine("explicit_xdata_path_required_for_edit=TRUE");
        prov.AppendLine("write_scope=ORDERED_TYPED_ROWS_OR_EXPLICIT_XDATA_PATH_OR_LAYER_ONLY");
        prov.AppendLine("reuse=TECH-XDATA-ORDERED-TABLE-001|B08-T07|B08-T08|T-09");

        var zoomReceipt = "[G-197 ZOOM RECEIPT]\nzoom_written=FALSE(read-only)\nobjects_modified=0";
        var layerReceipt = "[G-197 LAYER RECEIPT]\ntarget_layer=" +
            (req.LayerTargetExplicit ? req.TargetLayer : "NONE") +
            "\ninstance_layer_change=" + (req.Mode == XtbMode.LAYER ? "PLANNED" : "NOT_REQUESTED") +
            "\nxdata_modified=FALSE";
        var editReceipt = "[G-197 XDATA EDIT RECEIPT]\npath_scope=EXPLICIT_PATH_ONLY" +
            "\ntag=" + (req.Mode == XtbMode.EDIT ? req.EditTagCode.ToString(CultureInfo.InvariantCulture) : "NONE") +
            "\ntyped_rows_preserved=TRUE\nxdata_writes=" + (req.Mode == XtbMode.EDIT ? 1 : 0) + "(plan only)";
        var measureReceipt = "[G-197 MEASURE RECEIPT]\nrequested=" + req.MeasurementRequested +
            "\nunit=" + (req.MeasurementRequested ? req.MeasureUnit : "NONE") + "\nvalue=NOT_COMPUTED(plan only)";

        var manifest = "[XDATATABLE MANIFEST]\nmode=" + req.Mode + "\nobject=" + req.ObjectId +
            "\nappid=" + req.AppId + "\nitems=" + items.Count + "\nsort=" + req.SortMode +
            "\nrows=" + string.Join(";", rows.Select(r => r.DisplayText)) +
            "\nordinals=" + string.Join(",", outOrd) +
            "\noriginal_ordinal_preserved=" + ordinalPreserved +
            "\nprojection_sep='" + proj.Separator + "' reversible=" + proj.Reversible +
            "\nlayer_target=" + (req.LayerTargetExplicit ? req.TargetLayer : "NONE") +
            "\ncommit_state=" + commitState;

        var receipt = "[G-197 XData테이블 RECEIPT]\nrows_shown=" + rows.Count +
            "\nwrite_scope=ORDERED_TYPED_ROWS_OR_EXPLICIT_XDATA_PATH_OR_LAYER_ONLY" +
            "\nxdata_modified=" + (req.Mode == XtbMode.EDIT ? "PLANNED" : "FALSE") +
            "\nlayer_modified=" + (req.Mode == XtbMode.LAYER ? "PLANNED" : "FALSE") +
            "\nview_modified=FALSE" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_THEN_RESTORE_ORDINAL_ORDER_AND_PREVIOUS_VALUE";

        bool zoomReadOnly = true;
        return new XtbResult(steps, errors, rows, outOrd, ordinalPreserved, proj.Reversible,
            zoomReadOnly, true,
            zoomReceipt, layerReceipt, editReceipt, measureReceipt, commitState, manifest, prov.ToString(), receipt);
    }

    private static XtbResult Refused(List<string> steps, List<string> errors) =>
        new(steps, errors, new List<XtbRow>(), new List<int>(), true, true, true, true,
            "result=REFUSED", "", "", "", "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}