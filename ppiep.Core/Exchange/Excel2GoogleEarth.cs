using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using ClosedXML.Excel;

namespace ppiep.Core;

public enum ZMode { TwoD, ThreeD }
public enum RowErrorPolicy { RejectAll, SkipWithLedger }

public sealed record Excel2GeRequest(
    string SourceXlsxPath, string SheetName, string SourceRevision,
    string KeyColumn, string XColumn, string YColumn, string? ZColumn,
    int StartRow, int EndRow, string Locale, string Crs, GeodeticAxisOrder AxisOrder,
    ZMode ZMode, string Datum, RowErrorPolicy RowErrors,
    string TargetPath, TargetConflictPolicy? Conflict, ViewerPolicy Viewer, string ViewerUrl);

public sealed record EgeLossEntry(string Kind, string Detail);

public sealed record Excel2GeResult(
    IReadOnlyList<string> Errors, IReadOnlyList<EgeLossEntry> Losses,
    string MainPath, string MainReceipt, string ManifestPath, string ManifestReceipt,
    string ViewerReceipt, string Preview);

public static class Excel2GoogleEarthEngine
{
    private static readonly XNamespace Kml = "http://www.opengis.net/kml/2.2";

    public static Excel2GeResult Plan(Excel2GeRequest req) => Run(req, export: false, viewerLauncher: null);
    public static Excel2GeResult Export(Excel2GeRequest req, Action<string>? viewerLauncher) => Run(req, export: true, viewerLauncher);

    private static int ColIndex(string letter)
    {
        int n = 0;
        foreach (char ch in letter.Trim().ToUpperInvariant())
        {
            if (ch < 'A' || ch > 'Z') return -1;
            n = n * 26 + (ch - 'A' + 1);
        }
        return n;
    }

    private static Excel2GeResult Run(Excel2GeRequest req, bool export, Action<string>? viewerLauncher)
    {
        var errors = new List<string>();
        var losses = new List<EgeLossEntry>
        {
            new EgeLossEntry("EXCEL_RECALC_NOT_VERIFIED", "Excel 실제 재계산 미검증 — 수식은 캐시 값만 사용(재계산 경로 부재)."),
            new EgeLossEntry("KML_VIEWER_NOT_VERIFIED", "KML 뷰어(Google Earth) 실제 동작 미검증 — 파일 구조 검증까지."),
        };
        string empty = "";
        if (string.IsNullOrWhiteSpace(req.SourceXlsxPath) || !File.Exists(req.SourceXlsxPath)) errors.Add("원본 Excel 경로 명시+존재 필수.");
        if (string.IsNullOrWhiteSpace(req.SheetName)) errors.Add("시트명 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("SourceRevision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.Locale)) errors.Add("로케일 명시 필수(숫자 파싱·기본값 금지).");
        if (string.IsNullOrWhiteSpace(req.Crs)) errors.Add("CRS_UNKNOWN: CRS 미선언 — 거절.");
        else if (req.Crs.Trim() != "EPSG:4326") errors.Add("CRS_UNVERIFIED: EPSG:4326 항등만 — 투영 경로 부재.");
        if (req.StartRow < 1 || req.EndRow < req.StartRow) errors.Add("행 범위 명시 필수(1-based·Start≤End).");
        int kc = ColIndex(req.KeyColumn), xc = ColIndex(req.XColumn), yc = ColIndex(req.YColumn);
        int zc = req.ZColumn == null ? -1 : ColIndex(req.ZColumn);
        if (kc < 1 || xc < 1 || yc < 1) errors.Add("Key/X/Y 열 문자 명시 필수(A–Z).");
        if (req.ZMode == ZMode.ThreeD)
        {
            if (zc < 1) errors.Add("ThreeD — Z 열 명시 필수.");
            if (string.IsNullOrWhiteSpace(req.Datum)) errors.Add("고도 기준 불명 — ThreeD는 datum 선언 필수(명시 2D 대안 또는 보류).");
        }
        if (string.IsNullOrWhiteSpace(req.TargetPath)) errors.Add("대상 경로 명시 필수.");
        else if (!req.TargetPath.EndsWith(".kml", StringComparison.OrdinalIgnoreCase)) errors.Add("오도 확장자 금지 — .kml 필수.");
        if (errors.Count > 0) return new Excel2GeResult(errors, losses, empty, empty, empty, empty, empty, empty);

