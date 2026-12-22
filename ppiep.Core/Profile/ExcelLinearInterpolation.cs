using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;

namespace ppiep.Core;

public enum XlLinearOperation { Edc, Edd }
public enum XlLinearAnchorMode { ObservationsOnly, ChainedExplicit }
public enum XlLinearField { Ground, Invert }
public enum XlLinearExtrapolation { Reject, AllowExplicit }

public sealed record XlLinearRequest(
    string XlsxPath, string SheetName, int StartRow, int EndRow,
    string RowIdColumn, string StationColumn, string ValueColumn,
    XlLinearField Field, string UnitToken, string DatumToken,
    XlLinearAnchorMode AnchorMode, string PriorManifestPath,
    XlLinearExtrapolation Extrapolation, int DisplayDigits,
    string Revision, XlLinearOperation Operation, string OutputPath);

public sealed record XlLinearChange(int Row, string RowId, string Before, double After, string Origin, string Anchors);
public sealed record XlLinearLoss(string Kind, string Detail);

public sealed record XlLinearResult(
    IReadOnlyList<string> Errors, IReadOnlyList<XlLinearLoss> Losses,
    IReadOnlyList<XlLinearChange> Changes, IReadOnlyList<string> Conflicts,
    IReadOnlyList<string> Preserved, string OutputPath, string ManifestPath, string Receipt);

public static class ExcelLinearInterpolationEngine
{
    private sealed record Row(int R, string Id, double Station, string Raw, double? Value, bool Formula);

    private static bool TryNum(string s, out double v) =>
        double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && !double.IsNaN(v) && !double.IsInfinity(v);

    private static string Fmt(double v) => v.ToString("R", CultureInfo.InvariantCulture);

