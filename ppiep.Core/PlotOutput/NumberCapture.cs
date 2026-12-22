using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum TagStatus { Missing, Empty, Present }

public enum CaptureCollisionPolicy { RejectAll, SuffixIndex }

public enum CaptureAspectPolicy { Stretch, PreserveFit, PreserveCrop }

public enum CaptureState { Pending, Ok, Timeout, Failed }

public sealed record CaptureItem(
    string Handle, string? PrefixRaw, string? NumberRaw, TagStatus NumberTag);

public sealed record PixelRect(int X, int Y, int Width, int Height);

public sealed record NumberCaptureRequest(
    IReadOnlyList<CaptureItem> Items, PixelRect Crop, int PixelWidth, int PixelHeight,
    CaptureAspectPolicy Aspect, string BackgroundToken, string ZoomContextToken,
    string TargetDirectory, CaptureCollisionPolicy? CollisionPolicy,
    string SourceRevision);

public sealed record CapturePlanItem(
    string Id, string Handle, string OriginalName, string SafeName,
    string? PrefixRaw, string? NumberRaw, TagStatus NumberTag, int Order,
    CaptureState Render, CaptureState Save, string? FilePath, string? FileHash,
    string? Error);

public sealed record CapturePlan(
    IReadOnlyList<CapturePlanItem> Items, IReadOnlyList<string> Collisions,
    IReadOnlyList<string> Errors, string SourceRevision);

public sealed record CaptureRenderResult(CaptureState State, byte[]? PngBytes, string? Error);

public sealed record NumberCaptureResult(
    CapturePlan Plan, CaptureState Restore, string? RestoreError,
    string ManifestPath, string ReceiptPath, string Receipt);

public static class NumberCaptureEngine
{
    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

        public static string SafeFileName(string original)
    {
        var chars = original.Select(c => InvalidChars.Contains(c) ? '_' : c).ToArray();
        string safe = new string(chars).Trim();
        return safe.Length == 0 ? "_" : safe;
    }

