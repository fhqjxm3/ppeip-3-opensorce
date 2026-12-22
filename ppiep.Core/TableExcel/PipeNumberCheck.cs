using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public sealed record CadTextKey(string ObjectId, string RawText);
public sealed record SheetKeyCell(int Row, string Address, string? RawValue, bool IsFormula, bool IsError);
public sealed record CheckTargetCell(int Row, string Address, string? CurrentRaw, bool IsFormula, bool IsError, bool Protected);
public sealed record ExplicitCheckTarget(string ObjectId, int Row, string ExpectedCurrent);

public sealed record PipeCheckRequest(
    string WorkbookRevision,
    string CadSnapshotRevision,
    IReadOnlyList<CadTextKey> CadTexts,
    IReadOnlyList<SheetKeyCell> KeyCells,
    IReadOnlyList<CheckTargetCell> CheckCells,
    string SheetName,
    string KeyColumn,
    string CheckColumn,
    LeadingZeroPolicy LeadingZero,
    CasePolicy Case,
    KeyComparePolicy Compare,
    string CheckMark,
    bool PlanChecks,
    IReadOnlyList<ExplicitCheckTarget> ExplicitTargets);

public sealed record PipeCheckMatch(string ObjectId, string RawKey, string NormalizedKey, string Status, IReadOnlyList<string> Refs);
public sealed record CheckChange(int Row, string Address, string Before, string After, string Fingerprint);

public sealed record PipeCheckResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<PipeCheckMatch> Matches,
    IReadOnlyList<string> Unmatched,
    IReadOnlyList<string> Duplicates,
    IReadOnlyList<string> NormalizationCollisions,
    IReadOnlyList<CheckChange> CheckPlan,
    IReadOnlyList<string> CheckRejections,
    string Receipt);

public static class PipeNumberCheckEngine
{
    public const string NormalizationVersion = "nz-v1(leading-zero+case+compare)";

    public static PipeCheckResult Run(PipeCheckRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var matches = new List<PipeCheckMatch>();
        var unmatched = new List<string>();
        var duplicates = new List<string>();
        var collisions = new List<string>();
        var plan = new List<CheckChange>();
        var rejections = new List<string>();

        if (string.IsNullOrWhiteSpace(req.WorkbookRevision)) errors.Add("REVISION_CONFLICT: workbook revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.CadSnapshotRevision)) errors.Add("REVISION_CONFLICT: CAD snapshot revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.SheetName) || string.IsNullOrWhiteSpace(req.KeyColumn) || string.IsNullOrWhiteSpace(req.CheckColumn))
            errors.Add("UNBOUND_RANGE: worksheet/key열/check열 바인딩 명시 필수.");
        if (req.CadTexts.Count == 0) errors.Add("KEY_MISSING: 선택 CAD TEXT 없음.");
        if (req.KeyCells.Count == 0) errors.Add("UNBOUND_RANGE: 키 셀 snapshot 없음(시트/범위 바인딩 확인).");
        if (req.PlanChecks && string.IsNullOrWhiteSpace(req.CheckMark)) errors.Add("CHECKMARK_REQUIRED: 체크 마크 문자열 명시 필수(기본값 없음).");
        if (errors.Count > 0) return Empty(steps, errors, "거절: 게이트 미충족.");
        steps.Add($"revision wb={req.WorkbookRevision} cad={req.CadSnapshotRevision} · 시트 {req.SheetName} key={req.KeyColumn} check={req.CheckColumn}");
        steps.Add($"비교정책 LeadingZero={req.LeadingZero} Case={req.Case} Compare={req.Compare} · {NormalizationVersion}");