    public static XlLinearResult Run(XlLinearRequest req)
    {
        var errors = new List<string>();
        var losses = new List<XlLinearLoss>();
        var noList = new List<string>();
        var noChanges = new List<XlLinearChange>();
        XlLinearResult Fail(List<string> e) => new XlLinearResult(e, losses, noChanges, noList, noList, "", "", "");

        if (string.IsNullOrWhiteSpace(req.XlsxPath) || !File.Exists(req.XlsxPath)) errors.Add("원본 xlsx 경로 명시+존재 필수.");
        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("REVISION_CONFLICT: revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.UnitToken) || string.IsNullOrWhiteSpace(req.DatumToken)) errors.Add("단위/datum 명시 필수(미기재 — 추정 금지).");
        if (req.StartRow < 1 || req.EndRow < req.StartRow) errors.Add("행 범위 명시 필수.");
        if (req.DisplayDigits < 0 || req.DisplayDigits > 15) errors.Add("표시 자릿수 0–15.");
        if (string.IsNullOrWhiteSpace(req.OutputPath)) errors.Add("출력 새 경로 명시 필수.");
        else if (File.Exists(req.OutputPath)) errors.Add("OUTPUT_COLLISION: 출력 존재 — 새 파일만.");
        if (req.Operation == XlLinearOperation.Edd && (string.IsNullOrWhiteSpace(req.PriorManifestPath) || !File.Exists(req.PriorManifestPath)))
            errors.Add("HISTORY_MISSING: EDC manifest 부재 — 조건부 복구 이력 없음.");
        if (req.AnchorMode == XlLinearAnchorMode.ChainedExplicit && req.Operation == XlLinearOperation.Edc &&
            (string.IsNullOrWhiteSpace(req.PriorManifestPath) || !File.Exists(req.PriorManifestPath)))
            errors.Add("DERIVED_ANCHOR: ChainedExplicit는 prior manifest 필수(파생 앵커 근거 부재).");
        if (errors.Count > 0) return Fail(errors);

        string originalHash = SwmmSnapshotParser.Sha256Hex(SafeExcelWorkbook.ReadAllBytesShared(req.XlsxPath));
        int idc, stc, vac;
        try
        {
            idc = XLHelper.GetColumnNumberFromLetter(req.RowIdColumn);
            stc = XLHelper.GetColumnNumberFromLetter(req.StationColumn);
            vac = XLHelper.GetColumnNumberFromLetter(req.ValueColumn);
        }
        catch (Exception) { return Fail(new List<string> { "열 문자(A1) 해석 실패." }); }

        var conflicts = new List<string>();
        var preserved = new List<string>();
        var changes = new List<XlLinearChange>();

        var prior = new Dictionary<string, (string O, string G, string AnchorIds, string AnchorFps)>();
        string mSchema = "", mRevision = "";
        if (!string.IsNullOrWhiteSpace(req.PriorManifestPath) && File.Exists(req.PriorManifestPath))
        {
            foreach (string line in File.ReadAllLines(req.PriorManifestPath))
            {
                if (line.StartsWith("schema=", StringComparison.Ordinal)) mSchema = line.Substring(7).Trim();
                else if (line.StartsWith("revision=", StringComparison.Ordinal)) mRevision = line.Substring(9).Trim();
                else if (line.StartsWith("cell|", StringComparison.Ordinal))
                {
                    var p = line.Split('|');
                    if (p.Length >= 7) prior[p[2]] = (p[3], p[4], p[5], p[6]);
                }
            }
            if (mSchema != "edc-fingerprint-v1") return Fail(new List<string> { $"FINGERPRINT_SCHEMA_UNKNOWN: '{mSchema}'." });
            if (mRevision != req.Revision) return Fail(new List<string> { $"REVISION_CONFLICT: manifest '{mRevision}' ≠ expected '{req.Revision}'." });
        }

        var rows = new List<Row>();
        try
        {
            using var wb = SafeExcelWorkbook.OpenReadOnly(req.XlsxPath);
            var ws = wb.Worksheets.FirstOrDefault(w => w.Name == req.SheetName);
            if (ws == null) return Fail(new List<string> { $"시트 '{req.SheetName}' 부재." });
            var seenIds = new HashSet<string>();
            for (int r = req.StartRow; r <= req.EndRow; r++)
            {
                string id = ws.Cell(r, idc).IsEmpty() ? "" : ws.Cell(r, idc).Value.ToString().Trim();
                if (id == "") { conflicts.Add($"AMBIGUOUS_ROW: 행 {r} stable row ID 부재 — remap 불가(거절)."); continue; }
                if (!seenIds.Add(id)) { conflicts.Add($"AMBIGUOUS_ROW: 행 {r} row ID '{id}' 중복 — occurrence 결합 금지."); continue; }
                string stRaw = ws.Cell(r, stc).IsEmpty() ? "" : ws.Cell(r, stc).Value.ToString();
                if (!TryNum(stRaw, out double st)) { conflicts.Add($"행 {r}: chainage 유한 숫자 아님 — 거절."); continue; }
                var cell = ws.Cell(r, vac);
                bool formula = cell.HasFormula;
                string raw = cell.IsEmpty() ? "" : cell.Value.ToString();
                if (formula) { preserved.Add($"행 {r} '{id}' 수식 보존"); conflicts.Add($"FORMULA_CONFLICT: 행 {r} 수식 — 대상/앵커 제외(보존)."); continue; }
                double? val = null;
                if (raw != "")
                {
                    if (!TryNum(raw, out double vv)) { conflicts.Add($"행 {r}: 값 유한 숫자 아님('{raw}') — 거절."); continue; }
                    val = vv;
                    preserved.Add($"행 {r} '{id}' 관측/수기값 '{raw}' 보존(0/음수 유효)");
                }
                rows.Add(new Row(r, id, st, raw, val, formula));
            }
        }
        catch (Exception e) { return Fail(new List<string> { "XLSX 판독 오류: " + e.Message }); }

        if (req.Operation == XlLinearOperation.Edd)
        {
            if (prior.Count == 0) return Fail(new List<string> { "FINGERPRINT_MISMATCH: manifest 셀 항목 0건." });
            try
            {
                using var wb2 = SafeExcelWorkbook.OpenReadOnly(req.XlsxPath);
                var ws2 = wb2.Worksheets.First(w => w.Name == req.SheetName);
                int restored = 0, unchanged = 0;
                foreach (var row in rows)
                {
                    if (!prior.TryGetValue(row.Id, out var pe)) continue;
                    string c = row.Raw == "" ? "" : Fmt(row.Value ?? 0);
                    if (c == pe.O) { unchanged++; continue; }
                    if (c != pe.G) { conflicts.Add($"EDD_CONFLICT: 행 {row.R} '{row.Id}' C='{c}' ≠ G='{pe.G}' — 수기값 보존(복구 금지)."); continue; }
                    if (pe.O == "") ws2.Cell(row.R, vac).Clear();
                    else ws2.Cell(row.R, vac).Value = double.Parse(pe.O, NumberStyles.Float, CultureInfo.InvariantCulture);
                    changes.Add(new XlLinearChange(row.R, row.Id, c, pe.O == "" ? 0 : double.Parse(pe.O, NumberStyles.Float, CultureInfo.InvariantCulture), pe.O == "" ? "EDD_DELETE" : "EDD_RESTORE", ""));
                    restored++;
                }
                wb2.SaveAs(req.OutputPath);
                if (SwmmSnapshotParser.Sha256Hex(SafeExcelWorkbook.ReadAllBytesShared(req.XlsxPath)) != originalHash)
                    return Fail(new List<string> { "REVISION_CONFLICT: 원본 해시 변경 — 부분 효과 보존." });
                return new XlLinearResult(Array.Empty<string>(), losses, changes, conflicts, preserved, req.OutputPath, "",
                    $"EDD_APPLIED restored={restored} unchanged={unchanged} conflicts={conflicts.Count} 일치생성상태만 새파일 원본해시불변");
            }
            catch (Exception e) { return Fail(new List<string> { "EDD 오류: " + e.Message + " — 부분 효과 보존." }); }
        }

        var dupSt = rows.GroupBy(x => x.Station).Where(g => g.Count() > 1).ToList();
        if (dupSt.Count > 0)
            return new XlLinearResult(new List<string> { $"DUPLICATE_DISTANCE: chainage {dupSt[0].Key} 중복 — 분모 0(거절)." }, losses, noChanges, conflicts, preserved, "", "", "");

        var derivedIds = new HashSet<string>(prior.Keys);
        var anchors = new List<Row>();
        foreach (var row in rows.Where(x => x.Value.HasValue))
        {
            if (derivedIds.Contains(row.Id))
            {
                if (req.AnchorMode == XlLinearAnchorMode.ObservationsOnly)
                { losses.Add(new XlLinearLoss("DERIVED_ANCHOR", $"행 {row.R} '{row.Id}' 파생값 — 기본 제외(관측 앵커만).")); continue; }
                if (prior.TryGetValue(row.Id, out var pe) && Fmt(row.Value!.Value) != pe.G)
                { conflicts.Add($"STALE_ANCHOR: '{row.Id}' 원본 편집 감지(현재≠생성 기록) — 의존 무효(거절)."); continue; }
                anchors.Add(row);
            }
            else anchors.Add(row);
        }
        anchors = anchors.OrderBy(a => a.Station).ToList();
        if (req.AnchorMode == XlLinearAnchorMode.ChainedExplicit)
        {
            var deps = new Dictionary<string, string[]>();
            foreach (var kv in prior) deps[kv.Key] = kv.Value.AnchorIds.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var target in rows.Where(x => !x.Value.HasValue))
            {
                var stack = new Stack<string>();
                var visited = new HashSet<string>();
                stack.Push(target.Id);
                bool cycle = false;
                while (stack.Count > 0)
                {
                    string cur = stack.Pop();
                    if (!visited.Add(cur)) { cycle = true; break; }
                    if (deps.TryGetValue(cur, out var ds))
                        foreach (string d in ds) stack.Push(d);
                }
                if (cycle) { conflicts.Add($"DEPENDENCY_CYCLE: '{target.Id}' chained 의존 순환 — 무순환 필수(거절)."); }
            }
            if (conflicts.Any(c => c.StartsWith("DEPENDENCY_CYCLE")))
                return new XlLinearResult(new List<string> { "DEPENDENCY_CYCLE: 순환 의존 — EDC 거절." }, losses, noChanges, conflicts, preserved, "", "", "");
        }

        foreach (var target in rows.Where(x => !x.Value.HasValue))
        {
            var before = anchors.Where(a => a.Station < target.Station).OrderByDescending(a => a.Station).FirstOrDefault();
            var after = anchors.Where(a => a.Station > target.Station).OrderBy(a => a.Station).FirstOrDefault();
            if (before == null || after == null)
            {
                if (req.Extrapolation == XlLinearExtrapolation.Reject)
                { losses.Add(new XlLinearLoss("OUTSIDE_RANGE", $"행 {target.R} '{target.Id}' 앵커 범위 밖 — 외삽 기본 비활성.")); continue; }
                if (anchors.Count < 2) { losses.Add(new XlLinearLoss("MISSING_ANCHOR", $"행 {target.R} 앵커 2개 미만.")); continue; }
                before = anchors[0]; after = anchors[1];
                losses.Add(new XlLinearLoss("EXTRAPOLATION_EXPLICIT", $"행 {target.R} AllowExplicit 외삽."));
            }
            double span = after.Station - before.Station;
            if (span == 0) { conflicts.Add($"DUPLICATE_DISTANCE: 앵커 chainage 동일 — 행 {target.R} 거절."); continue; }
            double rr = (target.Station - before.Station) / span;
            double v = before.Value!.Value + rr * (after.Value!.Value - before.Value!.Value);
            if (double.IsNaN(v) || double.IsInfinity(v)) { conflicts.Add($"행 {target.R}: 수치 퇴화 — 거절."); continue; }
            string prov = $"anchors={before.Id},{after.Id} r={Fmt(rr)} field={req.Field}";
            losses.Add(new XlLinearLoss("INTERPOLATION_PROVENANCE", $"행 {target.R} 인접 2앵커 chainage 선형(다점 회귀 아님) — {prov} datum={req.DatumToken} unit={req.UnitToken}."));
            changes.Add(new XlLinearChange(target.R, target.Id, "", v, "EDC_INTERPOLATED", prov));
        }

        if (changes.Count == 0)
            return new XlLinearResult(new List<string> { "EDC 후보 0건 — NOT_APPLIED(빈 파일 생성 금지)." }, losses, noChanges, conflicts, preserved, "", "", "");
        try
        {
            using var wb2 = SafeExcelWorkbook.OpenReadOnly(req.XlsxPath);
            var ws2 = wb2.Worksheets.First(w => w.Name == req.SheetName);
            foreach (var ch in changes) ws2.Cell(ch.Row, vac).Value = ch.After;
            wb2.SaveAs(req.OutputPath);
            if (!File.Exists(req.OutputPath)) return Fail(new List<string> { "SAVE_FAILED: 출력 부재." });
            if (SwmmSnapshotParser.Sha256Hex(SafeExcelWorkbook.ReadAllBytesShared(req.XlsxPath)) != originalHash)
                return Fail(new List<string> { "REVISION_CONFLICT: 원본 해시 변경 — 부분 효과 보존." });
            using var wb3 = SafeExcelWorkbook.OpenReadOnly(req.OutputPath);
            var ws3 = wb3.Worksheets.First(w => w.Name == req.SheetName);
            var sb = new StringBuilder();
            sb.Append("schema=edc-fingerprint-v1\nrevision=").Append(req.Revision).Append("\nfield=").Append(req.Field).Append("\noriginalHash=").Append(originalHash).Append('\n');
            var anchorById = anchors.ToDictionary(a => a.Id, a => a);
            foreach (var ch in changes)
            {
                double back = ws3.Cell(ch.Row, vac).Value.GetNumber();
                if (Math.Abs(back - ch.After) > 1e-9)
                    return Fail(new List<string> { $"PARTIAL_COMMIT: 행 {ch.Row} readback 불일치." });
                var aids = ch.Anchors.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)[0].Substring(8).Split(',');
                string fps = string.Join(";", aids.Select(a => anchorById.TryGetValue(a, out var ar) ? Fmt(ar.Value ?? 0) : "?"));
                sb.Append("cell|").Append(ch.Row).Append('|').Append(ch.RowId).Append('|').Append(ch.Before).Append('|').Append(Fmt(ch.After))
                  .Append('|').Append(string.Join(",", aids)).Append('|').Append(fps).Append('\n');
            }
            foreach (var l in losses) sb.Append("loss|").Append(l.Kind).Append('|').Append(l.Detail).Append('\n');
            string manifestPath = req.OutputPath + ".edcmanifest.txt";
            File.WriteAllText(manifestPath, sb.ToString(), new UTF8Encoding(false));
            return new XlLinearResult(Array.Empty<string>(), losses, changes, conflicts, preserved, req.OutputPath, manifestPath,
                $"EDC_APPLIED cells={changes.Count} conflicts={conflicts.Count} preserved={preserved.Count} readback일치 원본해시불변 manifest생성");
        }
        catch (Exception e) { return Fail(new List<string> { "COMMIT_UNKNOWN: " + e.Message + " — 부분 효과 보존." }); }
    }
}