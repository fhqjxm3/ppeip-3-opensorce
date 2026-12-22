using System;
using System.Collections.Generic;
using System.Linq;

namespace ppiep.Core;

public enum DirectionPolicy { ModelDirection, ActualFlow }

public enum ZeroFlowPolicy { NoSuccessor, Unresolved }

public sealed record RunSnapshot(
    string RunId,
    DateTimeOffset TimeUtc,
    string SignConvention,
    IReadOnlyDictionary<string, double> LinkFlows, string? DrawingRevision = null)
{
    internal string? PublicationSha256 { get; init; }
}

public sealed record LinkBinding(
    string LinkId, string NetworkUuid, string Revision, string Namespace);

public sealed record TraversalOptions(int HopLimit);

public enum NextPipeStatus
{
    Ok,
    EmptyValid,
    MissingBinding,
    AmbiguousBinding,
    StaleNetwork,
    DirectionUnresolved,
    Cycle,
    TraversalLimit,
}

public sealed record SuccessorEvidence(string LinkId, string ViaNode, string Section, int SourceLine);

public sealed record NextPipeResult(
    NextPipeStatus Status,
    IReadOnlyList<SuccessorEvidence> Successors,
    bool BranchMultiple,
    IReadOnlyList<string> VisitedLinkIds,
    IReadOnlyList<string> OtherOutgoingLinkIds,
    string? Diagnostic);

public static class SwmmNextPipeQuery
{
        public const string TypedNamespace = "PIPETOOLS";

