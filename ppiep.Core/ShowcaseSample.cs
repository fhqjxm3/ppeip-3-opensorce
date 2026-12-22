using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace ppiep.Core;

public static class ShowcaseSample
{
    private static byte[] Load(string name)
    {
        var asm = typeof(ShowcaseSample).Assembly;
        using var s = asm.GetManifestResourceStream("ppiep.Core.Samples." + name)
            ?? throw new System.InvalidOperationException("내장 샘플 리소스 없음: " + name);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    public static byte[] Xlsx => Load("hydraulic_network.xlsx");
    public static byte[] SewerProfileXlsx => Load("demo_sewer_profile_review.xlsx");
    public static byte[] Stations => Load("demo_bundle_stations_json");

    private const string NextPipeInpText =
        "[TITLE]\nppiep showcase next-pipe demo\n\n[JUNCTIONS]\nJ1 0\nJ2 0\nJ3 0\n\n[CONDUITS]\nP J1 J2 100 0.01 0 0 0\nQ J2 J3 100 0.01 0 0 0\n\n[XSECTIONS]\nP CIRCULAR 1.0 0 0 0 1\nQ CIRCULAR 1.0 0 0 0 1\n";

        public static byte[] NextPipeInp => System.Text.Encoding.UTF8.GetBytes(NextPipeInpText);

        public static ClipBoundary ClipBoundary => new(new[]
    {
        new ClipPoint(0, 0), new ClipPoint(10, 0), new ClipPoint(10, 10), new ClipPoint(0, 10),
    });

        public static IReadOnlyList<ClipCandidate> ClipCandidates => new[]
    {
        new ClipCandidate("demo-in", ClipEntityKind.Point, new[] { new ClipPoint(5, 5) }),
        new ClipCandidate("demo-out", ClipEntityKind.Point, new[] { new ClipPoint(20, 20) }),
    };

        public static IReadOnlyList<XyRow> XyZoomRows => new[]
    {
        new XyRow(2, new XyCell(2, "A", XyCellKind.Number, "0", 0), new XyCell(2, "B", XyCellKind.Number, "0", 0)),
        new XyRow(3, new XyCell(3, "A", XyCellKind.Number, "10", 10), new XyCell(3, "B", XyCellKind.Number, "5", 5)),
        new XyRow(4, new XyCell(4, "A", XyCellKind.Empty, null, null), new XyCell(4, "B", XyCellKind.Number, "7", 7)),
    };

    public static IReadOnlyDictionary<string, string> Mapping
    {
        get
        {
            var d = new Dictionary<string, string>();
            using var doc = JsonDocument.Parse(Load("hydraulic_field_mapping.json"));
            foreach (var kv in doc.RootElement.EnumerateObject())
                d[kv.Name] = kv.Value.GetString()!;
            return d;
        }
    }
}
