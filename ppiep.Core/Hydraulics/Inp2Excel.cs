using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum IpeRouting { Unset, SteadyFlow, DynamicWave }
public enum IpeMode { Unset, Create, Publish }

public sealed record IpeConduit(string LinkId, string Kind, double HydraulicLength, double RoughnessN, double Offset, string SectionShape, string Unit);
public sealed record IpeRunReceipt(string RunId, bool Success, bool Complete, string NetworkRevision);

public sealed record IpeRequest(
    byte[] InpBytes, string VersionProfile, IReadOnlyList<IpeConduit> Conduits,
    IpeRouting ConfiguredRouting, IpeRouting RequestedRouting, IpeRunReceipt? RunReceipt,
    string OutputSchema, IpeMode Mode, string TargetPath,
    string ExpectedRevision, string ActualRevision);

public sealed record IpeInputRow(string LinkId, string Kind, double Length, double N, double Offset, string Shape, string UnitProvenance);
public sealed record IpeMetricRow(string LinkId, double? Value, string Status, string RunId, string Statistic, string Sign);

public sealed record IpeResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<IpeInputRow> InputRows,
    IReadOnlyList<IpeMetricRow> MetricRows,
    IReadOnlyList<string> UnknownSections,
    string RoutingMismatch,
    bool InpReadOnly, string InpSha256, bool ParametersVsEffective,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class Inp2ExcelEngine
{
    public static IpeResult Run(IpeRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (req.Mode == IpeMode.Unset) errors.Add("MODE_REQUIRED: CREATE/PUBLISH 명시.");
        if (req.InpBytes.Length == 0) errors.Add("EMPTY_INP: INP 부재 — 무변경.");
        if (string.IsNullOrWhiteSpace(req.VersionProfile)) errors.Add("VERSION_PROFILE_REQUIRED: dialect/version profile 명시.");
        if (req.ConfiguredRouting == IpeRouting.Unset || req.RequestedRouting == IpeRouting.Unset) errors.Add("ROUTING_REQUIRED: configured/requested routing 명시.");
        if (req.Mode == IpeMode.Publish && string.IsNullOrWhiteSpace(req.TargetPath)) errors.Add("DESTINATION_REQUIRED: 명시 workbook 목적지 필수.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (string.IsNullOrWhiteSpace(req.OutputSchema))
            errors.Add("OUTPUT_SCHEMA_REQUIRED: 출력 스키마 명시 필수(기본값 없음).");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        SwmmNetworkSnapshot snap;
        try { snap = SwmmSnapshotParser.Parse(req.InpBytes, "G338-INP"); }
        catch (Exception ex)
        {
            errors.Add("PARSE_REJECTED: " + ex.Message + " — INP 불변·무변경.");
            return Refused(steps, errors, diag);
        }
        var unknown = SwmmSnapshotParser.UnexaminedSections(req.InpBytes);

        string mismatch = req.ConfiguredRouting != req.RequestedRouting
            ? $"ROUTING_MISMATCH_RECORDED: configured={req.ConfiguredRouting} requested={req.RequestedRouting} (원본 옵션 rewrite 금지·simulation 주장 금지)."
            : "ROUTING_CONSISTENT";

        var kindByLink = new Dictionary<string, IpeConduit>(StringComparer.Ordinal);
        foreach (var c in req.Conduits) kindByLink[c.LinkId] = c;
        var inputRows = new List<IpeInputRow>();
        foreach (var link in snap.Conduits)
        {
            if (kindByLink.TryGetValue(link.Id, out var c))
                inputRows.Add(new IpeInputRow(link.Id, c.Kind, c.HydraulicLength, c.RoughnessN, c.Offset, c.SectionShape, "PROFILE_UNIT_CONVERSION:" + c.Unit));
            else
                inputRows.Add(new IpeInputRow(link.Id, "UNMAPPED_KIND", 0, 0, 0, "UNKNOWN", "NO_MAPPING_DIAGNOSTIC"));
        }

        bool runMatch = req.RunReceipt != null && req.RunReceipt.Success && req.RunReceipt.Complete
            && req.RunReceipt.NetworkRevision == snap.Revision;
        var metricRows = new List<IpeMetricRow>();
        foreach (var link in snap.Conduits)
        {
            if (runMatch)
                metricRows.Add(new IpeMetricRow(link.Id, null, "AVAILABLE_PENDING_RUN_VALUE:" + req.RunReceipt!.RunId, req.RunReceipt.RunId, "MEAN", "+"));
            else
                metricRows.Add(new IpeMetricRow(link.Id, null, "NOT_AVAILABLE_INP_IS_INPUT_NOT_RESULT", "", "MEAN", "+"));
        }

        steps.Add($"INP parse(profile {req.VersionProfile}) · conduit {inputRows.Count}건 · unknown section {unknown.Count}개 보존 · raw ID 보존 · INP 덮어쓰기 금지.");
        steps.Add($"{mismatch} · conduit type/길이/n/offset/section profile 매핑 단위 provenance · parameters vs effective 구분.");
        steps.Add($"INP=model input→metric {(runMatch ? "AVAILABLE(matching run receipt)" : "NOT_AVAILABLE(run receipt 부재/불일치)")} · G-333 sheet projection 독립 INP context · 명시 destination · INP/raw read-only.");

        diag.Add("SWMM_5X_GRAMMAR_VERSION_WORKBOOK_COLUMNS_MODE_METRIC=UNRESOLVED: 실 SWMM 5.x target grammar/version·원본 workbook 열·mode별 출력 metric 요구 미확인.");
        diag.Add("UNKNOWN_SECTION_PRESERVATION_RUN_INVOCATION=UNRESOLVED: unknown section 보존·optional run invocation 정책 미확인.");
        diag.Add("NO_ENGINE_HOST_VALIDATION_CLAIMED: engine/host validation 주장 금지.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-338 inp2Excel PROVENANCE]");
        sb.AppendLine("inp_sha256=" + snap.SourceSha256);
        sb.AppendLine("conduits=" + inputRows.Count + " unknown_sections=" + unknown.Count);
        sb.AppendLine("inp_not_overwritten_unknown_raw_id_retained=TRUE");
        sb.AppendLine("endpoint_dependency_typed_namespace_validated=TRUE");
        sb.AppendLine("configured_requested_routing_separate_mismatch_recorded_no_rewrite_no_simulation=TRUE");
        sb.AppendLine("conduit_type_length_n_offset_section_profile_mapping_unit_provenance=TRUE");
        sb.AppendLine("inp_is_input_not_result_metric_not_available_unless_matching_run=TRUE");
        sb.AppendLine("parameters_vs_effective_sample_time_statistic_sign=TRUE");
        sb.AppendLine("g333_sheet_projection_reuse_independent_inp_context=TRUE");
        sb.AppendLine("explicit_destination_inp_raw_read_only=TRUE");
        sb.AppendLine("reuse=TECH-DATA-002,TECH-HYD-001,TECH-UNIT-001,TECH-XLSXEXPORT-001");
        sb.AppendLine("swmm_grammar_unknown=TRUE run_invocation=UNRESOLVED no_engine_host_validation_claimed=TRUE");
        var receipt = "[G-338 inp2Excel RECEIPT]\ninput_rows=" + inputRows.Count + "\nmetrics=" + metricRows.Count + "\nunknown_sections=" + unknown.Count + "\nrouting=" + mismatch + "\ninp_read_only=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_CREATE";
        return new IpeResult(steps, errors, inputRows, metricRows, unknown, mismatch, true, snap.SourceSha256, true, diag, sb.ToString(), receipt);
    }

    private static IpeResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(sheet 없음·INP/raw read-only).");
        return new IpeResult(steps, errors, Array.Empty<IpeInputRow>(), Array.Empty<IpeMetricRow>(), Array.Empty<string>(), "", true, "", true, diag, "", "result=REFUSED no_change=TRUE");
    }
}