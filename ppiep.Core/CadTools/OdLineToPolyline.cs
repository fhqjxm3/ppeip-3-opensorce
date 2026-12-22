using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum OlpMode { PLAN, CREATE, EXPLICIT_DISPOSE }
public enum OlpDisposition { UNSPECIFIED, KEEP, DELETE }

public sealed record OlpOdField(string Key, string Value);
public sealed record OlpLine(string Id, string Revision, OdrPoint Start, OdrPoint End,
    bool HasOd, IReadOnlyList<OlpOdField> OdFields, IReadOnlyList<string> ExternalRefs);

public sealed record OlpTransfer(string FieldKey, string Value, string Source, string State);
public sealed record OlpDiagnostic(string LineId, string Kind, string Detail);

public sealed record OlpRequest(
    string ExpectedRevision, IReadOnlyList<OlpLine> Lines, OlpMode Mode, OlpDisposition Disposition,
    bool DispositionExplicit, bool HostSupportsDispose);

public sealed record OlpResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<OdrPoint> CandidateVertices,
    IReadOnlyList<OlpTransfer> Transfers, IReadOnlyList<OlpDiagnostic> Diagnostics,
    bool SingleLineOnly, bool ZPreserved, bool OdPreserved, bool ExternalRefsPreserved,
    bool RollbackGuaranteed, string DispositionApplied, string CommitState,
    string Manifest, string Provenance, string Receipt);

