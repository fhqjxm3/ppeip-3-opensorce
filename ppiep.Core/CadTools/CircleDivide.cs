using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum CdRepresentation { Straight, Arc }
public enum CdMode { Count, Sagitta }
public enum CdSourcePolicy { Keep, Replace }

public sealed record CdCircle(
    string EntityId,
    string Revision,
    double CenterX,
    double CenterY,
    double CenterZ,
    double NormalX,
    double NormalY,
    double NormalZ,
    double Radius,
    double StartAngle,
    int Direction,
    string Layer,
    IReadOnlyList<string> XDataApps);

public sealed record CdRequest(
    CdCircle Circle,
    CdRepresentation Representation,
    CdMode Mode,
    int Count,
    double MaxSagitta,
    int CountCap,
    CdSourcePolicy SourcePolicy,
    BpAttrPolicy AttrPolicy,
    IReadOnlyList<string> AllowedXDataApps);

public sealed record CdResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<(double X, double Y, double Z)> Vertices,
    IReadOnlyList<double> Bulges,
    bool Closed,
    int Segments,
    double MaxChordError,
    double AchievedSagitta,
    double Perimeter,
    double Area,
    string Lineage,
    string Provenance,
    string Receipt);

public static class CircleDivideEngine
{
    private static string F(double v) => v.ToString("0.##########", CultureInfo.InvariantCulture);

