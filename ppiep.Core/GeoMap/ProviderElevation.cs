using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum GeqPermission { DISPLAY_ONLY, DISPLAY_AND_STORE, UNRESOLVED }
public enum GeqRateStatus { OK, EXCEEDED }
public enum GeqResponseStatus { OK, FAILED, TIMEOUT, UNKNOWN }

public sealed record GeqPosition(double Easting, double Northing);
public sealed record GeqTmProfile(string ProfileId, string Crs, bool TransformAvailable);
public sealed record GeqProviderProfile(string ProviderId, bool IndependentIdentityResolved, GeqPermission Permission,
    double ResolutionMeters, string VerticalDatum, string BrandName);
public sealed record GeqStubResponse(GeqResponseStatus Status, double? Value, string ProviderId,
    string VerticalDatum, GeqRateStatus RateStatus, double ElapsedMs);
public sealed record GeqDiagnostic(string Kind, string Detail);
public sealed record GeqLoss(string Target, string Kind, string Detail);
public sealed record GeqSample(string RequestId, double Easting, double Northing, double? Value,
    string VerticalDatum, string ProviderId, double ResolutionMeters, string Status, bool ValueIsNull);

public sealed record GeqRequest(
    string RequestId, GeqPosition Position, string SourceCrs, GeqTmProfile TmProfile,
    GeqProviderProfile Provider, GeqStubResponse? Response,
    double TimeoutMs, double RequiredResolutionMeters, string RequiredVerticalDatum,
    bool ApplyConsented, double Epsilon);

public sealed record GeqResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, GeqSample? Sample,
    IReadOnlyList<GeqDiagnostic> Diagnostics, IReadOnlyList<GeqLoss> Losses,
    bool StoreAllowed, bool DisplayAllowed, bool DatumConverted, bool ProviderSubstituted,
    bool ValueNeverZeroOnFailure, bool BrandNotAssumed,
    string DisplayPlan, string ChangeSetPlan, string CommitState,
    string Manifest, string Provenance, string Receipt);

