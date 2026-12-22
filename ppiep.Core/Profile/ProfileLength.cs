using System;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum LglMode { HORIZONTAL, SLOPE_CHORD }
public enum LglAnchorPolicy { MIDPOINT, AT_POINT_A }
public enum LglZeroPolicy { OMIT, SHOW_ZERO }

public sealed record LglPoint(double X, double Y);

public sealed record LglFrame(
    double OriginX, double OriginY, double PaperUnitMm, double HorizontalScale, double VerticalScale,
    int Direction, double RefStation, double RefElevation, string Unit, string Crs);

public sealed record LglRequest(
    string ExpectedRevision, string ActualRevision, LglPoint A, LglPoint B, LglFrame Frame,
    LglMode? Mode, string TextStyle, double TextHeight, string NumberFormat,
    LglAnchorPolicy Anchor, LglZeroPolicy ZeroPolicy, string LabelPrefix);

public sealed record LglResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    double Distance, string QuantityKind, string Text, string Unit, double AnchorX, double AnchorY,
    double StationA, double StationB, double ElevationA, double ElevationB,
    bool LabelOmitted, string LabelEntityId, string InverseMetadata, string Manifest, string ResultRevision,
    string Provenance, string Receipt);

public static class ProfileLengthEngine
{
    public static LglResult Run(LglRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        var frameIn = req.Frame;
        var fr = frameIn ?? new LglFrame(0, 0, 0, 0, 0, 1, 0, 0, "", "");
        if (frameIn == null) errors.Add("UNKNOWN_FRAME: 참조 view/transform frame 없음 — 역변환 불가.");
        if (fr.HorizontalScale <= 0 || fr.VerticalScale <= 0) errors.Add("INVALID_SCALE: H/V 분모는 양수.");
        if (fr.PaperUnitMm <= 0) errors.Add("INVALID_SCALE: paper-unit factor q(mm/unit) 양수 필요.");
        if (fr.Direction != 1 && fr.Direction != -1) errors.Add("INVALID_SCALE: 참조 방향은 +1/-1만.");
        if (string.IsNullOrWhiteSpace(fr.Unit)) errors.Add("UNIT_UNKNOWN: 단위 명시 없이는 길이 표기 금지.");
        if (string.IsNullOrWhiteSpace(fr.Crs)) errors.Add("UNKNOWN_FRAME: 좌표계 명시 없이는 프레임 해석 금지.");
        if (!req.Mode.HasValue) errors.Add("AMBIGUOUS_MODE: HORIZONTAL 또는 SLOPE_CHORD 중 하나를 명시해야 한다.");
        if (string.IsNullOrWhiteSpace(req.TextStyle) || req.TextHeight <= 0)
            errors.Add("TEXT_STYLE_REQUIRED: 문자 스타일·높이 명시 필요.");
        if (string.IsNullOrWhiteSpace(req.NumberFormat))
            errors.Add("LABEL_FORMAT_REQUIRED: 수치 서식(F2 등) 명시 필요.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: expected '{req.ExpectedRevision}' actual '{req.ActualRevision}' — 재대조.");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(frame·mode·스타일·revision 확인).");
            return new LglResult(steps, errors, 0, "", "", fr.Unit, 0, 0, 0, 0, 0, 0,
                true, "", "", "", req.ActualRevision ?? "", "result=REFUSED no_change=TRUE", "");
        }

        double q = fr.PaperUnitMm;
        double dA = fr.RefStation + (req.A.X - fr.OriginX) * fr.HorizontalScale / (fr.Direction * q);
        double dB = fr.RefStation + (req.B.X - fr.OriginX) * fr.HorizontalScale / (fr.Direction * q);
        double zA = fr.RefElevation + (req.A.Y - fr.OriginY) * fr.VerticalScale / q;
        double zB = fr.RefElevation + (req.B.Y - fr.OriginY) * fr.VerticalScale / q;

