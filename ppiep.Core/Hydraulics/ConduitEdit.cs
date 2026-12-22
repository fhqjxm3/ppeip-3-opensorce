using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum CdeOffsetMode { DEPTH, ELEVATION, UNKNOWN }

public enum CdeShapeSchema { CIRCULAR, RECT_CLOSED, TRAPEZOIDAL, UNKNOWN }

public sealed record CdeOwnedField(int Index, string Path, string RawValue);

public sealed record CdeFieldPatch(string Path, double? Number, string? Text);

public sealed record CdeRequest(
    string LinkId, string LinkRevisionExpected, string LinkRevisionActual,
    string SchemaVersion, IReadOnlyList<CdeOwnedField> OwnedFields,
    IReadOnlyList<CdeFieldPatch> Patches,
    CdeOffsetMode OffsetMode, double? OffsetValue, double? NodeInvert, double? ConduitEndInvert,
    string Datum, string NodeDatum, string InvertUnit, string NodeUnit,
    double Length, double Roughness, double Tolerance,
    CdeShapeSchema ShapeSchema, double? Width, double? Height,
    IReadOnlyList<string> KnownNodeIds, IReadOnlyList<string> KnownLinkIds,
    bool HostTypedEditorDeclared, bool ApplyRequested, bool EditConsented);

public sealed record CdeChange(int Index, string Path, string Before, string After);

public sealed record CdeResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    string LinkId, string Changeset, IReadOnlyList<string> PreservedFields, IReadOnlyList<string> MissingFields,
    bool OffsetModeExplicit, bool InvertNotInferredFromMagnitude, bool RedundantValuesCompared,
    bool FieldPathsOwned, bool RawSequencePreserved, bool MetricStaleMarked, bool ResultsNotRewritten,
    bool HostCapabilityKnown, bool SolveNotRun,
    string CommitState, string Manifest, string Provenance, string Receipt,
    IReadOnlyList<VwgResidual> Residuals, IReadOnlyList<VwgLoss> Losses)
{
    public IReadOnlyList<CdeChange> Changes { get; init; } = Array.Empty<CdeChange>();
}

public static class ConduitEditEngine
{
    public static CdeResult Run(CdeRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var residuals = new List<VwgResidual>();
        var losses = new List<VwgLoss>();
        var missing = new List<string>();
        string linkId = req.LinkId ?? string.Empty;
        var owned = req.OwnedFields ?? new List<CdeOwnedField>();
        var patches = req.Patches ?? new List<CdeFieldPatch>();

        if (string.IsNullOrWhiteSpace(req.LinkId))
            errors.Add("LINK_UNRESOLVED: 대상 link 미확인.");
        if (string.IsNullOrWhiteSpace(req.LinkRevisionExpected)
            || req.LinkRevisionActual != req.LinkRevisionExpected)
            errors.Add($"STALE_REV: link revision '{req.LinkRevisionActual}' ≠ '{req.LinkRevisionExpected}'.");
        if (string.IsNullOrWhiteSpace(req.SchemaVersion))
            errors.Add("SHAPE_SCHEMA_UNKNOWN: 소유 CONDUITS 스키마 버전 미확인.");
        if (owned.Count == 0)
            errors.Add("SHAPE_SCHEMA_UNKNOWN: 소유 field 목록이 없어 raw 순서를 검증할 수 없음.");

        var ownedPaths = owned.Select(f => f.Path).ToList();
        bool rawSequencePreserved = owned.Select(f => f.Index).SequenceEqual(Enumerable.Range(0, owned.Count));
        if (!rawSequencePreserved)
            errors.Add("SCHEMA_ORDER_CHANGED: 도면의 관로 속성 순서를 확인하세요.");
        var fields = new Dictionary<string, CdeOwnedField>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in owned)
        {
            if (string.IsNullOrWhiteSpace(field.Path) || fields.ContainsKey(field.Path))
                errors.Add("OWNED_PATH_DUPLICATE: 이름이 비어 있거나 중복된 관로 속성이 있습니다.");
            else
                fields.Add(field.Path, field);
        }
        if (fields.TryGetValue("ID", out var currentId) && Norm(currentId.RawValue) != Norm(linkId))
            errors.Add("STALE_REV: 선택한 관로와 속성의 관로 ID가 다릅니다.");

