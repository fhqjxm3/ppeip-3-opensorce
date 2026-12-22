using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace ppiep.Core;

public static class SwmmDrawingTopology
{
    public static SwmmNetworkSnapshot Project(SwmmNetworkSnapshot original, IEnumerable<ConduitHydraulicData> overrides)
    {
        var byLink = new Dictionary<string, ConduitHydraulicData>(StringComparer.Ordinal);
        foreach (var change in overrides)
        {
            if (change.SourceRevision != original.SourceSha256)
                throw new InvalidOperationException("도면의 관로 변경값과 INP 버전이 다릅니다.");
            if (byLink.TryGetValue(change.LinkId, out var existing) && existing != change)
                throw new InvalidOperationException($"같은 관로 {change.LinkId}에 서로 다른 도면 변경값이 있습니다.");
            byLink[change.LinkId] = change;
        }
        if (byLink.Count == 0) return original;
        var nodes = new HashSet<string>(original.NodeIds, StringComparer.Ordinal);
        var applied = new HashSet<string>(StringComparer.Ordinal);
        var links = original.Links.Select(link =>
        {
            if (!byLink.TryGetValue(link.Id, out var change)) return link;
            if (!applied.Add(link.Id)) throw new InvalidOperationException("모델의 관로 ID가 중복됩니다.");
            return change.ApplyTopology(link, original.SourceSha256, nodes.Contains);
        }).ToArray();
        if (applied.Count != byLink.Count)
            throw new InvalidOperationException("도면의 변경값에 해당하는 관로를 INP에서 찾을 수 없습니다.");
        var changes = byLink.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value).ToArray();
        var revision = SwmmSnapshotParser.Sha256Hex(JsonSerializer.SerializeToUtf8Bytes(new
        {
            source = original.SourceSha256, changes,
        }));
        return original with
        {
            Links = Array.AsReadOnly(links), Revision = revision, DrawingEditsApplied = true,
            DrawingChanges = Array.AsReadOnly(changes),
        };
    }
}
