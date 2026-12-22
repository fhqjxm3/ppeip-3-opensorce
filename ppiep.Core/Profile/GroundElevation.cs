using System;
using System.Collections.Generic;
using System.Globalization;

namespace ppiep.Core;

public enum GroundExtrapolationPolicy { Reject, AllowExplicit }
public enum GroundWriteKind { ElevationText, ChainField }
public enum GroundMode { Query, Edit }

public sealed record GroundElevationRequest(
    double Ax, double Ay, string AzRaw, string AnchorARef,
    double Bx, double By, string BzRaw, string AnchorBRef,
    double Px, double Py,
    string XyUnitToken, string ZUnitToken,
    string DatumA, string DatumB, string TargetDatum,
    string ValueKindA, string ValueKindB,
    GroundExtrapolationPolicy Extrapolation, double? DeviationLimit,
    GroundWriteKind WriteKind, string TargetEntityRef, string TargetApp, string TargetField,
    int DisplayDigits, string Revision, GroundMode Mode);

public sealed record GroundLoss(string Kind, string Detail);

public sealed record GroundElevationResult(
    IReadOnlyList<string> Errors, IReadOnlyList<GroundLoss> Losses,
    double T, double Qx, double Qy, double E, double Z,
    string ValueOrigin, string Validity, string ProposalText,
    IReadOnlyList<string> Plan, string Receipt);

