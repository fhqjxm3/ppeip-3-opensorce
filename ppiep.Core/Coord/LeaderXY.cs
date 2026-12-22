using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum LeaderAnchorRole { Arrow, Landing, Explicit }
public enum LeaderOutputFrame { Wcs, Ucs, ProjectedCrs }
public enum LeaderZPolicy { Omit, Include, Separate }
public enum LeaderRoundingMode { NearestAway, Floor, Ceiling }
public enum LeaderAssociativity { Snapshot, ExplicitRefresh, Link }

public sealed record LeaderPoint(double X, double Y, double Z);
public sealed record LeaderUcsSnapshot(double Ox, double Oy, double Oz,
    double M00, double M01, double M02, double M10, double M11, double M12, double M20, double M21, double M22);

public sealed record LeaderRequest(
    string DrawingRevision,
    LeaderPoint Arrow,
    LeaderPoint Landing,
    LeaderAnchorRole AnchorRole,
    LeaderPoint? ExplicitAnchor,
    LeaderOutputFrame Frame,
    LeaderUcsSnapshot? Ucs,
    string AxisOrder,
    string Units,
    string? DrawingCrs,
    string? TargetCrs,
    LeaderZPolicy ZPolicy,
    int Decimals,
    LeaderRoundingMode Rounding,
    string DecimalSeparator,
    string Prefix,
    string Suffix,
    double LabelOffsetX,
    double LabelOffsetY,
    double TextHeight,
    LeaderAssociativity Associativity);

public sealed record LeaderGeometry(LeaderPoint Arrow, LeaderPoint Landing, LeaderPoint LabelPosition);

public sealed record LeaderResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    LeaderPoint? AnchorRaw,
    LeaderPoint? AnchorFrame,
    string Label,
    string? SeparateZLabel,
    LeaderGeometry? Geometry,
    string Provenance,
    string Receipt);

public static class LeaderXYEngine
{
    private static string F(double d) => d.ToString("R", CultureInfo.InvariantCulture);

