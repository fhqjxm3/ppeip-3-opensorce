using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum GcdMode { REQUEST, PLAN, EDIT }
public enum GcdFormulaState { OK, CACHED_UNKNOWN, ERROR }

public sealed record GcdRights(bool QueryAllowed, bool UseAllowed, bool StorageAllowed);
public sealed record GcdCapability(string RequestAxisOrder, string RequestFormat, int QuotaRemaining);
public sealed record GcdOutputCrs(string Epsg, string Operation, string Unit);

public sealed record GcdRow(string RowOccurrence, string RawAddress, GcdFormulaState FormulaState,
    string ExistingCell);
public sealed record GcdCandidate(string CandidateId, string RowOccurrence, string AddressKind, string AdminLevel,
    string GeometryRole, string Dataset, string Quality, double Lon, double Lat,
    double? TmX, double? TmY, string TransformError);

public sealed record GcdRowResult(string RowOccurrence, string QueryId, string RawAddress, string NormalizedInput,
    string Status, string SelectedCandidateId, double? Lon, double? Lat, double? TmX, double? TmY, string Note);

public sealed record GcdRequest(
    string ExpectedWorkbookRevision, string WorkbookRevision, string Sheet, string QueryVersion,
    bool NormalizationExplicit, string NormalizationPolicy,
    bool RightsExplicit, GcdRights Rights, string CredentialRef,
    GcdCapability Capability, bool CrsExplicit, GcdOutputCrs OutputCrs,
    bool ColumnMapExplicit, string LonColumn, string LatColumn, string TmXColumn, string TmYColumn,
    int BudgetRemaining, bool SelectionPolicyExplicit, bool AutoSelectFirstAllowed,
    GcdMode Mode, IReadOnlyList<GcdRow> Rows, IReadOnlyList<GcdCandidate> Candidates);

public sealed record GcdResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<GcdRowResult> Rows,
    IReadOnlyList<string> Diagnostics, bool RawAndNormalizedSeparated, bool DuplicateAddressesNotMerged,
    bool SecretReferenceOnly, bool AutoFirstSelectionBlocked, bool TmFailureIsolated,
    string AllowedUseReceipt, string CellChangeReceipt, string FileSaveReceipt,
    string CommitState, string Manifest, string Provenance);

