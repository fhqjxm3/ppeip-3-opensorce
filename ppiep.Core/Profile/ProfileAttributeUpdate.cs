using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;

namespace ppiep.Core;

public enum ProfileUpdatePolicy { FillBlanksOnly, OverwriteExplicit }
public enum ProfileUpdateOperation { Plan, Apply }

public sealed record ProfileAttrRequest(
    string XlsxPath, string SheetName, int StartRow, int EndRow,
    string StationColumn, string ElevationColumn,
    string ProviderCsvPath, string ProjectDatum, string ProjectUnit,
    string RouteRevision, IReadOnlyList<string> CadStations,
    ProfileUpdatePolicy Policy, ProfileUpdateOperation Operation, string OutputPath);

public sealed record ProfileCellChange(
    int Row, string Station, string Before, double After, string Provenance, string Kind);

public sealed record ProfileAttrLoss(string Kind, string Detail);

public sealed record ProfileAttrResult(
    IReadOnlyList<string> Errors, IReadOnlyList<ProfileAttrLoss> Losses,
    IReadOnlyList<ProfileCellChange> Changes, IReadOnlyList<string> Conflicts,
    IReadOnlyList<string> Preserved, IReadOnlyList<string> Missing,
    string OutputPath, string Receipt);

public static class ProfileAttributeUpdateEngine
{
    private static bool TryNum(string s, out double v) =>
        double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && !double.IsNaN(v) && !double.IsInfinity(v);

    public static ProfileAttrResult Run(ProfileAttrRequest req)
    {
        var errors = new List<string>();
        var losses = new List<ProfileAttrLoss>();
        var noList = new List<string>();
        var noChanges = new List<ProfileCellChange>();
        ProfileAttrResult Fail(List<string> e) =>
            new ProfileAttrResult(e, losses, noChanges, noList, noList, noList, "", "");

        if (string.IsNullOrWhiteSpace(req.XlsxPath) || !File.Exists(req.XlsxPath)) errors.Add("원본 xlsx 경로 명시+존재 필수.");
        if (string.IsNullOrWhiteSpace(req.ProviderCsvPath) || !File.Exists(req.ProviderCsvPath)) errors.Add("PROVIDER_RESTRICTED: provider 샘플 CSV 명시 공급 필수(실 호출 경로 부재·자동 대체 금지).");
        if (string.IsNullOrWhiteSpace(req.ProjectDatum)) errors.Add("DATUM_UNKNOWN: 프로젝트 기준면 명시 필수(LMSL 자동 간주 금지).");
        if (string.IsNullOrWhiteSpace(req.ProjectUnit)) errors.Add("UNIT_REQUIRED: 프로젝트 표고 단위 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.RouteRevision)) errors.Add("STALE_ROUTE: route revision 명시 필수.");
        if (req.StartRow < 1 || req.EndRow < req.StartRow) errors.Add("행 범위 명시 필수.");
        if (req.Operation == ProfileUpdateOperation.Apply)
        {
            if (string.IsNullOrWhiteSpace(req.OutputPath)) errors.Add("Apply 출력 새 경로 명시 필수.");
            else if (File.Exists(req.OutputPath)) errors.Add("OUTPUT_COLLISION: 출력 존재 — 새 파일만(원본 보존).");
        }
        if (errors.Count > 0) return Fail(errors);

        string provRevision = "";
        var samples = new Dictionary<string, (string Value, string Unit, string Datum, string Status, string Acquired, string Source)>();
        try
        {
            var lines = File.ReadAllLines(req.ProviderCsvPath);
            bool headerSeen = false;
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("#revision=", StringComparison.Ordinal)) { provRevision = line.Substring(10).Trim(); continue; }
                if (!headerSeen) { headerSeen = true; continue; }
                var p = line.Split(',');
                if (p.Length < 7) { errors.Add($"PROVIDER_SCHEMA: 행 필드 7개 미만 — 거절: {line}"); continue; }
                string st = p[0].Trim();
                if (samples.ContainsKey(st)) { errors.Add($"DUPLICATE_PROVIDER: station '{st}' 중복 공급 — 거절."); continue; }
                samples[st] = (p[1].Trim(), p[2].Trim(), p[3].Trim(), p[4].Trim(), p[5].Trim(), p[6].Trim());
            }
        }
        catch (Exception e) { return Fail(new List<string> { "provider CSV 판독 오류: " + e.Message }); }
        if (errors.Count > 0) return Fail(errors);
        if (provRevision != req.RouteRevision)
            return Fail(new List<string> { $"STALE_ROUTE: provider revision '{provRevision}' ≠ route '{req.RouteRevision}' — 셀 쓰기 전 거절." });
        if (samples.Count == 0) return Fail(new List<string> { "PROVIDER_RESTRICTED: 유효 샘플 0건." });

