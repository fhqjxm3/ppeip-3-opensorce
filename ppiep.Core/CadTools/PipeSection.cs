using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum PsMode { DiameterEndpoints, TemplatePlacement }
public enum PsDimSource { FromEndpoints, FromCatalog, FromTemplate }

public sealed record PsRequest(
    string Revision,
    CalcPlane Plane,
    (double X, double Y, double Z) P1,
    (double X, double Y, double Z) P2,
    PsMode Mode,
    bool DiameterDeclared,
    PsDimSource DimSource,
    (double X, double Y, double Z)? TemplateCenter,
    decimal? TemplateOD,
    decimal? CatalogOD,
    decimal? CatalogID,
    decimal? CatalogWall,
    bool CatalogUnitConfirmed,
    decimal CatalogTolerance,
    decimal UnitFactor,
    int DisplayDigits);

public sealed record PsResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    (double X, double Y, double Z) Center,
    decimal OuterDiameter,
    decimal? InnerDiameter,
    string OuterDisplay,
    string InnerDisplay,
    string CenterDisplay,
    bool InnerOmitted,
    string Provenance,
    string Receipt);

public static class PipeSectionEngine
{
    private static string FD(decimal v) => v.ToString("0.##########", CultureInfo.InvariantCulture);

    public static PsResult Run(PsRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: revision 명시 필수.");
        if (req.UnitFactor <= 0) errors.Add("UNIT_UNKNOWN: 단위 factor 양수 명시(물리 환산).");
        if (req.DisplayDigits < 0 || req.DisplayDigits > 10) errors.Add("DIGITS_INVALID: 표시 자릿수 0~10.");
        if (req.CatalogTolerance < 0) errors.Add("POLICY_INVALID: 카탈로그 정합 공차 0 이상 명시.");
        if (!Fin(req.P1.X) || !Fin(req.P1.Y) || !Fin(req.P1.Z) || !Fin(req.P2.X) || !Fin(req.P2.Y) || !Fin(req.P2.Z))
            errors.Add("NONFINITE: 비유한 좌표(0 치환 금지).");
        if (req.TemplateCenter is { } tc && (!Fin(tc.X) || !Fin(tc.Y) || !Fin(tc.Z)))
            errors.Add("NONFINITE: 비유한 템플릿 중심 좌표(0 치환 금지).");
        if (errors.Count > 0) return Empty(steps, errors);

        (double X, double Y, double Z) center;
        decimal od;
        double endpointDist = Dist(req.P1, req.P2, req.Plane);

        if (req.Mode == PsMode.DiameterEndpoints)
        {
            if (endpointDist < 1e-12)
            { errors.Add("DEGENERATE: 시작점/끝점 일치 — 단면 정의 불가(거절)."); return Empty(steps, errors); }
            center = ((req.P1.X + req.P2.X) / 2, (req.P1.Y + req.P2.Y) / 2, (req.P1.Z + req.P2.Z) / 2);
            if (req.DimSource == PsDimSource.FromEndpoints)
            {
                if (!req.DiameterDeclared)
                { errors.Add("UNSET_MODE: 거리를 직경으로 사용하려면 명시 선언 필수(자동 해석 금지)."); return Empty(steps, errors); }
                od = (decimal)endpointDist * req.UnitFactor;
            }
            else if (req.DimSource == PsDimSource.FromCatalog) od = CatalogOd(req, errors);
            else { errors.Add("UNSET_MODE: Template 치수원은 TemplatePlacement 모드 전용."); return Empty(steps, errors); }
        }
        else
        {
            if (req.TemplateCenter == null)
            { errors.Add("UNKNOWN_DIMENSIONS: 템플릿 중심 명시 필수."); return Empty(steps, errors); }
            center = req.TemplateCenter.Value;
            if (req.DimSource == PsDimSource.FromTemplate)
            {
                if (req.TemplateOD == null || req.TemplateOD <= 0)
                { errors.Add("UNKNOWN_DIMENSIONS: 템플릿 OD 양수 명시(0/결측 무효)."); return Empty(steps, errors); }
                od = req.TemplateOD.Value * req.UnitFactor;
            }
            else if (req.DimSource == PsDimSource.FromCatalog) od = CatalogOd(req, errors);
            else { errors.Add("UNSET_MODE: Endpoints 치수원은 DiameterEndpoints 모드 전용."); return Empty(steps, errors); }
        }
        if (errors.Count > 0) return Empty(steps, errors);
        if (od <= 0)
        { errors.Add("UNKNOWN_DIMENSIONS: 외경 0/음수 무효(결측과 0 분리)."); return Empty(steps, errors); }

        if (req.CatalogOD != null && req.CatalogID != null && req.CatalogWall != null)
        {
            if (!req.CatalogUnitConfirmed)
            { errors.Add("UNKNOWN_DIMENSIONS: 카탈로그 단위 미확인 — 정합 검사/계산 사용 금지."); return Empty(steps, errors); }
            decimal diff = Math.Abs(req.CatalogOD.Value - req.CatalogID.Value - 2 * req.CatalogWall.Value);
            if (diff > req.CatalogTolerance)
            { errors.Add($"INCONSISTENT_CATALOG: |OD−ID−2Wall|={FD(diff)} > 공차 {FD(req.CatalogTolerance)}(거절)."); return Empty(steps, errors); }
        }

        decimal? inner = null;
        bool innerOmitted = false;
        if (req.CatalogID != null)
        {
            if (!req.CatalogUnitConfirmed)
            { errors.Add("UNKNOWN_DIMENSIONS: 카탈로그 ID 단위 미확인 — 사용 금지."); return Empty(steps, errors); }
            decimal scaledId = req.CatalogID.Value * req.UnitFactor;
            if (scaledId <= 0 || scaledId >= od)
            { errors.Add($"UNKNOWN_DIMENSIONS: ID {FD(scaledId)} 무효(0<ID<OD={FD(od)} 필수·0은 결측 아님)."); return Empty(steps, errors); }
            inner = scaledId;
        }
        else if (req.CatalogWall != null)
        {
            if (!req.CatalogUnitConfirmed)
            { errors.Add("UNKNOWN_DIMENSIONS: 카탈로그 wall 단위 미확인 — 사용 금지."); return Empty(steps, errors); }
            decimal scaledWall = req.CatalogWall.Value * req.UnitFactor;
            if (scaledWall <= 0 || 2 * scaledWall >= od)
            { errors.Add($"UNKNOWN_DIMENSIONS: wall {FD(scaledWall)} 무효(0<wall<OD/2 필수)."); return Empty(steps, errors); }
            inner = od - 2 * scaledWall;
        }
        else innerOmitted = true;

        string fmt = "0." + new string('0', req.DisplayDigits);
        string outerDisp = Math.Round(od, req.DisplayDigits, MidpointRounding.AwayFromZero).ToString(fmt, CultureInfo.InvariantCulture);
        string innerDisp = inner != null ? Math.Round(inner.Value, req.DisplayDigits, MidpointRounding.AwayFromZero).ToString(fmt, CultureInfo.InvariantCulture) : "";
        (double a, double b) = req.Plane switch
        {
            CalcPlane.XY => (center.X, center.Y),
            CalcPlane.XZ => (center.X, center.Z),
            _ => (center.Y, center.Z),
        };
        string centerDisp = $"({Math.Round(a, req.DisplayDigits, MidpointRounding.AwayFromZero).ToString(fmt, CultureInfo.InvariantCulture)}, {Math.Round(b, req.DisplayDigits, MidpointRounding.AwayFromZero).ToString(fmt, CultureInfo.InvariantCulture)})";

        steps.Add($"단면: 모드 {req.Mode} · 치수원 {req.DimSource} · 평면 {req.Plane} · 중심 {centerDisp}.");
        steps.Add($"외경 OD={FD(od)}(표시 {outerDisp}) · 내경 {(inner != null ? $"ID={FD(inner.Value)}(표시 {innerDisp})" : "생략(INNER_UNKNOWN — 선폭 추론 금지)")}.");
        steps.Add($"물리 치수 원시 보존·표시 1회 반올림·단위 factor={FD(req.UnitFactor)} · 카탈로그 단위 확인={req.CatalogUnitConfirmed}.");
        steps.Add("신규 2D 결과만(중심 마크+외경원+내경원 조건부)·원본 보존·출력/커밋 상태 분리.");

        return new PsResult(steps, errors, center, od, inner, outerDisp, innerDisp, centerDisp, innerOmitted,
            BuildProvenance(req, center, od, inner, endpointDist), BuildReceipt(req, od, inner, innerOmitted));
    }

