using System;
using System.Collections.Generic;
using System.Linq;

namespace ppiep.Core;

public enum TextNamingSource { TextContent, ObjectId }

public sealed record TextRef(string Handle, string? TextRaw, string Layer, bool IsText);

public sealed record NumberCaptureTextRequest(
    IReadOnlyList<TextRef> Texts, IReadOnlyList<string> LayerFilter, bool AllLayers,
    TextNamingSource? Naming, PixelRect Crop, int PixelWidth, int PixelHeight,
    CaptureAspectPolicy Aspect, string BackgroundToken, string ZoomContextToken,
    string TargetDirectory, CaptureCollisionPolicy? CollisionPolicy, string SourceRevision);

public sealed record NumberCaptureTextResult(
    NumberCaptureResult Capture, IReadOnlyList<string> FilteredOut, IReadOnlyList<string> Errors);

public static class NumberCaptureTextEngine
{
        public static NumberCaptureTextResult Run(
        NumberCaptureTextRequest req,
        Func<CapturePlanItem, CaptureRenderResult> render,
        Func<CaptureState>? restore = null)
    {
        req = req with
        {
            Texts = req.Texts ?? Array.Empty<TextRef>(),
            LayerFilter = req.LayerFilter ?? Array.Empty<string>(),
        };
        var errors = new List<string>();
        var filteredOut = new List<string>();
        if (req.Naming == null)
            errors.Add("UNKNOWN_DIRECTION_FIELD: 파일명 소스 명시 필수(TextContent/ObjectId).");
        if (req.LayerFilter.Count == 0 && !req.AllLayers)
            errors.Add("UNKNOWN_FILTER: 레이어 필터 명시 필수(전체는 AllLayers 명시).");
        var items = new List<CaptureItem>();
        foreach (var t in req.Texts)
        {
            if (!t.IsText)
            { errors.Add($"TYPE_MISMATCH: {t.Handle} 비TEXT 항목 — 거절(블록 TAG 경로 강제 금지)."); continue; }
            if (!req.AllLayers && !req.LayerFilter.Contains(t.Layer))
            { filteredOut.Add($"FILTERED: {t.Handle} 레이어 '{t.Layer}' 필터 제외."); continue; }
            TagStatus tag = t.TextRaw == null ? TagStatus.Missing : t.TextRaw.Length == 0 ? TagStatus.Empty : TagStatus.Present;
            string? namePart = req.Naming == TextNamingSource.ObjectId ? t.Handle : t.TextRaw;
            items.Add(new CaptureItem(t.Handle, null, namePart, tag));
        }
        if (errors.Count > 0)
            return new NumberCaptureTextResult(
                new NumberCaptureResult(new CapturePlan(Array.Empty<CapturePlanItem>(), Array.Empty<string>(), errors, req.SourceRevision),
                    CaptureState.Pending, null, "", "", ""), filteredOut, errors);
        var captureReq = new NumberCaptureRequest(items, req.Crop, req.PixelWidth, req.PixelHeight,
            req.Aspect, req.BackgroundToken, req.ZoomContextToken, req.TargetDirectory,
            req.CollisionPolicy, req.SourceRevision);
        var result = NumberCaptureEngine.Execute(captureReq, render, restore);
        var allErrors = result.Plan.Errors
            .Select(e => e.Replace("FILE_COLLISION", "NAME_COLLISION"))
            .ToList();
        if (allErrors.Count > 0)
            result = result with { Plan = result.Plan with { Errors = allErrors } };
        return new NumberCaptureTextResult(result, filteredOut, allErrors);
    }
}