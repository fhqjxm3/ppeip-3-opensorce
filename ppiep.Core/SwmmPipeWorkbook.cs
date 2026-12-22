using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using ClosedXML.Excel;

namespace ppiep.Core;

public sealed class SwmmPipeWorkbook
{
    public const string BindingSchema = ConduitTags.Version;
    public const string BindingApp = ConduitTags.App;

    private readonly SpeOccurrence[] _captured;
    private readonly SpeMetric[] _metrics;
    private readonly Dictionary<string, InpWorkbook.Conduit> _mapped;
    private readonly HashSet<string> _drawingApplied;
    private readonly InpWorkbook? _source;
    private readonly string? _sourcePath;
    private readonly string _revision;
    private readonly bool _bindUnspecifiedPath;
    public SpeResult Plan { get; }

    private SwmmPipeWorkbook(SpeOccurrence[] captured, SpeMetric[] metrics,
        Dictionary<string, InpWorkbook.Conduit> mapped, HashSet<string> drawingApplied, InpWorkbook? source, string? sourcePath,
        string revision, bool bindUnspecifiedPath, SpeResult plan)
    {
        _captured = captured;
        _metrics = metrics;
        _mapped = mapped;
        _drawingApplied = drawingApplied;
        _source = source;
        _sourcePath = sourcePath;
        _revision = revision;
        _bindUnspecifiedPath = bindUnspecifiedPath;
        Plan = plan with { Rows = Array.AsReadOnly(plan.Rows.ToArray()),
            Errors = Array.AsReadOnly(plan.Errors.ToArray()), MetricRows = Array.AsReadOnly(plan.MetricRows.ToArray()),
            UnmappedDiagnostics = Array.AsReadOnly(plan.UnmappedDiagnostics.ToArray()) };
    }

    public static SpeOccurrence Decode(string handle, IReadOnlyList<SpeField> raw)
    {
        var fields = raw.ToArray();
        if (fields.Length == 0) return Unknown("PPiep 관로 연결 정보가 없습니다.");
        var tokens = fields.Select(field => new CnxToken(field.Code, field.Value)).ToArray();
        try
        {
            var identity = ConduitTags.Read(tokens);
            if (identity.LinkId == null) return Unknown("PPiep 관로 ID가 없습니다.");
            fields[0] = fields[0] with { Role = "APP" };
            int header = ConduitTags.HeaderIndex(tokens);
            fields[header] = fields[header] with { Role = "SCHEMA" };
            foreach (var item in identity.Fields)
                fields[item.Index] = fields[item.Index] with { Role = item.Role == "LINK" ? "ID" : item.Role };
            return new SpeOccurrence(handle, identity.LinkId, Array.AsReadOnly(fields), null, null,
                false, null, identity.InpPath);
        }
        catch (ArgumentException ex) { return Unknown(ex.Message); }

        SpeOccurrence Unknown(string issue) =>
            new SpeOccurrence(handle, "", Array.AsReadOnly(fields), null, null, false, null, null, issue);
    }

    public static string Revision(IEnumerable<SpeOccurrence> captured) =>
        SwmmSnapshotParser.Sha256Hex(JsonSerializer.SerializeToUtf8Bytes(captured.Select(o => new { o.OccId, o.Fields, o.HydraulicFields }).ToArray()));

