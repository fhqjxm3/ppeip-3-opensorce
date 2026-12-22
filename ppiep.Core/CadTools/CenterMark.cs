using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum CmLengthMode { Absolute, RadiusRatio }

public sealed record CmRequest(
    CdCircle Circle,
    string EntityType,
    CmLengthMode LengthMode,
    double LengthValue);

public sealed record CmLine((double X, double Y, double Z) A, (double X, double Y, double Z) B);

public sealed record CmResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<CmLine> Marks,
    double MarkLength,
    string SourceBinding,
    string Provenance,
    string Receipt);

public static class CenterMarkEngine
{
    private static string F(double v) => v.ToString("0.##########", CultureInfo.InvariantCulture);

    public static CmResult Run(CmRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var c = req.Circle;

        if (!string.Equals(req.EntityType, "CIRCLE", StringComparison.OrdinalIgnoreCase))
        { errors.Add($"UNSUPPORTED_ENTITY: {req.EntityType} — CIRCLE 전용(타원/공간 중심선 자동 확장 금지)."); return Empty(steps, errors); }
        if (c == null || string.IsNullOrWhiteSpace(c.EntityId)) errors.Add("ENTITY_REQUIRED: 원 명시.");
        else
        {
            if (string.IsNullOrWhiteSpace(c.Revision)) errors.Add("STALE: revision 동결 필수.");
            if (!(c.Radius > 0) || !Fin(c.Radius)) errors.Add("DEGENERATE: 반지름 양수 유한 필수.");
            if (!Fin(c.CenterX) || !Fin(c.CenterY) || !Fin(c.CenterZ)) errors.Add("NONFINITE: 중심 비유한(0 치환 금지).");
            double nl = Math.Sqrt(c.NormalX * c.NormalX + c.NormalY * c.NormalY + c.NormalZ * c.NormalZ);
            if (nl < 1e-12 || !Fin(nl)) errors.Add("UNKNOWN_FRAME: 법선 비영/유한 필수(평면 기저 정의 불가).");
        }
        if (!(req.LengthValue > 0) || !Fin(req.LengthValue))
            errors.Add("LENGTH_INVALID: 마크 길이/배율 양수 명시(기본값 없음).");
        if (errors.Count > 0 || c == null) return Empty(steps, errors);

        double markLen = req.LengthMode == CmLengthMode.Absolute ? req.LengthValue : req.LengthValue * c.Radius;
        if (markLen <= 0 || !Fin(markLen))
        { errors.Add("LENGTH_INVALID: 산출 마크 길이 양수 유한 필수."); return Empty(steps, errors); }

        double nl2 = Math.Sqrt(c.NormalX * c.NormalX + c.NormalY * c.NormalY + c.NormalZ * c.NormalZ);
        double nx = c.NormalX / nl2, ny = c.NormalY / nl2, nz = c.NormalZ / nl2;
        (double sx, double sy, double sz) seed = (Math.Abs(nx) < 1.0 / 64 && Math.Abs(ny) < 1.0 / 64) ? (0, 1, 0) : (0, 0, 1);
        double ux = seed.sy * nz - seed.sz * ny, uy = seed.sz * nx - seed.sx * nz, uz = seed.sx * ny - seed.sy * nx;
        double ul = Math.Sqrt(ux * ux + uy * uy + uz * uz);
        ux /= ul; uy /= ul; uz /= ul;
        double vx = ny * uz - nz * uy, vy = nz * ux - nx * uz, vz = nx * uy - ny * ux;

        double h = markLen / 2;
        var marks = new List<CmLine>
        {
            new((c.CenterX - ux * h, c.CenterY - uy * h, c.CenterZ - uz * h),
                (c.CenterX + ux * h, c.CenterY + uy * h, c.CenterZ + uz * h)),
            new((c.CenterX - vx * h, c.CenterY - vy * h, c.CenterZ - vz * h),
                (c.CenterX + vx * h, c.CenterY + vy * h, c.CenterZ + vz * h)),
        };
        string binding = $"{c.EntityId}@{c.Revision}";

        steps.Add($"원 {c.EntityId}(r={F(c.Radius)}) 평면 기저 u=({F(ux)},{F(uy)},{F(uz)}) v=({F(vx)},{F(vy)},{F(vz)}).");
        steps.Add($"십자 마크 2선 · 길이={F(markLen)}({req.LengthMode} {(req.LengthMode == CmLengthMode.RadiusRatio ? $"배율 {F(req.LengthValue)}×r" : "절대")}) · 중심 대칭·평면 내.");
        steps.Add($"source binding={binding} · 노선 중심선 아님 · 원 불변 · 신규 마크만 · 출력/커밋 상태 분리.");

        return new CmResult(steps, errors, marks, markLen, binding,
            BuildProvenance(req, markLen, ux, uy, uz, vx, vy, vz), BuildReceipt(req, markLen, binding));
    }

    private static bool Fin(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

    private static string BuildProvenance(CmRequest req, double markLen, double ux, double uy, double uz, double vx, double vy, double vz)
    {
        var sb = new StringBuilder();
        var c = req.Circle;
        sb.AppendLine("[G-137 Pipe센터 PROVENANCE]");
        sb.AppendLine($"circle={c.EntityId} revision={c.Revision} center=({F(c.CenterX)},{F(c.CenterY)},{F(c.CenterZ)}) radius={F(c.Radius)}");
        sb.AppendLine($"normal=({F(c.NormalX)},{F(c.NormalY)},{F(c.NormalZ)}) basis_u=({F(ux)},{F(uy)},{F(uz)}) basis_v=({F(vx)},{F(vy)},{F(vz)})");
        sb.AppendLine($"length_mode={req.LengthMode} length_value={F(req.LengthValue)} mark_length={F(markLen)}");
        sb.AppendLine("entity_type=CIRCLE_ONLY");
        sb.AppendLine("ellipse_spatial_extension=FORBIDDEN");
        sb.AppendLine("route_centerline=FORBIDDEN (원 평면 중심 마크만)");
        sb.AppendLine("arbitrary_axis_algorithm=1/64_THRESHOLD");
        sb.AppendLine("mark_in_circle_plane=TRUE");
        sb.AppendLine("source_binding=" + c.EntityId + "@" + c.Revision);
        sb.AppendLine("circle_immutable=TRUE");
        sb.AppendLine("new_marks_only=TRUE");
        return sb.ToString();
    }

    private static CmResult Empty(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족 — 원 불변(무변경).");
        return new CmResult(steps, errors, Array.Empty<CmLine>(), 0, "", "", "result=REFUSED circle_immutable=TRUE");
    }

    private static string BuildReceipt(CmRequest req, double markLen, string binding)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-137 Pipe센터 RECEIPT]");
        sb.AppendLine($"circle={req.Circle.EntityId}");
        sb.AppendLine($"revision={req.Circle.Revision}");
        sb.AppendLine($"marks=2");
        sb.AppendLine($"mark_length={F(markLen)}");
        sb.AppendLine($"length_mode={req.LengthMode}");
        sb.AppendLine($"source_binding={binding}");
        sb.AppendLine("output_commit_status_separate=TRUE");
        sb.AppendLine("circle_immutable=TRUE");
        sb.AppendLine("new_marks_only=TRUE");
        sb.AppendLine("route_centerline=FORBIDDEN");
        return sb.ToString();
    }
}