    public static NextPipeResult Query(
        SwmmNetworkSnapshot net,
        LinkBinding? binding,
        DirectionPolicy policy,
        RunSnapshot? run,
        ZeroFlowPolicy? zeroFlow,
        TraversalOptions? traversal)
    {
        if (net == null) throw new ArgumentNullException(nameof(net));
        var empty = Array.Empty<SuccessorEvidence>();
        var emptyIds = Array.Empty<string>();

        if (binding == null)
            return Fail(NextPipeStatus.MissingBinding, "링크 바인딩 없음 — XData 또는 명시 링크 ID 필요");
        if (!string.Equals(binding.Namespace, TypedNamespace, StringComparison.Ordinal))
            return Fail(NextPipeStatus.MissingBinding, "typed namespace 불일치: " + binding.Namespace);
        if (!string.Equals(binding.NetworkUuid, net.NetworkUuid, StringComparison.Ordinal) ||
            !string.Equals(binding.Revision, net.Revision, StringComparison.Ordinal))
            return Fail(NextPipeStatus.StaleNetwork, "네트워크 UUID/revision 불일치 — 스냅샷 재조회 필요");

        LinkRecord? current = null;
        int exactMatches = 0;
        bool caseOnlyMatch = false;
        bool nonConduitMatch = false;
        foreach (var link in net.Links)
        {
            if (string.Equals(link.Id, binding.LinkId, StringComparison.Ordinal))
            {
                if (link.Section == "CONDUITS") { current = link; exactMatches++; }
                else nonConduitMatch = true;
            }
            else if (string.Equals(link.Id, binding.LinkId, StringComparison.OrdinalIgnoreCase))
            {
                caseOnlyMatch = true;
            }
        }
        if (exactMatches > 1)
            return Fail(NextPipeStatus.AmbiguousBinding, "동일 ID 관로 복수 — 바인딩 모호");
        if (current == null)
        {
            if (caseOnlyMatch)
                return Fail(NextPipeStatus.AmbiguousBinding, "링크 ID 대소문자가 원본과 불일치");
            if (nonConduitMatch)
                return Fail(NextPipeStatus.MissingBinding, "선택 링크가 CONDUIT가 아님(펌프·웨어 등)");
            return Fail(NextPipeStatus.MissingBinding, "링크를 찾을 수 없음: " + binding.LinkId);
        }

        string destination;
        if (policy == DirectionPolicy.ModelDirection)
        {
            destination = current.ToNode;
        }
        else
        {
            if (net.DrawingEditsApplied && run?.DrawingRevision != net.Revision)
                return Fail(NextPipeStatus.DirectionUnresolved, "도면의 관로 변경값을 반영해 다시 해석한 뒤 실제 유향을 조회하세요.");
            if (run == null)
                return Fail(NextPipeStatus.DirectionUnresolved, "ACTUAL_FLOW에는 run/time/sign snapshot 필수");
            if (zeroFlow == null)
                return Fail(NextPipeStatus.DirectionUnresolved, "ACTUAL_FLOW에는 명시적 zero-flow 정책 필수");
            bool fromToPositive;
            if (run.SignConvention == "FROM_TO_POSITIVE") fromToPositive = true;
            else if (run.SignConvention == "TO_FROM_POSITIVE") fromToPositive = false;
            else return Fail(NextPipeStatus.DirectionUnresolved, "미지원 sign convention: " + run.SignConvention);
            if (net.DrawingChanges.Any(change => change.PublishedLinkId != null) && run.PublicationSha256 == null)
                return Fail(NextPipeStatus.DirectionUnresolved, "새 INP의 저장 기록과 해당 해석 결과를 연결하세요.");
            if (!run.LinkFlows.TryGetValue(current.Id, out double flow) || double.IsNaN(flow) || double.IsInfinity(flow))
                return Fail(NextPipeStatus.DirectionUnresolved, "run에 선택 링크 유량 없음: " + current.Id);
            if (flow == 0.0)
            {
                if (zeroFlow == ZeroFlowPolicy.NoSuccessor)
                    return new NextPipeResult(NextPipeStatus.EmptyValid, empty, false,
                        new[] { current.Id }, emptyIds, "영유량 — 정책 NoSuccessor(빈 유효 집합)");
                return Fail(NextPipeStatus.DirectionUnresolved, "영유량 — 정책 Unresolved(방향 미확정)");
            }
            bool forward = fromToPositive ? flow > 0 : flow < 0;
            destination = forward ? current.ToNode : current.FromNode;
        }

        var successors = new List<SuccessorEvidence>();
        var others = new List<string>();
        foreach (var link in net.Links)
        {
            if (!string.Equals(link.FromNode, destination, StringComparison.Ordinal)) continue;
            if (link.Section == "CONDUITS")
                successors.Add(new SuccessorEvidence(link.Id, destination, link.Section, link.SourceLine));
            else others.Add(link.Id);
        }
        successors.Sort((a, b) => string.CompareOrdinal(a.LinkId, b.LinkId));
        others.Sort(StringComparer.Ordinal);
        bool branchMultiple = successors.Count > 1;

        var visited = new List<string> { current.Id };
        if (traversal == null)
        {
            var status = successors.Count == 0 ? NextPipeStatus.EmptyValid : NextPipeStatus.Ok;
            return new NextPipeResult(status, successors, branchMultiple, visited, others,
                successors.Count == 0 ? "종단 노드 — 후속 관로 없음(빈 유효 집합)" : null);
        }

        if (traversal.HopLimit < 1)
            throw new ArgumentException("HopLimit은 1 이상", nameof(traversal));
        var visitedSet = new HashSet<string>(StringComparer.Ordinal) { current.Id };
        bool sawCycle = false, sawLimit = false;
        var frontier = new Queue<(string LinkId, int Hop)>();
        foreach (var s in successors) frontier.Enqueue((s.LinkId, 1));
        while (frontier.Count > 0)
        {
            var (linkId, hop) = frontier.Dequeue();
            if (visitedSet.Contains(linkId)) { sawCycle = true; continue; }
            if (hop > traversal.HopLimit) { sawLimit = true; continue; }
            visitedSet.Add(linkId);
            visited.Add(linkId);
            LinkRecord? next = null;
            foreach (var link in net.Conduits)
                if (string.Equals(link.Id, linkId, StringComparison.Ordinal)) { next = link; break; }
            if (next == null) continue;
            foreach (var link in net.Conduits)
            {
                if (string.Equals(link.FromNode, next.ToNode, StringComparison.Ordinal))
                    frontier.Enqueue((link.Id, hop + 1));
            }
        }
        var traversalStatus = sawCycle ? NextPipeStatus.Cycle
            : sawLimit ? NextPipeStatus.TraversalLimit
            : NextPipeStatus.Ok;
        string? diag = traversalStatus switch
        {
            NextPipeStatus.Cycle => "탐색 중 순환 검출(방문 링크 재등장)",
            NextPipeStatus.TraversalLimit => $"hop 제한 도달({traversal.HopLimit})",
            _ => successors.Count == 0 ? "종단 노드 — 탐색 완료(빈 유효 집합)" : "탐색 완료",
        };
        return new NextPipeResult(traversalStatus, successors, branchMultiple, visited, others, diag);

        NextPipeResult Fail(NextPipeStatus status, string diagnostic) =>
            new(status, empty, false, emptyIds, emptyIds, diagnostic);
    }
}