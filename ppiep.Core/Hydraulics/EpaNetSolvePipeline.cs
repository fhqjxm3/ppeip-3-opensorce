using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace ppiep.Core;

public static class EpaNetSolvePipeline
{
        public enum Status
    {
                Refused,
                RunFailed,
                TimedOut,
                SolvedWithTables,
                SolvedNoTables,
                SolvedNotConverged,
    }

    public sealed record NodeDisplay(string Id, double? Demand, double? Head, double? Pressure);
    public sealed record LinkDisplay(string Id, double? Flow, double? Velocity, double? UnitHeadloss);

    public sealed record Outcome(
        Status Status,
        string OneLine,
        IReadOnlyList<string> Detail,
        IReadOnlyList<NodeDisplay> Nodes,
        IReadOnlyList<LinkDisplay> Links,
        int? Trials,
        bool Converged,
        EpaNetCliRunner.Result? Run,
        EpaNetReportParser.ParseResult? Parse,
        string Receipt);

        public static Outcome Execute(EpaNetCliRunner.Request req)
    {
        var detail = new List<string>();

        var run = EpaNetCliRunner.Run(req);
        if (run.State == EpaNetCliRunner.State.Refused)
        {
            detail.AddRange(run.Errors);
            return new Outcome(Status.Refused, "실행 거절 — 조건을 확인하세요", detail,
                Array.Empty<NodeDisplay>(), Array.Empty<LinkDisplay>(), null, false, run, null,
                "status=REFUSED " + run.Receipt);
        }
        if (run.State == EpaNetCliRunner.State.TimedOut)
        {
            detail.AddRange(run.Errors);
            return new Outcome(Status.TimedOut, "시간 초과로 중단됨", detail,
                Array.Empty<NodeDisplay>(), Array.Empty<LinkDisplay>(), null, false, run, null,
                "status=TIMEDOUT " + run.Receipt);
        }
        if (run.State != EpaNetCliRunner.State.ExitedZero)
        {
            detail.AddRange(run.Errors);
            return new Outcome(Status.RunFailed, $"해석 실패 (exit {run.ExitCode})", detail,
                Array.Empty<NodeDisplay>(), Array.Empty<LinkDisplay>(), null, false, run, null,
                "status=RUN_FAILED " + run.Receipt);
        }

        if (!run.ReportCreated || !File.Exists(req.ReportPath))
        {
            detail.Add("REPORT_MISSING: 실행은 끝났지만 보고서 파일이 없다 — 결과를 해석할 수 없다.");
            return new Outcome(Status.RunFailed, "보고서 없음 — 결과 해석 불가", detail,
                Array.Empty<NodeDisplay>(), Array.Empty<LinkDisplay>(), null, false, run, null,
                "status=RUN_FAILED reason=NO_REPORT " + run.Receipt);
        }

        string text;
        try { text = File.ReadAllText(req.ReportPath); }
        catch (Exception ex)
        {
            detail.Add($"REPORT_UNREADABLE: {ex.GetType().Name}: {ex.Message}");
            return new Outcome(Status.RunFailed, "보고서를 읽을 수 없음", detail,
                Array.Empty<NodeDisplay>(), Array.Empty<LinkDisplay>(), null, false, run, null,
                "status=RUN_FAILED reason=UNREADABLE " + run.Receipt);
        }

        var parsed = EpaNetReportParser.Parse(text);
        detail.AddRange(parsed.Errors);
        detail.AddRange(parsed.Warnings);

        var nodes = parsed.Nodes
            .Select(n => new NodeDisplay(n.Id, n.Demand, n.Head, n.Pressure))
            .ToList();
        var links = parsed.Links
            .Select(l => new LinkDisplay(l.Id, l.Flow, l.Velocity, l.UnitHeadloss))
            .ToList();

        Status status;
        string oneLine;
        if (!parsed.Converged)
        {
            status = Status.SolvedNotConverged;
            oneLine = "해석은 끝났지만 수렴하지 못했습니다";
            detail.Add("NOT_CONVERGED: 수렴 실패 — 결과를 설계 근거로 쓰지 마세요.");
        }
        else if (!parsed.HasResultTables)
        {
            status = Status.SolvedNoTables;
            oneLine = "수렴 완료 · 상세 결과 표 없음";
            detail.Add("NO_TABLES: 보고서가 결과 표를 생략했습니다. " +
                       "INP 의 [REPORT] 에 'Nodes All'/'Links All' 을 넣으면 표가 생성됩니다.");
        }
        else
        {
            status = Status.SolvedWithTables;
            oneLine = $"수렴 완료 · 절점 {nodes.Count} · 관로 {links.Count}";
        }

        if (parsed.Version.Length > 0 && !parsed.Version.StartsWith("2.2", StringComparison.Ordinal))
            detail.Add($"VERSION_WARNING: 보고서 버전 '{parsed.Version}' — 2.2 가 아니다.");

        return new Outcome(
            status, oneLine, detail, nodes, links,
            parsed.TrialsAtFirstStep, parsed.Converged, run, parsed,
            $"status={status} " +
            $"run=exit{run.ExitCode} report={run.ReportBytes}B " +
            $"nodes={nodes.Count} links={links.Count} trials={parsed.TrialsAtFirstStep?.ToString(CultureInfo.InvariantCulture) ?? "NA"} " +
            $"tables={parsed.HasResultTables}");
    }

        public static IReadOnlyList<string[]> ToTableRows(Outcome outcome)
    {
        var rows = new List<string[]>();
        foreach (var n in outcome.Nodes)
            rows.Add(new[]
            {
                "절점", n.Id,
                Fmt(n.Demand), Fmt(n.Head), Fmt(n.Pressure),
            });
        foreach (var l in outcome.Links)
            rows.Add(new[]
            {
                "관로", l.Id,
                Fmt(l.Flow), Fmt(l.Velocity), Fmt(l.UnitHeadloss),
            });
        return rows;

        static string Fmt(double? v) =>
            v.HasValue ? v.Value.ToString("0.###", CultureInfo.InvariantCulture) : "-";
    }
}