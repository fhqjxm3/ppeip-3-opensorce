using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum AsClosure { EnterClose, SnapTolerance, RejectOpen }
public enum AsCancelPolicy { ExcludeIncomplete, CancelSession }

public sealed record AsRing(string RingId, IReadOnlyList<(double X, double Y, double Z)> Points, bool EnterClosed);

public sealed record AsRequest(
    string Revision,
    IReadOnlyList<AsRing> Rings,
    CalcPlane Plane,
    AsClosure Closure,
    double SnapTolerance,
    AsCancelPolicy CancelPolicy,
    decimal LengthScale,
    decimal AreaMultiplier,
    int DisplayDigits,
    double TextHeight,
    bool AnnotationRequested,
    double AnchorX,
    double AnchorY);

public sealed record AsRingDiagnostic(string RingId, string Status, int DuplicatesRemoved, string ClosureKind, decimal RawArea, string Detail);

public sealed record AsResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<AsRingDiagnostic> Diagnostics,
    decimal RawTotal,
    string DisplayTotal,
    string AnnotationText,
    string Provenance,
    string Receipt);

public static class AreaSumEngine
{
    private static string F(decimal v) => v.ToString("0.##########", CultureInfo.InvariantCulture);

    public static AsResult Run(AsRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: revision 명시 필수.");
        var rings = req.Rings ?? Array.Empty<AsRing>();
        if (rings.Count == 0) errors.Add("RING_REQUIRED: 링 1건 이상(점 순서 입력).");
        if (req.LengthScale <= 0) errors.Add("UNIT_UNKNOWN: 길이 환산 k 양수 명시(면적 k²).");
        if (req.AreaMultiplier <= 0) errors.Add("UNIT_UNKNOWN: 면적 배율 양수 명시(길이 환산과 별도).");
        if (req.DisplayDigits < 0 || req.DisplayDigits > 10) errors.Add("DIGITS_INVALID: 표시 자릿수 0~10.");
        if (req.TextHeight <= 0) errors.Add("STYLE_INVALID: 문자 높이 양수(표시만).");
        if (req.Closure == AsClosure.SnapTolerance && req.SnapTolerance <= 0)
            errors.Add("TOLERANCE_INVALID: 스냅 허용오차 양수 명시.");
        if (errors.Count > 0) return Empty(steps, errors);

        var diags = new List<AsRingDiagnostic>();
        decimal rawTotal = 0m;
        bool sessionCancelled = false;

        foreach (var ring in rings)
        {
            var pts = ring.Points ?? Array.Empty<(double, double, double)>();
            if (pts.Any(p => !Finite(p.X) || !Finite(p.Y) || !Finite(p.Z)))
            { diags.Add(new AsRingDiagnostic(ring.RingId, "NONFINITE", 0, "", 0m, "비유한/결손 좌표 — 0 치환 금지(거절).")); errors.Add($"NONFINITE: 링 {ring.RingId} 결손 좌표(0 치환 금지)."); continue; }
            Func<(double X, double Y, double Z), double> normal = req.Plane switch
            {
                CalcPlane.XY => p => p.Z,
                CalcPlane.XZ => p => p.Y,
                _ => p => p.X,
            };
            double n0 = normal(pts[0]);
            if (pts.Any(p => Math.Abs(normal(p) - n0) > 1e-9))
            { diags.Add(new AsRingDiagnostic(ring.RingId, "NON_PLANAR", 0, "", 0m, $"평면 잔차 위반({req.Plane}).")); errors.Add($"NON_PLANAR: 링 {ring.RingId} 평면 잔차 초과."); continue; }
            var ring2 = pts.Select(p => req.Plane switch
            {
                CalcPlane.XY => (p.X, p.Y),
                CalcPlane.XZ => (p.X, p.Z),
                _ => (p.Y, p.Z),
            }).ToList();
            int dup = 0;
            var cleaned = new List<(double x, double y)>();
            foreach (var p in ring2)
            {
                if (cleaned.Count > 0 && CalcEngine.Dist(cleaned[cleaned.Count - 1], p) < 1e-12) { dup++; continue; }
                cleaned.Add(p);
            }
            if (cleaned.Count > 1 && CalcEngine.Dist(cleaned[0], cleaned[cleaned.Count - 1]) < 1e-12)
            { cleaned.RemoveAt(cleaned.Count - 1); dup++; }
            if (cleaned.Distinct().Count() < 3)
            { diags.Add(new AsRingDiagnostic(ring.RingId, "DEGENERATE", dup, "", 0m, "고유점 3개 미만(퇴화 거절).")); errors.Add($"DEGENERATE: 링 {ring.RingId} 고유점 부족."); continue; }

            string closureKind;
            double endDist = CalcEngine.Dist(cleaned[0], cleaned[cleaned.Count - 1]);
            bool closed = endDist < 1e-9;
            if (closed) closureKind = "ALREADY_CLOSED";
            else if (req.Closure == AsClosure.EnterClose && ring.EnterClosed) { closureKind = "ENTER"; cleaned.Add(cleaned[0]); }
            else if (req.Closure == AsClosure.SnapTolerance && endDist <= req.SnapTolerance) { closureKind = "SNAP"; cleaned.Add(cleaned[0]); }
            else
            {
                if (req.Closure == AsClosure.RejectOpen)
                { diags.Add(new AsRingDiagnostic(ring.RingId, "OPEN_REJECTED", dup, "NONE", 0m, "미폐합 링 — RejectOpen 거절.")); errors.Add($"NOT_CLOSED: 링 {ring.RingId}(RejectOpen 모드)."); continue; }
                if (req.CancelPolicy == AsCancelPolicy.CancelSession)
                { sessionCancelled = true; diags.Add(new AsRingDiagnostic(ring.RingId, "OPEN", dup, "NONE", 0m, "미완성 링 — 세션 취소 정책.")); break; }
                diags.Add(new AsRingDiagnostic(ring.RingId, "EXCLUDED_OPEN", dup, "NONE", 0m, "미완성 링 제외(세션 유지·취소 분리)."));
                continue;
            }
            if (CalcEngine.SelfIntersects(cleaned))
            { diags.Add(new AsRingDiagnostic(ring.RingId, "SELF_INTERSECT", dup, closureKind, 0m, "자기교차 거절(임의 수리 금지).")); errors.Add($"SELF_INTERSECT: 링 {ring.RingId}."); continue; }
            double ox = cleaned[0].x, oy = cleaned[0].y;
            var translated = cleaned.Select(p => (p.x - ox, p.y - oy)).ToList();
            decimal area = Math.Abs(CalcEngine.Shoelace(translated));
            if (area < 1e-12m)
            { diags.Add(new AsRingDiagnostic(ring.RingId, "DEGENERATE", dup, closureKind, 0m, "퇴화 면적(거절).")); errors.Add($"DEGENERATE: 링 {ring.RingId} 면적 0."); continue; }
            diags.Add(new AsRingDiagnostic(ring.RingId, "OK", dup, closureKind, area, $"평행이동 shoelace·폐합 {closureKind}."));
            rawTotal += area;
        }

        if (sessionCancelled)
        { errors.Add("SESSION_CANCELLED: 미완성 링 — 세션 취소 정책(합산 없음·미완성 제외와 분리)."); return Empty(steps, errors, diags); }
        if (errors.Count > 0) return Empty(steps, errors, diags);
        if (diags.All(d => d.Status != "OK"))
        { errors.Add("RING_REQUIRED: 적격 링 0건."); return Empty(steps, errors, diags); }

        decimal factor = req.LengthScale * req.LengthScale * req.AreaMultiplier;
        string display = Math.Round(rawTotal * factor, req.DisplayDigits, MidpointRounding.AwayFromZero)
            .ToString("0." + new string('0', req.DisplayDigits), CultureInfo.InvariantCulture);
        string ann = req.AnnotationRequested ? $"Σ A={display}" : "";

        steps.Add($"링 {rings.Count}(적격 {diags.Count(d => d.Status == "OK")}) · 원시 합계={F(rawTotal)} · 표시={display}(k²×배율={F(factor)}·합산 후 1회 반올림).");
        steps.Add($"폐합={req.Closure} · 취소정책={req.CancelPolicy} · 평면={req.Plane} · 연속 중복 제거 lineage 기록.");
        steps.Add("곡선 모드 미지원(직선 링 기본·CURVE_MODE_DEFERRED)·annotation 별도 신규 후보·문자 높이 표시만.");

        return new AsResult(steps, errors, diags, rawTotal, display, ann,
            BuildProvenance(req, diags, rawTotal, display, factor), BuildReceipt(req, diags, rawTotal, display, factor));
    }