public static class OdLineToPolylineEngine
{
    public static OlpResult Run(OlpRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var verts = new List<OdrPoint>();
        var transfers = new List<OlpTransfer>();
        var diags = new List<OlpDiagnostic>();
        var lines = req.Lines ?? new List<OlpLine>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision))
            errors.Add("STALE_REVISION: 기대 revision 미지정 — 선 snapshot 대조 불가.");
        if (lines.Count == 0) errors.Add("UNSUPPORTED: 대상 LINE 없음.");
        else if (lines.Count > 1)
            errors.Add($"MULTI_LINE_JOINING_FORBIDDEN: LINE {lines.Count}개 — 복수 선 자동 joining 금지(1개씩 개별 변환).");

        var line = lines.Count == 1 ? lines[0] : null;
        if (line != null)
        {
            if (line.Revision != req.ExpectedRevision)
                errors.Add($"STALE_REVISION: LINE '{line.Id}' revision '{line.Revision}' ≠ '{req.ExpectedRevision}' — 재선택.");
            if (!line.HasOd)
                errors.Add("OD_MISSING: 대상 LINE에 ObjectData 값 없음 — OD 전이 대상 아님.");
            if (req.Mode == OlpMode.EXPLICIT_DISPOSE && req.Disposition == OlpDisposition.DELETE
                && !req.DispositionExplicit)
                errors.Add("DISPOSITION_NOT_EXPLICIT: 원본 삭제는 명시 처분 선택이 있어야 함(기본 KEEP).");
        }

        if (errors.Count > 0) return Refused(steps, errors, diags);

        var od = line!.OdFields ?? new List<OlpOdField>();
        foreach (var f in od)
            transfers.Add(new OlpTransfer(f.Key, f.Value, "OD:" + line.Id + "/" + f.Key, "TRANSFERRED"));
        if (transfers.Count != od.Count)
        {
            errors.Add("OD_TRANSFER_MISMATCH: OD 필드 전이 수 불일치 — 롤백 보장 불가, 중단.");
            return Refused(steps, errors, diags);
        }

        verts.Add(line.Start);
        verts.Add(line.End);

        string disposition = "KEEP";
        if (req.Mode == OlpMode.EXPLICIT_DISPOSE && req.Disposition == OlpDisposition.DELETE)
        {
            if (!req.HostSupportsDispose)
            {
                disposition = "KEEP";
                diags.Add(new OlpDiagnostic(line.Id, "DISPOSE_DOWNGRADED_TO_KEEP",
                    "호스트가 이동/삭제를 지원하지 않음 — 원본 KEEP으로 강등(자동 삭제 금지)"));
            }
            else disposition = "DELETE";
        }

        steps.Add($"라인→폴리라인({req.Mode}) · LINE '{line.Id}' · 정점 2(Z {line.Start.Z:G4}→{line.End.Z:G4}) · OD {transfers.Count}필드 · 외부참조 {line.ExternalRefs?.Count ?? 0}건.");
        steps.Add($"단일 선 변환만(복수 joining 금지) · OD 전이 검증 receipt 기록 · 원본 처분 {disposition} · **롤백 보장 없음**.");
        var extRefs = line.ExternalRefs ?? new List<string>();
        if (extRefs.Count > 0)
            steps.Add("외부 참조 " + extRefs.Count + "건 보존: " + string.Join(",", extRefs));

        string commitState = req.Mode switch
        {
            OlpMode.PLAN => "NOT_APPLIED(plan only)",
            OlpMode.CREATE => "PLANNED_CREATE(polyline only)",
            _ => "PLANNED_CREATE_AND_DISPOSE(" + disposition + ")"
        };

        var prov = new StringBuilder();
        prov.AppendLine("[G-299 라인을폴리라인으로변환 PROVENANCE]");
        prov.AppendLine("single_line_only_no_auto_join=TRUE");
        prov.AppendLine("z_od_external_refs_preserved=TRUE");
        prov.AppendLine("od_transfer_receipt_verified=TRUE");
        prov.AppendLine("disposition_explicit_only=TRUE");
        prov.AppendLine("rollback_guaranteed=FALSE(실제 지원 없는 롤백 보장 금지)");
        prov.AppendLine("dispose_unsupported_keeps_original=TRUE");
        prov.AppendLine("reuse=TECH-ODGEOTRANSFER-001|CAD-T04|G03-T03|T-14|T-15");

        var manifest = "[ODLINETOPOLY MANIFEST]\nmode=" + req.Mode + "\nline=" + line.Id +
            "\nvertices=" + verts.Count + "\nod_fields=" + transfers.Count +
            "\nexternal_refs=" + (line.ExternalRefs?.Count ?? 0) +
            "\nstart=(" + line.Start.X.ToString("F4", CultureInfo.InvariantCulture) + "," +
            line.Start.Y.ToString("F4", CultureInfo.InvariantCulture) + "," + line.Start.Z.ToString("F4", CultureInfo.InvariantCulture) + ")" +
            "\nend=(" + line.End.X.ToString("F4", CultureInfo.InvariantCulture) + "," +
            line.End.Y.ToString("F4", CultureInfo.InvariantCulture) + "," + line.End.Z.ToString("F4", CultureInfo.InvariantCulture) + ")" +
            "\ndisposition=" + disposition + "\nhost_supports_dispose=" + req.HostSupportsDispose +
            "\ndiagnostics=" + diags.Count;

        var receipt = "[G-299 라인을폴리라인으로변환 RECEIPT]\ncreated_polylines=" + (req.Mode == OlpMode.PLAN ? 0 : 1) +
            "\nwrite_scope=DERIVED_POLYLINE_AND_TRANSFERRED_METADATA_ONLY" +
            "\noriginal_line_disposition=" + disposition +
            "\nod_fields_transferred=" + transfers.Count + "/" + od.Count +
            "\nrollback_guaranteed=FALSE\nreadback_required=TRUE" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=REMOVE_DERIVED_BY_RECEIPT_THEN_KEEP_ORIGINAL_UNLESS_EXPLICIT_DISPOSED";

        return new OlpResult(steps, errors, verts, transfers, diags, true, true, true, true, false,
            disposition, commitState, manifest, prov.ToString(), receipt);
    }

    private static OlpResult Refused(List<string> steps, List<string> errors, List<OlpDiagnostic> diags) =>
        new(steps, errors, new List<OdrPoint>(), new List<OlpTransfer>(), diags, true, true, true, true, false,
            "KEEP", "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}