        var map = new Dictionary<string, List<SheetKeyCell>>(StringComparer.Ordinal);
        var rawByKey = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var kc in req.KeyCells)
        {
            if (kc.IsError) { rejections.Add($"FORMULA_ERROR: 키 셀 {kc.Address} 오류 값 — 매칭 제외(원본 보존)."); continue; }
            if (kc.IsFormula) { rejections.Add($"FORMULA_ERROR: 키 셀 {kc.Address} 수식 — 평가값 추론 금지, 매칭 제외."); continue; }
            if (kc.RawValue == null || kc.RawValue.Length == 0) continue;
            string norm = Normalize(kc.RawValue, req);
            if (!map.ContainsKey(norm)) { map[norm] = new List<SheetKeyCell>(); rawByKey[norm] = new HashSet<string>(StringComparer.Ordinal); }
            map[norm].Add(kc);
            rawByKey[norm].Add(kc.RawValue);
        }
        foreach (var kv in map)
        {
            if (kv.Value.Count > 1)
                duplicates.Add($"DUPLICATE_KEY: '{kv.Key}' 행 {string.Join(",", kv.Value.Select(c => c.Row.ToString(CultureInfo.InvariantCulture)))} (last-wins 금지).");
            if (rawByKey[kv.Key].Count > 1)
                collisions.Add($"NORMALIZATION_COLLISION: raw {string.Join("/", rawByKey[kv.Key].OrderBy(x => x, StringComparer.Ordinal))} → normalized '{kv.Key}'.");
        }
        steps.Add($"Excel 키 multimap {map.Count}키 · 중복 {duplicates.Count} · 정규화 충돌 {collisions.Count}");

        var checkByRow = new Dictionary<int, CheckTargetCell>();
        foreach (var cc in req.CheckCells)
        {
            if (!checkByRow.ContainsKey(cc.Row)) checkByRow[cc.Row] = cc;
        }
        var targets = new Dictionary<string, ExplicitCheckTarget>(StringComparer.Ordinal);
        foreach (var t in req.ExplicitTargets)
        {
            if (!targets.ContainsKey(t.ObjectId)) targets[t.ObjectId] = t;
        }

        foreach (var ct in req.CadTexts)
        {
            string rawKey = ct.RawText ?? "";
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                matches.Add(new PipeCheckMatch(ct.ObjectId, rawKey, "", "KeyMissing", Array.Empty<string>()));
                unmatched.Add($"KEY_MISSING: CAD {ct.ObjectId} raw 키 빈칸.");
                continue;
            }
            string norm = Normalize(rawKey, req);
            List<SheetKeyCell>? refs = map.ContainsKey(norm) ? map[norm] : null;
            int card = refs?.Count ?? 0;
            string status = card == 0 ? "NoMatch" : card == 1 ? "Unique" : "Multiple";
            var refAddrs = refs?.Select(c => c.Address).ToList() ?? new List<string>();
            bool ambiguous = req.Compare == KeyComparePolicy.NumericEquivalent && refs != null
                && refs.Any(c => !string.Equals(c.RawValue, ct.RawText, StringComparison.Ordinal));
            if (ambiguous) status = "Ambiguous";
            matches.Add(new PipeCheckMatch(ct.ObjectId, rawKey, norm, status, refAddrs));
            if (card == 0) unmatched.Add($"NO_MATCH: CAD {ct.ObjectId} '{ct.RawText}' → 시트 매칭 없음.");

            if (!req.PlanChecks) continue;

            int targetRow;
            if (status == "Unique") targetRow = refs![0].Row;
            else if (status == "Multiple" || status == "Ambiguous")
            {
                if (!targets.TryGetValue(ct.ObjectId, out var et))
                {
                    rejections.Add($"{(status == "Ambiguous" ? "AMBIGUOUS_MATCH" : "MULTIPLE_MATCH")}: CAD {ct.ObjectId} '{ct.RawText}' 일치 {card}건 {string.Join(",", refAddrs)} — 명시 target 필요(자동 첫 매칭 금지).");
                    continue;
                }
                if (!refAddrs.Contains(checkByRow.ContainsKey(et.Row) ? checkByRow[et.Row].Address : "") && !refs!.Any(c => c.Row == et.Row))
                {
                    rejections.Add($"UNBOUND_RANGE: CAD {ct.ObjectId} 명시 target 행 {et.Row} — 매칭 refs 밖(거절).");
                    continue;
                }
                if (!checkByRow.TryGetValue(et.Row, out var tcell))
                {
                    rejections.Add($"UNBOUND_RANGE: CAD {ct.ObjectId} 명시 target 행 {et.Row} 체크 셀 바인딩 부재.");
                    continue;
                }
                string tcur = tcell.CurrentRaw ?? "";
                if (!string.Equals(tcur, et.ExpectedCurrent, StringComparison.Ordinal))
                {
                    rejections.Add($"STALE_CHECK_CELL: CAD {ct.ObjectId} 행 {et.Row} 현재 '{tcur}' ≠ 기대 '{et.ExpectedCurrent}' — 재스냅샷 필요.");
                    continue;
                }
                targetRow = et.Row;
            }
            else continue;

            if (!checkByRow.TryGetValue(targetRow, out var cc))
            {
                rejections.Add($"UNBOUND_RANGE: 행 {targetRow} 체크 셀 바인딩 부재(CAD {ct.ObjectId}).");
                continue;
            }
            if (cc.Protected)
            {
                rejections.Add($"PROTECTED_RANGE: 행 {targetRow} {cc.Address} 보호 범위 — 체크 거절(원본 보존).");
                continue;
            }
            if (cc.IsFormula || cc.IsError)
            {
                rejections.Add($"FORMULA_ERROR: 행 {targetRow} {cc.Address} 수식/오류 — 덮어쓰기 금지.");
                continue;
            }
            string cur = cc.CurrentRaw ?? "";
            if (string.Equals(cur, req.CheckMark, StringComparison.Ordinal))
            {
                steps.Add($"멱등: 행 {targetRow} {cc.Address} 이미 '{req.CheckMark}' — 변경 없음.");
                continue;
            }
            string fp = Fingerprint(targetRow, cc.Address, cur);
            plan.Add(new CheckChange(targetRow, cc.Address, cur, req.CheckMark, fp));
            steps.Add($"체크 계획: 행 {targetRow} {cc.Address} '{cur}' → '{req.CheckMark}' (CAD {ct.ObjectId}, fingerprint {fp.Substring(0, 12)}…)");
        }

        return new PipeCheckResult(steps, errors, matches, unmatched, duplicates, collisions, plan, rejections,
            BuildReceipt(req, matches, plan, rejections, duplicates, collisions));
    }

    public static string Fingerprint(int row, string address, string currentRaw)
        => JsonContracts.Sha256Hex(Encoding.UTF8.GetBytes(row.ToString(CultureInfo.InvariantCulture) + "|" + address + "|" + currentRaw));

    private static string Normalize(string raw, PipeCheckRequest req)
    {
        string v = NumberFinder.NormalizeValue(raw, req.LeadingZero);
        if (req.Case == CasePolicy.Insensitive) v = v.ToUpperInvariant();
        if (req.Compare == KeyComparePolicy.NumericEquivalent
            && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            v = d.ToString("R", CultureInfo.InvariantCulture);
        return v;
    }

    private static PipeCheckResult Empty(List<string> steps, List<string> errors, string why)
    {
        steps.Add(why);
        return new PipeCheckResult(steps, errors, Array.Empty<PipeCheckMatch>(), Array.Empty<string>(),
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<CheckChange>(), Array.Empty<string>(), "result=REFUSED");
    }

    private static string BuildReceipt(PipeCheckRequest req, List<PipeCheckMatch> matches, List<CheckChange> plan,
        List<string> rejections, List<string> duplicates, List<string> collisions)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-345 관번호체크 RECEIPT]");
        sb.AppendLine($"workbook_revision={req.WorkbookRevision}");
        sb.AppendLine($"cad_revision={req.CadSnapshotRevision}");
        sb.AppendLine($"sheet={req.SheetName} key_column={req.KeyColumn} check_column={req.CheckColumn}");
        sb.AppendLine($"leading_zero={req.LeadingZero}");
        sb.AppendLine($"case_policy={req.Case}");
        sb.AppendLine($"compare_policy={req.Compare}");
        sb.AppendLine($"normalization_version={NormalizationVersion}");
        sb.AppendLine($"mode={(req.PlanChecks ? "QUERY+EDIT_PLAN" : "QUERY_ONLY")}");
        sb.AppendLine($"cad_keys={req.CadTexts.Count}");
        sb.AppendLine($"unique={matches.Count(m => m.Status == "Unique")}");
        sb.AppendLine($"multiple={matches.Count(m => m.Status == "Multiple")}");
        sb.AppendLine($"ambiguous={matches.Count(m => m.Status == "Ambiguous")}");
        sb.AppendLine($"no_match={matches.Count(m => m.Status == "NoMatch")}");
        sb.AppendLine($"duplicate_keys={duplicates.Count}");
        sb.AppendLine($"normalization_collisions={collisions.Count}");
        sb.AppendLine($"check_plan={plan.Count}");
        sb.AppendLine($"check_rejections={rejections.Count}");
        sb.AppendLine("search_readonly=TRUE (검색과 체크 마킹 분리)");
        sb.AppendLine("auto_first_match=FORBIDDEN");
        sb.AppendLine("key_originals=PRESERVED (키 셀 쓰기 경로 부재)");
        sb.AppendLine("multiple_match=EXPLICIT_TARGET_ONLY");
        sb.AppendLine("apply=NEW_FILE_ONLY+FINGERPRINT_READBACK (STALE_CELL 스킵·자동 rollback 없음)");
        sb.AppendLine("g346_alias=NOT_ESTABLISHED (명령 공존)");
        return sb.ToString();
    }
}