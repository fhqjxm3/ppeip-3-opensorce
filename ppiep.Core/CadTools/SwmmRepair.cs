using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum SwrSourceKind { TEXT, LINE, BLOCK }
public enum SwrSegmentProfile { UNSPECIFIED, OCCURRENCE_INDEX, INTERVAL }

public sealed record SwrRow(int RowIndex, string LinkId, string SegmentOccurrence, string LabelText);
public sealed record SwrSource(string SourceId, SwrSourceKind Kind, string LinkId, string SegmentOccurrence,
    IReadOnlyList<string> TagRoles, string LayerName, bool UserEdited);
public sealed record SwrPreset(string LabelLayer, string BlockLayer, string Frame, double TextHeight,
    IReadOnlyList<string> AllowedLayers);

public sealed record SwrManifestEntry(string LinkId, string SegmentOccurrence, string Status, string Detail);
public sealed record SwrPlanEntry(string SourceId, string RowKey, string Action, string Layer, string ReceiptLine);
public sealed record SwrDiagnostic(string Target, string Kind, string Detail);

public sealed record SwrRequest(
    string ExpectedWorkbookRevision, string WorkbookRevision,
    bool ColumnMapExplicit, string LinkIdColumn, string SegmentColumn, string LabelColumn,
    SwrSegmentProfile SegmentProfile, bool ProfileExplicit, SwrPreset Preset, bool PresetExplicit,
    IReadOnlyList<SwrRow> Rows, IReadOnlyList<SwrSource> Sources, IReadOnlyList<string> EditScopeLayers);

public sealed record SwrResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<SwrManifestEntry> Manifest,
    IReadOnlyList<SwrPlanEntry> Plan, IReadOnlyList<SwrDiagnostic> Diagnostics,
    int Matched, int Unmatched, int Ambiguous, bool MatchByTupleNotString, bool NoStationInference,
    bool WorkbookReadonly, bool PerObjectReceipt, string CommitState, string ManifestText,
    string Provenance, string Receipt);

