using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum OdtMode { PLAN, DRAW }
public enum OdtAggregation { PER_RECORD, CONCAT_ALL }

public sealed record OdtField(string FieldId, string RawValue, string DataType);
public sealed record OdtRecord(string RecordId, IReadOnlyList<OdtField> Fields);
public sealed record OdtFormat(string Layer, double TextHeight, string Separator, string LinePrefix);
public sealed record OdtRawSnapshot(string RecordId, string FieldId, string RawValue, string DataType);

public sealed record OdtLabel(string TargetRecord, string Text, OdrPoint Anchor, string Binding, string Lineage);
public sealed record OdtDiagnostic(string RecordId, string Kind, string Detail);

public sealed record OdtRequest(
    string ExpectedRevision, string TableName, IReadOnlyList<OdtRecord> Records,
    IReadOnlyList<string> SelectedFieldIds, bool FieldsExplicit,
    OdrPoint Anchor, bool AnchorExplicit, double AnchorLineStep, OdtFormat Format, bool FormatExplicit,
    OdtAggregation Aggregation, bool AggregationExplicit, OdtMode Mode, bool DrawApproved);

public sealed record OdtResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<OdtLabel> Labels,
    IReadOnlyList<OdtRawSnapshot> RawSnapshots, IReadOnlyList<OdtDiagnostic> Diagnostics,
    bool LabelSeparateFromRaw, bool OdUnchanged, bool TextOutputOnly, bool LiveBindingSeparatePolicy,
    bool ExactCommandUnresolved, string CommitState, string Manifest, string Provenance, string Receipt);