    public static SwmmPipeWorkbook Preview(IEnumerable<SpeOccurrence> occurrences, SpeGrain grain,
        string? sourcePath, byte[]? sourceBytes, bool bindUnspecifiedPath, IEnumerable<SpeMetric>? metrics = null,
        IReadOnlyList<ConduitHydraulicData>? drawingOverrides = null)
    {
        if ((sourcePath == null) != (sourceBytes == null))
            throw new ArgumentException("INP 파일과 읽은 내용을 확인하세요.");
        var source = sourceBytes == null ? null : InpWorkbook.Parse(sourceBytes);
        string? path = sourcePath == null ? null : Path.GetFullPath(sourcePath);
        var byLink = source?.Conduits.ToDictionary(c => c.Link.Id, StringComparer.Ordinal);
        var mapped = new Dictionary<string, InpWorkbook.Conduit>(StringComparer.Ordinal);
        var drawingApplied = new HashSet<string>(StringComparer.Ordinal);
        var effective = new Dictionary<string, ConduitHydraulicData>(StringComparer.Ordinal);
        foreach (var change in drawingOverrides ?? Array.Empty<ConduitHydraulicData>())
        {
            if (effective.TryGetValue(change.LinkId, out var previous) && previous != change)
                throw new InvalidOperationException($"같은 관로 {change.LinkId}에 서로 다른 도면 변경값이 있습니다.");
            effective[change.LinkId] = change;
        }
        var captured = occurrences.Select(o => o with
        {
            Fields = Array.AsReadOnly(o.Fields.ToArray()),
            HydraulicFields = o.HydraulicFields == null ? null : Array.AsReadOnly(o.HydraulicFields.ToArray()),
        }).ToArray();
        var projected = new List<SpeOccurrence>();
        foreach (var occurrence in captured)
        {
            var row = occurrence with { HydraulicLength = null, HydraulicLengthMapped = false };
            if (byLink == null || string.IsNullOrEmpty(row.LinkId)) { projected.Add(row); continue; }

            bool bound = row.SourceInpPath == null ? bindUnspecifiedPath : SamePath(path!, row.SourceInpPath);
            if (bound && byLink.TryGetValue(row.LinkId, out var conduit))
            {
                if (mapped.ContainsKey(row.OccId))
                    throw new InvalidOperationException("같은 CAD 객체가 중복 선택됐습니다.");
                try
                {
                    var stored = ConduitHydraulicData.Read(row.HydraulicFields ?? Array.Empty<SpeField>());
                    if (effective.TryGetValue(row.LinkId, out var drawingValue))
                    {
                        if (stored != null && stored != drawingValue)
                            throw new InvalidOperationException("선택한 객체와 도면의 관로 변경값이 서로 다릅니다.");
                        stored = drawingValue;
                    }
                    if (stored != null)
                    {
                        stored.RequireSourcePath(path!);
                        conduit = stored.Apply(conduit, source!.SourceSha256, source.NodeInverts);
                        drawingApplied.Add(row.OccId);
                    }
                    mapped.Add(row.OccId, conduit);
                    row = row with { HydraulicLengthMapped = true, HydraulicLength = conduit.Length };
                }
                catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
                {
                    row = row with { Issue = ex.Message };
                }
            }
            else
                row = row with { Issue = bound ? "선택한 INP에서 관거 ID를 찾을 수 없습니다." : "이 객체에 연결된 INP가 확인되지 않았습니다." };
            projected.Add(row);
        }

        bool hydraulicChanges = effective.Count > 0 || captured.Any(row => row.HydraulicFields?.Count > 0);
        var metricRows = metrics?.Select(metric => hydraulicChanges ? metric with { IsStale = true } : metric)
            .ToArray() ?? Array.Empty<SpeMetric>();
        string revision = Revision(captured);
        var request = new SpeRequest(projected, metricRows, grain, BindingSchema, source?.SourceSha256 ?? "",
            new[] { "APP", "SCHEMA", "ID", "INP_PATH", "LABEL", "NETWORK" }, SpeMode.Create, "", revision, revision);
        return new SwmmPipeWorkbook(captured, metricRows, mapped, drawingApplied, source, path, revision, bindUnspecifiedPath,
            SwmmPipeExportEngine.Run(request));
    }

