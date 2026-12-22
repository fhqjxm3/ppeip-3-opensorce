using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum FelMode { Profile2D, ModelZ }
public enum FelScaleMode { ExplicitFactor, Denominator }

public sealed record FelRequest(
    string DrawingRevision,
    double RefX, double RefY, double RefZ,
    double ReferenceLevel,
    double TargetX, double TargetY, double TargetZ,
    double AxisX, double AxisY,
    FelMode Mode,
    FelScaleMode ScaleMode,
    double KFactor,
    double HScaleDenom,
    double VScaleDenom,
    string Units,
    double UnitFactorToLevel,
    int Digits,
    LeaderRoundingMode Rounding,
    double TextHeight,
    double TextOffsetX,
    double TextOffsetY,
    string Prefix,
    string Suffix);

public sealed record FelResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    double? RawLevel,
    string DisplayText,
    double TextX,
    double TextY,
    string Provenance,
    string Receipt);

public static class FelEngine
{
    private static string F(double d) => d.ToString("R", CultureInfo.InvariantCulture);
    private static bool Finite(double d) => !double.IsNaN(d) && !double.IsInfinity(d);

    public static FelResult Run(FelRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.DrawingRevision)) errors.Add("REVISION_REQUIRED: 도면 revision 명시 필수.");
        foreach (var (v, name) in new[] { (req.RefX, "RefX"), (req.RefY, "RefY"), (req.RefZ, "RefZ"),
            (req.ReferenceLevel, "ReferenceLevel"), (req.TargetX, "TargetX"), (req.TargetY, "TargetY"), (req.TargetZ, "TargetZ") })
            if (!Finite(v)) errors.Add($"NONFINITE: {name} 유한값 필수(missing→0 금지).");
        double axisLen = Math.Sqrt(req.AxisX * req.AxisX + req.AxisY * req.AxisY);
        if (!Finite(axisLen) || axisLen <= 0) errors.Add("AXIS_UNKNOWN: 투영 수직축 벡터 영벡터 금지(명시 필수).");
        if (string.IsNullOrWhiteSpace(req.Units) || req.UnitFactorToLevel <= 0 || !Finite(req.UnitFactorToLevel))
            errors.Add("UNIT_UNKNOWN: 단위+레벨 환산 factor 양수 명시 필수(추측 금지).");
        double k = 0;
        if (req.ScaleMode == FelScaleMode.ExplicitFactor)
        {
            if (req.KFactor <= 0 || !Finite(req.KFactor)) errors.Add("SCALE_INVALID: 명시 k 양수 필수(0/음수 축척 거부).");
            else k = req.KFactor;
        }
        else
        {
            if (req.HScaleDenom <= 0 || req.VScaleDenom <= 0 || !Finite(req.HScaleDenom) || !Finite(req.VScaleDenom))
                errors.Add("SCALE_INVALID: 축척 분모 HS/VS 양수 필수(0/음수 거부).");
            else k = req.VScaleDenom * req.UnitFactorToLevel;
        }
        if (req.Digits < 0 || req.Digits > 15) errors.Add("DIGITS_RANGE: 표시 자리 0~15.");
        if (req.TextHeight <= 0 || !Finite(req.TextHeight)) errors.Add("TEXTHEIGHT_REQUIRED: 문자 높이 양수 명시 필수.");
        if (errors.Count > 0) return Empty(steps, errors, "거절: 게이트 미충족.");

        double ux = req.AxisX / axisLen, uy = req.AxisY / axisLen;
        steps.Add($"mode={req.Mode} · 축척={req.ScaleMode} k={F(k)} · 단위 {req.Units}(factor {F(req.UnitFactorToLevel)}) · 축 ({F(ux)},{F(uy)}) 단위화.");

        double raw;
        if (req.Mode == FelMode.Profile2D)
        {
            double dy = (req.TargetX - req.RefX) * ux + (req.TargetY - req.RefY) * uy;
            raw = req.ReferenceLevel + k * dy;
            steps.Add($"PROFILE_2D: Δy={F(dy)} (기준점 대비 단위축 투영) → L=L0+k·Δy={F(req.ReferenceLevel)}+{F(k)}×{F(dy)}={F(raw)}.");
        }
        else
        {
            double dz = req.TargetZ - req.RefZ;
            raw = req.ReferenceLevel + dz * req.UnitFactorToLevel;
            steps.Add($"MODEL_Z: ΔZ={F(dz)} ×단위factor={F(req.UnitFactorToLevel)} → L={F(raw)} (k 미적용 — 실제 Z 차+단위변환만).");
        }
        if (!Finite(raw)) return Empty(steps, new List<string>(errors) { "NONFINITE: 산출 레벨 비유한 — 표시 금지." }, "거절: 산출 비유한.");

        double p = Math.Pow(10, req.Digits);
        double rounded = req.Rounding switch
        {
            LeaderRoundingMode.Floor => Math.Floor(raw * p) / p,
            LeaderRoundingMode.Ceiling => Math.Ceiling(raw * p) / p,
            _ => Math.Round(raw, req.Digits, MidpointRounding.AwayFromZero),
        };
        if (rounded == 0) rounded = 0.0;
        string display = req.Prefix + rounded.ToString("F" + req.Digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) + req.Suffix + " " + req.Units;
        steps.Add($"표시 '{display}' (반올림 {req.Rounding}/{req.Digits}자리 — 출력만, 원시 {F(raw)} 보존).");

        double tx = req.TargetX + req.TextOffsetX, ty = req.TargetY + req.TextOffsetY;
        steps.Add($"라벨 위치 ({F(tx)},{F(ty)}) = 대상+offset(측정값 독립) · 문자높이 {F(req.TextHeight)} · 기준 기하 불변.");

        string provenance = BuildProvenance(req, k, raw, ux, uy);
        return new FelResult(steps, errors, raw, display, tx, ty, provenance, BuildReceipt(req, k, raw));
    }

    private static string BuildProvenance(FelRequest req, double k, double raw, double ux, double uy)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-144 FEL PROVENANCE]");
        sb.AppendLine($"revision={req.DrawingRevision}");
        sb.AppendLine($"reference_point=({F(req.RefX)},{F(req.RefY)},{F(req.RefZ)})");
        sb.AppendLine($"reference_level={F(req.ReferenceLevel)}");
        sb.AppendLine($"target_point=({F(req.TargetX)},{F(req.TargetY)},{F(req.TargetZ)})");
        sb.AppendLine($"projection_axis_unit=({F(ux)},{F(uy)})");
        sb.AppendLine($"mode={req.Mode}");
        sb.AppendLine($"scale_mode={req.ScaleMode}");
        sb.AppendLine($"k_used={F(k)}");
        if (req.ScaleMode == FelScaleMode.Denominator)
        {
            sb.AppendLine($"hs_denom={F(req.HScaleDenom)} (수평 거리/표시용 — 레벨 계산 혼입 금지)");
            sb.AppendLine($"vs_denom={F(req.VScaleDenom)}");
            sb.AppendLine($"vertical_exaggeration_diagnostic={F(req.HScaleDenom / req.VScaleDenom)} (HS/VS 진단만)");
        }
        sb.AppendLine($"units={req.Units} factor_to_level={F(req.UnitFactorToLevel)}");
        sb.AppendLine($"raw_level={F(raw)}");
        sb.AppendLine($"rounding={req.Rounding}/{req.Digits} (display only)");
        sb.AppendLine("retained_raw=TRUE");
        return sb.ToString();
    }

    private static FelResult Empty(List<string> steps, List<string> errors, string why)
    {
        steps.Add(why);
        return new FelResult(steps, errors, null, "", 0, 0, "", "result=REFUSED");
    }

    private static string BuildReceipt(FelRequest req, double k, double raw)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-144 FEL RECEIPT]");
        sb.AppendLine($"revision={req.DrawingRevision}");
        sb.AppendLine($"mode={req.Mode}");
        sb.AppendLine($"scale_mode={req.ScaleMode} k={F(k)}");
        sb.AppendLine($"raw_level={F(raw)}");
        sb.AppendLine($"units={req.Units}");
        sb.AppendLine($"rounding={req.Rounding}/{req.Digits}");
        sb.AppendLine($"text_height={F(req.TextHeight)}");
        sb.AppendLine("display_never_source_physical_value=TRUE");
        sb.AppendLine("reference_geometry=UNCHANGED");
        sb.AppendLine("rounding_display_only=TRUE");
        sb.AppendLine("text_position_independent_of_value=TRUE");
        sb.AppendLine("scale_zero_negative=REJECTED");
        sb.AppendLine("hs_level_conflation=FORBIDDEN");
        sb.AppendLine("missing_to_zero=FORBIDDEN");
        sb.AppendLine("output=NEW_ELEVATION_LABEL (명시 동의 시 어댑터 생성)");
        return sb.ToString();
    }
}