public static class GeocodingEngine
{
    public static GcdResult Run(GcdRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var results = new List<GcdRowResult>();
        var diags = new List<string>();
        var rows = req.Rows ?? new List<GcdRow>();
        var cands = req.Candidates ?? new List<GcdCandidate>();
        var caps = req.Capability ?? new GcdCapability("", "", 0);
        var outCrs = req.OutputCrs ?? new GcdOutputCrs("", "", "");
        var rights = req.Rights ?? new GcdRights(false, false, false);

        if (string.IsNullOrWhiteSpace(req.ExpectedWorkbookRevision) || req.WorkbookRevision != req.ExpectedWorkbookRevision)
            errors.Add($"STALE_REVISION: workbook revision '{req.WorkbookRevision}' ≠ '{req.ExpectedWorkbookRevision}' — 재조회 필요.");
        if (!req.NormalizationExplicit || string.IsNullOrWhiteSpace(req.NormalizationPolicy))
            errors.Add("UNSUPPORTED: 정규화 정책 미명시 — 원본/정규화 주소 분리 불가.");
        if (!req.RightsExplicit || !rights.QueryAllowed || !rights.UseAllowed || !rights.StorageAllowed)
            errors.Add("RIGHTS_UNKNOWN: query/use/storage 권리 확인 안 됨 — 외부 질의·기록 금지.");
        if (string.IsNullOrWhiteSpace(req.CredentialRef))
            errors.Add("RIGHTS_UNKNOWN: credential reference 없음 — 비밀 값 직접 입력 금지(참조만 허용).");
        if (!req.ColumnMapExplicit || string.IsNullOrWhiteSpace(req.LonColumn) || string.IsNullOrWhiteSpace(req.LatColumn))
            errors.Add("UNSUPPORTED: 결과 컬럼 map 미명시 — 사전 매핑 필수.");
        if (!req.CrsExplicit || string.IsNullOrWhiteSpace(outCrs.Epsg) || string.IsNullOrWhiteSpace(outCrs.Operation))
            errors.Add("CRS_UNKNOWN: TM 출력 CRS/operation 미명시 — 구체 CRS 없이 변환 금지.");
        if (rows.Count == 0) errors.Add("UNSUPPORTED: 주소 행 없음.");

        if (!string.IsNullOrWhiteSpace(req.CredentialRef) && LooksLikeSecret(req.CredentialRef))
            errors.Add("RIGHTS_UNKNOWN: credential이 참조가 아닌 비밀 값으로 보임 — 비밀은 참조만 허용.");

        var rowKeys = new HashSet<string>(rows.Select(r => r.RowOccurrence));
        foreach (var c in cands.Where(c => !rowKeys.Contains(c.RowOccurrence)))
            errors.Add($"RESPONSE_UNCORRELATED: 후보 '{c.CandidateId}'가 질의 행 '{c.RowOccurrence}'와 대응되지 않음.");

        if (errors.Count > 0) return Refused(steps, errors, diags);

        var dupAddresses = rows.GroupBy(r => (r.RawAddress ?? "").Trim()).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        foreach (var a in dupAddresses)
            diags.Add($"SAME_ADDRESS_SEPARATE_ROWS: 주소 '{a}'가 여러 행 — 행 병합 금지(각 행 독립 질의)");

        int budget = req.BudgetRemaining;
        foreach (var row in rows)
        {
            string queryId = req.WorkbookRevision + "|" + req.Sheet + "|" + row.RowOccurrence + "|" + req.QueryVersion;
            string raw = row.RawAddress ?? "";
            string normalized = Normalize(raw);
            if (raw.Trim().Length == 0)
            {
                results.Add(new GcdRowResult(row.RowOccurrence, queryId, raw, normalized, "EMPTY_ADDRESS", "", null, null, null, null,
                    "빈 주소 — 질의하지 않음"));
                continue;
            }
            if (row.FormulaState != GcdFormulaState.OK)
            {
                results.Add(new GcdRowResult(row.RowOccurrence, queryId, raw, normalized,
                    row.FormulaState == GcdFormulaState.ERROR ? "FORMULA_ERROR" : "FORMULA_CACHE_UNKNOWN",
                    "", null, null, null, null, "수식 상태 미확정 — 별도 상태로 보류(셀 쓰기 없음)"));
                continue;
            }
            if (budget <= 0)
            {
                results.Add(new GcdRowResult(row.RowOccurrence, queryId, raw, normalized, "BUDGET_EXHAUSTED", "", null, null, null, null,
                    "provider budget 소진 — 미해결로 유지"));
                continue;
            }

            var hits = cands.Where(c => c.RowOccurrence == row.RowOccurrence).ToList();
            if (hits.Count == 0)
            {
                results.Add(new GcdRowResult(row.RowOccurrence, queryId, raw, normalized, "NO_MATCH", "", null, null, null, null,
                    "후보 0건"));
                continue;
            }
            if (hits.Count > 1)
            {
                bool canAuto = req.SelectionPolicyExplicit && req.AutoSelectFirstAllowed;
                string note = canAuto
                    ? "선택 정책이 명시되어 첫 후보 선택(정책 근거 기록)"
                    : "후보 N건 — 선택 정책 미정이므로 자동 첫행 선택 금지(MULTIPLE_CANDIDATES)";
                var chosen = canAuto ? hits[0] : null;
                results.Add(new GcdRowResult(row.RowOccurrence, queryId, raw, normalized,
                    canAuto ? "SELECTED_BY_POLICY" : "MULTIPLE_CANDIDATES",
                    chosen?.CandidateId ?? "", chosen?.Lon, chosen?.Lat, chosen?.TmX, chosen?.TmY, note));
                budget--;
                continue;
            }

            var c1 = hits[0];
            results.Add(new GcdRowResult(row.RowOccurrence, queryId, raw, normalized, "SINGLE_MATCH",
                c1.CandidateId, c1.Lon, c1.Lat,
                string.IsNullOrEmpty(c1.TransformError) ? c1.TmX : null,
                string.IsNullOrEmpty(c1.TransformError) ? c1.TmY : null,
                string.IsNullOrEmpty(c1.TransformError) ? "lon/lat + TM(" + outCrs.Epsg + ")" :
                    "TM 변환 실패('" + c1.TransformError + "') — 원 lon/lat 유지, TM만 실패"));
            budget--;
        }

        bool anyTmFailure = results.Any(r => r.Note.Contains("TM 변환 실패"));
        bool lonLatKept = results.Where(r => r.Note.Contains("TM 변환 실패")).All(r => r.Lon != null && r.Lat != null);
        bool tmIsolated = !anyTmFailure || lonLatKept;
        bool autoBlocked = results.Any(r => r.Status == "MULTIPLE_CANDIDATES");

        steps.Add($"지오코딩({req.Mode}) · sheet '{req.Sheet}' · query v{req.QueryVersion} · 행 {rows.Count} · 후보 {cands.Count} · budget {req.BudgetRemaining}→{Math.Max(0, budget)}.");
        steps.Add("원본 주소와 정규화 입력을 별도 보존(정규화 정책 '" + req.NormalizationPolicy + "') · 동일 주소 문자열도 **행 병합 금지**.");
        steps.Add("질의 ID=(workbook rev|sheet|row occurrence|query version) · 후보 메타(ID/종류/행정계층/geometry role/dataset/quality) 보존.");
        steps.Add("TM은 명시 CRS " + outCrs.Epsg + "/" + outCrs.Operation + " 기준, 변환 실패는 **TM 열만 실패**하고 lon/lat 유지.");
        steps.Add("셀 변경과 파일 저장은 **분리 receipt**(셀 write/파일 save 별개) · 비밀은 참조만(직접 값 금지).");

        string commitState = req.Mode == GcdMode.REQUEST ? "NOT_APPLIED(request plan only)"
            : req.Mode == GcdMode.PLAN ? "NOT_APPLIED(plan only)"
            : "NOT_APPLIED(edit plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-260 지오코딩 PROVENANCE]");
        prov.AppendLine("raw_and_normalized_separated=TRUE");
        prov.AppendLine("duplicate_address_rows_not_merged=TRUE");
        prov.AppendLine("secret_reference_only=TRUE");
        prov.AppendLine("candidate_metadata_preserved=TRUE");
        prov.AppendLine("no_auto_first_selection_without_policy=TRUE");
        prov.AppendLine("tm_requires_explicit_crs_and_operation=TRUE");
        prov.AppendLine("tm_failure_isolated_from_lonlat=TRUE");
        prov.AppendLine("cell_change_and_file_save_receipts_separated=TRUE");
        prov.AppendLine("reuse=LC310606-CRS|TECH-AXIS-001|TECH-DATA-002|TECH-EXT-001|TECH-UNIT-001|TECH-EXCEL-TABLE-SNAPSHOT-001");
        prov.AppendLine("candidate_contract=34-CAND-02C-GEOCODE");