    public string SaveNew(string output)
    {
        if (Plan.Errors.Count != 0 || Plan.Rows.Count == 0)
            throw new InvalidOperationException("내보낼 관로를 확인하세요.");
        if (!string.Equals(Path.GetExtension(output), ".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("저장 파일의 확장자는 .xlsx여야 합니다.");

        using var inp = _sourcePath == null ? null : File.Open(_sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (inp != null)
        {
            using var copy = new MemoryStream();
            inp.CopyTo(copy);
            if (SwmmSnapshotParser.Sha256Hex(copy.ToArray()) != _source!.SourceSha256)
                throw new IOException("미리 보기 이후 INP가 바뀌었습니다. 파일을 다시 선택하세요.");
        }

        using var book = new XLWorkbook();
        var inputs = Sheet(book, "관거 입력", "행 기준 ID", "관로 ID", "수리 길이", "길이 단위",
            "유입 노드", "유출 노드", "Manning n", "유입 오프셋", "유출 오프셋", "오프셋 기준",
            "단면 형태", "단면 입력값", "CAD 핸들", "INP 원본 행", "입력 출처");
        var originals = Sheet(book, "XData 원본", "CAD 핸들", "관로 ID", "순서", "그룹 코드", "항목", "값 형식", "원본 값");
        var diagnostics = Sheet(book, "확인 사항", "메시지");
        var metrics = Sheet(book, "해석 지표", "행 기준 ID", "값", "상태", "실행", "시간", "통계", "부호", "단위", "정의");

        var byOccurrence = _captured.ToDictionary(row => row.OccId, StringComparer.Ordinal);
        var byLink = _captured.ToLookup(row => row.LinkId, StringComparer.Ordinal);
        int index = 2;
        foreach (var row in Plan.Rows)
        {
            var occurrence = row.RowGrain == SpeGrain.Link.ToString() ?
                byLink[row.IdText].Single() : byOccurrence[row.BindingId];
            var x = inputs.Row(index++);
            Text(x.Cell(1), row.BindingId);
            Text(x.Cell(2), row.IdText);
            Text(x.Cell(13), occurrence.OccId);
            if (_mapped.TryGetValue(occurrence.OccId, out var c))
            {
                x.Cell(3).Value = c.Length;
                Text(x.Cell(4), _source!.LengthUnit);
                Text(x.Cell(5), c.Link.FromNode);
                Text(x.Cell(6), c.Link.ToNode);
                x.Cell(7).Value = c.Roughness;
                if (c.InletOffset is double inlet) x.Cell(8).Value = inlet;
                if (c.OutletOffset is double outlet) x.Cell(9).Value = outlet;
                Text(x.Cell(10), _source.OffsetConvention);
                Text(x.Cell(11), c.Shape);
                Text(x.Cell(12), c.ShapeParameters);
                x.Cell(14).Value = c.Link.SourceLine;
                Text(x.Cell(15), _drawingApplied.Contains(occurrence.OccId) ? "도면 변경값 · " + _source.SourceSha256 : _source.SourceSha256);
            }
            else Text(x.Cell(15), "연결 INP 미확인");
        }

        int rawIndex = 2;
        foreach (var occurrence in _captured)
        {
            var fields = occurrence.Fields.Concat(occurrence.HydraulicFields ?? Array.Empty<SpeField>()).ToArray();
            for (int i = 0; i < fields.Length; i++)
            {
                var field = fields[i];
                var x = originals.Row(rawIndex++);
                Text(x.Cell(1), occurrence.OccId);
                Text(x.Cell(2), occurrence.LinkId);
                x.Cell(3).Value = i + 1;
                x.Cell(4).Value = field.Code;
                Text(x.Cell(5), field.Role);
                Text(x.Cell(6), field.ValueKind);
                Text(x.Cell(7), field.Value);
            }
        }

        for (int i = 0; i < Plan.UnmappedDiagnostics.Count; i++)
            Text(diagnostics.Cell(i + 2, 1), Plan.UnmappedDiagnostics[i]);
        for (int i = 0; i < _metrics.Length; i++)
        {
            var m = _metrics[i];
            var result = Plan.MetricRows[i];
            var x = metrics.Row(i + 2);
            Text(x.Cell(1), m.BindingId);
            if (result.Value is double value) x.Cell(2).Value = value;
            Text(x.Cell(3), result.Status);
            Text(x.Cell(4), m.RunId);
            Text(x.Cell(5), m.Time);
            Text(x.Cell(6), m.Statistic);
            Text(x.Cell(7), m.Sign);
            Text(x.Cell(8), m.Unit);
            Text(x.Cell(9), m.Definition);
        }

        ExcelTableDefaults.ApplyCenterAlignment(book);
        using var stream = new MemoryStream();
        book.SaveAs(stream);
        byte[] xlsx = stream.ToArray();
        using (var verified = new XLWorkbook(new MemoryStream(xlsx, false)))
        {
            var sheet = verified.Worksheet("관거 입력");
            for (int i = 0; i < Plan.Rows.Count; i++)
            {
                var expected = Plan.Rows[i];
                var length = sheet.Cell(i + 2, 3);
                var id = sheet.Cell(i + 2, 2);
                if (id.HasFormula || id.GetString() != expected.IdText ||
                    (expected.HydraulicLength is double value ? length.GetDouble() != value : !length.IsEmpty()))
                    throw new InvalidDataException("저장 전 관거 입력을 다시 읽은 값이 일치하지 않습니다.");
            }
        }

        string hash = SwmmSnapshotParser.Sha256Hex(xlsx);
        string receipt = ReviewOutput.SaveNew(output, xlsx, JsonSerializer.SerializeToUtf8Bytes(new
        {
            cadSelectionSha256 = _revision, sourceInpSha256 = _source?.SourceSha256, workbookSha256 = hash,
            bindUnspecifiedPath = _bindUnspecifiedPath, rows = Plan.Rows.Count,
            rawFields = rawIndex - 2, metrics = _metrics.Length, issues = Plan.UnmappedDiagnostics
        }));
        if (SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(output)) != hash)
            throw new IOException("저장한 엑셀 파일을 다시 읽은 해시가 일치하지 않습니다.");
        return receipt;
    }

    private static bool SamePath(string expected, string recorded)
    {
        if (!Path.IsPathRooted(recorded)) return false;
        try
        {
            return string.Equals(expected, Path.GetFullPath(recorded),
                Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
        {
            return false;
        }
    }

    private static void Text(IXLCell cell, string value) =>
        cell.Value = value.StartsWith("'", StringComparison.Ordinal) ? "'" + value : value;

    private static IXLWorksheet Sheet(XLWorkbook book, string title, params string[] headers)
    {
        var sheet = book.AddWorksheet(title);
        for (int i = 0; i < headers.Length; i++) Text(sheet.Cell(1, i + 1), headers[i]);
        sheet.SheetView.FreezeRows(1);
        sheet.Row(1).Style.Font.Bold = true;
        sheet.Columns(1, headers.Length).Width = 19;
        return sheet;
    }
}