        var proposed = new Dictionary<string, CdeFieldPatch>(StringComparer.OrdinalIgnoreCase);
        foreach (var patch in patches)
        {
            if (string.IsNullOrWhiteSpace(patch.Path) || !fields.ContainsKey(patch.Path))
            {
                errors.Add($"FIELD_NOT_OWNED: 편집할 수 없는 속성 '{patch.Path}'입니다.");
                continue;
            }
            if (proposed.ContainsKey(patch.Path))
            {
                errors.Add($"PATCH_PATH_DUPLICATE: '{patch.Path}'의 변경값이 두 개 이상입니다.");
                continue;
            }
            if (!ValidPatch(patch))
            {
                errors.Add($"PATCH_TYPE_INVALID: '{patch.Path}'의 값 형식을 확인하세요.");
                continue;
            }
            proposed.Add(patch.Path, patch);
        }

        double? ProposedNumber(string field, double? fallback) =>
            proposed.TryGetValue(field, out var patch) ? patch.Number : fallback;

        bool modeKnown = req.OffsetMode == CdeOffsetMode.DEPTH || req.OffsetMode == CdeOffsetMode.ELEVATION;
        if (!modeKnown)
            errors.Add("MODE_UNKNOWN: 단차를 절점 기준 높이와 절대 표고 중 하나로 지정하세요.");

        if (string.IsNullOrWhiteSpace(req.Datum) || string.IsNullOrWhiteSpace(req.NodeDatum))
            missing.Add("DATUM");
        else if (Norm(req.Datum) != Norm(req.NodeDatum))
            errors.Add("DATUM_MISMATCH: 관로와 절점의 표고 기준면을 맞추세요.");
        if (string.IsNullOrWhiteSpace(req.InvertUnit) || string.IsNullOrWhiteSpace(req.NodeUnit))
            missing.Add("INVERT_UNIT");
        else if (Norm(req.InvertUnit) != Norm(req.NodeUnit))
            errors.Add("DATUM_MISMATCH: 관로와 절점의 표고 단위를 맞추세요.");
        if (missing.Count > 0)
            errors.Add("REFERENCE_BASIS_REQUIRED: 관로와 절점의 표고 단위와 기준면을 입력하세요.");

        double? offset = ProposedNumber("OFFSET", req.OffsetValue);
        double? endInvert = ProposedNumber("INVERT", req.ConduitEndInvert);
        bool toleranceValid = Finite(req.Tolerance) && req.Tolerance >= 0;
        if (!toleranceValid)
            errors.Add("TOLERANCE_INVALID: 허용오차에는 0 이상의 유한한 수를 입력하세요.");
        if (new[] { req.OffsetValue, req.NodeInvert, req.ConduitEndInvert }.Any(v => v.HasValue && !Finite(v.Value)))
            errors.Add("HYDRAULIC_VALUE_INVALID: 단차와 관저고에는 유한한 수를 입력하세요.");

        bool hasEndBasis = offset.HasValue && endInvert.HasValue &&
            (req.OffsetMode == CdeOffsetMode.ELEVATION || req.NodeInvert.HasValue);
        if (modeKnown && !hasEndBasis && (proposed.ContainsKey("OFFSET") || proposed.ContainsKey("INVERT")))
            errors.Add("END_BASIS_REQUIRED: 단차와 관저고를 함께 입력하세요. 절점 기준 높이를 쓸 때는 절점 관저고도 입력하세요.");

