using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;

namespace ppiep.Core;

public enum CoordOffsetStage { None, PreSource, PostTarget }
public enum CoordCommitPolicy { AllRows, ValidRows }
public enum CoordWriteTarget { ResultColumns, OverwriteOriginalXY }
public enum CoordMode { Plan, Edit }

public sealed record CoordTransformRequest(
    string SourceXlsxPath, string SheetName, int StartRow, int EndRow,
    string XColumn, string YColumn,
    string SourceCrs, string TargetCrs, string SourceAxisToken, string TargetAxisToken,
    string SourceUnitToken, string TargetUnitToken, string Epoch,
    string OperationToken, string AccuracyProfile,
    double? AoiMinX, double? AoiMinY, double? AoiMaxX, double? AoiMaxY,
    double OffsetX, double OffsetY, string OffsetUnitToken, CoordOffsetStage OffsetStage,
    string OutputXColumn, string OutputYColumn, CoordWriteTarget WriteTarget,
    CoordCommitPolicy Commit, int DisplayDigits, string Locale,
    string SourceRevision, CoordMode Mode, string OutputPath);

public sealed record CoordRowResult(
    int Row, string RawX, string RawY, double OutX, double OutY,
    string Status, string HStatus, string VStatus);

public sealed record CoordLoss(string Kind, string Detail);

public sealed record CoordTransformResult(
    IReadOnlyList<string> Errors, IReadOnlyList<CoordLoss> Losses,
    IReadOnlyList<CoordRowResult> Rows, string Preview, string OffsetTrace,
    IReadOnlyList<string> Steps, string OutputPath, string ManifestPath, string Receipt);

public static class CoordinateTransformEngine
{
    private static bool TryNum(IXLCell cell, CultureInfo culture, out double v)
    {
        v = 0;
        if (cell.IsEmpty()) return false;
        var val = cell.Value;
        if (val.IsNumber) { v = val.GetNumber(); return !double.IsNaN(v) && !double.IsInfinity(v); }
        if (val.IsText) return double.TryParse(val.GetText(), NumberStyles.Float, culture, out v) && !double.IsNaN(v) && !double.IsInfinity(v);
        return false;
    }