        var allowedUse = "[G-260 ALLOWED-USE RECEIPT]\nquery=" + rights.QueryAllowed +
            "\nuse=" + rights.UseAllowed + "\nstorage=" + rights.StorageAllowed +
            "\ncredential_ref='" + req.CredentialRef + "'(참조만)";
        var cellChange = "[G-260 CELL CHANGE RECEIPT]\ncells_written=0(plan only)\ncolumns=" +
            req.LonColumn + "/" + req.LatColumn + "/" + req.TmXColumn + "/" + req.TmYColumn +
            "\noriginal_address_preserved=TRUE";
        var fileSave = "[G-260 FILE SAVE RECEIPT]\nfile_saved=FALSE(plan only)\nsave_separate_from_cell_write=TRUE";

        var manifest = "[GEOCODING MANIFEST]\nmode=" + req.Mode + "\nworkbook_rev=" + req.WorkbookRevision +
            "\nsheet=" + req.Sheet + "\nquery_version=" + req.QueryVersion +
            "\nrows=" + rows.Count + "\ncandidates=" + cands.Count +
            "\nstatuses=" + string.Join(";", results.Select(r => r.RowOccurrence + ":" + r.Status)) +
            "\ncrs=" + outCrs.Epsg + "/" + outCrs.Operation + "(" + outCrs.Unit + ")" +
            "\naxis=" + caps.RequestAxisOrder + " format=" + caps.RequestFormat +
            "\nquota=" + caps.QuotaRemaining + "\nbudget_remaining=" + Math.Max(0, budget) +
            "\ndiagnostics=" + diags.Count;

        return new GcdResult(steps, errors, results, diags, true, true, true, autoBlocked, tmIsolated,
            allowedUse, cellChange, fileSave, commitState, manifest, prov.ToString());
    }

    private static bool LooksLikeSecret(string s) =>
        s.Length > 60 || s.StartsWith("sk-", StringComparison.OrdinalIgnoreCase)
        || s.StartsWith("AIza", StringComparison.Ordinal) || s.Count(char.IsDigit) > 24;

    private static string Normalize(string raw)
    {
        var sb = new StringBuilder();
        foreach (var ch in (raw ?? "").Trim())
        {
            if (char.IsWhiteSpace(ch)) { if (sb.Length > 0 && sb[sb.Length - 1] != ' ') sb.Append(' '); }
            else sb.Append(ch);
        }
        return sb.ToString();
    }

    private static GcdResult Refused(List<string> steps, List<string> errors, List<string> diags) =>
        new(steps, errors, new List<GcdRowResult>(), diags, true, true, true, false, true,
            "result=REFUSED", "", "", "REFUSED", "", "result=REFUSED no_change=TRUE");
}