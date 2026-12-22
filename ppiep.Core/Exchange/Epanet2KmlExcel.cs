using System;
using System.Collections.Generic;
using System.Text;

namespace ppiep.Core;


public enum EkxSource { Unset, InpSnapshot, WorkbookDerived }

public sealed record EkxRequest(
    EkxSource Source,
    byte[] InpBytes, string InpHash,
    string WorkbookId, string SheetId, string SelectionId, string RowMapping,
    bool FormulaCacheUnresolved, bool MissingValues,
    string WorkbookRevision,
    string ParserProfile, string SourceCrs, GeodeticAxisOrder AxisOrder,
    EpanetAltitudePolicy Altitude, string Datum,
    Epanet2KmlMode Mode, string TargetPath, TargetConflictPolicy? Conflict,
    ViewerPolicy Viewer, string ViewerUrl,
    string ExpectedRevision, string ActualRevision);

public sealed record EkxResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    Epanet2KmlResult? KmlPlan,
    string SourceKind, string WorkbookLineage, bool WorkbookUnchanged,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class Epanet2KmlExcelEngine
{
    public static EkxResult Run(EkxRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (req.Source == EkxSource.Unset) errors.Add("SOURCE_REQUIRED: INP_SNAPSHOT/WORKBOOK_DERIVED 명시(자동 채택 금지).");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (string.IsNullOrWhiteSpace(req.SourceCrs)) errors.Add("CRS_REQUIRED: 좌표계 명시(미해결 CRS 거절).");
        if (string.IsNullOrWhiteSpace(req.TargetPath)) errors.Add("TARGET_REQUIRED: KML destination 명시.");
        if (errors.Count > 0) return Refused(steps, errors, diag, req);

        if (req.Source == EkxSource.InpSnapshot)
        {
            if (string.IsNullOrWhiteSpace(req.InpHash) || req.InpBytes.Length == 0)
                errors.Add("IDENTITY_REQUIRED: INP snapshot은 inpHash+bytes 동결 필수(active name만으론 불충분).");
            if (!string.IsNullOrWhiteSpace(req.WorkbookId) || !string.IsNullOrWhiteSpace(req.RowMapping))
                errors.Add("INP_NO_WORKBOOK_RECONSTRUCTION: INP 원천에 workbook 재구성 암시 금지.");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(req.WorkbookId) || string.IsNullOrWhiteSpace(req.SheetId) || string.IsNullOrWhiteSpace(req.SelectionId))
                errors.Add("IDENTITY_REQUIRED: workbookId+sheetId+selectionId 동결 필수(active sheet/name만으론 불충분).");
            if (string.IsNullOrWhiteSpace(req.RowMapping))
                errors.Add("ROW_MAPPING_REQUIRED: workbook 파생은 명시 row/typed mapping 필수.");
            if (string.IsNullOrWhiteSpace(req.WorkbookRevision))
                errors.Add("WORKBOOK_REVISION_REQUIRED: fresh workbook revision 필수.");
            if (req.FormulaCacheUnresolved)
                errors.Add("FORMULA_CACHE_UNRESOLVED: formula/cache 미해결 — 보류(재계산 책임 미확정).");
            if (req.MissingValues)
                errors.Add("MISSING_VALUES: 결측값 존재 — 보류(명시 처리 전 내보내기 금지).");
        }
        if (errors.Count > 0) return Refused(steps, errors, diag, req);

        var kmlReq = new Epanet2KmlRequest(req.InpBytes, req.InpHash, req.ParserProfile, req.SourceCrs,
            req.AxisOrder, req.Altitude, req.Datum, req.ExpectedRevision, req.Mode, req.TargetPath,
            req.Conflict, req.Viewer, req.ViewerUrl);
        var kml = Epanet2KmlEngine.Run(kmlReq);
        if (kml.Errors.Count > 0)
        {
            foreach (var er in kml.Errors) errors.Add(er);
            return Refused(steps, errors, diag, req);
        }

        string sourceKind = req.Source == EkxSource.InpSnapshot ? "INP_SNAPSHOT" : "WORKBOOK_DERIVED";
        string lineage = req.Source == EkxSource.InpSnapshot
            ? "inp_hash=" + req.InpHash
            : "workbook=" + req.WorkbookId + " sheet=" + req.SheetId + " selection=" + req.SelectionId + " revision=" + req.WorkbookRevision;
        steps.Add($"소스 {sourceKind} identity 동결 · 불변 snapshot → 공유 KML plan(G-308 엔진 재사용·별도 진입) · 노드 {kml.Nodes.Count} · 링크 {kml.Links.Count}.");
        steps.Add($"모드 {req.Mode}: PUBLISH 의도 파일만/LAUNCH viewer 독립 · workbook 읽기전용·원본 formula/value 불변.");

        diag.Add("EXCEL_INPUT_RESPONSIBILITY=UNRESOLVED: 실제 Excel 입력 책임·cache/recalc·parser profile·viewer invocation·target 권리 미확정.");
        diag.Add("EVIDENCE=INHERITED_ONLY_NO_FACT_UPGRADE: 승계 명세·사실 업그레이드 없음.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-363 Epanet2KmlExcel PROVENANCE]");
        sb.AppendLine("separate_entry_from_G308=TRUE");
        sb.AppendLine("source_kind=" + sourceKind);
        sb.AppendLine("identity_frozen=TRUE");
        sb.AppendLine("active_sheet_name_alone_insufficient=TRUE");
        sb.AppendLine("inp_no_workbook_reconstruction=TRUE");
        sb.AppendLine("workbook_row_mapping_explicit=TRUE");
        sb.AppendLine("formula_cache_missing_distinguished=TRUE");
        sb.AppendLine("shared_kml_plan_reused=TRUE");
        sb.AppendLine("workbook_readonly_unchanged=TRUE");
        sb.AppendLine("publish_launch_separate=TRUE");
        sb.AppendLine("reuse=LC310606-CRS,TECH-AXIS-001,TECH-EXCEL-TABLE-SNAPSHOT-001,TECH-EXPORTLIFECYCLE-001,TECH-FILE-001,TECH-GEOEXPORT-001");
        sb.AppendLine("excel_input_viewer_rights=UNRESOLVED evidence=INHERITED_ONLY");
        var receipt = "[G-363 Epanet2KmlExcel RECEIPT]\nsource=" + sourceKind + "\nmode=" + req.Mode + "\nmain=" + kml.MainPath + "\nmanifest=" + kml.ManifestPath + "\nworkbook_unchanged=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_PUBLISH";
        return new EkxResult(steps, errors, kml, sourceKind, lineage, true, diag, sb.ToString(), receipt);
    }

    private static EkxResult Refused(List<string> steps, List<string> errors, List<string> diag, EkxRequest req)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(KML 미생성·workbook 불변).");
        return new EkxResult(steps, errors, null, req.Source.ToString(), "", true, diag, "", "result=REFUSED no_change=TRUE");
    }
}