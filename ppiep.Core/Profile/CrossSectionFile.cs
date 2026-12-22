using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text;

namespace ppiep.Core;


public enum CfMode { Unset, Create, Publish }
public enum CfSign { Unset, LeftNegativeRightPositive, LeftPositiveRightNegative }

public sealed record CfSample(double Offset, double Elevation);
public sealed record CfRoute(string RouteId, string OccurrenceId, string Name, string Datum, string Role, IReadOnlyList<CfSample> Samples, bool Invalid = false);

public sealed record CfRequest(
    IReadOnlyList<CfRoute> Routes, string WorkbookRevision,
    double? Step, IReadOnlyList<double> ExplicitOffsets,
    double Width, double Translation,
    CfSign Sign, string CenterDatum, string CenterRole,
    CfMode Mode, string TargetDir, TargetConflictPolicy? Conflict,
    string ExpectedRevision, string ActualRevision);

public sealed record CfFile(string RouteId, string OccurrenceId, string Path, IReadOnlyList<string> OffsetCells, string CenterCell, string Outcome);

public sealed record CfResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<CfFile> Files,
    int Succeeded, int Failed,
    bool SourceUnchanged, bool PartialReceipt,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public sealed record CfPublication(string RouteId, string OccurrenceId, string? SavedPath, string Message);

