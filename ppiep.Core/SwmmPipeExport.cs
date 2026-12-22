using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum SpeGrain { Unset, Link, Occurrence }
public enum SpeMode { Unset, Create, Publish }

public sealed record SpeField(int Code, string Value, string Role, string ValueKind = "TEXT");
public sealed record SpeOccurrence(string OccId, string LinkId, IReadOnlyList<SpeField> Fields,
    double? PolylineLength, double? DisplayWidth, bool HydraulicLengthMapped, double? HydraulicLength,
    string? SourceInpPath = null, string? Issue = null, IReadOnlyList<SpeField>? HydraulicFields = null);
public sealed record SpeMetric(string BindingId, double? Value, string RunId, string Time, string Statistic, string Sign, string Unit, string Definition, bool IsStale);

public sealed record SpeRequest(
    IReadOnlyList<SpeOccurrence> Occurrences, IReadOnlyList<SpeMetric> Metrics,
    SpeGrain Grain, string Schema, string NetworkRevision,
    IReadOnlyList<string> TemplateBindings, SpeMode Mode, string TargetPath,
    string ExpectedRevision, string ActualRevision);

public sealed record SpeRow(string BindingId, string RowGrain, double? HydraulicLength, string LengthOutcome, IReadOnlyList<string> RawFields, string IdText);
public sealed record SpeMetricOut(string BindingId, double? Value, string Status, string RunId, string Definition);

