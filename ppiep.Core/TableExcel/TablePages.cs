using System.Collections.Generic;

namespace ppiep.Core;

public sealed record TableColumn(string Key, string Header, bool Numeric);

public sealed record TablePageDefinition(
    string FeatureKey, string Title, string Command, string Badge, string Subtitle,
    FeatureLayout Layout,
    IReadOnlyList<TableColumn> Columns, IReadOnlyList<Dictionary<string, string>> SampleRows);

public static class TablePageCatalog
{
    public static readonly IReadOnlyList<TablePageDefinition> All = new[]
    {
        new TablePageDefinition("table2excel", "표→Excel", "PPTABLE2EXCEL", "표 · EXPORT",
            "도면 표를 Excel로 내보내기 · 셀 지문 검사", FeatureLayout.TablePage,
            new List<TableColumn>
            {
                new("no", "번호", false),
                new("dist", "거리 (m)", true),
                new("ground", "지반고", true),
                new("invert", "관저고", true),
                new("depth", "심도", true),
            },
            new List<Dictionary<string, string>>
            {
                new() { ["no"] = "1", ["dist"] = "0.000", ["ground"] = "52.800", ["invert"] = "50.200", ["depth"] = "2.600" },
                new() { ["no"] = "2", ["dist"] = "20.000", ["ground"] = "52.400", ["invert"] = "49.900", ["depth"] = "2.500" },
                new() { ["no"] = "3", ["dist"] = "40.000", ["ground"] = "51.900", ["invert"] = "49.500", ["depth"] = "2.400" },
                new() { ["no"] = "4", ["dist"] = "60.000", ["ground"] = "51.200", ["invert"] = "49.000", ["depth"] = "2.200" },
                new() { ["no"] = "5", ["dist"] = "80.000", ["ground"] = "50.600", ["invert"] = "48.400", ["depth"] = "2.200" },
                new() { ["no"] = "6", ["dist"] = "100.000", ["ground"] = "49.800", ["invert"] = "47.700", ["depth"] = "2.100" },
                new() { ["no"] = "7", ["dist"] = "120.500", ["ground"] = "49.100", ["invert"] = "47.100", ["depth"] = "2.000" },
            }),

        new TablePageDefinition("vertex2excel", "정점→Excel", "PPVERTEX2EXCEL", "표 · EXPORT",
            "폴리선 정점 좌표를 Excel로", FeatureLayout.TablePage,
            new List<TableColumn>
            {
                new("vertex", "정점", false),
                new("x", "X", true),
                new("y", "Y", true),
                new("z", "Z", true),
                new("bulge", "곡률", true),
            },
            new List<Dictionary<string, string>>
            {
                new() { ["vertex"] = "1", ["x"] = "0.000", ["y"] = "0.000", ["z"] = "0.000", ["bulge"] = "0.000" },
                new() { ["vertex"] = "2", ["x"] = "10.000", ["y"] = "0.000", ["z"] = "0.000", ["bulge"] = "0.000" },
                new() { ["vertex"] = "3", ["x"] = "10.000", ["y"] = "8.000", ["z"] = "0.000", ["bulge"] = "0.250" },
                new() { ["vertex"] = "4", ["x"] = "0.000", ["y"] = "8.000", ["z"] = "0.000", ["bulge"] = "0.000" },
            }),

        new TablePageDefinition("cadtable2excel", "CAD 표→Excel", "PPCADTABLE2EXCEL", "표 · EXPORT",
            "CAD TABLE 엔티티를 셀로 내보내기", FeatureLayout.TablePage,
            new List<TableColumn>
            {
                new("row", "행", false),
                new("cell", "셀", false),
                new("value", "값", false),
                new("type", "형식", false),
            },
            new List<Dictionary<string, string>>
            {
                new() { ["row"] = "1", ["cell"] = "A1", ["value"] = "측점", ["type"] = "text" },
                new() { ["row"] = "1", ["cell"] = "B1", ["value"] = "지반고", ["type"] = "text" },
                new() { ["row"] = "2", ["cell"] = "A2", ["value"] = "S1", ["type"] = "text" },
                new() { ["row"] = "2", ["cell"] = "B2", ["value"] = "52.800", ["type"] = "number" },
            }),
    };

    public static TablePageDefinition? Find(string featureKey)
    {
        foreach (var t in All) if (t.FeatureKey == featureKey) return t;
        return null;
    }

        public static bool IsTablePage(string featureKey) => Find(featureKey) != null;
}