    private static bool AxisSwap(string token) =>
        token.Equals("NE", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("NorthEast", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("LatLon", StringComparison.OrdinalIgnoreCase);

    private static bool AxisKnown(string token) =>
        token.Equals("EN", StringComparison.OrdinalIgnoreCase) || token.Equals("EastNorth", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("NE", StringComparison.OrdinalIgnoreCase) || token.Equals("NorthEast", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("LonLat", StringComparison.OrdinalIgnoreCase) || token.Equals("LatLon", StringComparison.OrdinalIgnoreCase);

    private static bool UnitKnown(string token) =>
        token.Equals("degree", StringComparison.OrdinalIgnoreCase) || token.Equals("metre", StringComparison.OrdinalIgnoreCase) ||
        token.Equals("meter", StringComparison.OrdinalIgnoreCase);

    private static string UnitNorm(string token) =>
        token.Equals("degree", StringComparison.OrdinalIgnoreCase) ? "degree" : "metre";

    public static CoordTransformResult Run(CoordTransformRequest req)
    {
        var errors = new List<string>();
        var losses = new List<CoordLoss>();
        var noRows = new List<CoordRowResult>();
        var noSteps = new List<string>();
        CoordTransformResult Fail(List<string> e) => new CoordTransformResult(e, losses, noRows, "", "", noSteps, "", "", "");

        if (string.IsNullOrWhiteSpace(req.SourceXlsxPath) || !File.Exists(req.SourceXlsxPath)) errors.Add("원본 xlsx 경로 명시+존재 필수.");
        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("STALE_REVISION: revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.SourceCrs) || string.IsNullOrWhiteSpace(req.TargetCrs)) errors.Add("원천/목표 CRS 선언 필수(추정 금지).");
        if (req.StartRow < 1 || req.EndRow < req.StartRow) errors.Add("행 범위 명시 필수.");
        if (req.DisplayDigits < 0 || req.DisplayDigits > 15) errors.Add("표시 자릿수 0–15 범위.");
        if (errors.Count > 0) return Fail(errors);

        if (!AxisKnown(req.SourceAxisToken)) errors.Add($"AXIS_UNKNOWN: 원천 축 '{req.SourceAxisToken}'.");
        if (!AxisKnown(req.TargetAxisToken)) errors.Add($"AXIS_UNKNOWN: 목표 축 '{req.TargetAxisToken}'.");
        if (!UnitKnown(req.SourceUnitToken) || !UnitKnown(req.TargetUnitToken)) errors.Add("UNIT_MISMATCH: 단위 토큰(degree/metre) 명시 필수.");
        if (errors.Count > 0) return Fail(errors);
        string su = UnitNorm(req.SourceUnitToken); string tu = UnitNorm(req.TargetUnitToken);
        string srcCrs = KoreaGeodeticTransform.NormalizeCode(req.SourceCrs);
        string tgtCrs = KoreaGeodeticTransform.NormalizeCode(req.TargetCrs);
        bool sameCrs = string.Equals(srcCrs, tgtCrs, StringComparison.OrdinalIgnoreCase);
        bool opIsIdentity = string.Equals(req.OperationToken, "identity-same-crs", StringComparison.OrdinalIgnoreCase);
        bool opIsKoreaGeodetic = string.IsNullOrWhiteSpace(req.OperationToken)
            || req.OperationToken.Equals("korea-geodetic", StringComparison.OrdinalIgnoreCase)
            || req.OperationToken.Equals("auto", StringComparison.OrdinalIgnoreCase)
            || req.OperationToken.Equals("geodetic-tm", StringComparison.OrdinalIgnoreCase);
        bool srcSupported = KoreaGeodeticTransform.IsSupported(srcCrs);
        bool tgtSupported = KoreaGeodeticTransform.IsSupported(tgtCrs);
        bool useGeodeticEngine = !sameCrs && srcSupported && tgtSupported && opIsKoreaGeodetic;
        bool allowedSameCrs = sameCrs && (opIsIdentity || (opIsKoreaGeodetic && srcSupported));

        if (!useGeodeticEngine && !allowedSameCrs)
        {
            if (sameCrs || !opIsKoreaGeodetic)
                errors.Add($"MISSING_GRID: operation '{req.OperationToken}' — grid/변환식 부재(보수적 거절).");
            else
                errors.Add($"MISSING_GRID: CRS 상이({req.SourceCrs}→{req.TargetCrs}) — 지원 한국 측지 CRS 외 datum 변환 경로 부재.");

            if (string.IsNullOrWhiteSpace(req.AccuracyProfile)) errors.Add("ACCURACY_UNKNOWN: 정확도 profile 미선언.");
        }
        else if (useGeodeticEngine)
        {
            string expSrcUnit = KoreaGeodeticTransform.ExpectedUnit(srcCrs);
            string expTgtUnit = KoreaGeodeticTransform.ExpectedUnit(tgtCrs);
            if (!string.IsNullOrEmpty(expSrcUnit) && su != expSrcUnit)
                errors.Add($"UNIT_MISMATCH: {srcCrs} 원천 단위는 '{expSrcUnit}' 여야 합니다(현재 '{su}').");
            if (!string.IsNullOrEmpty(expTgtUnit) && tu != expTgtUnit)
                errors.Add($"UNIT_MISMATCH: {tgtCrs} 목표 단위는 '{expTgtUnit}' 여야 합니다(현재 '{tu}').");
        }
        else
        {
            if (su != tu) errors.Add($"UNIT_MISMATCH: {su}→{tu} 변환식 경로 부재 — 다른 단위 숫자만 복사 금지.");
        }
        bool hasOffset = req.OffsetX != 0 || req.OffsetY != 0;
        if (hasOffset)
        {
            if (req.OffsetStage == CoordOffsetStage.None) errors.Add("OFFSET_STAGE_UNKNOWN: offset≠0 — PRE_SOURCE/POST_TARGET 명시 필수.");
            if (!UnitKnown(req.OffsetUnitToken)) errors.Add("UNIT_MISMATCH: offset 단위 명시 필수.");
            else
            {
                string ou = UnitNorm(req.OffsetUnitToken);
                string frameUnit = req.OffsetStage == CoordOffsetStage.PreSource ? su : tu;
                if (ou != frameUnit) errors.Add($"UNIT_MISMATCH: offset 단위 {ou} ≠ {req.OffsetStage} 프레임 단위 {frameUnit} — degree+metre 덧셈 금지.");
            }
        }
        if (errors.Count > 0) return Fail(errors);
        if (req.Mode == CoordMode.Edit)
        {
            if (string.IsNullOrWhiteSpace(req.OutputPath)) errors.Add("EDIT — 출력 새 경로 명시 필수.");
            else if (File.Exists(req.OutputPath)) errors.Add("OUTPUT_COLLISION: 출력 존재 — 새 파일만(원본·기존 보존).");
            if (req.WriteTarget == CoordWriteTarget.ResultColumns &&
                (string.IsNullOrWhiteSpace(req.OutputXColumn) || string.IsNullOrWhiteSpace(req.OutputYColumn)))
                errors.Add("결과 열 매핑 명시 필수.");
        }
        if (errors.Count > 0) return Fail(errors);

        string originalHash = SwmmSnapshotParser.Sha256Hex(SafeExcelWorkbook.ReadAllBytesShared(req.SourceXlsxPath));
        var culture = string.IsNullOrWhiteSpace(req.Locale) ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(req.Locale);
        int xc, yc, oxc = 0, oyc = 0;
        try
        {
            xc = XLHelper.GetColumnNumberFromLetter(req.XColumn);
            yc = XLHelper.GetColumnNumberFromLetter(req.YColumn);
            if (req.WriteTarget == CoordWriteTarget.ResultColumns && req.Mode == CoordMode.Edit)
            {
                oxc = XLHelper.GetColumnNumberFromLetter(req.OutputXColumn);
                oyc = XLHelper.GetColumnNumberFromLetter(req.OutputYColumn);
            }
        }
        catch (Exception) { return Fail(new List<string> { "열 문자(A1 문법) 해석 실패 — 거절." }); }

        var rows = new List<CoordRowResult>();
        var rowErrors = new List<string>();
        var freeze = new List<string>();
        string geodeticSummary = "";
        bool srcSwap = AxisSwap(req.SourceAxisToken);
        bool tgtSwap = AxisSwap(req.TargetAxisToken);
        bool aoi = req.AoiMinX.HasValue && req.AoiMinY.HasValue && req.AoiMaxX.HasValue && req.AoiMaxY.HasValue;
        try
        {
            using var wb = SafeExcelWorkbook.OpenReadOnly(req.SourceXlsxPath);
            var ws = wb.Worksheets.FirstOrDefault(w => w.Name == req.SheetName);
            if (ws == null) return Fail(new List<string> { $"시트 '{req.SheetName}' 부재 — 거절." });
            for (int r = req.StartRow; r <= req.EndRow; r++)
            {
                var xCell = ws.Cell(r, xc);
                var yCell = ws.Cell(r, yc);
                string rawX = xCell.IsEmpty() ? "" : xCell.Value.ToString();
                string rawY = yCell.IsEmpty() ? "" : yCell.Value.ToString();
                freeze.Add($"row={r}|rawX={rawX}|rawY={rawY}|formulaX={(xCell.HasFormula ? xCell.FormulaA1 : "")}|formulaY={(yCell.HasFormula ? yCell.FormulaA1 : "")}|cacheX={(xCell.HasFormula ? xCell.CachedValue.ToString() : "")}|cacheY={(yCell.HasFormula ? yCell.CachedValue.ToString() : "")}");
                if (xCell.IsEmpty() || yCell.IsEmpty())
                { rowErrors.Add($"행 {r}: X/Y 빈 셀(유효 0과 구분) — 행 오류."); continue; }
                if (xCell.HasFormula || yCell.HasFormula)
                { rowErrors.Add($"FORMULA_CONFLICT: 행 {r} 수식 셀 — 좌표 열 수식 거절(재계산 금지)."); continue; }
                if (!TryNum(xCell, culture, out double xv) || !TryNum(yCell, culture, out double yv))
                { rowErrors.Add($"행 {r}: 유한 숫자 파싱 실패(로케일 {culture.Name}) — 행 오류."); continue; }
                double cx = srcSwap ? yv : xv;
                double cy = srcSwap ? xv : yv;
                if (aoi && (cx < req.AoiMinX!.Value || cx > req.AoiMaxX!.Value || cy < req.AoiMinY!.Value || cy > req.AoiMaxY!.Value))
                { rowErrors.Add($"OUTSIDE_AOI: 행 {r} ({cx},{cy}) 선언 AOI 밖 — 거절."); continue; }
                if (hasOffset && req.OffsetStage == CoordOffsetStage.PreSource) { cx += req.OffsetX; cy += req.OffsetY; }
                if (useGeodeticEngine)
                {
                    if (!KoreaGeodeticTransform.TryTransform(srcCrs, tgtCrs, cx, cy, out cx, out cy, out string opDesc, out string geoErr))
                    { rowErrors.Add($"행 {r}: {geoErr}"); continue; }
                    if (geodeticSummary.Length == 0) geodeticSummary = opDesc;
                }
                if (hasOffset && req.OffsetStage == CoordOffsetStage.PostTarget) { cx += req.OffsetX; cy += req.OffsetY; }
                double outX = tgtSwap ? cy : cx;
                double outY = tgtSwap ? cx : cy;
                rows.Add(new CoordRowResult(r, rawX, rawY, outX, outY, "OK",
                    "HORIZONTAL_TRANSFORMED_2D", "Z_NOT_TRANSFORMED"));
            }
        }
        catch (Exception e) { return Fail(new List<string> { "XLSX 판독 오류: " + e.Message }); }

        if (rowErrors.Count > 0 && req.Commit == CoordCommitPolicy.AllRows)
            return Fail(rowErrors);
        if (rowErrors.Count > 0)
            losses.Add(new CoordLoss("PARTIAL_VALID_ROWS", $"ValidRows 명시 — 무효 {rowErrors.Count}행 건너뜀(부분 상태 명시): " + string.Join("; ", rowErrors)));
        if (rows.Count == 0) return Fail(new List<string> { "유효 행 0건 — NOT_APPLIED." });

        var steps = new List<string>
        {
            $"1. 원천 축 정규화: {req.SourceAxisToken}→canonical(동/경,북/위){(srcSwap ? " [교환]" : "")}",
            hasOffset ? $"2. offset {(req.OffsetStage == CoordOffsetStage.PreSource ? "PRE_SOURCE=F(p+d_s)" : "POST_TARGET=F(p)+d_t")} d=({req.OffsetX},{req.OffsetY}) {UnitNorm(req.OffsetUnitToken)}" : "2. offset 없음",
            useGeodeticEngine
                ? $"3. operation KoreaGeodeticTransform({srcCrs}→{tgtCrs} · {geodeticSummary} · epoch={(string.IsNullOrWhiteSpace(req.Epoch) ? "미선언" : req.Epoch)})"
                : $"3. operation identity-same-crs({srcCrs} 항등·epoch={(string.IsNullOrWhiteSpace(req.Epoch) ? "미선언" : req.Epoch)})",
            $"4. 목표 축 역정규화: canonical→{req.TargetAxisToken}{(tgtSwap ? " [교환]" : "")}",
            useGeodeticEngine
                ? $"5. 단위 검사: {su}→{tu} (CRS 정의 단위 검증 통과)"
                : $"5. 단위 검사: {su}={(su == tu ? "동일" : "상이")} — 동일 CRS라도 축/단위 단계 기록(원문)",
            "6. Z 미변환(2D — 수직 변환 표기 금지)",
        };
        string offsetTrace = hasOffset
            ? $"stage={(req.OffsetStage == CoordOffsetStage.PreSource ? "PRE_SOURCE" : "POST_TARGET")} vector=({req.OffsetX},{req.OffsetY}) unit={UnitNorm(req.OffsetUnitToken)} frame={(req.OffsetStage == CoordOffsetStage.PreSource ? "source" : "target")}"
            : "offset=none";
        if (req.SourceAxisToken != req.TargetAxisToken)
            losses.Add(new CoordLoss("AXIS_STEP_RECORDED", $"축 변환 기록: {req.SourceAxisToken}→{req.TargetAxisToken}(동일 CRS라도 기록 원문)."));
        string preview = $"유효 {rows.Count}행 / 무효 {rowErrors.Count}행 · commit={req.Commit} · write={req.WriteTarget} · 표시자릿수={req.DisplayDigits}(값 full precision 분리)";

        if (req.Mode == CoordMode.Plan)
            return new CoordTransformResult(Array.Empty<string>(), losses, rows, preview, offsetTrace, steps, "", "", "");

        try
        {
            using var wb2 = SafeExcelWorkbook.OpenReadOnly(req.SourceXlsxPath);
            var ws2 = wb2.Worksheets.First(w => w.Name == req.SheetName);
            int tx = req.WriteTarget == CoordWriteTarget.OverwriteOriginalXY ? xc : oxc;
            int ty = req.WriteTarget == CoordWriteTarget.OverwriteOriginalXY ? yc : oyc;
            if (req.WriteTarget == CoordWriteTarget.ResultColumns)
            {
                foreach (var row in rows)
                {
                    if (!ws2.Cell(row.Row, tx).IsEmpty() || !ws2.Cell(row.Row, ty).IsEmpty())
                        return Fail(new List<string> { $"결과 열 비빈 셀(행 {row.Row}) — 빈 열만(덮어쓰기 금지)." });
                }
            }
            else
            {
                losses.Add(new CoordLoss("ORIGINAL_XY_OVERWRITE", "원본 X/Y 덮어쓰기 별도 명시 선택 — 영향: 좌표 열 값 교체(새 파일·원본 파일 불변)."));
            }
            foreach (var row in rows)
            {
                ws2.Cell(row.Row, tx).Value = row.OutX;
                ws2.Cell(row.Row, ty).Value = row.OutY;
            }
            wb2.SaveAs(req.OutputPath);
            if (!File.Exists(req.OutputPath))
                return Fail(new List<string> { "저장 실패 — 출력 부재." });
            if (SwmmSnapshotParser.Sha256Hex(SafeExcelWorkbook.ReadAllBytesShared(req.SourceXlsxPath)) != originalHash)
                return Fail(new List<string> { "STALE_REVISION: 원본 해시 변경 감지 — 부분 효과 보존·자동 rollback 금지." });
            using var wb3 = SafeExcelWorkbook.OpenReadOnly(req.OutputPath);
            var ws3 = wb3.Worksheets.First(w => w.Name == req.SheetName);
            foreach (var row in rows)
            {
                double bx = ws3.Cell(row.Row, tx).Value.GetNumber();
                double by = ws3.Cell(row.Row, ty).Value.GetNumber();
                if (Math.Abs(bx - row.OutX) > 1e-9 || Math.Abs(by - row.OutY) > 1e-9)
                    return Fail(new List<string> { $"ROUNDTRIP_ERROR: 행 {row.Row} readback 불일치 — 부분 효과 보존." });
            }
            string manifestPath = req.OutputPath + ".manifest.txt";
            var sb = new StringBuilder();
            sb.Append("#좌표변환 manifest — 동결 raw·단계·offset trace·부분 상태\n");
            sb.Append("revision=").Append(req.SourceRevision).Append(" originalHash=").Append(originalHash).Append('\n');
            sb.Append("crs=").Append(srcCrs).Append("→").Append(tgtCrs).Append(" units=").Append(su).Append("→").Append(tu)
              .Append(" op=").Append(useGeodeticEngine ? "korea-geodetic" : "identity-same-crs").Append('\n');
            foreach (string s in steps) sb.Append("step|").Append(s).Append('\n');
            sb.Append("offset|").Append(offsetTrace).Append('\n');
            foreach (string f in freeze) sb.Append("freeze|").Append(f).Append('\n');
            foreach (var row in rows)
                sb.Append("row|").Append(row.Row).Append("|out=").Append(row.OutX.ToString("R", CultureInfo.InvariantCulture))
                  .Append(',').Append(row.OutY.ToString("R", CultureInfo.InvariantCulture))
                  .Append("|display=").Append(Math.Round(row.OutX, req.DisplayDigits).ToString(CultureInfo.InvariantCulture))
                  .Append(',').Append(Math.Round(row.OutY, req.DisplayDigits).ToString(CultureInfo.InvariantCulture))
                  .Append('|').Append(row.HStatus).Append('|').Append(row.VStatus).Append('\n');
            foreach (string re in rowErrors) sb.Append("rowerror|").Append(re).Append('\n');
            foreach (var l in losses) sb.Append("loss|").Append(l.Kind).Append('|').Append(l.Detail).Append('\n');
            File.WriteAllText(manifestPath, sb.ToString(), new UTF8Encoding(false));
            string receipt = $"EDIT VERIFIED rows={rows.Count} partial={rowErrors.Count} readback일치 원본해시불변 메모리/파일상태분리 새파일";
            return new CoordTransformResult(Array.Empty<string>(), losses, rows, preview, offsetTrace, steps, req.OutputPath, manifestPath, receipt);
        }
        catch (Exception e)
        {
            return Fail(new List<string> { "EDIT 오류: " + e.Message + " — 부분 효과 보존·자동 재시도 금지." });
        }
    }
}