    private static bool Finite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

    private static string BuildProvenance(AsRequest req, IReadOnlyList<AsRingDiagnostic> diags, decimal rawTotal, string display, decimal factor)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-127 AreaSum PROVENANCE]");
        sb.AppendLine($"revision={req.Revision} plane={req.Plane} closure={req.Closure} snap_tol={req.SnapTolerance.ToString("0.###", CultureInfo.InvariantCulture)} cancel={req.CancelPolicy}");
        sb.AppendLine($"length_scale={F(req.LengthScale)} area_multiplier={F(req.AreaMultiplier)} combined_factor={F(factor)} digits={req.DisplayDigits} text_height={req.TextHeight.ToString("0.###", CultureInfo.InvariantCulture)}");
        foreach (var d in diags)
            sb.AppendLine($"ring {d.RingId}: {d.Status} dup_removed={d.DuplicatesRemoved} closure={d.ClosureKind} raw_area={F(d.RawArea)} {d.Detail}");
        sb.AppendLine($"raw_total={F(rawTotal)} display_total={display}");
        sb.AppendLine("consecutive_dup_only_with_lineage=TRUE");
        sb.AppendLine("translated_shoelace=TRUE");
        sb.AppendLine("length_scale_squared_once=TRUE");
        sb.AppendLine("area_multiplier_separate=TRUE");
        sb.AppendLine("aggregate_before_round=TRUE");
        sb.AppendLine("missing_to_zero=FORBIDDEN");
        sb.AppendLine("curve_mode=CURVE_MODE_DEFERRED (직선 링 기본)");
        sb.AppendLine("annotation_separate_changeset=TRUE");
        sb.AppendLine("text_height_display_only=TRUE");
        return sb.ToString();
    }

    private static AsResult Empty(List<string> steps, List<string> errors, IReadOnlyList<AsRingDiagnostic>? diags = null)
    {
        steps.Add("거절: 게이트 미충족.");
        return new AsResult(steps, errors, diags ?? Array.Empty<AsRingDiagnostic>(), 0m, "", "", "", "result=REFUSED");
    }

    private static string BuildReceipt(AsRequest req, IReadOnlyList<AsRingDiagnostic> diags, decimal rawTotal, string display, decimal factor)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-127 AreaSum RECEIPT]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"rings={req.Rings.Count}");
        sb.AppendLine($"ok={diags.Count(d => d.Status == "OK")}");
        sb.AppendLine($"excluded_open={diags.Count(d => d.Status == "EXCLUDED_OPEN")}");
        sb.AppendLine($"closure_mode={req.Closure}");
        sb.AppendLine($"cancel_policy={req.CancelPolicy}");
        sb.AppendLine($"raw_total={F(rawTotal)}");
        sb.AppendLine($"display_total={display}");
        sb.AppendLine($"length_scale={F(req.LengthScale)} (k² 적용)");
        sb.AppendLine($"area_multiplier={F(req.AreaMultiplier)} (별도)");
        sb.AppendLine($"display_digits={req.DisplayDigits}");
        sb.AppendLine("aggregate_before_round=TRUE");
        sb.AppendLine("enter_vs_snap_distinguished=TRUE");
        sb.AppendLine("missing_to_zero=FORBIDDEN");
        sb.AppendLine("curve_mode=CURVE_MODE_DEFERRED");
        sb.AppendLine($"annotation_requested={req.AnnotationRequested}");
        sb.AppendLine("ring_result_and_new_annotation_only=TRUE");
        sb.AppendLine("source_objects_immutable=TRUE");
        return sb.ToString();
    }
}