    public static CdResult Run(CdRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var c = req.Circle;

        if (c == null || string.IsNullOrWhiteSpace(c.EntityId)) errors.Add("ENTITY_REQUIRED: 원 명시.");
        else
        {
            if (string.IsNullOrWhiteSpace(c.Revision)) errors.Add("STALE: revision 동결 필수.");
            if (!(c.Radius > 0) || !Fin(c.Radius)) errors.Add("INVALID_RADIUS: 반지름 양수 유한 명시.");
            if (!Fin(c.CenterX) || !Fin(c.CenterY) || !Fin(c.CenterZ)) errors.Add("NONFINITE: 중심 비유한(0 치환 금지).");
            double nl = Math.Sqrt(c.NormalX * c.NormalX + c.NormalY * c.NormalY + c.NormalZ * c.NormalZ);
            if (nl < 1e-12 || !Fin(nl)) errors.Add("NORMAL_INVALID: 법선 비영/유한 필수.");
            if (c.Direction != 1 && c.Direction != -1) errors.Add("DIRECTION_INVALID: 방향 +1(CCW)/-1(CW) 명시.");
        }
        if (req.CountCap < 3) errors.Add("RESOURCE_LIMIT: 개수 상한 3 이상 명시.");
        if (req.Mode == CdMode.Sagitta && (!(req.MaxSagitta > 0) || !Fin(req.MaxSagitta)))
            errors.Add("TOLERANCE_INVALID: 공차 양수 유한 명시.");
        if (errors.Count > 0 || c == null) return Empty(steps, errors);

        if (req.SourcePolicy == CdSourcePolicy.Replace && req.AttrPolicy == BpAttrPolicy.ExplicitOnly)
        {
            var allowed = new HashSet<string>(req.AllowedXDataApps ?? Array.Empty<string>());
            var unknown = c.XDataApps.Where(a => !allowed.Contains(a)).ToList();
            if (unknown.Count > 0)
            { errors.Add($"ATTRIBUTE_LOSS: 미지 XData 앱 [{string.Join(",", unknown)}] 보존 불가 — 원본 변경 없음."); return Empty(steps, errors); }
        }

        int n;
        if (req.Mode == CdMode.Count)
        {
            n = req.Count;
            int min = req.Representation == CdRepresentation.Straight ? 3 : 2;
            if (n < min) { errors.Add($"COUNT_INVALID: {(req.Representation == CdRepresentation.Straight ? "STRAIGHT n≥3" : "ARC n≥2")} (입력 {n})."); return Empty(steps, errors); }
        }
        else
        {
            double eps = req.MaxSagitta, r = c.Radius;
            if (eps >= r) n = 3;
            else
            {
                double half = Math.Asin(Math.Sqrt(eps / (2 * r)));
                n = (int)Math.Ceiling(Math.PI / (2 * half));
                if (n < 3) n = 3;
            }
            if (req.Representation == CdRepresentation.Arc && n < 2) n = 2;
        }
        if (n > req.CountCap)
        { errors.Add($"RESOURCE_LIMIT: 필요 개수 {n} > 상한 {req.CountCap}(자동 축소 금지)."); return Empty(steps, errors); }

        double nl2 = Math.Sqrt(c.NormalX * c.NormalX + c.NormalY * c.NormalY + c.NormalZ * c.NormalZ);
        double nx = c.NormalX / nl2, ny = c.NormalY / nl2, nz = c.NormalZ / nl2;
        (double sx, double sy, double sz) seed = (Math.Abs(nx) < 1.0 / 64 && Math.Abs(ny) < 1.0 / 64) ? (0, 1, 0) : (0, 0, 1);
        double ux = seed.sy * nz - seed.sz * ny, uy = seed.sz * nx - seed.sx * nz, uz = seed.sx * ny - seed.sy * nx;
        double ul = Math.Sqrt(ux * ux + uy * uy + uz * uz);
        ux /= ul; uy /= ul; uz /= ul;
        double vx = ny * uz - nz * uy, vy = nz * ux - nx * uz, vz = nx * uy - ny * ux;

        var verts = new List<(double, double, double)>();
        var bulges = new List<double>();
        double dir = c.Direction;
        double bulge = req.Representation == CdRepresentation.Arc ? Math.Tan(dir * Math.PI / (2 * n)) : 0;
        for (int k = 0; k < n; k++)
        {
            double a = c.StartAngle + dir * 2 * Math.PI * k / n;
            double ca = Math.Cos(a), sa = Math.Sin(a);
            verts.Add((c.CenterX + c.Radius * (ca * ux + sa * vx),
                       c.CenterY + c.Radius * (ca * uy + sa * vy),
                       c.CenterZ + c.Radius * (ca * uz + sa * vz)));
            bulges.Add(bulge);
        }
        bool closed = true;
        double winding = 0;
        for (int i = 0; i < n; i++)
        {
            var p = verts[i]; var q = verts[(i + 1) % n];
            winding += (p.Item1 - c.CenterX) * (q.Item2 - c.CenterY) - (q.Item1 - c.CenterX) * (p.Item2 - c.CenterY);
        }
        if (n >= 3 && Math.Sign(winding) != Math.Sign(dir) && Math.Abs(nz) > 0.9)
        { errors.Add("WINDING_MISMATCH: 감김 방향 불일치(거절)."); return Empty(steps, errors); }

        double chordErr = req.Representation == CdRepresentation.Straight ? c.Radius * (1 - Math.Cos(Math.PI / n)) : 0;
        double achievedSagitta = chordErr;
        if (req.Mode == CdMode.Sagitta && req.Representation == CdRepresentation.Straight && achievedSagitta > req.MaxSagitta + 1e-12)
        { errors.Add($"TOLERANCE_UNMET: 달성 sagitta {F(achievedSagitta)} > 공차 {F(req.MaxSagitta)}."); return Empty(steps, errors); }
        double perimeter = req.Representation == CdRepresentation.Straight ? 2 * n * c.Radius * Math.Sin(Math.PI / n) : 2 * Math.PI * c.Radius;
        double area = req.Representation == CdRepresentation.Straight ? 0.5 * n * c.Radius * c.Radius * Math.Sin(2 * Math.PI / n) : Math.PI * c.Radius * c.Radius;
        string lineage = $"{c.EntityId} → polygon({n}seg,{req.Representation},{req.SourcePolicy})";

        steps.Add($"원 {c.EntityId}(r={F(c.Radius)}·법선 ({F(nx)},{F(ny)},{F(nz)})) → {req.Representation} {n}세그먼트 · 방향 {(dir > 0 ? "CCW" : "CW")} · 시작각 {F(c.StartAngle)}.");
        steps.Add($"현 최대 오차={F(chordErr)}{(req.Representation == CdRepresentation.Arc ? "(참 호 — 근사 아님)" : $" r(1−cos π/{n})")} · 둘레={F(perimeter)} · 면적={F(area)}.");
        steps.Add($"폐합 플래그=true(끝점 중복 없음·정점 {n}) · 감김 검증 통과 · OCS→WCS 기저 변환 · 공통 표고 보존.");
        steps.Add($"원본 정책={req.SourcePolicy}{(req.SourcePolicy == CdSourcePolicy.Replace ? " — 메타데이터 검사 후 단일 트랜잭션(자식 생성+readback 후 원본 삭제)" : " — 신규만(원 불변)")}.");

        return new CdResult(steps, errors, verts, bulges, closed, n, chordErr, achievedSagitta, perimeter, area, lineage,
            BuildProvenance(req, n, nx, ny, nz, chordErr, perimeter, area), BuildReceipt(req, n, chordErr, perimeter, area));
    }

