using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;

namespace ppiep.Core;

public enum GwGroupPolicy { StrictSameGroup, DeclaredCompatible }
public enum GwExtrapolationPolicy { Reject, AllowExplicit }
public enum GwValueKind { Depth, Elevation }
public enum GwOperation { Edit, Restore }

public sealed record GwSeriesRequest(
    string XlsxPath, string SheetName, int StartRow, int EndRow,
    string IdColumn, string LayerColumn, string EpochColumn,
    string DistanceColumn, string ValueColumn, string GroundColumn,
    GwValueKind Kind, string UnitToken, string DatumToken, string DryCodeToken,
    GwGroupPolicy GroupPolicy, IReadOnlyList<string> CompatibleDeclarations,
    IReadOnlyList<string> LayerOrder,
    GwExtrapolationPolicy Extrapolation, int DisplayDigits,
    string Revision, GwOperation Operation, string OutputPath, string RestoreManifestPath);

public sealed record GwCellChange(int Row, string Before, double After, string Origin, string Anchors, string Group);
public sealed record GwLoss(string Kind, string Detail);

public sealed record GwSeriesResult(
    IReadOnlyList<string> Errors, IReadOnlyList<GwLoss> Losses,
    IReadOnlyList<GwCellChange> Changes, IReadOnlyList<string> Conflicts,
    IReadOnlyList<string> Preserved, string OutputPath, string ManifestPath, string Receipt);

public static class GroundwaterSeriesEngine
{
    private sealed record Row(int R, string Id, string Layer, string Epoch, double Dist, string ValueRaw, double? Value, string GroundRaw, double? Ground, bool Dry, string Group);

    private static bool TryNum(string s, out double v) =>
        double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && !double.IsNaN(v) && !double.IsInfinity(v);

    private static string Fmt(double v) => v.ToString("R", CultureInfo.InvariantCulture);