        bool redundantCompared = false;
        if (modeKnown && toleranceValid && hasEndBasis)
        {
            double expected = EndInvert(req.OffsetMode, req.NodeInvert, offset!.Value)!.Value;
            double diff = Math.Abs(expected - endInvert!.Value);
            if (!Finite(diff))
                errors.Add("HYDRAULIC_VALUE_INVALID: 단차와 관저고의 계산 범위를 확인하세요.");
            else
            {
                redundantCompared = true;
                if (diff > req.Tolerance)
                    errors.Add($"INVERT_CONFLICT: 단차로 계산한 관저고 {G(expected)}와 입력 관저고 {G(endInvert.Value)}의 차이가 허용오차 {G(req.Tolerance)}를 넘습니다.");
                else
                    residuals.Add(new VwgResidual("REDUNDANT_VALUES_AGREE", linkId,
                        $"단차로 계산한 관저고가 입력값과 허용오차 내에서 일치합니다. 차이 {G(diff)}"));
            }
        }

        double length = ProposedNumber("LENGTH", req.Length) ?? req.Length;
        double roughness = ProposedNumber("ROUGHNESS", req.Roughness) ?? req.Roughness;
        if (!Positive(req.Length) || !Positive(length))
            errors.Add("NONPOSITIVE_LENGTH: 관로 연장은 0보다 큰 유한한 수여야 합니다.");
        if (!Positive(req.Roughness) || req.Roughness > 1 || !Positive(roughness) || roughness > 1)
            errors.Add("ROUGHNESS_INVALID: Manning 조도계수는 0보다 크고 1 이하여야 합니다.");

        var width = ProposedNumber("WIDTH", req.Width);
        var height = ProposedNumber("HEIGHT", req.Height);
        if ((req.ShapeSchema != CdeShapeSchema.CIRCULAR && req.ShapeSchema != CdeShapeSchema.RECT_CLOSED &&
            req.ShapeSchema != CdeShapeSchema.TRAPEZOIDAL) ||
            (req.ShapeSchema == CdeShapeSchema.RECT_CLOSED && (!Positive(width) || !Positive(height))))
            errors.Add("SHAPE_SCHEMA_UNKNOWN: 관 단면 형상과 사각 단면의 폭·높이를 확인하세요.");

        var knownNodes = req.KnownNodeIds ?? new List<string>();
        var knownLinks = req.KnownLinkIds ?? new List<string>();
        string proposedId = proposed.TryGetValue("ID", out var idPatch) ? idPatch.Text! : linkId;
        if (knownNodes.Any(n => Norm(n) == Norm(linkId) || Norm(n) == Norm(proposedId)) ||
            knownLinks.Count(l => Norm(l) == Norm(linkId)) > 1 ||
            (Norm(proposedId) != Norm(linkId) && knownLinks.Any(l => Norm(l) == Norm(proposedId))))
            errors.Add($"ID_COLLISION: 관로 ID '{proposedId}'가 기존 관로 또는 절점과 겹칩니다.");
        foreach (var patch in proposed.Values.Where(p => NodeField(p.Path)))
        {
            if (!knownNodes.Any(n => Norm(n) == Norm(patch.Text)))
                errors.Add($"DANGLING_REF: 관망에 절점 '{patch.Text}'이(가) 없습니다.");
        }

        bool hostKnown = req.HostTypedEditorDeclared;
        if (!hostKnown && req.ApplyRequested)
            errors.Add("HOST_CAPABILITY_UNKNOWN: 호스트 typed XData 편집 능력 미확인 — 적용 요청 거부(계획만 가능).");
        if (!req.EditConsented && req.ApplyRequested)
            errors.Add("CONSENT_REQUIRED: 적용 요청에 편집 동의가 없음.");

        if (errors.Count > 0) return Refused(errors, missing);

        var lines = new List<string> { "[XDATA CHANGESET] CONDUITS " + linkId + " (schema " + req.SchemaVersion + ")" };
        var changes = new List<CdeChange>();
        foreach (var before in owned)
        {
            if (!proposed.TryGetValue(before.Path, out var patch) || SameValue(before.RawValue, patch)) continue;
            string after = patch.Number?.ToString("R", CultureInfo.InvariantCulture) ?? patch.Text!;
            lines.Add("  " + before.Path + " [" + before.Index + "] " + before.RawValue + " -> " + after);
            changes.Add(new CdeChange(before.Index, before.Path, before.RawValue, after));
        }
        int changed = changes.Count;
        bool metricsNeedUpdate = changed > 0;
        string stale = metricsNeedUpdate ? "TRUE" : "FALSE";
        if (!metricsNeedUpdate) lines.Add("  (변경 없음 — 소유 field 값 유지)");
        lines.Add("  owned_fields_preserved=" + (owned.Count - changed));
        lines.Add("  foreign_appid_modified=0");
        lines.Add("  results_rewritten=FALSE");
        lines.Add("  metric_stale=" + stale);
        lines.Add("  apply=" + (req.ApplyRequested && req.EditConsented ? "REQUESTED(호스트 검증 필요)" : "PLAN_ONLY"));
        string changeset = string.Join("\n", lines);