public static class SwmmRepairEngine
{
    public static SwrResult Run(SwrRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var manifest = new List<SwrManifestEntry>();
        var plan = new List<SwrPlanEntry>();
        var diags = new List<SwrDiagnostic>();
        var rows = req.Rows ?? new List<SwrRow>();
        var sources = req.Sources ?? new List<SwrSource>();
        var scope = req.EditScopeLayers ?? new List<string>();
        var preset = req.Preset ?? new SwrPreset("", "", "", 0, new List<string>());

        if (string.IsNullOrWhiteSpace(req.ExpectedWorkbookRevision) || req.WorkbookRevision != req.ExpectedWorkbookRevision)
            errors.Add($"STALE_REV: workbook revision '{req.WorkbookRevision}' ≠ '{req.ExpectedWorkbookRevision}' — 재대조.");
        if (!req.ColumnMapExplicit || string.IsNullOrWhiteSpace(req.LinkIdColumn)
            || string.IsNullOrWhiteSpace(req.SegmentColumn) || string.IsNullOrWhiteSpace(req.LabelColumn))
            errors.Add("SEGMENT_ROLE_UNKNOWN: 열 역할 매핑(관번호/구간/라벨) 미명시 — 추정 금지.");
        if (!req.ProfileExplicit || req.SegmentProfile == SwrSegmentProfile.UNSPECIFIED)
            errors.Add("SEGMENT_ROLE_UNKNOWN: 구간 정의가 profile-bound인데 profile 미명시 — **자동 station 추론 금지**.");
        if (!req.PresetExplicit || string.IsNullOrWhiteSpace(preset.LabelLayer) || preset.TextHeight <= 0)
            errors.Add("UNSUPPORTED: 표현 preset(레이어/문자높이) 미지정.");
        var outOfScope = new[] { preset.LabelLayer, preset.BlockLayer }
            .Where(l => !string.IsNullOrWhiteSpace(l) &&
                (!scope.Contains(l) || (preset.AllowedLayers?.Count > 0 && !preset.AllowedLayers.Contains(l)))).ToList();
        if (outOfScope.Count > 0)
            errors.Add($"LAYER_CONFLICT: preset 레이어({string.Join(",", outOfScope)})가 edit scope 또는 허용 레이어 밖 — 쓰기 금지.");

        var dupKeys = rows.GroupBy(r => (Link: r.LinkId ?? "", Occ: r.SegmentOccurrence ?? ""))
            .Where(g => g.Count() > 1).Select(g => g.Key.Link + "/" + g.Key.Occ).ToList();
        if (dupKeys.Count > 0)
            errors.Add($"KEY_COLLISION: 동일 (link,구간) 키 중복({string.Join(",", dupKeys)}) — 행 순서·문자열 결합으로 해소 금지.");

        if (errors.Count > 0) return Refused(steps, errors, diags);

        steps.Add($"SwmmRepair(EDIT) · workbook rev {req.WorkbookRevision} · 열 {req.LinkIdColumn}/{req.SegmentColumn}/{req.LabelColumn} · 구간 profile {req.SegmentProfile} · 행 {rows.Count} · CAD source {sources.Count}.");

        var byTuple = sources.GroupBy(s => (s.LinkId, s.SegmentOccurrence))
            .ToDictionary(g => g.Key, g => g.ToList());

        int matched = 0, unmatched = 0, ambiguous = 0;
        foreach (var row in rows)
        {
            string key = row.LinkId + "/" + row.SegmentOccurrence;
            if (!byTuple.TryGetValue((row.LinkId, row.SegmentOccurrence), out var hits) || hits.Count == 0)
            {
                unmatched++;
                manifest.Add(new SwrManifestEntry(row.LinkId, row.SegmentOccurrence, "UNMATCHED",
                    "대응 CAD source 없음 — 생성 없음(원본 보존)"));
                diags.Add(new SwrDiagnostic(key, "MISSING_SOURCE", $"튜플({row.LinkId},{row.SegmentOccurrence})에 해당하는 CAD source 없음"));
                continue;
            }
            if (hits.Count > 1)
            {
                ambiguous++;
                manifest.Add(new SwrManifestEntry(row.LinkId, row.SegmentOccurrence, "AMBIGUOUS",
                    $"source {hits.Count}건 — 자동 선택 금지"));
                diags.Add(new SwrDiagnostic(key, "TAG_AMBIGUITY", $"동일 튜플 source {hits.Count}건 — Tag/객체 역할 해석 불가"));
                continue;
            }
            var src = hits[0];
            if (src.UserEdited)
            {
                ambiguous++;
                manifest.Add(new SwrManifestEntry(row.LinkId, row.SegmentOccurrence, "USER_EDIT_CONFLICT",
                    $"source '{src.SourceId}' 사용자 편집 — 덮어쓰기 금지"));
                diags.Add(new SwrDiagnostic(key, "USER_EDIT_CONFLICT", "사용자 편집 객체 충돌 — 수동 확인 필요"));
                continue;
            }
            if (src.Kind == SwrSourceKind.BLOCK && (src.TagRoles?.Count ?? 0) != 1)
            {
                ambiguous++;
                manifest.Add(new SwrManifestEntry(row.LinkId, row.SegmentOccurrence, "AMBIGUOUS",
                    $"블록 Tag 역할 후보 {src.TagRoles?.Count ?? 0}건 — 단일 역할 미확정"));
                diags.Add(new SwrDiagnostic(key, "TAG_AMBIGUITY", "블록 Tag 역할이 1개로 확정되지 않음"));
                continue;
            }

            matched++;
            manifest.Add(new SwrManifestEntry(row.LinkId, row.SegmentOccurrence, "MATCHED",
                $"source '{src.SourceId}' → 라벨 '{row.LabelText}'"));
            string layer = src.Kind == SwrSourceKind.BLOCK && !string.IsNullOrWhiteSpace(preset.BlockLayer)
                ? preset.BlockLayer : preset.LabelLayer;
            plan.Add(new SwrPlanEntry(src.SourceId, key, "UPDATE_LABEL", layer,
                "ROW:" + row.RowIndex + "|" + key + "->" + src.SourceId + "@" + req.WorkbookRevision + " label='" + row.LabelText + "'"));
        }

        steps.Add($"manifest: matched {matched} · unmatched {unmatched} · ambiguous/conflict {ambiguous} — **튜플 매칭**(연결 문자열·행 순서 미사용), 자동 station 추론 없음.");
        steps.Add($"계획 {plan.Count}건 · per-object receipt 기록 · workbook/수리값 읽기 전용·원본/무관 데이터 보존.");
        if (unmatched > 0 || ambiguous > 0)
            steps.Add("미해결 항목은 status 명시(unresolved status explicit) — 일괄 삭제·자동 재시도 금지.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-341 SwmmRepair PROVENANCE]");
        prov.AppendLine("match_by_tuple_not_concatenated_string=TRUE");
        prov.AppendLine("no_automatic_station_inference=TRUE");
        prov.AppendLine("per_object_typed_receipt=TRUE");
        prov.AppendLine("workbook_and_hydraulic_readonly=TRUE");
        prov.AppendLine("user_edit_conflict_preserved=TRUE");
        prov.AppendLine("unresolved_status_explicit=TRUE");
        prov.AppendLine("reuse=TECH-EXCEL-COMPOSITE-KEY-001|TECH-EXCEL-TABLE-SNAPSHOT-001|TECH-TAG-HEADER-MAP-001|TECH-LABEL-001|TECH-HOST-001");

        var manifestText = "[SWMMREPAIR MANIFEST]\nworkbook_rev=" + req.WorkbookRevision +
            "\ncolumns=" + req.LinkIdColumn + "/" + req.SegmentColumn + "/" + req.LabelColumn +
            "\nsegment_profile=" + req.SegmentProfile +
            "\nrows=" + rows.Count + "\nsources=" + sources.Count +
            "\nmatched=" + matched + "\nunmatched=" + unmatched + "\nambiguous=" + ambiguous +
            "\nplanned_updates=" + plan.Count + "\ndiagnostics=" + diags.Count +
            "\nmanifest_lines=" + string.Join(";", manifest.Select(m => m.LinkId + "/" + m.SegmentOccurrence + ":" + m.Status));

        var receipt = "[G-341 SwmmRepair RECEIPT]\nplanned_updates=" + plan.Count +
            "\nwrite_scope=OWNED_LABEL_OR_BLOCK_INSTANCES_AND_SCOPED_LAYERS_ONLY" +
            "\nworkbook_modified=FALSE\nhydraulic_modified=FALSE\nbulk_delete_performed=FALSE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=RETAIN_ORIGINAL_AND_USER_EDITS_RECONCILE_BEFORE_RETRY";

        return new SwrResult(steps, errors, manifest, plan, diags, matched, unmatched, ambiguous,
            true, true, true, true, "NOT_APPLIED(plan only)", manifestText, prov.ToString(), receipt);
    }

    private static SwrResult Refused(List<string> steps, List<string> errors, List<SwrDiagnostic> diags) =>
        new(steps, errors, new List<SwrManifestEntry>(), new List<SwrPlanEntry>(), diags, 0, 0, 0,
            true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}