public static class GroundElevationEngine
{
    public static GroundElevationResult Run(GroundElevationRequest req)
    {
        var errors = new List<string>();
        var losses = new List<GroundLoss>();
        var noPlan = new List<string>();
        GroundElevationResult Fail(List<string> e) =>
            new GroundElevationResult(e, losses, 0, 0, 0, 0, 0, "", "", "", noPlan, "");

        if (string.IsNullOrWhiteSpace(req.XyUnitToken)) errors.Add("XY_UNIT_REQUIRED: 좌표 길이 단위 명시 필수(추론 금지).");
        if (string.IsNullOrWhiteSpace(req.ZUnitToken)) errors.Add("Z_UNIT_REQUIRED: 표고 단위 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.DatumA) || string.IsNullOrWhiteSpace(req.DatumB) || string.IsNullOrWhiteSpace(req.TargetDatum))
            errors.Add("DATUM_REQUIRED: 기준점/목표 수직 기준면 명시 필수.");
        if (req.DisplayDigits < 0 || req.DisplayDigits > 15) errors.Add("표시 자릿수 0–15 범위.");
        if (errors.Count > 0) return Fail(errors);
        if (req.DatumA != req.DatumB) errors.Add($"DATUM_MISMATCH: 기준점 datum 상이({req.DatumA}≠{req.DatumB}).");
        if (req.TargetDatum != req.DatumA) errors.Add($"DATUM_MISMATCH: 목표 datum({req.TargetDatum})≠기준({req.DatumA}) — 변환 경로 부재.");
        if (string.IsNullOrWhiteSpace(req.ValueKindA) || string.IsNullOrWhiteSpace(req.ValueKindB) || req.ValueKindA != req.ValueKindB)
            errors.Add($"VALUE_KIND_MISMATCH: 고도 종류 일치 필수({req.ValueKindA}/{req.ValueKindB}).");
        if (errors.Count > 0) return Fail(errors);

        if (string.IsNullOrWhiteSpace(req.AzRaw)) errors.Add("MISSING_ANCHOR: 기준점 A 표고 원문 부재.");
        if (string.IsNullOrWhiteSpace(req.BzRaw)) errors.Add("MISSING_ANCHOR: 기준점 B 표고 원문 부재.");
        if (errors.Count > 0) return Fail(errors);
        if (!double.TryParse(req.AzRaw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double zA) || double.IsNaN(zA) || double.IsInfinity(zA))
            errors.Add($"Z_TEXT_PARSE_FAILED: A 원문 '{req.AzRaw}' 유한 숫자 아님(추론 파싱 금지).");
        if (!double.TryParse(req.BzRaw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double zB) || double.IsNaN(zB) || double.IsInfinity(zB))
            errors.Add($"Z_TEXT_PARSE_FAILED: B 원문 '{req.BzRaw}' 유한 숫자 아님(추론 파싱 금지).");
        if (errors.Count > 0) return Fail(errors);

        double vx = req.Bx - req.Ax, vy = req.By - req.Ay;
        double D = vx * vx + vy * vy;
        if (D == 0) return Fail(new List<string> { "ZERO_BASELINE: 기준점 XY 동일(분모 0) — 미쓰기." });
        double t = ((req.Px - req.Ax) * vx + (req.Py - req.Ay) * vy) / D;
        double qx = req.Ax + t * vx, qy = req.Ay + t * vy;
        double e = Math.Sqrt((req.Px - qx) * (req.Px - qx) + (req.Py - qy) * (req.Py - qy));
        if (double.IsNaN(t) || double.IsInfinity(t) || double.IsNaN(e) || double.IsInfinity(e))
            return Fail(new List<string> { "NUMERIC_DEGENERACY: 수치 퇴화(퇴화 공차 미결 — 보수적 거절)." });

        bool outside = t < 0 || t > 1;
        if (outside && req.Extrapolation == GroundExtrapolationPolicy.Reject)
            return Fail(new List<string> { $"OUTSIDE_RANGE: EXTRAPOLATION_DISABLED t={t.ToString("R", CultureInfo.InvariantCulture)}∉[0,1] — 외삽 미허용(기본 비활성)." });
        if (outside)
            losses.Add(new GroundLoss("EXTRAPOLATION_EXPLICIT", $"AllowExplicit 명시 — t={t.ToString("R", CultureInfo.InvariantCulture)} 외삽(추정 신뢰도 별도)."));

        double z; string origin; string validity;
        if (t == 0) { z = zA; origin = $"ANCHOR_REF:{req.AnchorARef}"; validity = "ANCHOR_ENDPOINT"; }
        else if (t == 1) { z = zB; origin = $"ANCHOR_REF:{req.AnchorBRef}"; validity = "ANCHOR_ENDPOINT"; }
        else
        {
            z = zA + t * (zB - zA);
            origin = "INTERPOLATED";
            validity = outside ? "EXTRAPOLATED_ESTIMATE" : "VALID_ESTIMATE";
            losses.Add(new GroundLoss("ESTIMATE_PROVENANCE", $"z는 선형 추정값(관측값 표시 금지) — 출처 A={req.AnchorARef}({req.AzRaw}) B={req.AnchorBRef}({req.BzRaw}) t={t.ToString("R", CultureInfo.InvariantCulture)} datum={req.DatumA} unit={req.ZUnitToken}."));
        }
        if (double.IsNaN(z) || double.IsInfinity(z))
            return Fail(new List<string> { "NUMERIC_DEGENERACY: 보간 표고 수치 퇴화." });

        if (req.Mode == GroundMode.Edit)
        {
            if (!req.DeviationLimit.HasValue) errors.Add("DEVIATION_LIMIT_REQUIRED: EDIT 횡편차 허용치 명시 필수(누락 미쓰기).");
            else if (e > req.DeviationLimit.Value) errors.Add($"OUTSIDE_DEVIATION: e={e.ToString("R", CultureInfo.InvariantCulture)} > 허용 {req.DeviationLimit.Value} — 독립 검사 거절.");
            if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE_REVISION: EDIT revision 명시 필수.");
        }
        else if (req.DeviationLimit.HasValue && e > req.DeviationLimit.Value)
        {
            losses.Add(new GroundLoss("DEVIATION_EXCEEDED_QUERY", $"QUERY 편차 초과 보고(쓰기 없음): e={e.ToString("R", CultureInfo.InvariantCulture)} > {req.DeviationLimit.Value}."));
        }
        if (errors.Count > 0) return Fail(errors);

        string proposal = z.ToString("F" + req.DisplayDigits, CultureInfo.InvariantCulture);
        if (req.Mode == GroundMode.Query)
            return new GroundElevationResult(Array.Empty<string>(), losses, t, qx, qy, e, z, origin, validity, proposal, noPlan,
                "QUERY PROPOSAL_ONLY — 쓰기 없음(제안/적용 분리).");

        var plan = new List<string>();
        if (req.WriteKind == GroundWriteKind.ElevationText)
        {
            plan.Add($"NEW_TEXT|pos=({req.Px.ToString("R", CultureInfo.InvariantCulture)},{req.Py.ToString("R", CultureInfo.InvariantCulture)})|text={proposal}|datum={req.TargetDatum}|unit={req.ZUnitToken}|origin={origin}");
            losses.Add(new GroundLoss("DELTA_ONLY", "새 고도 TEXT만 추가 — 기준점 관측 TEXT 불변(덮어쓰기 금지)."));
        }
        else
        {
            if (string.IsNullOrWhiteSpace(req.TargetEntityRef) || string.IsNullOrWhiteSpace(req.TargetApp) || string.IsNullOrWhiteSpace(req.TargetField))
                return Fail(new List<string> { "TARGET_FIELD_REQUIRED: Chain 속성 대상 entity/app/field 명시 필수." });
            plan.Add($"XDATA_DELTA|entity={req.TargetEntityRef}|app={req.TargetApp}|field={req.TargetField}|value={proposal}|datum={req.TargetDatum}|unit={req.ZUnitToken}|origin={origin}");
            losses.Add(new GroundLoss("DELTA_ONLY", $"명시 필드 {req.TargetApp}:{req.TargetField} delta만 — 다른 XData/관측값 불변."));
        }
        string receipt = $"EDIT_PLAN_READY kind={req.WriteKind} t={t.ToString("R", CultureInfo.InvariantCulture)} e={e.ToString("R", CultureInfo.InvariantCulture)} origin={origin} revision={req.Revision} 관측값불변";
        return new GroundElevationResult(Array.Empty<string>(), losses, t, qx, qy, e, z, origin, validity, proposal, plan, receipt);
    }
}