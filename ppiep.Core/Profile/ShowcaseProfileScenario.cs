using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ppiep.Core;

public sealed record ShowcaseProfileLine(double StartDistance, double StartElevation,
    double EndDistance, double EndElevation, bool IsGround = false);

public sealed class ShowcaseProfileScenario
{
    public const int StepCount = 5;
    public const string Parameters = "수리 시트 · P → Q 정방향 · 단위 m · 시작 측점 0 m · 20 m 기준 측점 표기 · 원본 선언 표고 · 수식 캐시 사용 안 함";
    public string Folder { get; }
    private const string SampleHash = "d998c6cf1d3d6b06fe876e36f4f00dcb04c72e10f1f7f8a66605057f2f97fed7";
    private string Source => Path.Combine(Folder, "demo_sewer_profile_review.xlsx");
    private string Bundle => Path.Combine(Folder, "review-bundle.zip");
    private string Stations => Path.Combine(Folder, "station-template.json");

    public ShowcaseProfileScenario(string folder)
    {
        Folder = folder;
        Directory.CreateDirectory(folder);
    }

    public string OpenSample()
    {
        var input = ShowcaseSample.SewerProfileXlsx;
        WriteNew(Source, input);
        var hash = JsonContracts.Sha256Hex(File.ReadAllBytes(Source));
        if (hash != SampleHash)
            throw new InvalidOperationException("수리계산 XLSX 샘플 해시가 일치하지 않습니다.");
        return $"샘플 사본 열기 · {Path.GetFileName(Source)} · {input.Length:N0} B · SHA-256 {hash.Substring(0, 12)}";
    }

    public string CreateBundle()
    {
        var source = File.ReadAllBytes(Source);
        if (JsonContracts.Sha256Hex(source) != SampleHash)
            throw new InvalidOperationException("샘플 사본이 바뀌었습니다.");
        var stations = JsonNode.Parse(ShowcaseSample.Stations)!.AsObject();
        stations["source_sha256"] = SampleHash;
        var stationInput = System.Text.Encoding.UTF8.GetBytes(stations.ToJsonString());
        var (zip, receipt) = ShowcaseRunner.PackSampleProfile(source, ShowcaseSample.Mapping, stationInput);
        WriteNew(Bundle, zip);
        WriteNew(Path.Combine(Folder, "bundle-receipt.json"), receipt);
        var parts = BundleReader.ReadDiagnosticsParts(File.ReadAllBytes(Bundle));
        using var lengths = JsonDocument.Parse(parts.Lengths);
        var values = lengths.RootElement.GetProperty("lengths").EnumerateArray()
            .Select(link => $"{link.GetProperty("link_id").GetString()} {link.GetProperty("length").GetString()} m");
        return $"PPBUNDLE · {Path.GetFileName(Bundle)} · {zip.Length:N0} B · 선언 연장 {string.Join(" / ", values)}";
    }

    public string CreateStationTemplate()
    {
        using var fixture = JsonDocument.Parse(ShowcaseSample.Stations);
        var labels = fixture.RootElement.GetProperty("visits").EnumerateArray()
            .Select(v => (v.GetProperty("index").GetInt32(), v.GetProperty("label").GetString()!)).ToArray();
        var (output, receipt) = StationTemplate.MakeTemplate(File.ReadAllBytes(Bundle), labels);
        WriteNew(Stations, output);
        WriteNew(Path.Combine(Folder, "station-receipt.json"), System.Text.Encoding.UTF8.GetBytes(receipt));
        using var template = JsonDocument.Parse(File.ReadAllBytes(Stations));
        var actual = template.RootElement.GetProperty("visits").EnumerateArray()
            .Select(v => v.GetProperty("label").GetString()).ToArray();
        if (!actual.SequenceEqual(labels.Select(l => l.Item2)))
            throw new InvalidOperationException("측점 표기 readback이 샘플 입력과 일치하지 않습니다.");
        return $"PPSTATION · {actual.Length}개 측점 · {string.Join(", ", actual)}";
    }

    public (ShowcaseProfileLine[] Lines, string Detail) Diagnose()
    {
        var parts = BundleReader.ReadDiagnosticsParts(File.ReadAllBytes(Bundle));
        var diagnostic = ProfileDiagnostics.Diagnose(parts.Network, parts.Route, parts.Lengths, parts.Elevations, 10);
        var route = RouteInspector.Inspect(parts.Network, parts.Route);
        var network = NetworkDiagnostics.Diagnose(parts.Network);
        using var stations = JsonDocument.Parse(File.ReadAllBytes(Stations));
        var marked = stations.RootElement.GetProperty("visits").EnumerateArray().ToArray();
        if (route.Status != "CONNECTED" || network.Components.Count != 1 ||
            !diagnostic.Segments.Select(s => s.LinkId).SequenceEqual(new[] { "P", "Q" }) ||
            marked.Length != 3 || diagnostic.Visits.Count != marked.Length ||
            !marked.Select(v => v.GetProperty("distance").GetString()).SequenceEqual(diagnostic.Visits.Select(v => v.Distance)))
            throw new InvalidOperationException("노선 연결 또는 측점 거리 교차 확인에 실패했습니다.");

        var lines = diagnostic.Profile.Occurrences.Select(o => new ShowcaseProfileLine(
            Number(o.Base.StartDistance), Number(o.StartLinkInvert?.Value),
            Number(o.Base.EndDistance), Number(o.EndLinkInvert?.Value))).ToArray();
        if (!lines.SequenceEqual(new[]
            {
                new ShowcaseProfileLine(0, 97.60, 80, 97.20),
                new ShowcaseProfileLine(80, 97.20, 200, 96.60),
            }))
            throw new InvalidOperationException("선언된 거리·관저고가 시나리오 기대값과 일치하지 않습니다.");
        var ground = diagnostic.Profile.Visits.Zip(diagnostic.Profile.Visits.Skip(1), (from, to) =>
            new ShowcaseProfileLine(Number(from.Base.Distance), Number(from.Ground?.Value),
                Number(to.Base.Distance), Number(to.Ground?.Value), IsGround: true));
        var report = new { diagnostic.Segments, diagnostic.Visits, RouteStatus = route.Status, Components = network.Components.Count };
        string reportPath = Path.Combine(Folder, "diagnostics.json");
        WriteNew(reportPath, JsonSerializer.SerializeToUtf8Bytes(report));
        using var reread = JsonDocument.Parse(File.ReadAllBytes(reportPath));
        if (reread.RootElement.GetProperty("Segments").GetArrayLength() != lines.Length)
            throw new InvalidOperationException("진단 결과 파일 readback이 일치하지 않습니다.");
        string slopes = string.Join(" · ", diagnostic.Segments.Select(s => $"{s.LinkId} Δ표고 {s.DeltaElevation ?? "미확인"} m (끝−시작)"));
        return (lines.Concat(ground).ToArray(), $"PPDIAG · 분리 계통 {network.Components.Count}개 · 구간 {lines.Length} · {slopes}");
    }

    private static double Number(string? value)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result) ||
            double.IsNaN(result) || double.IsInfinity(result))
            throw new InvalidOperationException("CAD 종단을 그릴 수 있는 유한한 거리·표고가 필요합니다.");
        return result;
    }

    private static void WriteNew(string path, byte[] bytes)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(bytes, 0, bytes.Length);
    }
}
