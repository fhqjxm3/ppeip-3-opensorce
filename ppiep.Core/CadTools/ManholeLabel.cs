using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum MhMode { PLAN, DRAW }
public enum MhRole { UNASSIGNED, MANHOLE_NO, WIDTH_DIM, ELEVATION }

public sealed record MhField(string FieldId, string? Value, bool IsNumeric);
public sealed record MhRecord(string RecordId, string RawIdentifier, IReadOnlyList<MhField> Fields);
public sealed record MhManhole(string ManholeRef, string Revision, IReadOnlyList<MhRecord> Records);
public sealed record MhRoleMap(string FieldId, MhRole Role);
public sealed record MhBlockDef(string BlockName, string Layer, double TextHeight);

public sealed record MhFieldProvenance(string Label, string Source, string Value, string Note);
public sealed record MhLabel(string ManholeRef, string Text, string WidthText, string ElevationText, string Lineage);
public sealed record MhUnmapped(string ManholeRef, string FieldId, string Value);
public sealed record MhDiagnostic(string ManholeRef, string Kind, string Detail);

public sealed record MhRequest(
    string ExpectedRevision, IReadOnlyList<MhManhole> Manholes, IReadOnlyList<MhRoleMap> RoleMap,
    bool OdSupported, bool RoleMapExplicit, bool DatumSpecified, string DatumText, string UnitText,
    MhBlockDef? Block, MhMode Mode, bool DrawApproved);

public sealed record MhResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<MhLabel> Labels,
    IReadOnlyList<MhUnmapped> Unmapped, IReadOnlyList<MhFieldProvenance> Provenance,
    IReadOnlyList<MhDiagnostic> Diagnostics, bool SameDimensionDifferentRole,
    bool BlockCandidateReported, bool PhysicalManholeAsserted, bool OdUnchanged, bool DatumUnknown,
    string CommitState, string Manifest, string ProvenanceText, string Receipt);