        public static CapturePlan Plan(NumberCaptureRequest req)
    {
        req = req with { Items = req.Items ?? Array.Empty<CaptureItem>() };
        var errors = new List<string>();
        var collisions = new List<string>();
        if (string.IsNullOrWhiteSpace(req.SourceRevision))
            errors.Add("STALE: source revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.TargetDirectory))
            errors.Add("TARGET_CONFLICT: 대상 디렉터리 명시 필수.");
        if (req.Crop.Width <= 0 || req.Crop.Height <= 0)
            errors.Add("UNKNOWN_DIRECTION_FIELD: crop 픽셀 사각형 양수 명시 필수.");
        if (req.PixelWidth <= 0 || req.PixelHeight <= 0)
            errors.Add("UNKNOWN_DIRECTION_FIELD: 출력 pixel size 양수 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.BackgroundToken))
            errors.Add("UNKNOWN_DIRECTION_FIELD: 배경 토큰 명시 필수(추론 금지).");
        if (req.CollisionPolicy == null)
            errors.Add("TARGET_CONFLICT: 충돌 정책 명시 필수(RejectAll/SuffixIndex).");
        if (req.Items.Count == 0)
            errors.Add("ORPHAN_BINDING: 캡처 항목 0건.");
        var items = new List<CapturePlanItem>();
        var safeCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < req.Items.Count; i++)
        {
            var item = req.Items[i];
            string original = (item.PrefixRaw ?? "") + (item.NumberRaw ?? "");
            if (original.Length == 0) original = item.Handle;
            string safe = SafeFileName(original);
            items.Add(new CapturePlanItem(item.Handle, item.Handle, original, safe,
                item.PrefixRaw, item.NumberRaw, item.NumberTag, i,
                CaptureState.Pending, CaptureState.Pending, null, null, null));
            safeCount.TryGetValue(safe, out int n);
            safeCount[safe] = n + 1;
        }
        foreach (var kv in safeCount.Where(kv => kv.Value > 1))
            collisions.Add($"FILE_COLLISION: 안전 이름 '{kv.Key}' {kv.Value}건 — 전체 계획 충돌.");
        if (collisions.Count > 0 && req.CollisionPolicy == CaptureCollisionPolicy.RejectAll)
            errors.AddRange(collisions);
        if (collisions.Count > 0 && req.CollisionPolicy == CaptureCollisionPolicy.SuffixIndex)
        {
            var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var resolved = new List<CapturePlanItem>();
            foreach (var it in items)
            {
                string safe = it.SafeName;
                if (safeCount[it.SafeName] > 1)
                {
                    seen.TryGetValue(it.SafeName, out int k);
                    seen[it.SafeName] = k + 1;
                    safe = it.SafeName + "-" + (k + 1);
                }
                resolved.Add(it with { SafeName = safe });
            }
            items = resolved;
        }
        return new CapturePlan(items, collisions, errors, req.SourceRevision);
    }

        public static NumberCaptureResult Execute(
        NumberCaptureRequest req,
        Func<CapturePlanItem, CaptureRenderResult> render,
        Func<CaptureState>? restore = null)
    {
        var plan = Plan(req);
        if (plan.Errors.Count > 0)
            return new NumberCaptureResult(plan, CaptureState.Pending, null, "", "", "");
        Directory.CreateDirectory(req.TargetDirectory);
        var executed = new List<CapturePlanItem>();
        foreach (var item in plan.Items)
        {
            var rr = render(item);
            if (rr.State != CaptureState.Ok || rr.PngBytes == null || rr.PngBytes.Length == 0)
            {
                executed.Add(item with { Render = rr.State == CaptureState.Pending ? CaptureState.Failed : rr.State, Error = rr.Error ?? "렌더 미완료(명시 상태 부재)." });
                continue;
            }
            string path = Path.Combine(req.TargetDirectory, item.SafeName + ".png");
            if (File.Exists(path))
            {
                executed.Add(item with { Render = CaptureState.Ok, Save = CaptureState.Failed, Error = "TARGET_CONFLICT: 기존 파일 존재 — 덮어쓰기 경로 부재." });
                continue;
            }
            try
            {
                WBlockBatchEngine.AtomicWrite(path, rr.PngBytes);
                string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(path));
                string expect = SwmmSnapshotParser.Sha256Hex(rr.PngBytes);
                if (hash != expect)
                {
                    executed.Add(item with { Render = CaptureState.Ok, Save = CaptureState.Failed, Error = "READBACK_MISMATCH: 해시 불일치." });
                    continue;
                }
                executed.Add(item with { Render = CaptureState.Ok, Save = CaptureState.Ok, FilePath = path, FileHash = hash });
            }
            catch (Exception ex)
            {
                executed.Add(item with { Render = CaptureState.Ok, Save = CaptureState.Failed, Error = ex.Message });
            }
        }
        CaptureState restoreState = CaptureState.Ok;
        string? restoreError = null;
        if (restore != null)
        {
            restoreState = restore();
            if (restoreState != CaptureState.Ok)
                restoreError = "RESTORE_FAILED: 상태 복원 실패 — 이미지 성공과 별개(자동 재시도 없음).";
        }
        var finalPlan = plan with { Items = executed };
        string manifestPath = Path.Combine(req.TargetDirectory, "capture-manifest-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".json");
        string receiptPath = Path.Combine(req.TargetDirectory, "capture-receipt-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".json");
        string manifest = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = "ppiep.numbercapture-manifest.v1",
            ["sourceRevision"] = req.SourceRevision,
            ["crop"] = new { req.Crop.X, req.Crop.Y, req.Crop.Width, req.Crop.Height },
            ["pixelSize"] = new { req.PixelWidth, req.PixelHeight },
            ["aspect"] = req.Aspect.ToString(),
            ["background"] = req.BackgroundToken,
            ["zoomContext"] = req.ZoomContextToken,
            ["images"] = executed.Select(it => new Dictionary<string, object?>
            {
                ["id"] = it.Id,
                ["originalName"] = it.OriginalName,
                ["safeName"] = it.SafeName,
                ["prefixRaw"] = it.PrefixRaw,
                ["numberRaw"] = it.NumberRaw,
                ["tagStatus"] = it.NumberTag.ToString(),
                ["order"] = it.Order,
                ["render"] = it.Render.ToString(),
                ["save"] = it.Save.ToString(),
                ["file"] = it.FilePath,
                ["sha256"] = it.FileHash,
                ["error"] = it.Error,
            }).ToList(),
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        WBlockBatchEngine.AtomicWrite(manifestPath, Encoding.UTF8.GetBytes(manifest));
        int okCount = executed.Count(it => it.Save == CaptureState.Ok);
        string receipt = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = "ppiep.numbercapture-receipt.v1",
            ["planned"] = plan.Items.Count,
            ["renderOk"] = executed.Count(it => it.Render == CaptureState.Ok),
            ["renderTimeout"] = executed.Count(it => it.Render == CaptureState.Timeout),
            ["saveOk"] = okCount,
            ["restore"] = restoreState.ToString(),
            ["restoreError"] = restoreError,
            ["note"] = "restore는 이미지 성공과 별개 · 지연 완료 판정 없음 · 자동 재시도 없음 · 도면좌표→화면 매핑 UNKNOWN(픽셀 명시)",
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        WBlockBatchEngine.AtomicWrite(receiptPath, Encoding.UTF8.GetBytes(receipt));
        string summary = $"CAPTURE|planned={plan.Items.Count}|saveOk={okCount}|renderTimeout={executed.Count(it => it.Render == CaptureState.Timeout)}|restore={restoreState}(별개)|manifest+receipt|sha대조OK";
        return new NumberCaptureResult(finalPlan, restoreState, restoreError, manifestPath, receiptPath, summary);
    }
}