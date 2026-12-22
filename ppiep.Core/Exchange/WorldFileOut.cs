using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum WorldFileExtension { Jgw, Pgw, Tfw, Wld }
public enum CrsRelation { AlreadyOutputCrs, Nonlinear }
public enum ImageScope { FullFootprint, Crop }

public sealed record PixelBasis(double UX, double UY, double VX, double VY);

public sealed record WorldFileRequest(
    string InstanceId, string SourceRevision,
    double BottomLeftX, double BottomLeftY, PixelBasis Basis, bool BasisVerified,
    int Width, int Height, string DrawingUnit, string OutputCrs,
    CrsRelation CrsRelation, ImageScope Scope, int PrecisionDigits, double? MaxCornerError,
    WorldFileExtension Extension, string TargetPath, TargetConflictPolicy? Conflict);

public sealed record WfLossEntry(string Kind, string Detail);

public sealed record WorldFileResult(
    IReadOnlyList<string> Errors, IReadOnlyList<WfLossEntry> Losses,
    string MainPath, string MainReceipt, string ManifestPath, string ManifestReceipt,
    string Preview, double CornerError);

public static class WorldFileOutEngine
{
    private static string Ext(WorldFileExtension e) => e switch
    {
        WorldFileExtension.Jgw => ".jgw", WorldFileExtension.Pgw => ".pgw",
        WorldFileExtension.Tfw => ".tfw", _ => ".wld",
    };

    public static WorldFileResult Plan(WorldFileRequest req) => Run(req, export: false);
    public static WorldFileResult Export(WorldFileRequest req) => Run(req, export: true);