public static class ManholeLabelEngine
{
    public static MhResult Run(MhRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var labels = new List<MhLabel>();
        var unmapped = new List<MhUnmapped>();
        var prov = new List<MhFieldProvenance>();
        var diags = new List<MhDiagnostic>();
        var mans = req.Manholes ?? new List<MhManhole>();
        var maps = req.RoleMap ?? new List<MhRoleMap>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision))
            errors.Add("STALE_REVISION: 기대 revision 미지정 — source revision 대조 불가.");
        if (!req.OdSupported)
            errors.Add("OD_UNSUPPORTED: ObjectTable(OD) 지원 미확정 — 맨홀 라벨 생성 금지.");
        if (!req.RoleMapExplicit || maps.Count == 0)
            errors.Add("FIELD_ROLE_UNRESOLVED: 필드 의미 역할(semantic roles) 미명시 — 역할 추정 금지.");
        if (maps.Any(m => m.Role == MhRole.UNASSIGNED))
            errors.Add("FIELD_ROLE_UNRESOLVED: 역할 미배정 필드 존재 — 명시 역할 필요.");
        var dupRole = maps.GroupBy(m => m.FieldId).Any(g => g.Select(x => x.Role).Distinct().Count() > 1);
        if (dupRole)
            errors.Add("FIELD_ROLE_CONFLICT: 같은 필드가 둘 이상 역할로 매핑됨 — 치수/표고 혼입 금지.");
        if (req.Mode == MhMode.DRAW && !req.DrawApproved)
            errors.Add("DRAW_CONSENT_REQUIRED: DRAW는 명시 동의 없이 실행 불가.");
        if (mans.Count == 0) errors.Add("UNSUPPORTED: 선택 CAD 객체 없음.");

        if (errors.Count > 0) return Refused(steps, errors, diags);

        bool datumUnknown = !req.DatumSpecified;
        bool sameDimDiffRole = false;
        int ambiguous = 0;
        var roleOf = maps.ToDictionary(m => m.FieldId, m => m.Role);
        string roleList = string.Join(",", maps.Select(m => m.FieldId + "=" + m.Role));

        steps.Add($"맨홀라벨({req.Mode}) · 선택 {mans.Count} · 역할 {roleList} · datum {(datumUnknown ? "UNKNOWN(raw 표시)" : req.DatumText)} · 블록 {(req.Block == null ? "없음" : req.Block.BlockName)}.");

        foreach (var mh in mans)
        {
            var recs = mh.Records ?? new List<MhRecord>();
            if (recs.Count != 1)
            {
                ambiguous++;
                diags.Add(new MhDiagnostic(mh.ManholeRef, "AMBIGUOUS_RECORD", $"OD record {recs.Count}건 — 1:1 매칭 실패로 라벨 미생성"));
                continue;
            }
            var rec = recs[0];
            var fields = rec.Fields ?? new List<MhField>();

            string? no = null, width = null, elev = null;
            foreach (var f in fields)
            {
                if (!roleOf.TryGetValue(f.FieldId, out var role))
                {
                    unmapped.Add(new MhUnmapped(mh.ManholeRef, f.FieldId, f.Value ?? ""));
                    continue;
                }
                switch (role)
                {
                    case MhRole.MANHOLE_NO: no = f.Value; break;
                    case MhRole.WIDTH_DIM: width = f.Value; break;
                    case MhRole.ELEVATION: elev = f.Value; break;
                }
            }

            if (string.IsNullOrWhiteSpace(no))
            {
                diags.Add(new MhDiagnostic(mh.ManholeRef, "FIELD_MISSING", "맨홀번호(역할 MANHOLE_NO) 값 없음 — 라벨 미생성"));
                continue;
            }

            if (!string.IsNullOrWhiteSpace(width) && !string.IsNullOrWhiteSpace(elev)
                && string.Equals((width ?? "").Trim(), (elev ?? "").Trim(), StringComparison.Ordinal))
            {
                sameDimDiffRole = true;
                diags.Add(new MhDiagnostic(mh.ManholeRef, "SAME_VALUE_DIFFERENT_ROLE",
                    $"가로 '{width}' 와 고도 '{elev}' 값이 동일 — 역할은 다르므로 치수/표고 표기를 분리 유지"));
            }

            string widthText = string.IsNullOrWhiteSpace(width) ? "" : width!.Trim() + (req.UnitText.Length > 0 ? " " + req.UnitText : "");
            string elevText;
            if (string.IsNullOrWhiteSpace(elev)) elevText = "";
            else if (datumUnknown)
            {
                elevText = elev!.Trim() + " (raw·datum unknown)";
                diags.Add(new MhDiagnostic(mh.ManholeRef, "UNKNOWN_DATUM", "datum 미확정 — 고도는 raw 텍스트로만 표시(변환 없음)"));
            }
            else elevText = elev!.Trim() + " (" + req.DatumText + ")";

            var parts = new List<string> { no!.Trim() };
            if (widthText.Length > 0) parts.Add("가로 " + widthText);
            if (elevText.Length > 0) parts.Add("고도 " + elevText);
            string text = string.Join(" / ", parts);

            labels.Add(new MhLabel(mh.ManholeRef, text, widthText, elevText,
                "MANHOLE:" + mh.ManholeRef + "@" + req.ExpectedRevision + "->LABEL(rec=" + rec.RawIdentifier + ")"));

            prov.Add(new MhFieldProvenance("맨홀번호", "OD:" + rec.RecordId + "/" + maps.First(x => x.Role == MhRole.MANHOLE_NO).FieldId, no.Trim(), "역할 MANHOLE_NO"));
            if (width != null)
                prov.Add(new MhFieldProvenance("가로치수", "OD:" + rec.RecordId + "/" + maps.First(x => x.Role == MhRole.WIDTH_DIM).FieldId, width.Trim(), "역할 WIDTH_DIM(표고와 분리)"));
            if (elev != null)
                prov.Add(new MhFieldProvenance("고도", "OD:" + rec.RecordId + "/" + maps.First(x => x.Role == MhRole.ELEVATION).FieldId, elev.Trim(),
                    datumUnknown ? "역할 ELEVATION · datum UNKNOWN → raw 표시만" : "역할 ELEVATION · datum " + req.DatumText));
        }

        steps.Add($"라벨 {labels.Count}건 · unmapped 필드 {unmapped.Count}건 · 진단 {diags.Count}건 · OD 원본 불변.");
        if (unmapped.Count > 0)
            steps.Add($"unmapped report: {string.Join("; ", unmapped.Select(u => u.ManholeRef + "/" + u.FieldId))} — 역할 미지정으로 라벨에서 제외(원문 보존).");
        if (req.Block != null)
        {
            steps.Add($"블록 후보 '{req.Block.BlockName}'(레이어 {req.Block.Layer}) — **블록 원점 UNRESOLVED**, style은 물리 맨홀과 분리(물리 연결 확정 없음).");
            diags.Add(new MhDiagnostic("-", "BLOCK_ORIGIN_UNRESOLVED", "블록 원점 미확정(unknowns) — 삽입 위치는 명시 입력 필요"));
        }

        string commitState = req.Mode == MhMode.DRAW ? "PLANNED_DRAW(label/optional block only)" : "NOT_APPLIED(plan only)";

        var provText = new StringBuilder();
        provText.AppendLine("[G-296 맨홀라벨 PROVENANCE]");
        provText.AppendLine("od_original_unchanged=TRUE");
        provText.AppendLine("field_roles_explicit=TRUE");
        provText.AppendLine("width_and_elevation_roles_separated=TRUE");
        provText.AppendLine("datum_unknown_raw_text_only=" + (datumUnknown ? "TRUE" : "FALSE"));
        provText.AppendLine("unmapped_fields_reported=TRUE");
        provText.AppendLine("block_style_separate_from_physical_manhole=TRUE");
        provText.AppendLine("physical_connection_asserted=FALSE");
        provText.AppendLine("unknowns=WIDTH_ELEV_MIX_SEMANTICS|BLOCK_ORIGIN|FIELD_MAPPING");
        provText.AppendLine("candidate_contract=34-CAND-02B-LABEL(미확정)");

        var manifest = "[MANHOLELABEL MANIFEST]\nmode=" + req.Mode + "\nmanholes=" + mans.Count +
            "\nlabels=" + labels.Count + "\nunmapped=" + unmapped.Count + "\nambiguous=" + ambiguous +
            "\ndiagnostics=" + diags.Count + "\nroles=" + maps.Count +
            "\ndatum=" + (datumUnknown ? "UNKNOWN" : req.DatumText) + "\nunit=" + req.UnitText +
            "\nblock=" + (req.Block == null ? "NONE" : req.Block.BlockName + "@" + req.Block.Layer +
                " h=" + req.Block.TextHeight.ToString("G4", CultureInfo.InvariantCulture));

        var receipt = "[G-296 맨홀라벨 RECEIPT]\nplanned_labels=" + labels.Count +
            "\nplanned_blocks=" + (req.Block == null ? 0 : labels.Count) +
            "\nwrite_scope=NEW_LABEL_AND_OPTIONAL_BLOCK_ONLY" +
            "\nod_modified=FALSE\nphysical_manhole_asserted=FALSE\nbim_asserted=FALSE" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=REMOVE_CREATED_LABEL_OR_BLOCK_BY_RECEIPT(OD 원본 보존)";

        return new MhResult(steps, errors, labels, unmapped, prov, diags, sameDimDiffRole,
            req.Block != null, false, true, datumUnknown, commitState, manifest, provText.ToString(), receipt);
    }

    private static MhResult Refused(List<string> steps, List<string> errors, List<MhDiagnostic> diags) =>
        new(steps, errors, new List<MhLabel>(), new List<MhUnmapped>(), new List<MhFieldProvenance>(), diags,
            false, false, false, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}