public static class OdAttributeOutputEngine
{
    public static OdtResult Run(OdtRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var labels = new List<OdtLabel>();
        var raws = new List<OdtRawSnapshot>();
        var diags = new List<OdtDiagnostic>();
        var recs = req.Records ?? new List<OdtRecord>();
        var fieldIds = req.SelectedFieldIds ?? new List<string>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision))
            errors.Add("STALE_REVISION: 기대 revision 미지정 — OD 스냅샷 대조 불가.");
        if (string.IsNullOrWhiteSpace(req.TableName))
            errors.Add("UNSUPPORTED: 대상 OD 테이블 미지정.");
        if (!req.FieldsExplicit || fieldIds.Count == 0)
            errors.Add("UNSUPPORTED: 출력 필드 미선택 — 필드 추정 금지.");
        if (!req.AnchorExplicit) errors.Add("ANCHOR_UNSPECIFIED: 라벨 anchor 미명시 — 배치 창작 금지.");
        if (!req.FormatExplicit || req.Format == null || req.Format.TextHeight <= 0 || string.IsNullOrWhiteSpace(req.Format.Layer))
            errors.Add("UNSUPPORTED: 포맷/스타일(레이어·문자높이) 미지정.");
        if (recs.Count == 0) errors.Add("UNSUPPORTED: 선택 레코드 없음.");
        if (req.Aggregation == OdtAggregation.CONCAT_ALL && !req.AggregationExplicit)
            errors.Add("AGGREGATION_NOT_EXPLICIT: 다중 레코드 집계는 명시 선택이 있어야 함(기본은 레코드별 라벨).");
        if (req.Mode == OdtMode.DRAW && !req.DrawApproved)
            errors.Add("DRAW_CONSENT_REQUIRED: DRAW는 명시 동의 없이 실행 불가.");

        if (errors.Count > 0) return Refused(steps, errors, diags);

        steps.Add($"od속성출력({req.Mode}) · 테이블 '{req.TableName}' · 레코드 {recs.Count} · 필드 {fieldIds.Count}({string.Join(",", fieldIds)}) · 집계 {req.Aggregation}.");

        foreach (var r in recs)
            foreach (var fid in fieldIds)
            {
                var f = (r.Fields ?? new List<OdtField>()).FirstOrDefault(x => x.FieldId == fid);
                if (f == null)
                {
                    diags.Add(new OdtDiagnostic(r.RecordId, "FIELD_NOT_IN_RECORD", $"필드 '{fid}' 없음 — 해당 레코드 라벨에서 제외"));
                    continue;
                }
                raws.Add(new OdtRawSnapshot(r.RecordId, f.FieldId, f.RawValue, f.DataType));
            }

        string sep = string.IsNullOrEmpty(req.Format!.Separator) ? " / " : req.Format.Separator;

        if (req.Aggregation == OdtAggregation.CONCAT_ALL)
        {
            var parts = new List<string>();
            foreach (var r in recs)
            {
                var vals = raws.Where(x => x.RecordId == r.RecordId).Select(x => x.RawValue).ToList();
                if (vals.Count > 0) parts.Add((req.Format.LinePrefix ?? "") + string.Join(sep, vals));
            }
            labels.Add(new OdtLabel("AGGREGATE:" + string.Join("+", recs.Select(r => r.RecordId)),
                string.Join(" | ", parts), req.Anchor, "OD_TABLE:" + req.TableName,
                "ODAGG:" + req.TableName + "@" + req.ExpectedRevision + "->LABEL(records=" + recs.Count + ")"));
            steps.Add("명시 집계(CONCAT_ALL) — 레코드들을 하나의 라벨로 결합(집계는 명시 선택일 때만).");
        }
        else
        {
            for (int i = 0; i < recs.Count; i++)
            {
                var r = recs[i];
                var vals = raws.Where(x => x.RecordId == r.RecordId).Select(x => x.RawValue).ToList();
                if (vals.Count == 0) continue;
                var anchor = new OdrPoint(req.Anchor.X, req.Anchor.Y + i * req.AnchorLineStep, req.Anchor.Z);
                string text = (req.Format.LinePrefix ?? "") + string.Join(sep, vals);
                labels.Add(new OdtLabel(r.RecordId, text, anchor, "OD_TABLE:" + req.TableName,
                    "ODREC:" + r.RecordId + "@" + req.ExpectedRevision + "->LABEL"));
            }
            steps.Add($"레코드별 라벨 {labels.Count}건 · anchor 간격 {req.AnchorLineStep:G4} · 포맷과 배치(anchor/pose) 분리 적용.");
        }

        steps.Add($"raw typed snapshot {raws.Count}건 별도 보존 · **파생 라벨은 원시 OD 값과 별개** · OD 원본 불변(텍스트 출력만).");

        string commitState = req.Mode == OdtMode.DRAW ? "PLANNED_DRAW(text labels only)" : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-301 od속성출력 PROVENANCE]");
        prov.AppendLine("derived_label_separate_from_raw_value=TRUE");
        prov.AppendLine("per_record_default_aggregation_explicit_only=TRUE");
        prov.AppendLine("format_and_anchor_pose_separated=TRUE");
        prov.AppendLine("od_original_unchanged=TRUE");
        prov.AppendLine("text_output_only=TRUE");
        prov.AppendLine("update_live_binding=SEPARATE_POLICY(미지원)");
        prov.AppendLine("exact_command_and_layout=UNRESOLVED(미정 배치/명령 창작 금지)");
        prov.AppendLine("candidate_contract=PROPOSED-ODLABEL-001(미확정)");

        var manifest = "[ODATTROUTPUT MANIFEST]\nmode=" + req.Mode + "\ntable=" + req.TableName +
            "\nrecords=" + recs.Count + "\nfields=" + fieldIds.Count + "\nlabels=" + labels.Count +
            "\nraw_snapshots=" + raws.Count + "\naggregation=" + req.Aggregation +
            "\nanchor=(" + req.Anchor.X.ToString("F3", CultureInfo.InvariantCulture) + "," +
            req.Anchor.Y.ToString("F3", CultureInfo.InvariantCulture) + "," + req.Anchor.Z.ToString("F3", CultureInfo.InvariantCulture) + ")" +
            "\nanchor_line_step=" + req.AnchorLineStep.ToString("G4", CultureInfo.InvariantCulture) +
            "\nstyle=" + req.Format.Layer + "/" + req.Format.TextHeight.ToString("G4", CultureInfo.InvariantCulture) +
            "\nseparator='" + sep + "'\ndiagnostics=" + diags.Count;

        var receipt = "[G-301 od속성출력 RECEIPT]\nplanned_labels=" + labels.Count +
            "\nwrite_scope=NEW_TEXT_LABELS_ONLY" +
            "\nod_modified=FALSE\ntext_output_only=TRUE\nlive_binding_created=FALSE" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=REMOVE_CREATED_LABELS_BY_RECEIPT(OD 원본 보존)";

        return new OdtResult(steps, errors, labels, raws, diags, true, true, true, true, true,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static OdtResult Refused(List<string> steps, List<string> errors, List<OdtDiagnostic> diags) =>
        new(steps, errors, new List<OdtLabel>(), new List<OdtRawSnapshot>(), diags, true, true, true, true, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}