    public static LeaderResult Run(LeaderRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.DrawingRevision)) errors.Add("REVISION_REQUIRED: 도면 revision 명시 필수.");
        if (req.AnchorRole == LeaderAnchorRole.Explicit && req.ExplicitAnchor == null)
            errors.Add("COORDINATE_MISSING: Explicit anchor 역할은 명시 점 필수.");
        if (req.AxisOrder != "XY" && req.AxisOrder != "YX") errors.Add("AXIS_UNKNOWN: 축 순서 XY/YX 명시 필수(임의 출력 금지).");
        if (req.Decimals < 0 || req.Decimals > 15) errors.Add("ROUNDING_RANGE: decimals 0~15 필수.");
        if (string.IsNullOrEmpty(req.DecimalSeparator)) errors.Add("FORMAT_REQUIRED: 소수 구분자 명시 필수.");
        if (req.TextHeight <= 0) errors.Add("TEXTHEIGHT_REQUIRED: 라벨 문자 높이 양수 명시 필수.");
        if (req.Frame == LeaderOutputFrame.Wcs && req.Ucs == null)
            errors.Add("TRANSFORM_FAILED: WCS 프레임은 UCS 4×4 snapshot 필수(점 변환 p=o+R·p).");
        if (req.Frame == LeaderOutputFrame.ProjectedCrs)
        {
            if (string.IsNullOrWhiteSpace(req.DrawingCrs) || string.IsNullOrWhiteSpace(req.TargetCrs))
                errors.Add("CRS_UNKNOWN: 도면/대상 CRS 명시 필수(임의 EPSG/경위도 추정 금지).");
            else if (!string.Equals(req.DrawingCrs, req.TargetCrs, StringComparison.Ordinal))
                errors.Add("TRANSFORM_FAILED: 상이 CRS 실변환 pipeline/grid 부재 — 자동 투영 금지(ballpark 금지).");
        }
        if (errors.Count > 0) return Empty(steps, errors, "거절: 게이트 미충족.");

        LeaderPoint raw = req.AnchorRole switch
        {
            LeaderAnchorRole.Arrow => req.Arrow,
            LeaderAnchorRole.Landing => req.Landing,
            _ => req.ExplicitAnchor!,
        };
        steps.Add($"anchor 역할={req.AnchorRole} raw=({F(raw.X)},{F(raw.Y)},{F(raw.Z)}) — 원시 보존.");

        LeaderPoint framed;
        string pipeline;
        if (req.Frame == LeaderOutputFrame.Wcs)
        {
            var u = req.Ucs!;
            framed = new LeaderPoint(
                u.Ox + u.M00 * raw.X + u.M01 * raw.Y + u.M02 * raw.Z,
                u.Oy + u.M10 * raw.X + u.M11 * raw.Y + u.M12 * raw.Z,
                u.Oz + u.M20 * raw.X + u.M21 * raw.Y + u.M22 * raw.Z);
            pipeline = "ucs-to-wcs-point-v1";
            steps.Add($"WCS 점 변환 p=o+R·p → ({F(framed.X)},{F(framed.Y)},{F(framed.Z)}) (pipeline {pipeline}).");
        }
        else if (req.Frame == LeaderOutputFrame.Ucs)
        {
            framed = raw;
            pipeline = "ucs-identity-v1";
            steps.Add("UCS 프레임 identity(변환 없음).");
        }
        else
        {
            framed = raw;
            pipeline = "crs-identity-v1";
            steps.Add($"동일 CRS({req.DrawingCrs}) identity — 단위 주석만, 실변환 없음.");
        }

        double c1 = req.AxisOrder == "XY" ? framed.X : framed.Y;
        double c2 = req.AxisOrder == "XY" ? framed.Y : framed.X;
        string n1 = req.AxisOrder.Substring(0, 1), n2 = req.AxisOrder.Substring(1, 1);
        steps.Add($"축 순서 {req.AxisOrder}(재배열은 CRS 변환 아님) · 단위 '{(string.IsNullOrWhiteSpace(req.Units) ? "(단위 미상)" : req.Units)}'.");

        string s1 = FormatDisplay(c1, req), s2 = FormatDisplay(c2, req);
        string unitAnnex = string.IsNullOrWhiteSpace(req.Units) ? " (단위 미상)" : " " + req.Units;
        string label = req.Prefix + n1 + "=" + s1 + ", " + n2 + "=" + s2;
        string? sepZ = null;
        if (req.ZPolicy == LeaderZPolicy.Include) label += ", Z=" + FormatDisplay(framed.Z, req);
        else if (req.ZPolicy == LeaderZPolicy.Separate) sepZ = "Z=" + FormatDisplay(framed.Z, req);
        label += req.Suffix + unitAnnex;
        if (sepZ != null) sepZ += req.Suffix + unitAnnex;
        steps.Add($"라벨 '{label}'" + (sepZ != null ? $" · 별도 Z '{sepZ}'" : "") + $" (반올림 {req.Rounding}/{req.Decimals}자리 — 기하 역쓰기 금지).");

        var geom = new LeaderGeometry(req.Arrow, req.Landing,
            new LeaderPoint(req.Landing.X + req.LabelOffsetX, req.Landing.Y + req.LabelOffsetY, req.Landing.Z));
        steps.Add($"리더 기하: 화살표({F(req.Arrow.X)},{F(req.Arrow.Y)}) → landing({F(req.Landing.X)},{F(req.Landing.Y)}) → 라벨 위치(raw+offset, 문자높이 {F(req.TextHeight)}).");

        string provenance = BuildProvenance(req, raw, framed, pipeline);
        return new LeaderResult(steps, errors, raw, framed, label, sepZ, geom, provenance, BuildReceipt(req, pipeline));
    }

    private static string FormatDisplay(double v, LeaderRequest req)
    {
        double p = Math.Pow(10, req.Decimals);
        double r = req.Rounding switch
        {
            LeaderRoundingMode.Floor => Math.Floor(v * p) / p,
            LeaderRoundingMode.Ceiling => Math.Ceiling(v * p) / p,
            _ => Math.Round(v, req.Decimals, MidpointRounding.AwayFromZero),
        };
        if (r == 0) r = 0.0;
        string s = r.ToString("F" + req.Decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        if (req.DecimalSeparator != ".") s = s.Replace(".", req.DecimalSeparator);
        return s;
    }

    private static string BuildProvenance(LeaderRequest req, LeaderPoint raw, LeaderPoint framed, string pipeline)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-226 리더XY PROVENANCE]");
        sb.AppendLine($"revision={req.DrawingRevision}");
        sb.AppendLine($"anchor_role={req.AnchorRole}");
        sb.AppendLine($"raw_anchor=({F(raw.X)},{F(raw.Y)},{F(raw.Z)})");
        sb.AppendLine($"frame={req.Frame}");
        sb.AppendLine($"pipeline_id={pipeline}");
        if (req.Ucs != null)
        {
            var u = req.Ucs;
            string mat = string.Join(",", new[] { u.Ox, u.Oy, u.Oz, u.M00, u.M01, u.M02, u.M10, u.M11, u.M12, u.M20, u.M21, u.M22 }.Select(F));
            sb.AppendLine($"ucs_snapshot={mat}");
            sb.AppendLine($"ucs_hash={JsonContracts.Sha256Hex(Encoding.UTF8.GetBytes(mat)).Substring(0, 16)}");
        }
        sb.AppendLine($"axis_order={req.AxisOrder} (재배열≠CRS 변환)");
        sb.AppendLine($"units={(string.IsNullOrWhiteSpace(req.Units) ? "UNKNOWN_ANNOTATED" : req.Units)}");
        sb.AppendLine($"drawing_crs={req.DrawingCrs ?? "(미지정)"}");
        sb.AppendLine($"target_crs={req.TargetCrs ?? "(미지정)"}");
        sb.AppendLine($"framed_anchor=({F(framed.X)},{F(framed.Y)},{F(framed.Z)})");
        sb.AppendLine($"rounding={req.Rounding}/{req.Decimals} separator='{req.DecimalSeparator}'");
        sb.AppendLine($"z_policy={req.ZPolicy}");
        sb.AppendLine($"associativity={req.Associativity}");
        sb.AppendLine("retained_raw=TRUE");
        return sb.ToString();
    }

    private static string BuildReceipt(LeaderRequest req, string pipeline)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-226 리더XY RECEIPT]");
        sb.AppendLine($"revision={req.DrawingRevision}");
        sb.AppendLine($"frame={req.Frame}");
        sb.AppendLine($"pipeline_id={pipeline}");
        sb.AppendLine($"anchor_role={req.AnchorRole}");
        sb.AppendLine($"axis_order={req.AxisOrder}");
        sb.AppendLine($"z_policy={req.ZPolicy}");
        sb.AppendLine($"rounding={req.Rounding}/{req.Decimals}");
        sb.AppendLine($"associativity={req.Associativity}");
        sb.AppendLine("display_values_never_written_back=TRUE");
        sb.AppendLine("rounding_display_only=TRUE (기하 변경 금지)");
        sb.AppendLine("geometry_from_raw=TRUE");
        sb.AppendLine("no_auto_projection=TRUE");
        sb.AppendLine("axis_reorder_not_crs_transform=TRUE");
        sb.AppendLine("source_coordinates=UNCHANGED");
        sb.AppendLine("output=NEW_LEADER+LABEL (명시 동의 시 어댑터 생성)");
        if (req.Associativity == LeaderAssociativity.Link)
            sb.AppendLine("link_host_capability=UNVERIFIED (최종 일괄 검증)");
        return sb.ToString();
    }

    private static LeaderResult Empty(List<string> steps, List<string> errors, string why)
    {
        steps.Add(why);
        return new LeaderResult(steps, errors, null, null, "", null, null, "", "result=REFUSED");
    }
}