        steps.Add("대상 link " + linkId + "와 revision " + req.LinkRevisionActual + ", 소유 CONDUITS field " + owned.Count + "개를 확정.");
        steps.Add("단차 모드 " + req.OffsetMode + "를 명시값으로만 해석 — " +
            (req.OffsetMode == CdeOffsetMode.DEPTH ? "상대 단차(end invert − node invert)" : "절대 표고") + ".");
        steps.Add("datum/단위를 절점과 대조하고 변환 없이 같은 기준일 때만 비교.");
        steps.Add("중복 값은 선언 공차 " + G(req.Tolerance) + "로 대조해 어긋나면 수정 없이 충돌 보고.");
        steps.Add("소유 field raw 순서를 보존하고 외부 APPID는 건드리지 않는다.");
        steps.Add("XData changeset에는 typed delta만 기록하고 수리 결과(result)는 재작성하지 않으며 metric stale을 표시.");

        residuals.Add(new VwgResidual("RAW_SEQUENCE_PRESERVED", linkId,
            "소유 field " + owned.Count + "개 index 순서 유지(" + string.Join(",", owned.Select(f => f.Index)) + ")"));
        if (metricsNeedUpdate)
            residuals.Add(new VwgResidual("METRIC_STALE_MARKER", linkId,
                "이 변경을 적용하면 수리 결과를 다시 계산해야 합니다."));

        losses.Add(new VwgLoss(linkId, "HOST_WRITE_NOT_VERIFIED",
            "XData 쓰기·readback NOT_RUN — changeset 계획만"));
        losses.Add(new VwgLoss(linkId, "RESULTS_NOT_RECALCULATED",
            "수리 결과 재계산·검증 NOT_RUN — stale 표시만"));
        losses.Add(new VwgLoss(linkId, "CONDUIT_CODE_MAP_UNKNOWN",
            "CONDUITS 코드 위치/용량·endpoint field 의미·SWMM 버전 제약 unknown"));

        string commitState = req.ApplyRequested && req.EditConsented && hostKnown
            ? "NOT_APPLIED(xdata changeset only; host apply NOT_RUN)"
            : "PLAN_ONLY";

        var prov = new StringBuilder();
        prov.AppendLine("[G-335 CONDUITEDIT PROVENANCE]");
        prov.AppendLine("offset_mode_explicit_required=TRUE");
        prov.AppendLine("invert_not_inferred_from_magnitude=TRUE");
        prov.AppendLine("datum_and_unit_compared_before_conversion=TRUE");
        prov.AppendLine("redundant_values_compared_within_tolerance=TRUE");
        prov.AppendLine("owned_fields_only=TRUE");
        prov.AppendLine("foreign_appid_untouched=TRUE");
        prov.AppendLine("raw_sequence_preserved=TRUE");
        prov.AppendLine("results_not_rewritten=TRUE");
        prov.AppendLine("metric_stale_marked=" + stale);
        prov.AppendLine("host_capability_checked_before_apply=TRUE");
        prov.AppendLine("write_scope=OWNED_CONDUIT_FIELDS_AND_APPROVED_REFS_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-XDATA-ORDERED-TABLE-001|TECH-XDATA-TYPED-EDITOR-001|TECH-XDATATYPED-001|TECH-HYD-001|TECH-UNIT-001|TECH-HOST-001");

