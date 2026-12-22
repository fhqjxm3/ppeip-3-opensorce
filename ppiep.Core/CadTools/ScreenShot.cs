using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ppiep.Core;

public enum ScreenShotMode { Region, FullScreen }

public enum ScreenShotFormat { Png, Jpeg, Bmp }

public enum ScreenShotBackground { White, Black }

public sealed record ScreenShotRequest(
    ScreenShotMode Mode, PixelRect? Region, int OutputWidth, int OutputHeight,
    double DpiX, double DpiY, ScreenShotBackground Background, ScreenShotFormat Format,
    CaptureAspectPolicy Aspect, string TargetPath, TargetConflictPolicy? ConflictPolicy,
    string SourceRevision);

public sealed record ScreenShotRenderResult(CaptureState State, byte[]? Bytes, string? ActualFormat, string? Error);

public sealed record PrintIntentReceipt(string DeviceName, string Status, string Note);

public sealed record ScreenShotResult(
    IReadOnlyList<string> Errors, string RenderReceipt, string SaveReceipt,
    string TargetPath, string FileHash);

public static class ScreenShotEngine
{
        public static IReadOnlyList<string> Plan(ScreenShotRequest req)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("STALE: source revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.TargetPath)) errors.Add("UNKNOWN_EFFECT: 대상 경로 명시 필수.");
        if (req.Mode == ScreenShotMode.Region && req.Region == null)
            errors.Add("UNSUPPORTED: Region 모드는 픽셀 사각형 명시 필수.");
        if (req.Region != null && (req.Region.Width <= 0 || req.Region.Height <= 0))
            errors.Add("UNSUPPORTED: 캡처 범위 가로/세로 >0 필수.");
        if (req.OutputWidth <= 0 || req.OutputHeight <= 0)
            errors.Add("UNSUPPORTED: 출력 픽셀 가로/세로 >0 명시 필수(DPI와 별도).");
        if (req.DpiX <= 0 || req.DpiY <= 0)
            errors.Add("UNSUPPORTED: DPI 메타데이터 >0 명시 필수(해상도와 구분).");
        return errors;
    }

        public static ScreenShotResult Run(
        ScreenShotRequest req,
        Func<PixelRect, ScreenShotBackground, ScreenShotFormat, ScreenShotRenderResult> render,
        Func<PixelRect> fullScreenExtent)
    {
        var errors = new List<string>(Plan(req));
        if (errors.Count > 0)
            return new ScreenShotResult(errors, "", "", "", "");
        PixelRect source = req.Mode == ScreenShotMode.Region ? req.Region! : fullScreenExtent();
        if (source.Width <= 0 || source.Height <= 0)
        {
            errors.Add("UNKNOWN_EFFECT: 가상 화면 범위 무효 — 렌더 미실행.");
            return new ScreenShotResult(errors, "", "", "", "");
        }
        var rendered = render(source, req.Background, req.Format);
        string renderReceipt = $"CAPTURE|mode={req.Mode}|source={source.Width}x{source.Height}|output={req.OutputWidth}x{req.OutputHeight}|dpi={req.DpiX}x{req.DpiY}|aspect={req.Aspect}|state={rendered.State}";
        if (rendered.State != CaptureState.Ok)
        {
            errors.Add($"UNKNOWN_EFFECT: 렌더 실패(state={rendered.State}) — {rendered.Error ?? "사유 미상"} · 저장 미실행.");
            return new ScreenShotResult(errors, renderReceipt, "", "", "");
        }
        if (rendered.Bytes == null || rendered.Bytes.Length == 0)
        {
            errors.Add("UNKNOWN_EFFECT: 렌더 바이트 부재 — 저장 미실행.");
            return new ScreenShotResult(errors, renderReceipt, "", "", "");
        }
        string expected = req.Format.ToString().ToUpperInvariant();
        if (!string.Equals(rendered.ActualFormat, expected, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"UNSUPPORTED: 형식 불일치(요청 {expected}·실제 {rendered.ActualFormat}) — 거절.");
            return new ScreenShotResult(errors, renderReceipt, "", "", "");
        }
        string target = req.TargetPath;
        if (File.Exists(target))
        {
            if (req.ConflictPolicy == null)
            {
                errors.Add("STALE: 기존 대상 존재 — SeparateName/Replace 명시 선택 필수(자동 overwrite 금지).");
                return new ScreenShotResult(errors, renderReceipt, "", "", "");
            }
            if (req.ConflictPolicy == TargetConflictPolicy.SeparateName)
            {
                string dir = Path.GetDirectoryName(target) ?? ".";
                string name = Path.GetFileNameWithoutExtension(target);
                string ext = Path.GetExtension(target);
                int n = 1;
                do { target = Path.Combine(dir, $"{name}-{n}{ext}"); n++; } while (File.Exists(target));
            }
        }
        string staging = target + ".staging-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(staging, rendered.Bytes);
        string writtenHash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(staging));
        string sourceHash = SwmmSnapshotParser.Sha256Hex(rendered.Bytes);
        if (writtenHash != sourceHash)
        {
            File.Delete(staging);
            errors.Add("UNKNOWN_EFFECT: staging readback 해시 불일치 — 폐기, 대상 무변경.");
            return new ScreenShotResult(errors, renderReceipt, "", "", "");
        }
        if (File.Exists(target)) File.Replace(staging, target, null);
        else File.Move(staging, target);
        string finalHash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(target));
        string saveReceipt = $"SAVE|format={req.Format}|bytes={rendered.Bytes.Length}|readback해시일치|sha256={finalHash.Substring(0, 16)}|CAD불변";
        return new ScreenShotResult(errors, renderReceipt, saveReceipt, target, finalHash);
    }

        public static PrintIntentReceipt RecordPrintIntent(ScreenShotRequest req, string deviceName)
    {
        return new PrintIntentReceipt(
            string.IsNullOrWhiteSpace(deviceName) ? "(장치 미지정)" : deviceName,
            "SUBMISSION_UNKNOWN",
            "PRINT|의도 기록만 — 장치 제출 성공 단정 금지(외부 상태 미검증). 실제 제출은 사용자 장치/최종 일괄 범위. 자동 재시도 부재.");
    }
}