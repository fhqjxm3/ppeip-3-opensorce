using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum PilMode { PLAN, DRAW }
public enum PilDirectionRole { UNSET, FROM_TO, TO_FROM }

public sealed record PilField(string FieldId, string? Value, bool IsNumeric);
public sealed record PilOdRecord(string RecordId, string RawIdentifier, IReadOnlyList<PilField> Fields, bool? StartEndInverted);
public sealed record PilPipe(string PipeRef, string Revision, IReadOnlyList<PilOdRecord> Records);

public sealed record PilMapping(string PipeNumberFieldId, string InvertFieldId, bool DatumSpecified, string DatumText,
    string UnitText, PilDirectionRole DirectionRole, double TextHeight, string Layer);

public sealed record PilFieldProvenance(string FieldName, string Source, string Value, string Note);
public sealed record PilLabel(string PipeRef, string Text, OdrPoint Position, string DirectionArrow,
    bool NumberingInverted, string Lineage);
public sealed record PilDiagnostic(string PipeRef, string Kind, string Detail);

public sealed record PilRequest(
    string ExpectedRevision, IReadOnlyList<PilPipe> Pipes, PilMapping Mapping, PilMode Mode,
    bool OdSupported, bool MappingExplicit, bool DatumExplicit, bool DirectionExplicit,
    bool MappingIsUnknownObserved, bool DrawApproved);

public sealed record PilResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<PilLabel> Labels,
    IReadOnlyList<PilFieldProvenance> Provenance, IReadOnlyList<PilDiagnostic> Diagnostics,
    bool OdReadOnly, bool GeometryDirectionUnchanged, bool FlowInferred, bool DatumUnknown,
    string CommitState, string Manifest, string ProvenanceText, string Receipt);

