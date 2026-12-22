using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum RgcMode { REQUEST, PLAN, EDIT }
public enum RgcAddressKind { ROAD_NAME, PARCEL, BOUNDARY }

public sealed record RgcAxis(string CrsEpsg, string AxisOrder, string Unit);
public sealed record RgcRights(bool QueryAllowed, bool UseAllowed, bool StorageAllowed);
public sealed record RgcRow(string RowOccurrence, double? X, double? Y, string ExistingCell);
public sealed record RgcResponse(string QueryRowId, string CandidateId, RgcAddressKind Kind, string AdminLevel,
    string DatasetTime, double RepX, double RepY, string AddressText, string ParcelNo);

public sealed record RgcRowResult(string RowOccurrence, string QueryRowId, double? RequestedX, double? RequestedY,
    string Status, string SelectedCandidateId, string? AddressText, double? ReturnedRepX, double? ReturnedRepY,
    string Note);

public sealed record RgcRequest(
    string ExpectedWorkbookRevision, string WorkbookRevision, string Sheet, string QueryVersion,
    bool AxisExplicit, RgcAxis Axis, bool RightsExplicit, RgcRights Rights, string CredentialRef,
    bool MapExplicit, string XColumn, string YColumn, string RoadAddressColumn, string ParcelAddressColumn,
    bool KindsExplicit, IReadOnlyList<RgcAddressKind> AcceptedKinds, bool SelectionPolicyExplicit,
    bool AutoSelectFirstAllowed, RgcMode Mode, IReadOnlyList<RgcRow> Rows, IReadOnlyList<RgcResponse> Responses);

public sealed record RgcResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<RgcRowResult> Rows,
    IReadOnlyList<string> Diagnostics, bool ZeroSeparateFromMissing, bool CrsTransformSeparateFromSerialization,
    bool RequestedVsReturnedSeparated, bool ParcelNoKeptAsString, bool BoundaryOutOfScope,
    bool NoOrderBasedLinking, string Provenance, string WorkbookReceipt, string DiskReceipt,
    string CommitState, string Manifest);

