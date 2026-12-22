using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ppiep.Core;

public static class SwmmRunInput
{
    public static RunSnapshot Read(byte[] runJson, SwmmNetworkSnapshot network,
        byte[]? publicationReceipt = null, byte[]? publishedInp = null, byte[]? sourceInp = null)
    {
        using var document = JsonDocument.Parse(runJson);
        var run = Properties(document.RootElement);
        string runId = Text(run, "run_id");
        string sign = Text(run, "sign_convention");
        string? revision = Text(run, "drawing_revision");
        if (string.IsNullOrWhiteSpace(runId) ||
            !DateTimeOffset.TryParse(Text(run, "time_utc"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ||
            (sign != "FROM_TO_POSITIVE" && sign != "TO_FROM_POSITIVE") ||
            !run.TryGetValue("link_flows", out var data))
            throw new InvalidDataException("유량 JSON의 실행 ID, 시각, 부호 기준과 관로별 유량을 확인하세요.");

        var renames = network.DrawingChanges.Where(change => change.PublishedLinkId != null)
            .ToDictionary(change => change.LinkId, change => change.PublishedLinkId!, StringComparer.Ordinal);
        if (renames.Count > 0 && (publicationReceipt == null || publishedInp == null || sourceInp == null))
            throw new InvalidDataException("관로 ID를 바꾼 경우 새 INP 저장 기록과 해당 INP가 필요합니다.");

        string? publicationHash = null;
        if (publicationReceipt != null || publishedInp != null)
        {
            if (publicationReceipt == null || publishedInp == null || sourceInp == null || !network.DrawingEditsApplied)
                throw new InvalidDataException("도면에 연결된 원본 INP와 새 INP 저장 기록을 확인하세요.");
            var expected = SwmmDrawingInp.Build(sourceInp, network.DrawingChanges);
            using var receiptDocument = JsonDocument.Parse(publicationReceipt);
            var receipt = Properties(receiptDocument.RootElement);
            publicationHash = SwmmSnapshotParser.Sha256Hex(publishedInp);
            if (expected.SourceRevision != network.SourceSha256 || expected.DrawingRevision != network.Revision ||
                publicationHash != expected.OutputSha256 || Text(receipt, "source_sha256") != network.SourceSha256 ||
                Text(receipt, "drawing_revision") != network.Revision || Text(receipt, "output_sha256") != publicationHash ||
                Text(run, "input_sha256") != publicationHash || revision != network.Revision ||
                !receipt.TryGetValue("published_link_ids", out var recordedIds) || !MatchingNames(recordedIds, renames))
                throw new InvalidDataException("유량 JSON, 새 INP 저장 기록 또는 도면의 버전이 일치하지 않습니다.");
        }
        else if (Text(run, "input_sha256") is { Length: > 0 } inputHash && inputHash != network.SourceSha256)
        {
            throw new InvalidDataException("유량 JSON의 입력 해시와 원본 INP가 다릅니다.");
        }

        var toStable = new Dictionary<string, string>(StringComparer.Ordinal);
        if (publicationHash != null)
            foreach (var link in network.Links)
                toStable.Add(renames.TryGetValue(link.Id, out var published) ? published : link.Id, link.Id);
        var flows = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var field in Properties(data))
        {
            if (field.Value.ValueKind != JsonValueKind.Number || !field.Value.TryGetDouble(out double flow) ||
                double.IsNaN(flow) || double.IsInfinity(flow))
                throw new InvalidDataException($"관로 '{field.Key}'의 유한한 유량을 입력하세요.");
            string id = field.Key;
            if (publicationHash != null && !toStable.TryGetValue(field.Key, out id!))
                throw new InvalidDataException($"새 INP에서 해석한 관로 '{field.Key}'를 찾을 수 없습니다.");
            flows.Add(id, flow);
        }
        return new RunSnapshot(runId, time.ToUniversalTime(), sign, new ReadOnlyDictionary<string, double>(flows),
            string.IsNullOrEmpty(revision) ? null : revision) { PublicationSha256 = publicationHash };
    }

    private static Dictionary<string, JsonElement> Properties(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("JSON 개체 형식을 확인하세요.");
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (result.ContainsKey(property.Name))
                throw new InvalidDataException($"JSON의 '{property.Name}' 항목이 중복됩니다.");
            result.Add(property.Name, property.Value);
        }
        return result;
    }

    private static bool MatchingNames(JsonElement value, Dictionary<string, string> expected)
    {
        var names = Properties(value);
        return names.Count == expected.Count && expected.All(pair => Text(names, pair.Key) == pair.Value);
    }

    private static string Text(Dictionary<string, JsonElement> properties, string key) =>
        properties.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
}