    public static GwSeriesResult Run(GwSeriesRequest req)
    {
        var errors = new List<string>();
        var losses = new List<GwLoss>();
        var noList = new List<string>();
        var noChanges = new List<GwCellChange>();
        GwSeriesResult Fail(List<string> e) => new GwSeriesResult(e, losses, noChanges, noList, noList, "", "", "");

        if (string.IsNullOrWhiteSpace(req.XlsxPath) || !File.Exists(req.XlsxPath)) errors.Add("원본 xlsx 경로 명시+존재 필수.");
        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE_REVISION: revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.UnitToken) || string.IsNullOrWhiteSpace(req.DatumToken)) errors.Add("단위/datum 명시 필수(미기재 원문 — 추정 금지).");
        if (req.Kind == GwValueKind.Depth && string.IsNullOrWhiteSpace(req.DryCodeToken)) errors.Add("DRY_CODE_REQUIRED: dry 코드 명시 필수(미기재 — 빈 셀과 dry 구분 불가).");
        if (req.StartRow < 1 || req.EndRow < req.StartRow) errors.Add("행 범위 명시 필수.");
        if (req.DisplayDigits < 0 || req.DisplayDigits > 15) errors.Add("표시 자릿수 0–15.");
        if (string.IsNullOrWhiteSpace(req.OutputPath)) errors.Add("출력 새 경로 명시 필수.");
        else if (File.Exists(req.OutputPath)) errors.Add("OUTPUT_COLLISION: 출력 존재 — 새 파일만.");
        if (req.Operation == GwOperation.Restore && (string.IsNullOrWhiteSpace(req.RestoreManifestPath) || !File.Exists(req.RestoreManifestPath)))
            errors.Add("HISTORY_MISSING: EDIT manifest 부재 — 복구 이력 없음(거절).");
        if (errors.Count > 0) return Fail(errors);

        string originalHash = SwmmSnapshotParser.Sha256Hex(SafeExcelWorkbook.ReadAllBytesShared(req.XlsxPath));
        int idc, lyc, epc, dic, vac, grc;
        try
        {
            idc = XLHelper.GetColumnNumberFromLetter(req.IdColumn);
            lyc = XLHelper.GetColumnNumberFromLetter(req.LayerColumn);
            epc = XLHelper.GetColumnNumberFromLetter(req.EpochColumn);
            dic = XLHelper.GetColumnNumberFromLetter(req.DistanceColumn);
            vac = XLHelper.GetColumnNumberFromLetter(req.ValueColumn);
            grc = XLHelper.GetColumnNumberFromLetter(req.GroundColumn);
        }
        catch (Exception) { return Fail(new List<string> { "열 문자(A1) 해석 실패." }); }

        var conflicts = new List<string>();
        var preserved = new List<string>();
        var changes = new List<GwCellChange>();

        if (req.Operation == GwOperation.Restore)
        {
            var entries = new List<(int Row, string O, string G)>();
            string mSchema = "", mRevision = "";
            foreach (string line in File.ReadAllLines(req.RestoreManifestPath))
            {
                if (line.StartsWith("schema=", StringComparison.Ordinal)) mSchema = line.Substring(7).Trim();
                else if (line.StartsWith("revision=", StringComparison.Ordinal)) mRevision = line.Substring(9).Trim();
                else if (line.StartsWith("cell|", StringComparison.Ordinal))
                {
                    var p = line.Split('|');
                    if (p.Length >= 4 && int.TryParse(p[1], out int rr)) entries.Add((rr, p[2], p[3]));
                }
            }
            if (mSchema != "gw-fingerprint-v1") return Fail(new List<string> { $"FINGERPRINT_SCHEMA_UNKNOWN: '{mSchema}' — 미지 schema(거절)." });
            if (mRevision != req.Revision) return Fail(new List<string> { $"STALE_REVISION: manifest '{mRevision}' ≠ expected '{req.Revision}' — commit 전 재검증 거절." });
            if (entries.Count == 0) return Fail(new List<string> { "FINGERPRINT_MISMATCH: manifest 셀 항목 0건." });
            try
            {
                using var wb = SafeExcelWorkbook.OpenReadOnly(req.XlsxPath);
                var ws = wb.Worksheets.FirstOrDefault(w => w.Name == req.SheetName)
                    ?? throw new InvalidOperationException($"시트 '{req.SheetName}' 부재.");
                using var wb2 = SafeExcelWorkbook.OpenReadOnly(req.XlsxPath);
                var ws2 = wb2.Worksheets.First(w => w.Name == req.SheetName);
                int restored = 0, unchanged = 0;
                foreach (var (row, o, g) in entries)
                {
                    var cell = ws.Cell(row, vac);
                    if (cell.HasFormula) { conflicts.Add($"FORMULA_CONFLICT: 행 {row} 수식 — 복구 제외(보존)."); continue; }
                    string c = cell.IsEmpty() ? "" : Fmt(cell.Value.GetNumber());
                    if (c == o) { unchanged++; continue; }
                    if (c != g) { conflicts.Add($"RESTORE_CONFLICT: 행 {row} C='{c}' ≠ G='{g}' — 수동 변경 의심(복구 금지)."); continue; }
                    if (o == "") ws2.Cell(row, vac).Clear();
                    else ws2.Cell(row, vac).Value = double.Parse(o, NumberStyles.Float, CultureInfo.InvariantCulture);
                    changes.Add(new GwCellChange(row, c, o == "" ? 0 : double.Parse(o, NumberStyles.Float, CultureInfo.InvariantCulture), o == "" ? "RESTORE_DELETE" : "RESTORE_VALUE", "", ""));
                    restored++;
                }
                wb2.SaveAs(req.OutputPath);
                if (SwmmSnapshotParser.Sha256Hex(SafeExcelWorkbook.ReadAllBytesShared(req.XlsxPath)) != originalHash)
                    return Fail(new List<string> { "STALE_REVISION: 원본 해시 변경 — 부분 효과 보존." });
                string receipt = $"RESTORE_APPLIED restored={restored} unchanged={unchanged} conflicts={conflicts.Count} 새파일 원본해시불변 (삭제=빈 O 복구)";
                return new GwSeriesResult(Array.Empty<string>(), losses, changes, conflicts, preserved, req.OutputPath, "", receipt);
            }
            catch (Exception e) { return Fail(new List<string> { "RESTORE 오류: " + e.Message + " — 부분 효과 보존." }); }
        }

        var rows = new List<Row>();
        try
        {
            using var wb = SafeExcelWorkbook.OpenReadOnly(req.XlsxPath);
            var ws = wb.Worksheets.FirstOrDefault(w => w.Name == req.SheetName);
            if (ws == null) return Fail(new List<string> { $"시트 '{req.SheetName}' 부재." });
            for (int r = req.StartRow; r <= req.EndRow; r++)
            {
                string id = ws.Cell(r, idc).IsEmpty() ? "" : ws.Cell(r, idc).Value.ToString().Trim();
                string layer = ws.Cell(r, lyc).IsEmpty() ? "" : ws.Cell(r, lyc).Value.ToString().Trim();
                string epoch = ws.Cell(r, epc).IsEmpty() ? "" : ws.Cell(r, epc).Value.ToString().Trim();
                string distRaw = ws.Cell(r, dic).IsEmpty() ? "" : ws.Cell(r, dic).Value.ToString();
                var vCell = ws.Cell(r, vac);
                string vRaw = vCell.IsEmpty() ? "" : vCell.Value.ToString();
                string gRaw = ws.Cell(r, grc).IsEmpty() ? "" : ws.Cell(r, grc).Value.ToString();
                if (id == "" || layer == "" || epoch == "")
                { conflicts.Add($"행 {r}: 시추ID/층/epoch 미기재 — 호환 그룹 판정 불가(보간 차단·GROUND_UNKNOWN 계열)."); continue; }
                if (!TryNum(distRaw, out double dist))
                { conflicts.Add($"행 {r}: 거리 유한 숫자 아님 — 행 거절."); continue; }
                if (vCell.HasFormula)
                { preserved.Add($"행 {r} 수식 보존"); conflicts.Add($"FORMULA_CONFLICT: 행 {r} 수식 셀 — 보간 대상 제외(보존)."); continue; }
                bool dry = req.Kind == GwValueKind.Depth && vRaw.Trim() == req.DryCodeToken;
                if (dry) { losses.Add(new GwLoss("DRY_STATE", $"행 {r} '{id}' dry 코드 '{vRaw}' — 수치화 금지(no fake zero).")); continue; }
                double? val = null;
                if (vRaw != "")
                {
                    if (!TryNum(vRaw, out double vv)) { conflicts.Add($"행 {r}: 값 유한 숫자 아님('{vRaw}') — 행 거절."); continue; }
                    val = vv;
                    preserved.Add($"행 {r} 관측값 '{vRaw}' 보존(0/음수 유효)");
                }
                double? ground = null;
                if (req.Kind == GwValueKind.Depth)
                {
                    if (gRaw == "" || !TryNum(gRaw, out double gv))
                    { conflicts.Add($"GROUND_UNKNOWN: 행 {r} 대응 지반고 관측 부재/비수치 — depth 변환 금지."); continue; }
                    ground = gv;
                }
                rows.Add(new Row(r, id, layer, epoch, dist, vRaw, val, gRaw, ground, dry, $"{id}|{layer}|{epoch}"));
            }
        }
        catch (Exception e) { return Fail(new List<string> { "XLSX 판독 오류: " + e.Message }); }

        if (req.LayerOrder.Count > 0)
        {
            var orderIdx = req.LayerOrder.Select((l, i) => (l, i)).ToDictionary(x => x.l, x => x.i);
            foreach (var grp in rows.GroupBy(x => x.Id))
            {
                var layers = grp.Select(x => x.Layer).Distinct().Where(l => orderIdx.ContainsKey(l)).OrderBy(l => orderIdx[l]).ToList();
                var byDist = grp.Where(x => orderIdx.ContainsKey(x.Layer)).OrderBy(x => x.Dist).Select(x => x.Layer).Distinct().ToList();
                if (!layers.SequenceEqual(byDist))
                    conflicts.Add($"STRATIGRAPHY_CONFLICT: 시추 '{grp.Key}' 층 순서 역전/중첩 의심 — 진단만(자동 수리 금지·보간 차단).");
            }
        }
        var blockedGroups = new HashSet<string>(conflicts.Where(c => c.StartsWith("STRATIGRAPHY_CONFLICT")).Select(c => c.Split('\'')[1]));

        var compat = new HashSet<string>(req.CompatibleDeclarations ?? Array.Empty<string>());
        foreach (var grp in rows.GroupBy(x => x.Group))
        {
            if (blockedGroups.Contains(grp.Key.Split('|')[0])) continue;
            var ordered = grp.OrderBy(x => x.Dist).ToList();
            var dup = ordered.GroupBy(x => x.Dist).Where(g => g.Count() > 1).ToList();
            if (dup.Count > 0)
            { conflicts.Add($"DUPLICATE_DISTANCE: 그룹 '{grp.Key}' 동일 물리거리 {dup[0].Key} — 분모 0 거절."); continue; }
            var anchors = ordered.Where(x => x.Value.HasValue).ToList();
            foreach (var target in ordered.Where(x => !x.Value.HasValue))
            {
                List<Row> pool = anchors;
                if (req.GroupPolicy == GwGroupPolicy.DeclaredCompatible && compat.Count > 0)
                    pool = rows.Where(x => x.Value.HasValue && (x.Group == grp.Key || compat.Contains(x.Group + ">" + grp.Key) || compat.Contains(grp.Key + ">" + x.Group))).OrderBy(x => x.Dist).ToList();
                var before = pool.Where(a => a.Dist < target.Dist).OrderByDescending(a => a.Dist).FirstOrDefault();
                var after = pool.Where(a => a.Dist > target.Dist).OrderBy(a => a.Dist).FirstOrDefault();
                if (before == null || after == null)
                {
                    if (req.Extrapolation == GwExtrapolationPolicy.Reject)
                    { losses.Add(new GwLoss("OUTSIDE_RANGE", $"행 {target.R} 그룹 '{grp.Key}' 앵커 범위 밖 — 외삽 기본 비활성(거절).")); continue; }
                    var two = pool.Count >= 2 ? pool.Take(2).ToList() : null;
                    if (two == null) { losses.Add(new GwLoss("MISSING_ANCHOR", $"행 {target.R} 앵커 2개 미만 — 보간 불가.")); continue; }
                    before = two[0]; after = two[1];
                    losses.Add(new GwLoss("EXTRAPOLATION_EXPLICIT", $"행 {target.R} AllowExplicit 외삽(추정 신뢰도 별도)."));
                }
                double span = after.Dist - before.Dist;
                if (span == 0) { conflicts.Add($"DUPLICATE_DISTANCE: 앵커 거리 동일 — 행 {target.R} 거절."); continue; }
                double rr = (target.Dist - before.Dist) / span;
                double v = before.Value!.Value + rr * (after.Value!.Value - before.Value!.Value);
                double result = v;
                string prov = $"anchors={before.R},{after.R} r={Fmt(rr)} kind={req.Kind}";
                if (req.Kind == GwValueKind.Depth)
                {
                    if (!target.Ground.HasValue) { conflicts.Add($"GROUND_UNKNOWN: 행 {target.R} 목표 지반고 부재 — 변환 금지."); continue; }
                    result = target.Ground.Value - v;
                    prov += $" ground={Fmt(target.Ground.Value)} waterElev=ground-depth";
                }
                if (double.IsNaN(result) || double.IsInfinity(result))
                { conflicts.Add($"행 {target.R}: 보간 수치 퇴화 — 거절."); continue; }
                losses.Add(new GwLoss("ESTIMATE_NOT_PREDICTION", $"행 {target.R} 수치 보간 추정(지질 예측 아님) — {prov} datum={req.DatumToken} unit={req.UnitToken}."));
                changes.Add(new GwCellChange(target.R, "", result, "INTERPOLATED", prov, grp.Key));
            }
        }

        if (changes.Count == 0)
            return new GwSeriesResult(new List<string> { "보간 후보 0건 — NOT_APPLIED(빈 파일 생성 금지)." }, losses, noChanges, conflicts, preserved, "", "", "");
        try
        {
            using var wb2 = SafeExcelWorkbook.OpenReadOnly(req.XlsxPath);
            var ws2 = wb2.Worksheets.First(w => w.Name == req.SheetName);
            foreach (var ch in changes) ws2.Cell(ch.Row, vac).Value = ch.After;
            wb2.SaveAs(req.OutputPath);
            if (!File.Exists(req.OutputPath)) return Fail(new List<string> { "SAVE_FAILED: 출력 부재." });
            if (SwmmSnapshotParser.Sha256Hex(SafeExcelWorkbook.ReadAllBytesShared(req.XlsxPath)) != originalHash)
                return Fail(new List<string> { "STALE_REVISION: 원본 해시 변경 — 부분 효과 보존." });
            using var wb3 = SafeExcelWorkbook.OpenReadOnly(req.OutputPath);
            var ws3 = wb3.Worksheets.First(w => w.Name == req.SheetName);
            var sb = new StringBuilder();
            sb.Append("schema=gw-fingerprint-v1\nrevision=").Append(req.Revision).Append("\noriginalHash=").Append(originalHash).Append('\n');
            foreach (var ch in changes)
            {
                double back = ws3.Cell(ch.Row, vac).Value.GetNumber();
                if (Math.Abs(back - ch.After) > 1e-9)
                    return Fail(new List<string> { $"PARTIAL_COMMIT: 행 {ch.Row} readback 불일치 — 부분 효과 보존." });
                sb.Append("cell|").Append(ch.Row).Append('|').Append(ch.Before).Append('|').Append(Fmt(ch.After)).Append('|').Append(ch.Origin).Append('|').Append(ch.Anchors).Append('\n');
            }
            foreach (var l in losses) sb.Append("loss|").Append(l.Kind).Append('|').Append(l.Detail).Append('\n');
            string manifestPath = req.OutputPath + ".gwmanifest.txt";
            File.WriteAllText(manifestPath, sb.ToString(), new UTF8Encoding(false));
            string receipt = $"EDIT_APPLIED cells={changes.Count} conflicts={conflicts.Count} preserved={preserved.Count} readback일치 원본해시불변 manifest생성(복구용)";
            return new GwSeriesResult(Array.Empty<string>(), losses, changes, conflicts, preserved, req.OutputPath, manifestPath, receipt);
        }
        catch (Exception e) { return Fail(new List<string> { "COMMIT_UNKNOWN: " + e.Message + " — 부분 효과 보존·자동 재시도 금지." }); }
    }
}