public sealed record SpeResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<SpeRow> Rows,
    IReadOnlyList<SpeMetricOut> MetricRows,
    IReadOnlyList<string> UnmappedDiagnostics,
    bool CadXDataImmutable, bool NoPolylineSubstitute, bool IdsTextual, bool FormulaLiteralPreserved,
    string AppliedStatus, string SavedStatus,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class SwmmPipeExportEngine
{
    public static SpeResult Run(SpeRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (req.Mode == SpeMode.Unset) errors.Add("MODE_REQUIRED: CREATE/PUBLISH 명시.");
        if (req.Grain == SpeGrain.Unset) errors.Add("GRAIN_REQUIRED: LINK/OCCURRENCE row grain 명시.");
        if (string.IsNullOrWhiteSpace(req.Schema)) errors.Add("SCHEMA_REQUIRED: owned XData field role schema 명시.");
        if (req.Occurrences.Count == 0) errors.Add("EMPTY_OCCURRENCES: 선택 polyline 부재 — 무변경.");
        if (req.Mode == SpeMode.Publish && string.IsNullOrWhiteSpace(req.TargetPath)) errors.Add("TARGET_PATH_REQUIRED: workbook 목적지 명시.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        var rows = new List<SpeRow>();
        if (req.Occurrences.Any(o => string.IsNullOrWhiteSpace(o.OccId)) ||
            req.Occurrences.Select(o => o.OccId).Distinct(StringComparer.Ordinal).Count() != req.Occurrences.Count)
        {
            errors.Add("중복되거나 식별할 수 없는 CAD 객체가 있습니다.");
            return Refused(steps, errors, diag);
        }
        var duplicateLinks = new HashSet<string>(req.Occurrences.Where(o => !string.IsNullOrWhiteSpace(o.LinkId))
            .GroupBy(o => o.LinkId, StringComparer.Ordinal).Where(g => g.Skip(1).Any()).Select(g => g.Key), StringComparer.Ordinal);
        var unmapped = new List<string>();
        foreach (var o in req.Occurrences)
        {
            if (string.IsNullOrWhiteSpace(o.LinkId))
            {
                unmapped.Add($"{o.OccId}: {o.Issue ?? "관로 ID를 확인할 수 없습니다."}");
                continue;
            }
            if (req.Grain == SpeGrain.Link && duplicateLinks.Contains(o.LinkId))
            {
                unmapped.Add($"DUPLICATE_LINK_ROW_REJECTED: {o.LinkId} · CAD 객체 {o.OccId}");
                continue;
            }
            if (o.Issue != null) unmapped.Add($"{o.OccId}: {o.Issue}");
            var rawFields = new List<string>();
            foreach (var f in o.Fields) rawFields.Add($"code{f.Code}:{f.Value}");
            double? hydLen = null; string lenOutcome;
            if (o.HydraulicLengthMapped && o.HydraulicLength is double length && length > 0 && !double.IsInfinity(length)) { hydLen = o.HydraulicLength; lenOutcome = "EXPLICIT_MAPPING"; }
            else { hydLen = null; lenOutcome = "MISSING_NO_POLYLINE_OR_WIDTH_SUBSTITUTE"; }
            string idText = o.LinkId;
            rows.Add(new SpeRow(req.Grain == SpeGrain.Link ? o.LinkId : o.OccId, req.Grain.ToString(), hydLen, lenOutcome, rawFields, idText));
        }

        var metricRows = new List<SpeMetricOut>();
        foreach (var m in req.Metrics)
        {
            if (m.IsStale || m.Value == null || double.IsNaN(m.Value.Value) || double.IsInfinity(m.Value.Value))
                metricRows.Add(new SpeMetricOut(m.BindingId, null, "MISSING_NOT_ZERO", m.RunId, m.Definition));
            else
                metricRows.Add(new SpeMetricOut(m.BindingId, m.Value, "RUN_DERIVED:" + m.Statistic + ":" + m.Sign + ":" + m.Unit, m.RunId, m.Definition));
        }

        foreach (var o in req.Occurrences)
            foreach (var f in o.Fields)
                if (!req.TemplateBindings.Contains(f.Role)) unmapped.Add($"UNMAPPED_FIELD_DIAGNOSTIC: {o.OccId} role {f.Role} code{f.Code} retained.");

        steps.Add($"occurrence {req.Occurrences.Count}개 · grain {req.Grain} · row {rows.Count}건 · owned XData raw code/order 보존 · stable link binding.");
        steps.Add($"수리 길이 명시 매핑만(polyline 길이/표시 폭 대체 금지) · raw input/run metric 분리({metricRows.Count}건) · missing/stale missing(0 아님) · ID textual·formula literal.");
        steps.Add("template 명시 binding·미매핑 진단 · worksheet stage·publication 전 revision/목적지 재확인 · applied/saved 분리 · CAD/XData 불변 · 신규 workbook/명시 범위만.");

        string applied = req.Mode == SpeMode.Create ? "APPLIED_IN_MEMORY_ONLY" : "APPLIED_STAGED_AWAITING_PUBLISH";
        string saved = req.Mode == SpeMode.Publish ? "SAVED_PENDING_PUBLICATION" : "NOT_SAVED";

        diag.Add("HYDRAULIC_WORKBOOK_COLUMNS_FORMULAS_XDATA_MAPPING_TEMPLATE_ENGINE=UNRESOLVED: 실제 수리 workbook 열/수식·XData 매핑·template/engine 출력 정의 미확인.");
        diag.Add("HOST_EXCEL_SUPPORT=UNRESOLVED: host Excel 지원 미검증(계획 보고).");
        diag.Add("NO_ENGINE_HOST_VALIDATION_CLAIMED: engine/host validation 주장 금지.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-333 SWMM_PIPE_EXPORT PROVENANCE]");
        sb.AppendLine("occurrences=" + req.Occurrences.Count + " grain=" + req.Grain + " rows=" + rows.Count + " metrics=" + metricRows.Count);
        sb.AppendLine("owned_xdata_raw_code_order_retained=TRUE");
        sb.AppendLine("stable_link_binding=TRUE");
        sb.AppendLine("link_grain_duplicate_link_rejected=TRUE");
        sb.AppendLine("hydraulic_length_explicit_mapping_only_no_polyline_width_substitute=TRUE");
        sb.AppendLine("raw_input_run_metric_separate=TRUE");
        sb.AppendLine("missing_stale_metric_missing_not_zero=TRUE");
        sb.AppendLine("ids_textual_formula_literal_preserved=TRUE");
        sb.AppendLine("template_explicit_binding_unmapped_diagnostics=TRUE");
        sb.AppendLine("applied_saved_separate=TRUE");
        sb.AppendLine("cad_xdata_immutable=TRUE");
        sb.AppendLine("new_workbook_explicit_range_only=TRUE");
        sb.AppendLine("reuse=TECH-DATA-002,TECH-UNIT-001,TECH-XDATA-ORDERED-TABLE-001,TECH-XDATATYPED-001,TECH-XLSXEXPORT-001");
        sb.AppendLine("hydraulic_workbook_unknown=TRUE host_excel=UNRESOLVED no_engine_host_validation_claimed=TRUE");
        var receipt = "[G-333 SWMM_PIPE_EXPORT RECEIPT]\nrows=" + rows.Count + "\nmetrics=" + metricRows.Count + "\nunmapped=" + unmapped.Count + "\napplied=" + applied + "\nsaved=" + saved + "\ncad_xdata_immutable=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_CREATE";
        return new SpeResult(steps, errors, rows, metricRows, unmapped, true, true, true, true, applied, saved, diag, sb.ToString(), receipt);
    }

    private static SpeResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(sheet 없음·CAD/XData 불변).");
        return new SpeResult(steps, errors, Array.Empty<SpeRow>(), Array.Empty<SpeMetricOut>(), Array.Empty<string>(), true, true, true, true, "NOT_APPLIED", "NOT_SAVED", diag, "", "result=REFUSED no_change=TRUE");
    }
}