public static class PipeLabelEngine
{
    public static PilResult Run(PilRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var labels = new List<PilLabel>();
        var prov = new List<PilFieldProvenance>();
        var diags = new List<PilDiagnostic>();
        var pipes = req.Pipes ?? new List<PilPipe>();
        var map = req.Mapping;

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision))
            errors.Add("STALE_REVISION: 기대 revision 미지정 — source revision 대조 불가.");
        if (!req.OdSupported)
            errors.Add("OD_UNSUPPORTED: ObjectTable(OD) 지원 미확정 — ZWCAD OD 지원 여부 UNKNOWN, 라벨 생성 금지.");
        if (!req.MappingExplicit || map == null)
            errors.Add("UNSUPPORTED: 관번호/관저고 필드 mapping 미명시 — 신규 기본값 채택 금지.");
        if (map != null && (string.IsNullOrWhiteSpace(map.PipeNumberFieldId)))
            errors.Add("UNSUPPORTED: 관번호 필드 ID 없음.");
        if (map != null && (map.TextHeight <= 0 || string.IsNullOrWhiteSpace(map.Layer)))
            errors.Add("UNSUPPORTED: 스타일(문자 높이/레이어) 미지정.");
        if (req.Mode == PilMode.DRAW && !req.DrawApproved)
            errors.Add("DRAW_CONSENT_REQUIRED: DRAW는 명시 동의 없이 실행 불가.");
        if (pipes.Count == 0) errors.Add("UNSUPPORTED: 선택 CAD 객체 없음.");

        if (req.MappingIsUnknownObserved)
            steps.Add("MAPPING_UNKNOWN_OBSERVED: 매핑이 미확인 상태로 관측됨 — 표기에 미확인 표시(자동 추정 금지).");
        if (errors.Count > 0) return Refused(steps, errors, diags);

        bool datumUnknown = !map!.DatumSpecified || !req.DatumExplicit;
        bool flowInferred = false;
        int ambiguous = 0;

        steps.Add($"Pipe라벨({req.Mode}) · 선택 객체 {pipes.Count} · 관번호 필드 '{map.PipeNumberFieldId}' · 관저고 필드 '{map.InvertFieldId}' · datum {(datumUnknown ? "UNKNOWN(원문 표시만)" : map.DatumText)} · 방향 role {(map.DirectionRole == PilDirectionRole.UNSET ? "UNSET(흐름 추론 금지)" : map.DirectionRole.ToString())}.");

        foreach (var pipe in pipes)
        {
            var recs = pipe.Records ?? new List<PilOdRecord>();
            if (recs.Count != 1)
            {
                ambiguous++;
                diags.Add(new PilDiagnostic(pipe.PipeRef, "AMBIGUOUS_RECORD",
                    $"OD record {recs.Count}건 — 1:1 매칭 실패로 라벨 미생성"));
                continue;
            }
            var rec = recs[0];
            if (string.IsNullOrWhiteSpace(rec.RawIdentifier))
                diags.Add(new PilDiagnostic(pipe.PipeRef, "RAW_IDENTIFIER_MISSING", "raw 식별자 없음 — 계보 추적 불가 기록"));

            var numField = rec.Fields?.FirstOrDefault(f => f.FieldId == map.PipeNumberFieldId);
            var invField = rec.Fields?.FirstOrDefault(f => f.FieldId == map.InvertFieldId);
            if (numField == null || string.IsNullOrWhiteSpace(numField.Value))
            {
                diags.Add(new PilDiagnostic(pipe.PipeRef, "FIELD_MISSING", $"관번호 필드 '{map.PipeNumberFieldId}' 값 없음 — 라벨 미생성"));
                continue;
            }

            string number = numField.Value!.Trim();
            string invertText;
            if (datumUnknown)
            {
                invertText = invField?.Value == null ? "" : invField.Value.Trim() + " (raw·datum unknown)";
            }
            else
            {
                invertText = invField?.Value == null ? "" : invField.Value.Trim() + " " + (map.UnitText ?? "");
            }

            string direction = "NONE";
            if (map.DirectionRole == PilDirectionRole.FROM_TO) direction = "FROM→TO";
            else if (map.DirectionRole == PilDirectionRole.TO_FROM) direction = "TO→FROM";
            else diags.Add(new PilDiagnostic(pipe.PipeRef, "DIRECTION_ROLE_UNSET",
                "방향 source role 미지정 — 화살표 미생성(흐름 추론 금지)"));

            bool inverted = rec.StartEndInverted == true;
            string text = invertText.Length > 0 ? number + " / " + invertText : number;

            var anchor = new OdrPoint(0, 0, 0);
            labels.Add(new PilLabel(pipe.PipeRef, text, anchor, direction, inverted,
                "PIPE:" + pipe.PipeRef + "@" + req.ExpectedRevision + "->LABEL(rec=" + rec.RawIdentifier + ")"));

            prov.Add(new PilFieldProvenance("관로번호", "OD:" + rec.RecordId + "/" + map.PipeNumberFieldId, number, "raw 식별자 유지"));
            if (invField != null)
                prov.Add(new PilFieldProvenance("관저고", "OD:" + rec.RecordId + "/" + map.InvertFieldId, invField.Value ?? "",
                    datumUnknown ? "datum UNKNOWN → raw 표시만(변환 없음)" : "datum " + map.DatumText + " 기준"));
            prov.Add(new PilFieldProvenance("방향", "ROLE:" + map.DirectionRole, direction,
                map.DirectionRole == PilDirectionRole.UNSET ? "role 미지정 — 흐름 추론 금지" : "명시 role만 사용"));
            prov.Add(new PilFieldProvenance("start/end invert", "OD:" + rec.RecordId + "/StartEndInverted",
                inverted ? "TRUE" : "FALSE", "numbering에만 적용 · geometry 방향 불변"));
        }

        steps.Add($"라벨 {labels.Count}건 · 진단 {diags.Count}건(ambiguous {ambiguous}) · per-field provenance {prov.Count}건 · OD 읽기 전용.");
        if (datumUnknown) steps.Add("datum 미확정 — 관저고는 **raw 텍스트로만** 표시(단위 변환·기준 추정 없음).");
        steps.Add("start/end invert는 numbering에만 적용되고 **geometry 방향은 불변** — 두 개념 분리 기록.");

        string commitState = req.Mode == PilMode.DRAW ? "PLANNED_DRAW(label/block only)" : "NOT_APPLIED(plan only)";

        var provText = new StringBuilder();
        provText.AppendLine("[G-295 Pipe라벨 PROVENANCE]");
        provText.AppendLine("od_read_only=TRUE");
        provText.AppendLine("cardinality_one_to_one_required=TRUE");
        provText.AppendLine("raw_identifier_preserved=TRUE");
        provText.AppendLine("start_end_invert_separate_from_geometry_direction=TRUE");
        provText.AppendLine("datum_unknown_raw_text_only=TRUE");
        provText.AppendLine("flow_direction_never_inferred=TRUE");
        provText.AppendLine("per_field_provenance=TRUE");
        provText.AppendLine("unknowns=ZWCAD_OD_UNRESOLVED|FIELD_MAPPING_UNRESOLVED|ARROW_DIRECTION_UNRESOLVED");
        provText.AppendLine("candidate_contract=34-CAND-02B-LABEL(미확정)");

        var manifest = "[PIPELABEL MANIFEST]\nmode=" + req.Mode + "\npipes=" + pipes.Count +
            "\nlabels=" + labels.Count + "\nambiguous=" + ambiguous + "\ndiagnostics=" + diags.Count +
            "\npipe_number_field=" + map.PipeNumberFieldId + "\ninvert_field=" + map.InvertFieldId +
            "\ndatum=" + (datumUnknown ? "UNKNOWN" : map.DatumText) + "\nunit=" + (map.UnitText ?? "") +
            "\ndirection_role=" + map.DirectionRole + "\ntext_height=" + map.TextHeight.ToString("G4", CultureInfo.InvariantCulture) +
            "\nlayer=" + map.Layer + "\nod_supported=" + req.OdSupported;

        var receipt = "[G-295 Pipe라벨 RECEIPT]\nplanned_labels=" + labels.Count +
            "\nwrite_scope=NEW_LABEL_AND_SELECTED_BLOCK_ONLY" +
            "\nod_modified=FALSE\nphysical_connection_asserted=FALSE\nbim_asserted=FALSE" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=REMOVE_CREATED_LABELS_BY_RECEIPT(원본 OD/곡선 보존)";

        return new PilResult(steps, errors, labels, prov, diags, true, true, flowInferred, datumUnknown,
            commitState, manifest, provText.ToString(), receipt);
    }

    private static PilResult Refused(List<string> steps, List<string> errors, List<PilDiagnostic> diags) =>
        new(steps, errors, new List<PilLabel>(), new List<PilFieldProvenance>(), diags,
            true, true, false, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}