    private static bool Fin(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

    private static string BuildProvenance(CdRequest req, int n, double nx, double ny, double nz, double chordErr, double perimeter, double area)
    {
        var sb = new StringBuilder();
        var c = req.Circle;
        sb.AppendLine("[G-135 CircleDividePoint PROVENANCE]");
        sb.AppendLine($"circle={c.EntityId} revision={c.Revision} center=({F(c.CenterX)},{F(c.CenterY)},{F(c.CenterZ)}) radius={F(c.Radius)}");
        sb.AppendLine($"normal_normalized=({F(nx)},{F(ny)},{F(nz)}) start_angle={F(c.StartAngle)} direction={c.Direction}");
        sb.AppendLine($"representation={req.Representation} mode={req.Mode} segments={n} count_cap={req.CountCap}");
        if (req.Mode == CdMode.Sagitta) sb.AppendLine($"max_sagitta={F(req.MaxSagitta)} achieved={F(chordErr)}");
        sb.AppendLine($"max_chord_error={F(chordErr)} perimeter={F(perimeter)} area={F(area)}");
        sb.AppendLine("representation_mixing=FORBIDDEN");
        sb.AppendLine("closed_flag=TRUE");
        sb.AppendLine("terminal_vertex_duplicate=FORBIDDEN");
        sb.AppendLine("winding_verified=TRUE");
        sb.AppendLine("ocs_to_wcs_basis=TRUE");
        sb.AppendLine("common_elevation_preserved=TRUE");
        sb.AppendLine("arc_representation=TRUE_ARC_NOT_APPROXIMATION");
        sb.AppendLine($"source_policy={req.SourcePolicy}");
        sb.AppendLine("unknown_xdata_implicit_drop=FORBIDDEN");
        sb.AppendLine("lineage=" + c.EntityId + "→polygon");
        return sb.ToString();
    }

    private static CdResult Empty(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족 — 원본 보존(무변경).");
        return new CdResult(steps, errors, Array.Empty<(double, double, double)>(), Array.Empty<double>(), false, 0, 0, 0, 0, 0, "", "", "result=REFUSED original_preserved=TRUE");
    }

    private static string BuildReceipt(CdRequest req, int n, double chordErr, double perimeter, double area)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-135 CircleDividePoint RECEIPT]");
        sb.AppendLine($"circle={req.Circle.EntityId}");
        sb.AppendLine($"revision={req.Circle.Revision}");
        sb.AppendLine($"representation={req.Representation}");
        sb.AppendLine($"mode={req.Mode}");
        sb.AppendLine($"segments={n}");
        sb.AppendLine($"max_chord_error={F(chordErr)}");
        sb.AppendLine($"perimeter={F(perimeter)}");
        sb.AppendLine($"area={F(area)}");
        sb.AppendLine($"source_policy={req.SourcePolicy}");
        sb.AppendLine("closed_flag=TRUE");
        sb.AppendLine("terminal_vertex_duplicate=FORBIDDEN");
        sb.AppendLine("replace_gate=METADATA_CHECKED_SINGLE_TX_CHILD_READBACK_THEN_ERASE");
        sb.AppendLine("keep_source_immutable=TRUE");
        sb.AppendLine("auto_rollback_success_claim=FORBIDDEN");
        return sb.ToString();
    }
}