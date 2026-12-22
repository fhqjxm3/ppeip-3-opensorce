using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ppiep.Core;

public sealed class SwmmDrawingInp
{
    private static readonly Regex Lines = new Regex(@"[^\r\n]+(?:\r\n|\r|\n)?|\r\n|\r|\n", RegexOptions.CultureInvariant);
    private static readonly Regex Tokens = new Regex(@"(?:""[^""]*""|[^\s;])+|;.*", RegexOptions.CultureInvariant);
    private readonly byte[] _bytes;
    private readonly ConduitHydraulicData[] _changes;
    private readonly bool _hasRelativeFiles;
    private readonly Dictionary<string, string> _renames;

    public string SourceRevision { get; }
    public string DrawingRevision { get; }
    public string OutputSha256 { get; }
    public int ChangedConduits => _changes.Select(change => change.LinkId).Distinct(StringComparer.Ordinal).Count();

    private SwmmDrawingInp(byte[] bytes, ConduitHydraulicData[] changes, string sourceRevision,
        string drawingRevision, bool hasRelativeFiles, Dictionary<string, string> renames)
    {
        _bytes = bytes;
        _changes = changes;
        _hasRelativeFiles = hasRelativeFiles;
        _renames = renames;
        SourceRevision = sourceRevision;
        DrawingRevision = drawingRevision;
        OutputSha256 = SwmmSnapshotParser.Sha256Hex(bytes);
    }