        double dd = dB - dA;
        double dz = zB - zA;
        var modeVal = req.Mode ?? LglMode.HORIZONTAL;
        bool slope = modeVal == LglMode.SLOPE_CHORD;
        double dist = slope ? Math.Sqrt(dd * dd + dz * dz) : Math.Abs(dd);
        string kind = slope ? "CHORD_LENGTH" : "HORIZONTAL_DISTANCE";

        bool coincident = dist <= 1e-12;
        bool omit = coincident && req.ZeroPolicy == LglZeroPolicy.OMIT;
        string text = omit ? "" : req.LabelPrefix + dist.ToString(req.NumberFormat, CultureInfo.InvariantCulture) + fr.Unit;
        string entityId = omit ? "" : "LEN:0001";

        double ax = req.Anchor == LglAnchorPolicy.AT_POINT_A ? req.A.X : (req.A.X + req.B.X) / 2.0;
        double ay = req.Anchor == LglAnchorPolicy.AT_POINT_A ? req.A.Y : (req.A.Y + req.B.Y) / 2.0;

        steps.Add($"종단길이(CREATE·{modeVal}) · 두 점 chord만(곡선/경로 길이 추정 금지) · 물리 d {dA:F3}→{dB:F3} · z {zA:F3}→{zB:F3}.");
        steps.Add($"quantity kind '{kind}'와 표시 문자 분리 · 값 {dist.ToString(req.NumberFormat, CultureInfo.InvariantCulture)} · 단위 {fr.Unit} · 문자 스타일 '{req.TextStyle}' h={req.TextHeight:F2}.");
        steps.Add($"생성 문자 {(!omit ? 1 : 0)}건(anchor {(req.Anchor == LglAnchorPolicy.AT_POINT_A ? "POINT_A" : "MIDPOINT")}) · 원본 종단 read-only · coincidence {(coincident ? "예" : "아니오")}(0거리 정책 {req.ZeroPolicy}).");
        steps.Add("H/V 실제 정의·좌표 frame·종단길이 사용자 의미 UNKNOWN — 추정 확장 금지.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-085 종단길이 PROVENANCE]");
        sb.AppendLine("two_point_chord_only=TRUE");
        sb.AppendLine("no_curve_or_path_length_inference=TRUE");
        sb.AppendLine("quantity_kind_and_display_text_separated=TRUE");
        sb.AppendLine("paper_to_physical_conversion_once=TRUE");
        sb.AppendLine("generated_text_only_original_profile_readonly=TRUE");
        sb.AppendLine("output_and_commit_status_separated=TRUE");
        sb.AppendLine("reuse=TECH-HOST-001|TECH-PROFILE-008|TECH-UNIT-001");

        string inverse = "d = d0 + (x - x0)*H/(dir*q) ; z = z0 + (y - y0)*V/q";
        var manifest = "[PROFILELENGTH MANIFEST]\nmode=" + modeVal + "\nquantity_kind=" + kind +
            "\nvalue=" + dist.ToString("F6", CultureInfo.InvariantCulture) + "\nunit=" + fr.Unit +
            "\ntext='" + text + "'\nanchor=" + req.Anchor + "\nzero_policy=" + req.ZeroPolicy;
        var receipt = "[G-085 종단길이 RECEIPT]\ncreated_text_count=" + (omit ? 0 : 1) +
            "\nquantity_kind=" + kind + "\nvalue=" + dist.ToString("F6", CultureInfo.InvariantCulture) +
            "\ncommit_state=NOT_APPLIED(plan only)\nundo_scope=CREATED_TEXT_ONLY\noriginal_profile_unchanged=TRUE" +
            "\nauto_retry=FALSE\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";

        return new LglResult(steps, errors, dist, kind, text, fr.Unit, ax, ay, dA, dB, zA, zB,
            omit, entityId, inverse, manifest, req.ActualRevision, sb.ToString(), receipt);
    }
}