        string originalHash = SwmmSnapshotParser.Sha256Hex(SafeExcelWorkbook.ReadAllBytesShared(req.XlsxPath));
        int sc, ec;
        try
        {
            sc = XLHelper.GetColumnNumberFromLetter(req.StationColumn);
            ec = XLHelper.GetColumnNumberFromLetter(req.ElevationColumn);
        }
        catch (Exception) { return Fail(new List<string> { "열 문자(A1) 해석 실패." }); }

        var changes = new List<ProfileCellChange>();
        var conflicts = new List<string>();
        var preserved = new List<string>();
        var missing = new List<string>();
        var seenStations = new HashSet<string>();
        var cadSet = new HashSet<string>(req.CadStations ?? Array.Empty<string>());
        try
        {
            using var wb = SafeExcelWorkbook.OpenReadOnly(req.XlsxPath);
            var ws = wb.Worksheets.FirstOrDefault(w => w.Name == req.SheetName);
            if (ws == null) return Fail(new List<string> { $"시트 '{req.SheetName}' 부재." });
            for (int r = req.StartRow; r <= req.EndRow; r++)
            {
                var stCell = ws.Cell(r, sc);
                string station = stCell.IsEmpty() ? "" : stCell.Value.ToString().Trim();
                if (station == "") { conflicts.Add($"행 {r}: 측점 빈 셀 — 행 거절(결측 추정 금지)."); continue; }
                if (!seenStations.Add(station))
                { conflicts.Add($"DUPLICATE_STATION: 행 {r} '{station}' occurrence 중복 — per-cell conflict(무쓰기)."); continue; }
                if (cadSet.Count > 0 && !cadSet.Contains(station))
                { losses.Add(new ProfileAttrLoss("UNBOUND_STATION", $"행 {r} '{station}' CAD 바인딩 외 — 무쓰기.")); continue; }
                if (!samples.TryGetValue(station, out var s))
                { missing.Add($"행 {r} '{station}': NODATA provider 샘플 부재 — overwrite 금지."); continue; }
                if (s.Status == "error")
                { losses.Add(new ProfileAttrLoss("PROVIDER_ERROR", $"행 {r} '{station}': provider 실패(status=error·{s.Source}) — fallback 금지·0 변환 금지.")); continue; }
                if (s.Status == "missing")
                { missing.Add($"행 {r} '{station}': NODATA(status=missing) — 0 변환 금지."); continue; }
                if (s.Status != "valid")
                { losses.Add(new ProfileAttrLoss("PROVIDER_STATUS_UNKNOWN", $"행 {r} '{station}': 미지 status '{s.Status}' — 보수적 무쓰기.")); continue; }
                if (string.IsNullOrWhiteSpace(s.Datum))
                { conflicts.Add($"DATUM_UNKNOWN: 행 {r} provider datum 미선언 — 숫자 복사 금지."); continue; }
                if (s.Datum != req.ProjectDatum)
                { conflicts.Add($"DATUM_MISMATCH: 행 {r} provider '{s.Datum}' ≠ project '{req.ProjectDatum}' — 숫자 복사 금지(기준면 변환 경로 부재)."); continue; }
                if (s.Unit != req.ProjectUnit)
                { conflicts.Add($"UNIT_MISMATCH: 행 {r} provider '{s.Unit}' ≠ project '{req.ProjectUnit}'."); continue; }
                if (!TryNum(s.Value, out double pv))
                { conflicts.Add($"행 {r} '{station}': provider 값 유한 숫자 아님('{s.Value}') — 거절."); continue; }
                var cell = ws.Cell(r, ec);
                string before = cell.IsEmpty() ? "" : cell.Value.ToString();
                string prov = $"provider={s.Source} acquired={s.Acquired} datum={s.Datum} unit={s.Unit} status=valid";
                if (cell.HasFormula)
                {
                    conflicts.Add($"FORMULA_CONFLICT: 행 {r} 수식 셀 — 정책 무관 보존(재계산 금지).");
                    preserved.Add($"행 {r} '{station}' 수식 보존");
                    continue;
                }
                if (!cell.IsEmpty())
                {
                    if (req.Policy == ProfileUpdatePolicy.FillBlanksOnly)
                    {
                        conflicts.Add($"SOURCE_CONFLICT: 행 {r} '{station}' 기존 값 '{before}'(0/음수 유효) — FillBlanksOnly 보존.");
                        preserved.Add($"행 {r} '{station}' 관측값 '{before}' 보존");
                        continue;
                    }
                    losses.Add(new ProfileAttrLoss("SOURCE_CONFLICT_OVERWRITE", $"행 {r} '{station}' OverwriteExplicit 명시 — before='{before}' 기록·관측값 교체 delta."));
                    changes.Add(new ProfileCellChange(r, station, before, pv, prov, "OVERWRITE_DECLARED"));
                    continue;
                }
                changes.Add(new ProfileCellChange(r, station, "", pv, prov, "FILL_BLANK"));
            }
        }
        catch (Exception e) { return Fail(new List<string> { "XLSX 판독 오류: " + e.Message }); }