    public static SwmmDrawingInp Build(byte[] source, IEnumerable<ConduitHydraulicData> drawingChanges)
    {
        var changes = drawingChanges.Distinct().OrderBy(change => change.LinkId, StringComparer.Ordinal).ToArray();
        if (changes.Length == 0) throw new InvalidOperationException("이 INP에 연결된 도면 변경값이 없습니다.");
        var inputs = InpWorkbook.Parse(source);
        var snapshot = inputs.Topology;
        var projected = SwmmDrawingTopology.Project(snapshot, changes);
        var renames = changes.Where(change => change.PublishedLinkId != null && change.PublishedLinkId != change.LinkId)
            .ToDictionary(change => change.LinkId, change => change.PublishedLinkId!, StringComparer.OrdinalIgnoreCase);
        var identifiers = new HashSet<string>(snapshot.NodeIds, StringComparer.OrdinalIgnoreCase);
        foreach (var link in snapshot.Links)
        {
            string renamed = Rename(link).Id;
            if (!identifiers.Add(renamed) && (renames.ContainsKey(link.Id) || renames.Values.Contains(renamed, StringComparer.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"새 관로 ID '{renamed}'가 기존 절점 또는 관로와 중복됩니다.");
        }

        var byId = changes.ToDictionary(c => c.LinkId, StringComparer.OrdinalIgnoreCase);
        var projectedInputs = inputs.Conduits.Where(c => byId.ContainsKey(c.Link.Id)).ToDictionary(
            c => c.Link.Id, c => byId[c.Link.Id].Apply(c, snapshot.SourceSha256, inputs.NodeInverts),
            StringComparer.OrdinalIgnoreCase);

        var text = new StringBuilder();
        string section = "";
        bool relative = false;
        foreach (Match row in Lines.Matches(Encoding.UTF8.GetString(source)))
        {
            string line = row.Value;
            var tokens = Tokens.Matches(line).Cast<Match>().TakeWhile(token => !token.Value.StartsWith(";", StringComparison.Ordinal)).ToArray();
            string header = tokens.Length == 0 ? "" :
                line.Substring(tokens[0].Index, tokens[tokens.Length - 1].Index +
                    tokens[tokens.Length - 1].Length - tokens[0].Index).TrimStart('\uFEFF').Trim();
            if (header.StartsWith("[", StringComparison.Ordinal) && header.EndsWith("]", StringComparison.Ordinal))
                section = header.Substring(1, header.Length - 2).Trim().ToUpperInvariant();
            else if (tokens.Length > 0)
            {
                relative |= HasRelativeFile(section, tokens);
                IEnumerable<(int, string?)> replacements = Array.Empty<(int, string?)>();
                if (projectedInputs.TryGetValue(tokens[0].Value, out var input))
                {
                    if (section == "CONDUITS")
                    {
                        var change = byId[input.Link.Id];
                        replacements = new[]
                        {
                            (1, change.StartNode), (2, change.EndNode), (3, Number(change.Length)),
                            (4, Number(change.Roughness)), (5, Number(change.InletOffset)), (6, Number(change.OutletOffset))
                        };
                    }
                    else if (section == "XSECTIONS")
                        replacements = input.ShapeParameters.Split(' ').Select((value, index) => (index + 2, (string?)value));
                }
                if (renames.Count > 0)
                    replacements = replacements.Concat(LinkReferenceTokens(section, tokens, renames));
                line = Replace(line, tokens, replacements);
            }
            text.Append(line);
        }
        byte[] output = Encoding.UTF8.GetBytes(text.ToString());
        var verified = InpWorkbook.Parse(output);
        var expectedInputs = inputs.Conduits.Select(input =>
        {
            var effective = projectedInputs.TryGetValue(input.Link.Id, out var expected) ? expected : input;
            return effective with { Link = Rename(effective.Link) };
        });
        if (verified.OffsetConvention != inputs.OffsetConvention || verified.LengthUnit != inputs.LengthUnit ||
            !verified.Conduits.SequenceEqual(expectedInputs))
            throw new InvalidDataException("저장 전 재판독한 SWMM 관로 값이 변경안과 일치하지 않습니다.");
        var actualNetwork = SwmmSnapshotParser.Parse(output, "swmm:publish");
        if (!actualNetwork.Links.SequenceEqual(projected.Links.Select(Rename)) || !actualNetwork.NodeIds.SequenceEqual(projected.NodeIds))
            throw new InvalidDataException("저장 전 재판독한 SWMM 관망 연결이 변경안과 일치하지 않습니다.");

        return new SwmmDrawingInp(output, changes, snapshot.SourceSha256, projected.Revision, relative, renames);

        LinkRecord Rename(LinkRecord link) => renames.TryGetValue(link.Id, out string? renamed)
            ? link with { Id = renamed } : link;
    }

    public byte[] CopyBytes() => (byte[])_bytes.Clone();

    public string SaveNew(string sourcePath, string outputPath)
    {
        sourcePath = Path.GetFullPath(sourcePath);
        outputPath = Path.GetFullPath(outputPath);
        if (!string.Equals(Path.GetExtension(outputPath), ".inp", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("새 SWMM 모델은 .inp 파일로 저장하세요.");
        if (string.Equals(sourcePath, outputPath, StringComparison.OrdinalIgnoreCase))
            throw new IOException("원본과 다른 INP 파일 이름을 지정하세요.");
        if (_hasRelativeFiles && !string.Equals(Path.GetDirectoryName(sourcePath), Path.GetDirectoryName(outputPath),
            StringComparison.OrdinalIgnoreCase))
            throw new IOException("상대 경로로 연결된 파일이 있습니다. 원본 INP가 있는 폴더에 새 이름으로 저장하세요.");
        foreach (var record in _changes) record.RequireSourcePath(sourcePath);
        using var stream = File.Open(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var input = new MemoryStream();
        stream.CopyTo(input);
        if (SwmmSnapshotParser.Sha256Hex(input.ToArray()) != SourceRevision)
            throw new IOException("미리 보기 이후 원본 INP가 바뀌었습니다. 다시 검토하세요.");
        var receipt = JsonSerializer.SerializeToUtf8Bytes(new
        {
            source_sha256 = SourceRevision, drawing_revision = DrawingRevision, output_sha256 = OutputSha256,
            conduits = _changes.Select(change => change.LinkId).ToArray(), published_link_ids = _renames
        });
        return ReviewOutput.SaveNew(outputPath, _bytes, receipt);
    }

    private static IEnumerable<(int, string?)> LinkReferenceTokens(string section, Match[] tokens,
        Dictionary<string, string> renames)
    {
        if (section == "PROFILES" && tokens.Skip(1).Any(token => renames.ContainsKey(token.Value.Trim('"'))))
            throw new InvalidOperationException("[PROFILES]의 관로 참조를 확인할 수 없습니다. 프로파일을 먼저 정리하세요.");

        IEnumerable<int> indices = section switch
        {
            "CONDUITS" or "XSECTIONS" or "LOSSES" or "VERTICES" or "INLET_USAGE" => new[] { 0 },
            "DIVIDERS" => new[] { 2 },
            "TAGS" when Is(0, "LINK") => new[] { 1 },
            "REPORT" when StartsWith(0, "LINKS") && !Is(1, "ALL") && !Is(1, "NONE") => Enumerable.Range(1, tokens.Length - 1),
            "CONTROLS" => ControlReferences(),
            _ => Array.Empty<int>(),
        };
        foreach (int index in indices)
        {
            if (index >= tokens.Length) continue;
            string raw = tokens[index].Value;
            if (!renames.TryGetValue(raw.Trim('"'), out var value)) continue;
            yield return (index, raw.StartsWith("\"", StringComparison.Ordinal) ? "\"" + value + "\"" : value);
        }

        bool Is(int index, string value) => index >= 0 && index < tokens.Length &&
            tokens[index].Value.Trim('"').Equals(value, StringComparison.OrdinalIgnoreCase);
        bool StartsWith(int index, string value) => index >= 0 && index < tokens.Length &&
            tokens[index].Value.Trim('"').StartsWith(value, StringComparison.OrdinalIgnoreCase);

        bool IsLinkObject(int index) => StartsWith(index, "LINK") || StartsWith(index, "CONDUIT") || StartsWith(index, "PUMP") ||
            StartsWith(index, "ORIFICE") || StartsWith(index, "WEIR") || StartsWith(index, "OUTLET");

        IEnumerable<int> ControlReferences()
        {
            if (StartsWith(0, "VARIABLE") && Is(2, "=") && IsLinkObject(3)) yield return 4;
            if (StartsWith(0, "IF") || StartsWith(0, "AND") || StartsWith(0, "OR") || StartsWith(0, "THEN") || StartsWith(0, "ELSE"))
            {
                if (IsLinkObject(1)) yield return 2;
                for (int index = 2; index < tokens.Length - 2; index++)
                    if ((Is(index, "=") || Is(index, "<>") || Is(index, ">") || Is(index, "<") ||
                        Is(index, ">=") || Is(index, "<=")) && IsLinkObject(index + 1))
                        yield return index + 2;
            }
        }
    }

    private static string Replace(string line, Match[] tokens, IEnumerable<(int Index, string? Value)> replacements)
    {
        var result = new StringBuilder(line);
        foreach (var change in replacements.Where(edit => edit.Value != null).OrderByDescending(edit => edit.Index))
        {
            if (change.Index >= tokens.Length)
                throw new InvalidDataException("관로 또는 단면의 필요한 입력 열이 없습니다.");
            var token = tokens[change.Index];
            if (token.Value != change.Value)
                result.Remove(token.Index, token.Length).Insert(token.Index, change.Value);
        }
        string edited = result.ToString();
        if (edited != line && Encoding.UTF8.GetByteCount(edited.TrimEnd('\r', '\n')) >= 1023)
            throw new InvalidDataException("변경한 SWMM 입력 줄이 5.2 해석기의 입력 길이 한도를 넘습니다.");
        return edited;
    }

    private static string? Number(double? value) => value?.ToString("R", CultureInfo.InvariantCulture);

    private static bool HasRelativeFile(string section, Match[] tokens)
    {
        string? file = section switch
        {
            "FILES" => At(2),
            "TIMESERIES" or "TEMPERATURE" when Is(1, "FILE") => At(2),
            "RAINGAGES" when Is(4, "FILE") => At(5),
            "BACKDROP" when Is(0, "FILE") => At(1),
            "OPTIONS" when Is(0, "TEMPDIR") => At(1),
            _ => null,
        };
        if (file == null) return false;
        file = file.Trim('"');
        return !file.StartsWith("/", StringComparison.Ordinal) && !file.StartsWith(@"\\", StringComparison.Ordinal) &&
            !Regex.IsMatch(file, @"^[A-Za-z]:[/\\]", RegexOptions.CultureInvariant);

        string? At(int index) => tokens.Length > index ? tokens[index].Value : null;
        bool Is(int index, string value) => string.Equals(At(index), value, StringComparison.OrdinalIgnoreCase);
    }
}