    private static WorldFileResult Run(WorldFileRequest req, bool export)
    {
        var errors = new List<string>();
        var losses = new List<WfLossEntry>
        {
            new WfLossEntry("CRS_SEPARATE_MANIFEST", "World file 자체는 CRS 선언 불가 — 별도 manifest에 provenance 기록(명세 불변식)."),
            new WfLossEntry("CLIP_NOT_INCLUDED", "전체 이미지 footprint 기준 — clip 별도·래스터 bytes 불변."),
            new WfLossEntry("NO_MANUFACTURER_EQUIVALENCE", "원본 제조사 동등성 주장 없음(명세 불변식)."),
        };
        string empty = "";
        if (string.IsNullOrWhiteSpace(req.InstanceId)) errors.Add("InstanceId 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("SourceRevision 명시 필수(STALE 판정).");
        if (string.IsNullOrWhiteSpace(req.TargetPath)) errors.Add("대상 sidecar 경로 명시 필수.");
        if (!req.TargetPath.EndsWith(Ext(req.Extension), StringComparison.OrdinalIgnoreCase))
            errors.Add($"확장자 프로필 불일치 — {Ext(req.Extension)} 필수(우선순위 UNKNOWN·자동 채택 금지).");
        if (req.Width <= 0 || req.Height <= 0) errors.Add("픽셀 크기 W,H 양수 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.DrawingUnit)) errors.Add("도면 단위 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.OutputCrs)) errors.Add("CRS_UNKNOWN: 출력 CRS 미선언 — 거절.");
        if (req.CrsRelation == CrsRelation.Nonlinear)
            errors.Add("NON_AFFINE: drawing→출력 CRS 비선형 — 6계수 표현 불가·재표본화 경로 부재(보류).");
        if (req.Scope == ImageScope.Crop)
            errors.Add("UNSUPPORTED: crop 모드 — 별도 derivative 크기·affine 필요(범위 밖·거절).");
        if (!req.BasisVerified) errors.Add("기저 정의 검증 명시(BasisVerified) 필수 — 미검증 거절.");
        if (req.PrecisionDigits < 0 || req.PrecisionDigits > 15) errors.Add("정밀도 0–15 명시 필수.");
        double[] vals = { req.BottomLeftX, req.BottomLeftY, req.Basis.UX, req.Basis.UY, req.Basis.VX, req.Basis.VY };
        if (vals.Any(v => double.IsNaN(v) || double.IsInfinity(v))) errors.Add("유한 수 필수 — NaN/Infinity 거절.");
        double det = req.Basis.UX * req.Basis.VY - req.Basis.UY * req.Basis.VX;
        if (Math.Abs(det) < 1e-12) errors.Add("ILL_CONDITIONED: 기저 행렬식 0 근방(평행/퇴화) — 거절.");
        if (errors.Count > 0) return new WorldFileResult(errors, losses, empty, empty, empty, empty, empty, 0);

        double ox = req.BottomLeftX + req.Height * req.Basis.VX;
        double oy = req.BottomLeftY + req.Height * req.Basis.VY;
        double a = req.Basis.UX, d = req.Basis.UY, b = -req.Basis.VX, e = -req.Basis.VY;
        double c = ox + (req.Basis.UX - req.Basis.VX) / 2.0;
        double f = oy + (req.Basis.UY - req.Basis.VY) / 2.0;
        double[] exact = { a, d, b, e, c, f };
        double[] rounded = exact.Select(v => { double r = Math.Round(v, req.PrecisionDigits); return r == 0 ? 0.0 : r; }).ToArray();
        if (rounded.Any(v => double.IsNaN(v) || double.IsInfinity(v)))
            errors.Add("ROUNDTRIP_ERROR: 반올림 후 유한 수 아님 — 거절.");

        double cornerError = 0;
        (int px, int py)[] corners = { (0, 0), (req.Width - 1, 0), (0, req.Height - 1), (req.Width - 1, req.Height - 1) };
        foreach (var (px, py) in corners)
        {
            double xe = exact[4] + exact[0] * px + exact[2] * py;
            double ye = exact[5] + exact[1] * px + exact[3] * py;
            double xr = rounded[4] + rounded[0] * px + rounded[2] * py;
            double yr = rounded[5] + rounded[1] * px + rounded[3] * py;
            cornerError = Math.Max(cornerError, Math.Sqrt((xe - xr) * (xe - xr) + (ye - yr) * (ye - yr)));
        }
        losses.Add(new WfLossEntry("CORNER_ERROR_REVIEW", $"정밀도 {req.PrecisionDigits}자리 네 모서리 최대 오차 {cornerError.ToString("R", CultureInfo.InvariantCulture)}(단위 {req.DrawingUnit})."));
        if (req.MaxCornerError.HasValue && cornerError > req.MaxCornerError.Value)
            errors.Add($"정밀도 허용오차 초과 — 오차 {cornerError.ToString("R", CultureInfo.InvariantCulture)} > 명시 {req.MaxCornerError.Value}(거절·자동 정밀도 상향 금지).");
        string preview = string.Join("\n", rounded.Select(v => v.ToString("F" + req.PrecisionDigits, CultureInfo.InvariantCulture)));
        if (errors.Count > 0) return new WorldFileResult(errors, losses, empty, empty, empty, empty, preview, cornerError);
        if (!export) return new WorldFileResult(errors, losses, empty, empty, empty, empty, preview, cornerError);

        string mainPath = req.TargetPath;
        string manifestPath = mainPath + ".manifest.json";
        string placementHash = SwmmSnapshotParser.Sha256Hex(Encoding.UTF8.GetBytes(
            string.Join("|", exact.Select(v => v.ToString("R", CultureInfo.InvariantCulture))) + $"|{req.Width}x{req.Height}"));
        foreach (string t in new[] { mainPath, manifestPath })
            if (File.Exists(t) && req.Conflict == null)
                return new WorldFileResult(new[] { $"OUTPUT_COLLISION: 기존 대상 '{Path.GetFileName(t)}' 존재 — SeparateName/Replace 명시 선택 필수." }, losses, empty, empty, empty, empty, preview, cornerError);
        if (req.Conflict == TargetConflictPolicy.SeparateName)
        {
            mainPath = Separate(mainPath);
            manifestPath = mainPath + ".manifest.json";
            if (File.Exists(manifestPath)) manifestPath = Separate(manifestPath);
        }
        else if (req.Conflict == TargetConflictPolicy.Replace && File.Exists(manifestPath))
        {
            try
            {
                string existing = File.ReadAllText(manifestPath);
                int idx = existing.IndexOf("\"PlacementHash\": \"", StringComparison.Ordinal);
                if (idx >= 0)
                {
                    string old = existing.Substring(idx + 18, 64);
                    if (old != placementHash)
                        return new WorldFileResult(new[] { "GEOREF_CONFLICT: 기존 manifest 배치 해시 상이 — 복수 instance 다른 배치 덮어쓰기 금지(거절)." }, losses, empty, empty, empty, empty, preview, cornerError);
                }
            }
            catch {
                return new WorldFileResult(new[] { "GEOREF_CONFLICT: 기존 manifest 판독 불가 — 배치 대조 불가·보수적 거절." }, losses, empty, empty, empty, empty, preview, cornerError);
            }
        }

        var staging = mainPath + ".staging-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(staging, preview + "\n", new UTF8Encoding(false));
            var lines = File.ReadAllLines(staging).Where(l => l.Trim().Length > 0).ToArray();
            if (lines.Length != 6)
            {
                File.Delete(staging);
                return new WorldFileResult(new[] { $"ROUNDTRIP_ERROR: 재읽기 {lines.Length}줄 — 정확히 6줄 필수·staging 폐기." }, losses, empty, empty, empty, empty, preview, cornerError);
            }
            for (int i = 0; i < 6; i++)
            {
                if (!double.TryParse(lines[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double rv)
                    || double.IsNaN(rv) || double.IsInfinity(rv) || rv != rounded[i])
                {
                    File.Delete(staging);
                    return new WorldFileResult(new[] { $"ROUNDTRIP_ERROR: 계수 {i} 재읽기 불일치 — staging 폐기·대상 무변경." }, losses, empty, empty, empty, empty, preview, cornerError);
                }
            }
            string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(staging));
            if (File.Exists(mainPath)) File.Replace(staging, mainPath, null);
            else File.Move(staging, mainPath);
            if (SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(mainPath)) != hash)
                return new WorldFileResult(new[] { "UNKNOWN_EFFECT: 재읽기 해시 불일치 — 부분 효과 가능·자동 재시도 금지." }, losses, empty, empty, empty, empty, preview, cornerError);
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"InstanceId\": \"").Append(Json(req.InstanceId)).Append("\",\n");
            sb.Append("  \"SourceRevision\": \"").Append(Json(req.SourceRevision)).Append("\",\n");
            sb.Append("  \"OutputCrs\": \"").Append(Json(req.OutputCrs)).Append("\",\n");
            sb.Append("  \"DrawingUnit\": \"").Append(Json(req.DrawingUnit)).Append("\",\n");
            sb.Append("  \"Extension\": \"").Append(Ext(req.Extension)).Append("\",\n");
            sb.Append("  \"PixelSize\": \"").Append(req.Width).Append('x').Append(req.Height).Append("\",\n");
            sb.Append("  \"PlacementHash\": \"").Append(placementHash).Append("\",\n");
            sb.Append("  \"CornerError\": \"").Append(cornerError.ToString("R", CultureInfo.InvariantCulture)).Append("\",\n");
            sb.Append("  \"Scalars\": [").Append(string.Join(", ", rounded.Select(v => v.ToString("R", CultureInfo.InvariantCulture)))).Append("],\n");
            sb.Append("  \"Note\": \"CRS는 이 manifest에만 선언(world file 자체 선언 불가). DWG·래스터 bytes·clip 불변. 제조사 동등성 주장 없음.\"\n");
            sb.Append("}\n");
            string manifestHash = WriteAtomic(manifestPath, Encoding.UTF8.GetBytes(sb.ToString()));
            string written = File.ReadAllText(manifestPath);
            if (!written.Contains("\"SourceRevision\": \"" + Json(req.SourceRevision) + "\""))
                return new WorldFileResult(new[] { "ROUNDTRIP_ERROR: manifest revision 대조 실패 — 부분 효과 보존·자동 재시도 금지." }, losses, mainPath, $"SIDECAR VERIFIED SHA256={hash}", empty, empty, preview, cornerError);
            string receipt = $"WORLDFILE VERIFIED SHA256={hash} scalars=6 순서=A,D,B,E,C,F precision={req.PrecisionDigits} cornerError={cornerError.ToString("R", CultureInfo.InvariantCulture)} 재읽기대조일치 revision대조일치 원본불변";
            return new WorldFileResult(Array.Empty<string>(), losses, mainPath, receipt, manifestPath, $"MANIFEST VERIFIED SHA256={manifestHash} CRS={req.OutputCrs}", empty, cornerError);
        }
        catch (Exception ex)
        {
            if (File.Exists(staging)) File.Delete(staging);
            return new WorldFileResult(new[] { "UNKNOWN_EFFECT: " + ex.Message + " — staging 폐기·자동 재시도 금지." }, losses, empty, empty, empty, empty, preview, cornerError);
        }
    }

    private static string Json(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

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