public static class CrossSectionFileEngine
{
    public static CfResult Run(CfRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (req.Mode == CfMode.Unset) errors.Add("MODE_REQUIRED: CREATE/PUBLISH 명시(자동 채택 금지).");
        if (req.Sign == CfSign.Unset) errors.Add("SIGN_REQUIRED: 부호 export convention 명시(sign profile mandatory).");
        if (req.Routes.Count == 0) errors.Add("EMPTY_ROUTES: 노선 부재 — 무변경.");
        if (req.Step == null && req.ExplicitOffsets.Count == 0) errors.Add("GRID_REQUIRED: 간격 또는 오프셋 목록을 입력하세요.");
        if (!Finite(req.Width) || req.Width < 0 || !Finite(req.Translation) ||
            req.ExplicitOffsets.Count > 10_000 || req.ExplicitOffsets.Any(o => !Finite(o) || !Finite(o + req.Translation)) ||
            (req.ExplicitOffsets.Count == 0 && (req.Step is not double stepSize ||
                !Finite(stepSize) || stepSize <= 0 || req.Width / stepSize >= 10_000 ||
                !Finite(req.Width / 2 + Math.Abs(req.Translation)))))
            errors.Add("GRID_INVALID: 폭, 간격, 좌우 이동 및 횡단점 수를 확인하세요.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (req.Mode == CfMode.Publish)
        {
            if (string.IsNullOrWhiteSpace(req.TargetDir)) errors.Add("TARGET_DIR_REQUIRED: 출력 폴더 명시.");
            if (req.Conflict == null) errors.Add("CONFLICT_REQUIRED: 대상 충돌 정책 명시.");
        }
        if (errors.Count > 0) return Refused(steps, errors, diag);

        var offsets = new List<double>();
        if (req.ExplicitOffsets.Count > 0) offsets.AddRange(req.ExplicitOffsets);
        else
        {
            double step = req.Step!.Value;
            int count = (int)Math.Floor(req.Width / step + 1e-12) + 1;
            for (int i = 0; i < count; i++) offsets.Add(-req.Width / 2 + i * step);
        }
        steps.Add($"route {req.Routes.Count}개 section target 사전 계획 · grid {offsets.Count}점(step={req.Step} width={req.Width} translation={req.Translation} 구분) · 부호 {req.Sign}.");

        var files = new List<CfFile>();
        int ok = 0, failed = 0;
        foreach (var rt in req.Routes)
        {
            if (rt.Invalid || rt.Samples.Any(sample => !Finite(sample.Offset) || !Finite(sample.Elevation)))
            {
                failed++;
                files.Add(new CfFile(rt.RouteId, rt.OccurrenceId, "", Array.Empty<string>(), "", "FAILED_INVALID_ROUTE"));
                continue;
            }
            var cells = new List<string>();
            foreach (var o in offsets)
            {
                double signed = req.Sign == CfSign.LeftNegativeRightPositive ? o : -o;
                signed += req.Translation;
                double? elev = null;
                foreach (var s in rt.Samples) if (Math.Abs(s.Offset - o) < 1e-6) { elev = s.Elevation; break; }
                cells.Add(signed.ToString("0.###", CultureInfo.InvariantCulture) + ":" + (elev.HasValue ? elev.Value.ToString("0.###", CultureInfo.InvariantCulture) : "NULL"));
            }
            string center = "NULL";
            if (rt.Datum == req.CenterDatum && rt.Role == req.CenterRole)
            {
                foreach (var s in rt.Samples) if (Math.Abs(s.Offset) < 1e-6) { center = s.Elevation.ToString("0.###", CultureInfo.InvariantCulture); break; }
            }
            string path = req.Mode == CfMode.Publish ? System.IO.Path.Combine(req.TargetDir, rt.RouteId + "_" + rt.OccurrenceId + ".csv") : "";
            files.Add(new CfFile(rt.RouteId, rt.OccurrenceId, path, cells, center, "PLANNED_NOT_WRITTEN"));
            ok++;
        }

        steps.Add($"노선/occurrence별 새 template {ok}건 · 실패 {failed}건(한 파일 실패가 타 파일 성공 미삭제) · 미샘플 NULL · center 동일 datum/role 시만 exact · source 불변.");

        diag.Add("OFFSET_MEANING_TEMPLATE_STRUCTURE_PATH_DEFAULTS=UNKNOWN: offset 거리 의미(폭/간격)·양식 열/시트/경로/기본값 미확인·독립 간격 정책 원제품 규칙 해석 금지.");
        diag.Add("HOST_SECTION_CREATE=UNRESOLVED: 실 호스트 횡단 파일 생성 transaction 미검증(계획 보고).");
        diag.Add("EVIDENCE=INHERITED_ONLY_NO_FACT_UPGRADE: 승계 명세·사실 업그레이드 없음.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-357 횡단파일생성 PROVENANCE]");
        sb.AppendLine("files=" + files.Count + " succeeded=" + ok + " failed=" + failed);
        sb.AppendLine("sign_profile_mandatory=TRUE");
        sb.AppendLine("width_step_translation_distinct=TRUE");
        sb.AppendLine("center_elevation_same_datum_role_only=TRUE");
        sb.AppendLine("missing_unsampled_elevation_null=TRUE");
        sb.AppendLine("reuse_g092_semantic_separate_adapter_id=TRUE");
        sb.AppendLine("per_route_occurrence_new_template=TRUE");
        sb.AppendLine("source_unchanged=TRUE");
        sb.AppendLine("per_file_receipt_partial=TRUE");
        sb.AppendLine("reuse=TECH-PROFILE-010,G-092");
        sb.AppendLine("offset_meaning_template_unknown=TRUE host_create=UNRESOLVED evidence=INHERITED_ONLY");
        var receipt = "[G-357 횡단파일생성 RECEIPT]\nsucceeded=" + ok + "\nfailed=" + failed + "\nsource_unchanged=TRUE\npartial_receipt=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_CREATE";
        return new CfResult(steps, errors, files, ok, failed, true, failed > 0, diag, sb.ToString(), receipt);
    }

    public static IReadOnlyList<CfPublication> PublishNew(string directory, CfResult plan)
    {
        if (plan.Errors.Count != 0)
            throw new ArgumentException("횡단 설정을 확인하세요.", nameof(plan));
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathRooted(directory) || !Directory.Exists(directory))
            throw new ArgumentException("기존 저장 폴더의 전체 경로를 입력하세요.", nameof(directory));

        var results = new List<CfPublication>();
        foreach (var file in plan.Files)
        {
            if (file.Outcome != "PLANNED_NOT_WRITTEN" || !SafeId(file.RouteId) || !SafeId(file.OccurrenceId))
            {
                results.Add(new CfPublication(file.RouteId, file.OccurrenceId, null,
                    "노선 입력을 확인하세요. 파일 이름에는 영문, 숫자, 하이픈, 밑줄을 사용할 수 있습니다."));
                continue;
            }

            string path = Path.Combine(directory, file.RouteId + "_" + file.OccurrenceId + ".csv");
            try
            {
                var text = new StringBuilder("offset,elevation\r\n");
                foreach (var cell in file.OffsetCells)
                    text.Append(cell.Replace(':', ',')).Append("\r\n");
                byte[] bytes = Encoding.UTF8.GetBytes(text.ToString());
                byte[] receipt = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    route_id = file.RouteId,
                    occurrence_id = file.OccurrenceId,
                    center_elevation = file.CenterCell,
                    output_sha256 = SwmmSnapshotParser.Sha256Hex(bytes)
                });
                ReviewOutput.SaveNew(path, bytes, receipt);
                results.Add(new CfPublication(file.RouteId, file.OccurrenceId, path, "저장 완료"));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                results.Add(new CfPublication(file.RouteId, file.OccurrenceId, null, ex.Message));
            }
        }
        return results;
    }

    private static bool SafeId(string id) => id.Length is > 0 and <= 80 &&
        id.All(c => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
                    (c >= '0' && c <= '9') || c == '_' || c == '-');

    private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

    private static CfResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(횡단 파일 미생성·source 불변).");
        return new CfResult(steps, errors, Array.Empty<CfFile>(), 0, 0, true, false, diag, "", "result=REFUSED no_change=TRUE");
    }
}