public static class ProviderElevationEngine
{
    public static GeqResult Run(GeqRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diags = new List<GeqDiagnostic>();
        var losses = new List<GeqLoss>();
        var tm = req.TmProfile;
        var pv = req.Provider;

        if (tm == null || string.IsNullOrWhiteSpace(tm.Crs) || !tm.TransformAvailable)
            errors.Add("CRS_UNRESOLVED: TM profile 좌표 변환 불가 — 표고 질의 금지.");
        else if (!string.Equals(tm.Crs.Trim(), (req.SourceCrs ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
            errors.Add($"CRS_UNRESOLVED: source CRS '{req.SourceCrs}' ≠ TM '{tm.Crs}' — 변환 정책 미정.");
        if (pv == null || string.IsNullOrWhiteSpace(pv.ProviderId))
            errors.Add("UNSUPPORTED: provider profile 미지정.");
        else if (!pv.IndependentIdentityResolved)
            errors.Add("PROVIDER_IDENTITY_UNRESOLVED: 브랜드명만으로 공급자 정체성을 가정할 수 없음 — 독립 식별자 필요.");
        if (pv != null && !string.IsNullOrWhiteSpace(req.RequiredVerticalDatum)
            && !string.Equals(pv.VerticalDatum, req.RequiredVerticalDatum, StringComparison.Ordinal))
            diags.Add(new GeqDiagnostic("DATUM_CRITERIA_MISMATCH",
                $"요청 수직기준 '{req.RequiredVerticalDatum}' ≠ 프로필 '{pv.VerticalDatum}' — 변환 없이 표시"));
        if (pv != null && req.RequiredResolutionMeters > 0 && pv.ResolutionMeters > req.RequiredResolutionMeters)
            diags.Add(new GeqDiagnostic("RESOLUTION_INSUFFICIENT",
                $"해상도 {pv.ResolutionMeters.ToString("G6", CultureInfo.InvariantCulture)}m > 요구 " +
                req.RequiredResolutionMeters.ToString("G6", CultureInfo.InvariantCulture) + "m"));
        if (errors.Count > 0 || tm == null || pv == null) return Refused(steps, errors, diags, losses);
        var tmv = tm;
        var pvv = pv;
        if (string.IsNullOrWhiteSpace(req.RequestId))
            errors.Add("UNSUPPORTED: request identity 없음 — 중복/재현 불가.");
        if (req.Response == null)
        {
            errors.Add("NO_PROVIDER_CALL: 응답 없음 — 표고 값 미확정(0으로 대체 금지).");
            return Refused(steps, errors, diags, losses);
        }
        if (req.Response.RateStatus == GeqRateStatus.EXCEEDED)
        {
            errors.Add("RATE_LIMITED: 공급자 rate 한도 초과 — 재시도 정책 필요.");
            return Refused(steps, errors, diags, losses);
        }
        if (req.Response.Status == GeqResponseStatus.TIMEOUT || req.Response.ElapsedMs > req.TimeoutMs)
        {
            errors.Add("TIMEOUT: 시간 한도 초과 — 표고 미확정(0 대체 금지).");
            return Refused(steps, errors, diags, losses);
        }
        if (errors.Count > 0) return Refused(steps, errors, diags, losses);

        bool ok = req.Response.Status == GeqResponseStatus.OK && req.Response.Value.HasValue;
        double? value = ok ? req.Response.Value : null;
        if (!ok)
            diags.Add(new GeqDiagnostic("FAILED_VALUE_NULL",
                "공급자 실패/미확정 응답 — 값을 0으로 대체하지 않고 null 유지"));
        bool substituted = !string.IsNullOrWhiteSpace(req.Response.ProviderId)
            && !string.Equals(req.Response.ProviderId, pvv.ProviderId, StringComparison.Ordinal);
        if (substituted)
            errors.Add($"PROVIDER_MISMATCH: 응답 공급자 '{req.Response.ProviderId}' ≠ 요청 '{pvv.ProviderId}' — 자동 대체 금지.");
        if (errors.Count > 0) return Refused(steps, errors, diags, losses);

        bool datumMatch = string.Equals(req.Response.VerticalDatum, pvv.VerticalDatum, StringComparison.Ordinal);
        if (!datumMatch)
            diags.Add(new GeqDiagnostic("DATUM_MISMATCH",
                $"응답 수직기준 '{req.Response.VerticalDatum}' ≠ 프로필 '{pvv.VerticalDatum}' — 변환하지 않음"));

        bool storeAllowed = pvv.Permission == GeqPermission.DISPLAY_AND_STORE;
        bool displayAllowed = pvv.Permission != GeqPermission.UNRESOLVED;
        if (pvv.Permission == GeqPermission.UNRESOLVED)
            losses.Add(new GeqLoss("STORAGE", "PERMISSION_UNRESOLVED_NO_PERSIST",
                "공급자 저장 권한 불명 — 값 영속화/캐시 기록 금지(표시도 보류)"));
        if (pvv.Permission == GeqPermission.DISPLAY_ONLY)
            losses.Add(new GeqLoss("STORAGE", "DISPLAY_ONLY_NO_PERSIST",
                "표시 전용 권한 — 도면/DB 저장 없음"));

        var sample = new GeqSample(req.RequestId, req.Position.Easting, req.Position.Northing, value,
            req.Response.VerticalDatum, pvv.ProviderId, pvv.ResolutionMeters,
            ok ? "OK" : req.Response.Status.ToString(), value == null);

        steps.Add($"표고 조회 · request '{req.RequestId}' · TM '{tmv.ProfileId}'({tmv.Crs}) · provider '{pvv.ProviderId}' · 권한 {pvv.Permission} · 해상도 {pvv.ResolutionMeters.ToString("G6", CultureInfo.InvariantCulture)}m · 수직기준 '{pvv.VerticalDatum}'.");
        steps.Add("**TM profile 및 coordinate transform 확인** 후 source CRS 일치를 검증.");
        steps.Add("**공급자 프로필·권한·해상도/수직 기준 지정** — 브랜드명만으로 정체성을 가정하지 않음.");
        steps.Add("**request identity와 timeout/rate status** 확인 — 한도 초과·시간 초과 시 값 미확정.");
        steps.Add("**응답값/상태 검사** — 실패/미확정은 0이 아니라 null 유지, 다른 공급자 응답으로 자동 대체 금지.");
        steps.Add("**허용된 표현만 제공** — 저장 권한 불명이면 영속화 금지, 표시/변경 계획을 분리.");

        string displayPlan = displayAllowed && value.HasValue
            ? "DISPLAY points=1 request=" + req.RequestId + " value=" + value!.Value.ToString("G9", CultureInfo.InvariantCulture)
            : "DISPLAY none";
        string changeSetPlan = req.ApplyConsented && storeAllowed && value.HasValue
            ? "CHANGESET points=1 (허용된 저장 권한)"
            : "CHANGESET none";
        var diagText = string.Join(" | ", diags.Select(d => d.Kind));
        if (diags.Count > 0) steps.Add("진단: " + diagText);

        string commitState = req.ApplyConsented && storeAllowed && value.HasValue
            ? "NOT_APPLIED(changeset plan; host write pending)"
            : "NOT_APPLIED(display plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-007 GoogleElev PROVENANCE]");
        prov.AppendLine("provider_identity_not_assumed_from_brand=TRUE");
        prov.AppendLine("failed_or_unknown_value_not_zero=TRUE");
        prov.AppendLine("no_persist_when_permission_unresolved=TRUE");
        prov.AppendLine("sampling_accuracy_and_vertical_datum_separate=TRUE");
        prov.AppendLine("no_automatic_provider_substitution=TRUE");
        prov.AppendLine("real_provider_call_made=FALSE");
        prov.AppendLine("datum_conversion_claimed=FALSE");
        prov.AppendLine("provider_storage_right_separate=TRUE");
        prov.AppendLine("write_scope=PROVIDER_SAMPLE_DISPLAY_AND_PERMITTED_CHANGESET_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=LC310606-CRS|TECH-EXT-001|T-11|T-14|T-17");

        var manifest = "[PROVIDERELEV MANIFEST]\nrequest=" + req.RequestId +
            "\ntm=" + tm.ProfileId + ":" + tm.Crs +
            "\nprovider=" + pv.ProviderId + "\npermission=" + pv.Permission +
            "\nresolution=" + pv.ResolutionMeters.ToString("G9", CultureInfo.InvariantCulture) +
            "\nvertical_datum=" + pv.VerticalDatum +
            "\nposition=" + req.Position.Easting.ToString("G9", CultureInfo.InvariantCulture) + "," +
            req.Position.Northing.ToString("G9", CultureInfo.InvariantCulture) +
            "\nvalue=" + (value.HasValue ? value.Value.ToString("G9", CultureInfo.InvariantCulture) : "NULL") +
            "\nresponse_status=" + req.Response.Status +
            "\ndiagnostics=" + string.Join(";", diags.Select(d => d.Kind)) +
            "\nstore_allowed=" + storeAllowed + "\ndisplay_allowed=" + displayAllowed +
            "\ndisplay=" + displayPlan + "\nchangeset=" + changeSetPlan +
            "\ncommit_state=" + commitState;

        var receipt = "[G-007 GoogleElev RECEIPT]\nvalue=" +
            (value.HasValue ? value.Value.ToString("G9", CultureInfo.InvariantCulture) : "NULL") +
            "\nvalue_is_null=" + (value == null) +
            "\nstore_allowed=" + storeAllowed +
            "\nreal_provider_call_made=FALSE" +
            "\nwrite_scope=PROVIDER_SAMPLE_DISPLAY_AND_PERMITTED_CHANGESET_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_DISPLAY_AND_REMOVE_BY_RECEIPT";

        return new GeqResult(steps, errors, sample, diags, losses, storeAllowed, displayAllowed,
            false, false, true, true, displayPlan, changeSetPlan, commitState,
            manifest, prov.ToString(), receipt);
    }

    private static GeqResult Refused(List<string> steps, List<string> errors,
        List<GeqDiagnostic> diags, List<GeqLoss> losses) =>
        new(steps, errors, null, diags, losses, false, false, false, false, true, true,
            "DISPLAY none", "CHANGESET none", "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}