        if (req.Operation == ProfileUpdateOperation.Plan)
            return new ProfileAttrResult(Array.Empty<string>(), losses, changes, conflicts, preserved, missing, "",
                $"PLAN_READY candidates={changes.Count} conflicts={conflicts.Count} preserved={preserved.Count} missing={missing.Count} — 쓰기 없음(WORKING).");

        if (changes.Count == 0)
            return Fail(new List<string> { "적용 후보 0건 — NOT_APPLIED(빈 파일 생성 금지)." });
        try
        {
            using var wb2 = SafeExcelWorkbook.OpenReadOnly(req.XlsxPath);
            var ws2 = wb2.Worksheets.First(w => w.Name == req.SheetName);
            foreach (var ch in changes) ws2.Cell(ch.Row, ec).Value = ch.After;
            wb2.SaveAs(req.OutputPath);
            if (!File.Exists(req.OutputPath)) return Fail(new List<string> { "SAVE_FAILED: 출력 부재 — 부분 효과 보존." });
            if (SwmmSnapshotParser.Sha256Hex(SafeExcelWorkbook.ReadAllBytesShared(req.XlsxPath)) != originalHash)
                return Fail(new List<string> { "STALE_REVISION: 원본 해시 변경 — 부분 효과 보존·자동 rollback 금지." });
            using var wb3 = SafeExcelWorkbook.OpenReadOnly(req.OutputPath);
            var ws3 = wb3.Worksheets.First(w => w.Name == req.SheetName);
            foreach (var ch in changes)
            {
                if (Math.Abs(ws3.Cell(ch.Row, ec).Value.GetNumber() - ch.After) > 1e-9)
                    return Fail(new List<string> { $"PARTIAL_COMMIT: 행 {ch.Row} readback 불일치 — 부분 효과 보존." });
            }
            string receipt = $"APPLIED_NEW_FILE cells={changes.Count} conflicts={conflicts.Count} preserved={preserved.Count} missing={missing.Count} readback일치 원본해시불변 WORKING→DISK_SAVED(새 파일·in-place 경로 부재)";
            return new ProfileAttrResult(Array.Empty<string>(), losses, changes, conflicts, preserved, missing, req.OutputPath, receipt);
        }
        catch (Exception e)
        {
            return Fail(new List<string> { "COMMIT_UNKNOWN: " + e.Message + " — 부분 효과 보존·자동 재시도 금지." });
        }
    }
}