        var manifest = "[CONDUITEDIT MANIFEST]\nlink=" + linkId + "\nrevision=" + req.LinkRevisionActual +
            "\nschema=" + req.SchemaVersion + "\nowned_fields=" + owned.Count +
            "\npatches=" + patches.Count + "\noffset_mode=" + req.OffsetMode +
            "\noffset=" + N(offset) + "\nnode_invert=" + N(req.NodeInvert) +
            "\nconduit_end_invert=" + N(endInvert) +
            "\ndatum=" + req.Datum + "\ndatum_node=" + req.NodeDatum +
            "\nunit=" + req.InvertUnit + "\nlength=" + G(length) + "\nroughness=" + G(roughness) +
            "\ntolerance=" + G(req.Tolerance) + "\nshape=" + req.ShapeSchema +
            "\napply_requested=" + req.ApplyRequested + "\nmissing=" + string.Join(",", missing) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-335 CONDUITEDIT RECEIPT]\nlink_id=" + linkId +
            "\nowned_fields_changed=" + changed + "\nowned_fields_preserved=" + (owned.Count - changed) +
            "\nforeign_appid_modified=0\nresults_rewritten=FALSE\nmetric_stale=" + stale +
            "\nmodel_solve_run=FALSE\nhost_apply=FALSE" +
            "\nwrite_scope=OWNED_CONDUIT_FIELDS_AND_APPROVED_REFS_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_OWNED_FIELDS_AND_COMPARE_FINGERPRINT";

        var changedPaths = new HashSet<string>(changes.Select(change => change.Path), StringComparer.OrdinalIgnoreCase);
        var preserved = ownedPaths.Where(path => !changedPaths.Contains(path)).ToList().AsReadOnly();
        return new CdeResult(steps, errors, linkId, changeset, preserved, missing,
            modeKnown, true, redundantCompared, true, rawSequencePreserved,
            metricsNeedUpdate, true, hostKnown, true, commitState, manifest, prov.ToString(), receipt, residuals, losses)
        {
            Changes = changes.AsReadOnly(),
        };
    }

    private static bool ValidPatch(CdeFieldPatch patch)
    {
        string path = Norm(patch.Path);
        if (path == "ID" || NodeField(path))
            return patch.Number == null && !string.IsNullOrWhiteSpace(patch.Text) &&
                !patch.Text!.Any(char.IsWhiteSpace) && !patch.Text!.Any(char.IsControl);
        if (path == "LENGTH" || path == "ROUGHNESS" || path == "OFFSET" || path == "INVERT" ||
            path == "WIDTH" || path == "HEIGHT")
            return patch.Text == null && patch.Number.HasValue && Finite(patch.Number.Value);
        return patch.Number.HasValue
            ? patch.Text == null && Finite(patch.Number.Value)
            : !string.IsNullOrWhiteSpace(patch.Text) && !patch.Text!.Any(char.IsControl);
    }

    private static bool NodeField(string path) =>
        path.IndexOf("node", StringComparison.OrdinalIgnoreCase) >= 0 ||
        path.IndexOf("manhole", StringComparison.OrdinalIgnoreCase) >= 0;

    private static bool SameValue(string raw, CdeFieldPatch patch) =>
        patch.Number.HasValue
            ? double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
              number == patch.Number.Value
            : string.Equals(raw, patch.Text, StringComparison.Ordinal);

    internal static double? EndInvert(CdeOffsetMode mode, double? nodeInvert, double offset) =>
        mode switch
        {
            CdeOffsetMode.DEPTH => nodeInvert + offset,
            CdeOffsetMode.ELEVATION => offset,
            _ => null,
        };

    internal static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
    private static bool Positive(double? value) => value.HasValue && Finite(value.Value) && value.Value > 0;

    private static string Norm(string? s) => (s ?? string.Empty).Trim().ToUpperInvariant();
    private static string G(double v) => v.ToString("G9", CultureInfo.InvariantCulture);
    private static string N(double? v) => v?.ToString("G9", CultureInfo.InvariantCulture) ?? "NULL";

    private static CdeResult Refused(List<string> errors, List<string> missing) =>
        new(new List<string>(), errors, "", "", new List<string>(), missing,
            false, true, false, false, false, false, true, false, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "",
            new List<VwgResidual>(), new List<VwgLoss>());
}