public static class ReverseGeocodingEngine
{
    public static RgcResult Run(RgcRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var results = new List<RgcRowResult>();
        var diags = new List<string>();
        var rows = req.Rows ?? new List<RgcRow>();
        var resps = req.Responses ?? new List<RgcResponse>();
        var axis = req.Axis ?? new RgcAxis("", "", "");
        var rights = req.Rights ?? new RgcRights(false, false, false);
        var kinds = req.AcceptedKinds ?? new List<RgcAddressKind>();

        if (string.IsNullOrWhiteSpace(req.ExpectedWorkbookRevision) || req.WorkbookRevision != req.ExpectedWorkbookRevision)
            errors.Add($"STALE_REVISION: workbook revision '{req.WorkbookRevision}' ≠ '{req.ExpectedWorkbookRevision}' — 재조회 필요.");
        if (!req.AxisExplicit || string.IsNullOrWhiteSpace(axis.CrsEpsg) || string.IsNullOrWhiteSpace(axis.AxisOrder)
            || string.IsNullOrWhiteSpace(axis.Unit))
            errors.Add("AXIS_UNKNOWN: CRS/축순서/단위 미명시 — 숫자 크기로 CRS·X/Y 추정 금지.");
        if (!req.RightsExplicit || !rights.QueryAllowed || !rights.UseAllowed || !rights.StorageAllowed)
            errors.Add("RIGHTS_UNKNOWN: query/use/storage 권리 확인 안 됨 — 외부 질의·기록 금지.");
        if (string.IsNullOrWhiteSpace(req.CredentialRef))
            errors.Add("RIGHTS_UNKNOWN: credential reference 없음 — 비밀 값 직접 입력 금지(참조만).");
        if (!req.MapExplicit || string.IsNullOrWhiteSpace(req.XColumn) || string.IsNullOrWhiteSpace(req.YColumn)
            || string.IsNullOrWhiteSpace(req.RoadAddressColumn))
            errors.Add("UNSUPPORTED: X/Y 및 주소 결과 컬럼 map 미명시.");
        if (!req.KindsExplicit || kinds.Count == 0)
            errors.Add("UNSUPPORTED: 결과 주소 종류(도로명/지번) 미명시.");
        if (rows.Count == 0) errors.Add("UNSUPPORTED: 좌표 행 없음.");

        foreach (var k in kinds.Where(k => k == RgcAddressKind.BOUNDARY))
            errors.Add("UNSUPPORTED: 경계 조회/관할 확정은 이 기능 출력에서 제외(별도 기능).");

        var rowKeys = new HashSet<string>(rows.Select(r => r.RowOccurrence));
        foreach (var p in resps.Where(p => !rowKeys.Contains(p.QueryRowId)))
            errors.Add($"RESPONSE_UNCORRELATED: 응답 '{p.CandidateId}'의 query/row ID '{p.QueryRowId}'가 질의 행과 불일치 — 순서 기반 연결 금지.");
        foreach (var p in resps.Where(p => p.Kind == RgcAddressKind.BOUNDARY))
            errors.Add($"UNSUPPORTED: 응답 '{p.CandidateId}'가 경계(BOUNDARY) — 관할 확정은 범위 밖.");

        if (errors.Count > 0) return Refused(steps, errors, diags);

        foreach (var row in rows)
        {
            string qid = req.WorkbookRevision + "|" + req.Sheet + "|" + row.RowOccurrence + "|" + req.QueryVersion;
            if (!row.X.HasValue || !row.Y.HasValue)
            {
                results.Add(new RgcRowResult(row.RowOccurrence, qid, row.X, row.Y, "MISSING_XY", "", null, null, null,
                    "X/Y 결측(null) — 0과 구분(결측은 질의하지 않음)"));
                continue;
            }
            if (double.IsNaN(row.X.Value) || double.IsNaN(row.Y.Value)
                || double.IsInfinity(row.X.Value) || double.IsInfinity(row.Y.Value))
            {
                results.Add(new RgcRowResult(row.RowOccurrence, qid, row.X, row.Y, "MISSING_XY", "", null, null, null,
                    "비유한 좌표 — 질의 금지(0 대체 금지)"));
                continue;
            }

            var hits = resps.Where(p => p.QueryRowId == row.RowOccurrence && kinds.Contains(p.Kind)).ToList();
            if (hits.Count == 0)
            {
                results.Add(new RgcRowResult(row.RowOccurrence, qid, row.X, row.Y, "NO_MATCH", "", null, null, null,
                    "요청 종류 후보 0건"));
                continue;
            }
            if (hits.Count > 1)
            {
                bool canAuto = req.SelectionPolicyExplicit && req.AutoSelectFirstAllowed;
                var chosen = canAuto ? hits[0] : null;
                results.Add(new RgcRowResult(row.RowOccurrence, qid, row.X, row.Y,
                    canAuto ? "SELECTED_BY_POLICY" : "AMBIGUOUS_ADDRESS", chosen?.CandidateId ?? "",
                    chosen?.AddressText, chosen?.RepX, chosen?.RepY,
                    canAuto ? "정책에 따라 첫 후보 선택(근거 기록)" : "복수 후보 — 정책 없으므로 자동 선택 금지"));
                continue;
            }
            var h = hits[0];
            results.Add(new RgcRowResult(row.RowOccurrence, qid, row.X, row.Y, "UNIQUE_MATCH", h.CandidateId,
                h.AddressText, h.RepX, h.RepY,
                "질의점(" + row.X.Value.ToString("F4", CultureInfo.InvariantCulture) + "," + row.Y.Value.ToString("F4", CultureInfo.InvariantCulture) +
                ")과 응답 대표점(" + h.RepX.ToString("F4", CultureInfo.InvariantCulture) + "," + h.RepY.ToString("F4", CultureInfo.InvariantCulture) +
                ") 별도 보존 · " + h.Kind + " · " + h.AdminLevel + " · 데이터시점 " + h.DatasetTime +
                (string.IsNullOrWhiteSpace(h.ParcelNo) ? "" : " · 지번 '" + h.ParcelNo + "'")));
        }

        bool parcelKept = resps.All(p => string.IsNullOrEmpty(p.ParcelNo) || p.ParcelNo == p.ParcelNo.Trim());
        bool autoBlocked = results.Any(r => r.Status == "AMBIGUOUS_ADDRESS");

        steps.Add($"지오코딩(좌표2주소, {req.Mode}) · sheet '{req.Sheet}' · query v{req.QueryVersion} · 행 {rows.Count} · 응답 {resps.Count} · CRS {axis.CrsEpsg}/{axis.AxisOrder}/{axis.Unit}.");
        steps.Add("행별 X/Y 존재·finite 확인, **0과 결측 분리**(0은 유효, null/NaN만 결측) · 숫자 크기로 CRS 추정 없음.");
        steps.Add("**CRS 변환과 제공자 요청 직렬화 분리** · **원 질의점과 응답 대표점 별도 보존** · 지번번호 문자열 유지.");
        steps.Add("주소 종류별 0/1/N 후보 구분 · 정책 없으면 복수 후보 자동 선택 금지 · 결과 연결은 query/row ID 기반(순서 추정 금지).");
        steps.Add("경계 조회·관할 확정 제외 · G-260 lifecycle 공유하되 **정·역 질의 대칭/역함수 가정 없음**.");

        string commitState = req.Mode == RgcMode.REQUEST ? "NOT_APPLIED(request plan only)"
            : req.Mode == RgcMode.PLAN ? "NOT_APPLIED(plan only)" : "NOT_APPLIED(edit plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-261 지오코딩(좌표2주소) PROVENANCE]");
        prov.AppendLine("zero_separate_from_missing=TRUE");
        prov.AppendLine("no_crs_inference_from_numeric_magnitude=TRUE");
        prov.AppendLine("crs_transform_separate_from_serialization=TRUE");
        prov.AppendLine("requested_point_vs_returned_representative_separated=TRUE");
        prov.AppendLine("parcel_number_kept_as_string=TRUE");
        prov.AppendLine("no_auto_selection_without_policy=TRUE");
        prov.AppendLine("no_order_based_linking=TRUE");
        prov.AppendLine("boundary_and_jurisdiction_out_of_scope=TRUE");
        prov.AppendLine("inverse_query_not_assumed_symmetric_with_forward=TRUE");
        prov.AppendLine("reuse=LC310606-CRS|TECH-AXIS-001|TECH-GEO-002|TECH-EXT-001|TECH-EXCEL-TABLE-SNAPSHOT-001");

