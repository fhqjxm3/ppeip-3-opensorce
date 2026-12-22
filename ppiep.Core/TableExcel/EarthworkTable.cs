using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using ClosedXML.Excel;
using System.Text;

namespace ppiep.Core;


public enum EtMode { Unset, Publish, Edit }

public sealed record EtRow(string RowKey, string ParentKey, double Distance, double Quantity, string Unit, bool IsMapped = true);
public sealed record EtParent(string ParentKey, int ExpectedChildCount);

public sealed record EtRequest(
    IReadOnlyList<EtRow> Rows, IReadOnlyList<EtParent> Parents,
    string Route, string Occurrence, string Schema, string Unit,
    string TargetPath, string Format, EtMode Mode,
    string ExpectedRevision, string ActualRevision);

public sealed record EtExportRow(string RowKey, double Distance, double Quantity, string Unit, string Outcome);
public sealed record EtTotal(string ParentKey, double? Total, string Outcome);
public sealed record EtLoss(string RowKey, string Reason);

public sealed record EtResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<EtExportRow> ExportRows,
    IReadOnlyList<EtTotal> Totals,
    IReadOnlyList<EtLoss> LossManifest,
    bool SourceReadOnly, bool NoReverseCalculation,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class EarthworkTableEngine
{
    public static EtResult Run(EtRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (req.Mode == EtMode.Unset) errors.Add("MODE_REQUIRED: PUBLISH/EDIT 명시.");
        if (string.IsNullOrWhiteSpace(req.Schema)) errors.Add("SCHEMA_REQUIRED: 명시 schema 필수.");
        if (string.IsNullOrWhiteSpace(req.Unit)) errors.Add("UNIT_REQUIRED: 단위 명시.");
        if (req.Rows.Any(row => string.IsNullOrWhiteSpace(row.RowKey) || row.Unit != req.Unit ||
            double.IsNaN(row.Distance) || double.IsInfinity(row.Distance) ||
            double.IsNaN(row.Quantity) || double.IsInfinity(row.Quantity)))
            errors.Add("ROWS_INVALID: 행 키, 수치와 수량 단위를 확인하세요.");
        if (req.Parents.Any(parent => string.IsNullOrWhiteSpace(parent.ParentKey) || parent.ExpectedChildCount <= 0) ||
            req.Parents.Select(parent => parent.ParentKey).Distinct(StringComparer.Ordinal).Count() != req.Parents.Count)
            errors.Add("PARENTS_INVALID: 소계 그룹과 예상 행 수를 확인하세요.");
        if (req.Rows.Count == 0) errors.Add("EMPTY_ROWS: 토적표 행 부재 — 무변경.");
        if (req.Mode == EtMode.Publish && string.IsNullOrWhiteSpace(req.TargetPath)) errors.Add("TARGET_PATH_REQUIRED: 출력 파일 명시.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        var keyCount = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var r in req.Rows)
        {
            keyCount.TryGetValue(r.RowKey, out int c);
            keyCount[r.RowKey] = c + 1;
        }

        var exportRows = new List<EtExportRow>();
        var loss = new List<EtLoss>();
        var childSum = new Dictionary<string, double>(StringComparer.Ordinal);
        var childCount = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var r in req.Rows)
        {
            if (keyCount[r.RowKey] > 1)
            {
                loss.Add(new EtLoss(r.RowKey, "DUPLICATE_BINDING"));
                continue;
            }
            if (!r.IsMapped)
            {
                loss.Add(new EtLoss(r.RowKey, "UNMAPPED_FIELD_LOSS"));
                continue;
            }
            exportRows.Add(new EtExportRow(r.RowKey, r.Distance, r.Quantity, r.Unit, "EXPORTED_EXISTING_VALUE"));
            if (!string.IsNullOrEmpty(r.ParentKey))
            {
                childSum.TryGetValue(r.ParentKey, out double s);
                childSum[r.ParentKey] = s + r.Quantity;
                childCount.TryGetValue(r.ParentKey, out int n);
                childCount[r.ParentKey] = n + 1;
            }
        }

        var totals = new List<EtTotal>();
        foreach (var p in req.Parents)
        {
            childCount.TryGetValue(p.ParentKey, out int n);
            childSum.TryGetValue(p.ParentKey, out double s);
            if (n == p.ExpectedChildCount && !double.IsInfinity(s) && !double.IsNaN(s))
                totals.Add(new EtTotal(p.ParentKey, s, "TOTAL_COMPLETE_DISJOINT"));
            else
                totals.Add(new EtTotal(p.ParentKey, null, "NO_TOTAL_INCOMPLETE_OR_OVERLAP"));
        }

        steps.Add($"토적표 행 {req.Rows.Count}개 · schema={req.Schema} 단위={req.Unit} 키 match · export {exportRows.Count}건(기존 값·신규 토량 역산 금지) · loss {loss.Count}건.");
        steps.Add($"부모자식 소계 {totals.Count}건(완전/disjoint 시만 total) · CAD 원본 표 읽기 전용 · 지정 출력 파일/범위만 · lineage·publish receipt.");

        diag.Add("EARTHWORK_TAG_FIELD_QTY_FORMAT_EXCEL_COMPAT=UNRESOLVED: 실제 토적표 Tag·필드 수량 의미/양식·Excel 파일 호환성 미확인.");
        diag.Add("HOST_EXPORT=UNRESOLVED: 실 호스트 Excel export transaction 미검증(계획 보고).");
        diag.Add("EVIDENCE=INHERITED_ONLY_NO_FACT_UPGRADE: 승계 명세·사실 업그레이드 없음.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-097 토적표생성 PROVENANCE]");
        sb.AppendLine("rows=" + req.Rows.Count + " export=" + exportRows.Count + " totals=" + totals.Count + " loss=" + loss.Count);
        sb.AppendLine("explicit_schema_unit_key_match=TRUE");
        sb.AppendLine("duplicate_binding_check=TRUE");
        sb.AppendLine("parent_child_subtotal_check=TRUE");
        sb.AppendLine("totals_only_complete_disjoint=TRUE");
        sb.AppendLine("export_existing_values_no_reverse_calculation=TRUE");
        sb.AppendLine("loss_manifest=TRUE");
        sb.AppendLine("cad_source_table_read_only=TRUE");
        sb.AppendLine("designated_output_file_range_only=TRUE");
        sb.AppendLine("reuse=TECH-CAD-TABLE-XLSX-EXPORT-001,TECH-EXCEL-COMPOSITE-KEY-001,TECH-EXCEL-TABLE-SNAPSHOT-001,TECH-QTY-002,TECH-UNIT-001");
        sb.AppendLine("earthwork_tag_qty_unknown=TRUE host_export=UNRESOLVED evidence=INHERITED_ONLY");
        var receipt = "[G-097 토적표생성 RECEIPT]\nexport=" + exportRows.Count + "\ntotals=" + totals.Count + "\nloss=" + loss.Count + "\nsource_read_only=TRUE\nno_reverse_calculation=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_CREATE";
        return new EtResult(steps, errors, exportRows, totals, loss, true, true, diag, sb.ToString(), receipt);
    }

    public static string SaveWorkbook(string path, EtResult plan)
    {
        if (plan.Errors.Count != 0 || plan.ExportRows.Count == 0)
            throw new ArgumentException("내보낼 수 있는 수량 행이 없습니다.", nameof(plan));
        if (!string.Equals(Path.GetExtension(path), ".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("저장할 파일의 확장자는 .xlsx여야 합니다.", nameof(path));

        using var workbook = new XLWorkbook();
        var values = AddSheet(workbook, "수량", "행 키", "거리", "기존 수량", "수량 단위");
        for (int i = 0; i < plan.ExportRows.Count; i++)
        {
            var item = plan.ExportRows[i];
            var row = values.Row(i + 2);
            row.Cell(1).Value = item.RowKey;
            row.Cell(2).Value = item.Distance;
            row.Cell(3).Value = item.Quantity;
            row.Cell(4).Value = item.Unit;
        }

        var totals = AddSheet(workbook, "소계", "그룹", "소계", "상태");
        for (int i = 0; i < plan.Totals.Count; i++)
        {
            var item = plan.Totals[i];
            var row = totals.Row(i + 2);
            row.Cell(1).Value = item.ParentKey;
            if (item.Total is double total) row.Cell(2).Value = total;
            row.Cell(3).Value = item.Total.HasValue ? "계산됨" : "소계 조건 미충족";
        }

        var excluded = AddSheet(workbook, "제외 내역", "행 키", "사유");
        for (int i = 0; i < plan.LossManifest.Count; i++)
        {
            var item = plan.LossManifest[i];
            excluded.Cell(i + 2, 1).Value = item.RowKey;
            excluded.Cell(i + 2, 2).Value = item.Reason == "DUPLICATE_BINDING" ? "중복 행 키" : "연결되지 않은 필드";
        }

        ExcelTableDefaults.ApplyCenterAlignment(workbook);
        using var content = new MemoryStream();
        workbook.SaveAs(content);
        byte[] bytes = content.ToArray();
        var receipt = JsonSerializer.SerializeToUtf8Bytes(new
        {
            output_sha256 = SwmmSnapshotParser.Sha256Hex(bytes),
            row_count = plan.ExportRows.Count,
            totals = plan.Totals,
            excluded_rows = plan.LossManifest,
            provenance = plan.Provenance
        });
        return ReviewOutput.SaveNew(path, bytes, receipt);
    }

    private static IXLWorksheet AddSheet(XLWorkbook workbook, string title, params string[] headers)
    {
        var sheet = workbook.AddWorksheet(title);
        for (int i = 0; i < headers.Length; i++)
            sheet.Cell(1, i + 1).Value = headers[i];
        sheet.Row(1).Style.Font.Bold = true;
        sheet.SheetView.FreezeRows(1);
        sheet.Columns(1, headers.Length).Width = 20;
        return sheet;
    }

    private static EtResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(export 없음·CAD 원본 표 읽기 전용).");
        return new EtResult(steps, errors, Array.Empty<EtExportRow>(), Array.Empty<EtTotal>(), Array.Empty<EtLoss>(), true, true, diag, "", "result=REFUSED no_change=TRUE");
    }
}