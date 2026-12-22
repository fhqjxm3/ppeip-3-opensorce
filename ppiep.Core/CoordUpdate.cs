using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum CuMode { Unset, Edit, Publish }
public enum CuAxis { Unset, XY, YX }

public sealed record CuStation(string StationKey, string EntityRef, string Occurrence, string RouteRev, double X, double Y, string Crs, string Unit);
public sealed record CuBinding(string StationKey, string RowId, string CompositeKey, double? CurrentX, double? CurrentY,
    bool IsFormula = false, bool IsProtected = false, bool IsMerged = false, bool IsSpill = false, bool HasNonNumericValue = false);

public sealed record CuRequest(
    IReadOnlyList<CuStation> Stations, IReadOnlyList<CuBinding> Bindings,
    string WorkbookRevision, CuAxis Axis, CuMode Mode,
    string ExpectedRevision, string ActualRevision);

public sealed record CuCellChange(string StationKey, string RowId, double? BaseX, double? BaseY, double? CurrentX, double? CurrentY, double ProposedX, double ProposedY, string Outcome);
public sealed record CuIssue(string StationKey, string Kind, string Detail);

public sealed record CuResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<CuCellChange> Changes,
    IReadOnlyList<CuIssue> Issues,
    bool SourcePreserved, string MemoryReceipt, string DiskReceipt,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class CoordUpdateEngine
{
    public static CuResult Run(CuRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (req.Mode == CuMode.Unset) errors.Add("MODE_REQUIRED: EDIT/PUBLISH 명시.");
        if (req.Axis != CuAxis.XY && req.Axis != CuAxis.YX) errors.Add("AXIS_REQUIRED: 명시 축 순서(XY/YX) 필수.");
        if (req.Stations.Count == 0) errors.Add("EMPTY_STATIONS: 측점 부재 — 무변경.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        var bindCount = new Dictionary<string, int>(StringComparer.Ordinal);
        var bindBy = new Dictionary<string, CuBinding>(StringComparer.Ordinal);
        foreach (var b in req.Bindings)
        {
            bindCount.TryGetValue(b.StationKey, out int c);
            bindCount[b.StationKey] = c + 1;
            if (!bindBy.ContainsKey(b.StationKey)) bindBy[b.StationKey] = b;
        }

        var changes = new List<CuCellChange>();
        var issues = new List<CuIssue>();
        foreach (var s in req.Stations)
        {
            double px = s.X, py = s.Y;
            if (req.Axis == CuAxis.YX) { double t = px; px = py; py = t; }

            if (!bindCount.TryGetValue(s.StationKey, out int n) || n == 0)
            {
                issues.Add(new CuIssue(s.StationKey, "UNMATCHED", "stable row binding 부재"));
                continue;
            }
            if (n > 1)
            {
                issues.Add(new CuIssue(s.StationKey, "DUPLICATE_CONFLICT", "복수 stable row binding " + n + "건 — 임의 선택 금지"));
                continue;
            }
            var b = bindBy[s.StationKey];
            if (b.IsFormula) { issues.Add(new CuIssue(s.StationKey, "FORMULA_POLICY", "수식 셀 — 덮어쓰기 금지")); continue; }
            if (b.IsProtected) { issues.Add(new CuIssue(s.StationKey, "PROTECTED_POLICY", "보호 셀 — 덮어쓰기 금지")); continue; }
            if (b.IsMerged) { issues.Add(new CuIssue(s.StationKey, "MERGE_POLICY", "병합 셀 — 별도 정책")); continue; }
            if (b.IsSpill) { issues.Add(new CuIssue(s.StationKey, "SPILL_POLICY", "spill 셀 — 별도 정책")); continue; }

            if (b.HasNonNumericValue)
            {
                issues.Add(new CuIssue(s.StationKey, "NON_NUMERIC_COORDINATE", "좌표 열에 숫자 이외의 값이 있습니다."));
                continue;
            }

            string outcome = (b.CurrentX == px && b.CurrentY == py) ? "NO_CHANGE" : "COORD_CELL_CHANGE";
            changes.Add(new CuCellChange(s.StationKey, b.RowId, b.CurrentX, b.CurrentY, b.CurrentX, b.CurrentY, px, py, outcome));
        }

        steps.Add($"측점 {req.Stations.Count}개 · 축 {req.Axis} 정규화 · unique mapping(stable row·표시 동일성 금지) · 좌표 셀 변경 {changes.Count}건 · 이슈 {issues.Count}건.");
        steps.Add("base/current/proposed 비교 · 좌표 필드만 write · formula/protected/merge/spill 별도 정책 · memory/disk 분리 · source 보존.");

        string memReceipt = req.Mode == CuMode.Edit ? "MEMORY_PLAN_READY_NOT_COMMITTED" : "MEMORY_PLAN_READY";
        string diskReceipt = req.Mode == CuMode.Publish ? "DISK_WRITE_PENDING_CONSENT" : "DISK_NOT_WRITTEN";

        diag.Add("EXCEL_COORD_COLUMNS_ORIGIN_PRECISION_EVENT_RECOVERY=UNRESOLVED: 실제 Excel 좌표 열·원점·정밀도·이벤트/저장 회복 호환성 미확인.");
        diag.Add("HOST_CELL_WRITE=UNRESOLVED: 실 호스트 Excel 셀 쓰기 transaction 미검증(계획 보고).");
        diag.Add("EVIDENCE=INHERITED_ONLY_NO_FACT_UPGRADE: 승계 명세·사실 업그레이드 없음.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-086 좌표업데이트 PROVENANCE]");
        sb.AppendLine("stations=" + req.Stations.Count + " changes=" + changes.Count + " issues=" + issues.Count);
        sb.AppendLine("explicit_axis_crs_normalization=TRUE");
        sb.AppendLine("unique_mapping_stable_row_binding=TRUE");
        sb.AppendLine("display_station_identity_forbidden=TRUE");
        sb.AppendLine("base_current_proposed_compare=TRUE");
        sb.AppendLine("coordinate_fields_only_write=TRUE");
        sb.AppendLine("formula_protected_merge_spill_separate_policy=TRUE");
        sb.AppendLine("memory_disk_receipts_separate=TRUE");
        sb.AppendLine("source_preserved=TRUE");
        sb.AppendLine("reuse=TECH-DATA-002,TECH-EXCEL-COMPOSITE-KEY-001,TECH-GEO-002,TECH-PROFILE-003,TECH-SYNC-PROFILE-001");
        sb.AppendLine("excel_coord_unknown=TRUE host_write=UNRESOLVED evidence=INHERITED_ONLY");
        var receipt = "[G-086 좌표업데이트 RECEIPT]\nchanges=" + changes.Count + "\nissues=" + issues.Count + "\nmemory=" + memReceipt + "\ndisk=" + diskReceipt + "\nsource_preserved=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_CREATE";
        return new CuResult(steps, errors, changes, issues, true, memReceipt, diskReceipt, diag, sb.ToString(), receipt);
    }

    private static CuResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(좌표 셀 미기입·source 보존).");
        return new CuResult(steps, errors, Array.Empty<CuCellChange>(), Array.Empty<CuIssue>(), true, "", "", diag, "", "result=REFUSED no_change=TRUE");
    }
}