        string sourceHashBefore = SwmmSnapshotParser.Sha256Hex(SafeExcelWorkbook.ReadAllBytesShared(req.SourceXlsxPath));
        CultureInfo culture;
        try { culture = CultureInfo.GetCultureInfo(req.Locale); }
        catch (Exception) { return new Excel2GeResult(new[] { "로케일 인식 불가 — 명시 로케일 거절." }, losses, empty, empty, empty, empty, empty, empty); }

        var rows = new List<(int RowId, string Key, double Lon, double Lat, double? Alt)>();
        var rowErrors = new List<string>();
        var mapLines = new List<string> { "RowId,Key,Status,PlacemarkIndex" };
        try
        {
            using var wb = SafeExcelWorkbook.OpenReadOnly(req.SourceXlsxPath);
            var ws = wb.Worksheets.FirstOrDefault(w => w.Name == req.SheetName);
            if (ws == null) return new Excel2GeResult(new[] { $"시트 '{req.SheetName}' 부재 — 거절." }, losses, empty, empty, empty, empty, empty, empty);
            if (req.AxisOrder == GeodeticAxisOrder.LatLon)
                losses.Add(new EgeLossEntry("AXIS_SWAP", "LatLon 선언 — X=lat,Y=lon → 출력 lon,lat 교환."));
            for (int r = req.StartRow; r <= req.EndRow; r++)
            {
                var keyCell = ws.Cell(r, kc);
                var xCell = ws.Cell(r, xc);
                var yCell = ws.Cell(r, yc);
                string key = keyCell.IsEmpty() ? "" : keyCell.Value.ToString();
                if (xCell.IsEmpty() || yCell.IsEmpty())
                { rowErrors.Add($"행 {r}: X/Y 빈 셀(유효 0과 구분) — 행 오류."); mapLines.Add($"{r},\"{key.Replace("\"", "\"\"")}\",EMPTY_CELL,"); continue; }
                if (xCell.HasFormula || yCell.HasFormula)
                    losses.Add(new EgeLossEntry("FORMULA_CACHE_ONLY", $"행 {r}: 수식 셀 — 캐시 값만(재계산 금지)."));
                if (!TryNum(xCell, culture, out double xv) || !TryNum(yCell, culture, out double yv))
                { rowErrors.Add($"행 {r}: 숫자 파싱 실패(로케일 {req.Locale}) — 행 오류."); mapLines.Add($"{r},\"{key.Replace("\"", "\"\"")}\",PARSE_ERROR,"); continue; }
                double? alt = null;
                if (req.ZMode == ZMode.ThreeD)
                {
                    var zCell = ws.Cell(r, zc);
                    if (zCell.IsEmpty())
                    { rowErrors.Add($"행 {r}: Z 빈 셀(ThreeD) — 행 오류."); mapLines.Add($"{r},\"{key.Replace("\"", "\"\"")}\",EMPTY_Z,"); continue; }
                    if (!TryNum(zCell, culture, out double zv))
                    { rowErrors.Add($"행 {r}: Z 파싱 실패 — 행 오류."); mapLines.Add($"{r},\"{key.Replace("\"", "\"\"")}\",PARSE_ERROR_Z,"); continue; }
                    alt = zv;
                }
                double lon = req.AxisOrder == GeodeticAxisOrder.LonLat ? xv : yv;
                double lat = req.AxisOrder == GeodeticAxisOrder.LonLat ? yv : xv;
                rows.Add((r, key, lon, lat, alt));
                mapLines.Add($"{r},\"{key.Replace("\"", "\"\"")}\",OK,{rows.Count - 1}");
            }
        }
        catch (Exception e)
        {
            return new Excel2GeResult(new[] { "원본 판독 실패(NOT_APPLIED·원본 불변): " + e.Message }, losses, empty, empty, empty, empty, empty, empty);
        }
        if (rowErrors.Count > 0)
        {
            foreach (var re in rowErrors) losses.Add(new EgeLossEntry("ROW_ERROR", re));
            if (req.RowErrors == RowErrorPolicy.RejectAll)
                return new Excel2GeResult(new[] { $"행 오류 {rowErrors.Count}건 — RejectAll 정책 전체 거절(원본 불변)." }, losses, empty, empty, empty, empty, empty, empty);
        }
        if (rows.Count == 0)
            return new Excel2GeResult(new[] { "유효 행 0건 — NOT_APPLIED." }, losses, empty, empty, empty, empty, empty, empty);
        var dupKeys = rows.GroupBy(x => x.Key).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        foreach (var dk in dupKeys)
            losses.Add(new EgeLossEntry("DUPLICATE_KEY_ROWID", $"중복 키 '{dk}' — 원행 ID로 구분(키 덮어쓰기 금지)."));

        var doc = new XDocument(
            new XElement(Kml + "kml",
                new XElement(Kml + "Document",
                    new XElement(Kml + "name", "Excel2GoogleEarth"),
                    rows.Select(t =>
                    {
                        string coord = t.Lon.ToString("R", CultureInfo.InvariantCulture) + "," + t.Lat.ToString("R", CultureInfo.InvariantCulture)
                            + (t.Alt.HasValue ? "," + t.Alt.GetValueOrDefault().ToString("R", CultureInfo.InvariantCulture) : "");
                        return new XElement(Kml + "Placemark",
                            new XElement(Kml + "name", $"{t.Key} (row {t.RowId})"),
                            new XElement(Kml + "Point", new XElement(Kml + "coordinates", coord)));
                    }))));
        string xml = doc.Declaration + "\n" + doc.ToString();
        string preview = $"유효 {rows.Count}행 · 행오류 {rowErrors.Count} · 중복키 {dupKeys.Count} · Z={req.ZMode}\n"
            + (xml.Length > 600 ? xml.Substring(0, 600) : xml);
        if (!export) return new Excel2GeResult(errors, losses, empty, empty, empty, empty, empty, preview);

        string mainPath = req.TargetPath;
        string manifestPath = mainPath + ".manifest.csv";
        foreach (string t in new[] { mainPath, manifestPath })
            if (File.Exists(t) && req.Conflict == null)
                return new Excel2GeResult(new[] { $"STALE: 기존 대상 '{Path.GetFileName(t)}' 존재 — SeparateName/Replace 명시 선택 필수." }, losses, empty, empty, empty, empty, empty, preview);
        if (req.Conflict == TargetConflictPolicy.SeparateName)
        {
            mainPath = Separate(mainPath);
            manifestPath = Separate(manifestPath);
        }
        var staging = mainPath + ".staging-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(staging, xml, new UTF8Encoding(false));
            var read = XDocument.Load(staging);
            var pms = read.Descendants(Kml + "Placemark").ToList();
            if (pms.Count != rows.Count)
            {
                File.Delete(staging);
                return new Excel2GeResult(new[] { $"재파싱 Placemark 수 불일치 — staging 폐기." }, losses, empty, empty, empty, empty, empty, preview);
            }
            for (int i = 0; i < pms.Count; i++)
            {
                string expected = rows[i].Lon.ToString("R", CultureInfo.InvariantCulture) + "," + rows[i].Lat.ToString("R", CultureInfo.InvariantCulture)
                    + (rows[i].Alt.HasValue ? "," + rows[i].Alt.GetValueOrDefault().ToString("R", CultureInfo.InvariantCulture) : "");
                string actual = pms[i].Element(Kml + "Point")?.Element(Kml + "coordinates")?.Value ?? "";
                if (actual != expected)
                {
                    File.Delete(staging);
                    return new Excel2GeResult(new[] { $"재파싱 좌표 불일치(행 {rows[i].RowId}) — staging 폐기·대상 무변경." }, losses, empty, empty, empty, empty, empty, preview);
                }
            }
            string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(staging));
            if (File.Exists(mainPath)) File.Replace(staging, mainPath, null);
            else File.Move(staging, mainPath);
            if (SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(mainPath)) != hash)
                return new Excel2GeResult(new[] { "UNKNOWN_EFFECT: 재읽기 해시 불일치 — 자동 재시도 금지." }, losses, empty, empty, empty, empty, empty, preview);
            string sourceHashAfter = SwmmSnapshotParser.Sha256Hex(SafeExcelWorkbook.ReadAllBytesShared(req.SourceXlsxPath));
            if (sourceHashAfter != sourceHashBefore)
                return new Excel2GeResult(new[] { "EXTERNAL_MODIFIED: 원본 Excel 해시 변경 감지 — 부분 효과 보존·자동 rollback 금지." }, losses, mainPath, $"KML VERIFIED SHA256={hash}", empty, empty, empty, preview);
            string manifestText = string.Join("\n", mapLines) + $"\n#revision={req.SourceRevision}\n#crs={req.Crs}\n#원Excel불변해시={sourceHashBefore}\n";
            string manifestHash = WriteAtomic(manifestPath, Encoding.UTF8.GetBytes(manifestText));
            string receipt = $"KML VERIFIED SHA256={hash} placemarks={rows.Count} rowErrors={rowErrors.Count} Z={req.ZMode} 재파싱대조일치 원Excel불변(해시일치)";
            string viewerReceipt = ViewerStep(req, viewerLauncher, "KML 검산 완료");
            return new Excel2GeResult(Array.Empty<string>(), losses, mainPath, receipt, manifestPath, $"MANIFEST VERIFIED SHA256={manifestHash} rows={mapLines.Count - 1}", viewerReceipt, empty);
        }
        catch (Exception e)
        {
            if (File.Exists(staging)) File.Delete(staging);
            return new Excel2GeResult(new[] { "UNKNOWN_EFFECT: " + e.Message + " — staging 폐기·자동 재시도 금지." }, losses, empty, empty, empty, empty, empty, preview);
        }
    }

    private static bool TryNum(IXLCell cell, CultureInfo culture, out double v)
    {
        v = 0;
        var val = cell.Value;
        if (val.IsNumber) { v = val.GetNumber(); return !double.IsNaN(v) && !double.IsInfinity(v); }
        if (val.IsText) return double.TryParse(val.GetText(), NumberStyles.Float, culture, out v) && !double.IsNaN(v) && !double.IsInfinity(v);
        if (val.IsBoolean) return false;
        string s = val.ToString();
        return s.Length > 0 && double.TryParse(s, NumberStyles.Float, culture, out v) && !double.IsNaN(v) && !double.IsInfinity(v);
    }

    private static string ViewerStep(Excel2GeRequest req, Action<string>? launcher, string priorStage)
    {
        if (req.Viewer == ViewerPolicy.None) return "VIEWER_NOT_REQUESTED: 정책 None — 외부 앱 호출 없음(분리 원칙).";
        if (string.IsNullOrWhiteSpace(req.ViewerUrl)) return "VIEWER_URL_MISSING: 명시 URL 부재 — 추측 금지·의도 기록만.";
        if (launcher == null) return "VIEWER_LAUNCHER_ABSENT: 콜백 부재 — 실행 불가 기록.";
        try
        {
            launcher(req.ViewerUrl);
            return $"VIEWER_LAUNCH_ATTEMPTED: {priorStage} 후 별도 시도 url={req.ViewerUrl} — 성공 단정 금지(외부 상태).";
        }
        catch (Exception e)
        {
            return $"VIEWER_LAUNCH_FAILED: {e.Message} — 정직 기록·자동 재시도 금지(파일 효과 보존).";
        }
    }

    private static string Separate(string path)
    {
        string dir = Path.GetDirectoryName(path) ?? ".";
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        int n = 1;
        string candidate;
        do { candidate = Path.Combine(dir, $"{name}-{n}{ext}"); n++; } while (File.Exists(candidate));
        return candidate;
    }

    private static string WriteAtomic(string target, byte[] bytes)
    {
        string staging = target + ".staging-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(staging, bytes);
        string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(staging));
        if (hash != SwmmSnapshotParser.Sha256Hex(bytes))
        {
            File.Delete(staging);
            throw new IOException("스테이징 다시 읽기 해시 불일치 — 폐기.");
        }
        if (File.Exists(target)) File.Replace(staging, target, null);
        else File.Move(staging, target);
        return SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(target));
    }
}