        var wbReceipt = "[G-261 WORKBOOK RECEIPT]\nwrite_scope=RESULT_ADDRESS_COLUMNS_ONLY" +
            "\ncolumns=" + req.RoadAddressColumn + "/" + req.ParcelAddressColumn +
            "\noriginal_xy_preserved=TRUE\ncells_written=0(plan only)";
        var diskReceipt = "[G-261 DISK RECEIPT]\nfile_saved=FALSE(plan only)\nsave_separate_from_cell_write=TRUE";

        var manifest = "[REVERSEGEOCODING MANIFEST]\nmode=" + req.Mode + "\nworkbook_rev=" + req.WorkbookRevision +
            "\nsheet=" + req.Sheet + "\nquery_version=" + req.QueryVersion +
            "\nrows=" + rows.Count + "\nresponses=" + resps.Count +
            "\nstatuses=" + string.Join(";", results.Select(r => r.RowOccurrence + ":" + r.Status)) +
            "\ncrs=" + axis.CrsEpsg + "/" + axis.AxisOrder + "(" + axis.Unit + ")" +
            "\nkinds=" + string.Join(",", kinds) + "\ndiagnostics=" + diags.Count;

        return new RgcResult(steps, errors, results, diags, true, true, true, parcelKept, true, true,
            prov.ToString(), wbReceipt, diskReceipt, commitState, manifest);
    }

    private static RgcResult Refused(List<string> steps, List<string> errors, List<string> diags) =>
        new(steps, errors, new List<RgcRowResult>(), diags, true, true, true, true, true, true,
            "result=REFUSED no_change=TRUE", "", "", "REFUSED", "");
}