    private static decimal CatalogOd(PsRequest req, List<string> errors)
    {
        if (req.CatalogOD == null)
        { errors.Add("UNKNOWN_DIMENSIONS: 카탈로그 OD 결측(치수원 Catalog 명시 시 필수)."); return 0; }
        if (!req.CatalogUnitConfirmed)
        { errors.Add("UNKNOWN_DIMENSIONS: 카탈로그 단위 미확인 치수는 계산에 사용 금지."); return 0; }
        if (req.CatalogOD <= 0)
        { errors.Add("UNKNOWN_DIMENSIONS: 카탈로그 OD 0/음수 무효(0은 결측과 분리)."); return 0; }
        return req.CatalogOD.Value * req.UnitFactor;
    }

    private static bool Fin(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
    private static double Dist((double X, double Y, double Z) a, (double X, double Y, double Z) b, CalcPlane plane)
    {
        (double d1, double d2) = plane switch
        {
            CalcPlane.XY => (a.X - b.X, a.Y - b.Y),
            CalcPlane.XZ => (a.X - b.X, a.Z - b.Z),
            _ => (a.Y - b.Y, a.Z - b.Z),
        };
        return Math.Sqrt(d1 * d1 + d2 * d2);
    }

    private static string BuildProvenance(PsRequest req, (double X, double Y, double Z) center, decimal od, decimal? inner, double endpointDist)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-136 Pipe단면생성 PROVENANCE]");
        sb.AppendLine($"revision={req.Revision} plane={req.Plane} mode={req.Mode} dim_source={req.DimSource}");
        sb.AppendLine($"p1=({req.P1.X.ToString("0.###", CultureInfo.InvariantCulture)},{req.P1.Y.ToString("0.###", CultureInfo.InvariantCulture)},{req.P1.Z.ToString("0.###", CultureInfo.InvariantCulture)}) p2=({req.P2.X.ToString("0.###", CultureInfo.InvariantCulture)},{req.P2.Y.ToString("0.###", CultureInfo.InvariantCulture)},{req.P2.Z.ToString("0.###", CultureInfo.InvariantCulture)}) endpoint_dist={endpointDist.ToString("0.##########", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"diameter_declared={req.DiameterDeclared} center=({center.X.ToString("0.##########", CultureInfo.InvariantCulture)},{center.Y.ToString("0.##########", CultureInfo.InvariantCulture)},{center.Z.ToString("0.##########", CultureInfo.InvariantCulture)})");
        sb.AppendLine($"catalog_od={(req.CatalogOD?.ToString() ?? "MISSING")} catalog_id={(req.CatalogID?.ToString() ?? "MISSING")} catalog_wall={(req.CatalogWall?.ToString() ?? "MISSING")} unit_confirmed={req.CatalogUnitConfirmed}");
        sb.AppendLine($"outer_diameter_physical={FD(od)} inner_diameter_physical={(inner != null ? FD(inner.Value) : "OMITTED")}");
        sb.AppendLine($"unit_factor={FD(req.UnitFactor)} display_digits={req.DisplayDigits}");
        sb.AppendLine("distance_as_diameter=DECLARED_ONLY");
        sb.AppendLine("dimension_inference_from_linewidth=FORBIDDEN");
        sb.AppendLine("unit_unconfirmed_dimension_use=FORBIDDEN");
        sb.AppendLine("zero_vs_missing=SEPARATED");
        sb.AppendLine("physical_vs_display=SEPARATED");
        sb.AppendLine("display_round_once=TRUE");
        sb.AppendLine("source_preserved=TRUE");
        sb.AppendLine("new_2d_result_only=TRUE");
        return sb.ToString();
    }

    private static PsResult Empty(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족 — 원본 보존(무변경).");
        return new PsResult(steps, errors, (0, 0, 0), 0m, null, "", "", "", false, "", "result=REFUSED source_preserved=TRUE");
    }

    private static string BuildReceipt(PsRequest req, decimal od, decimal? inner, bool innerOmitted)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-136 Pipe단면생성 RECEIPT]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"mode={req.Mode}");
        sb.AppendLine($"dim_source={req.DimSource}");
        sb.AppendLine($"plane={req.Plane}");
        sb.AppendLine($"outer_diameter={FD(od)}");
        sb.AppendLine($"inner_diameter={(inner != null ? FD(inner.Value) : "OMITTED")}");
        sb.AppendLine($"inner_omitted={innerOmitted}");
        sb.AppendLine($"catalog_unit_confirmed={req.CatalogUnitConfirmed}");
        sb.AppendLine($"unit_factor={FD(req.UnitFactor)}");
        sb.AppendLine("output_commit_status_separate=TRUE");
        sb.AppendLine("source_preserved=TRUE");
        sb.AppendLine("new_entities_only=TRUE");
        sb.AppendLine("INNER_UNKNOWN=내경 생략(유효 ID/wall 부재)");
        return sb.ToString();
    }
}