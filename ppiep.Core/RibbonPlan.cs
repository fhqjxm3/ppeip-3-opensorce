using System;
using System.Collections.Generic;
using System.Linq;

namespace ppiep.Core;


public enum RibbonItemSize { Large, Small }

public sealed record RibbonItemSpec(
    string Key,
    string Label,
    string Command,
    string ToolTip,
    RibbonItemSize Size,
    string Icon32,
    string Icon16,
    FeatureLayout Layout);

public sealed record RibbonPanelSpec(
    string Title,
    IReadOnlyList<RibbonItemSpec> Items,
    bool IsEntry = false,
    bool IsSearch = false,
    bool IsUtility = false);

public static class RibbonPlan
{
        public const string SearchCommand = "PPIEP";

        public const string DocStampCommand = "DCSP";

        public const int LargePerPanel = 4;

        public const int SmallPerPanel = 9;

        public const double DefaultLabelFontSize = 11.0;

    public const double DefaultLargeIcon = 32.0;
    public const double DefaultSmallIcon = 16.0;

    public const string DefaultFontFamily = "Pretendard, Malgun Gothic, Segoe UI";

    public static IReadOnlyList<RibbonPanelSpec> Build()
    {
        var byKey = FeatureCatalog.Ordered.ToDictionary(f => f.Key, StringComparer.Ordinal);
        RibbonItemSpec Pick(string key, string label, RibbonItemSize size)
        {
            if (!byKey.TryGetValue(key, out Feature? f))
            {
                throw new InvalidOperationException("RibbonPlan 참조 키를 FeatureCatalog에서 찾을 수 없습니다: " + key);
            }

            return new RibbonItemSpec(
                f.Key, label, f.Command, f.Description, size,
                "ic_" + f.Key + ".png", "ic16_" + f.Key + ".png", FeatureLayouts.For(f.Key));
        }

        return new[]
        {
            new RibbonPanelSpec("PPiep", new[]
            {
                Entry("search", "기능\n검색", SearchCommand, "전체 320개 빠이프 기능을 한글·초성·명령어로 빠르게 찾아 실행합니다."),
            }, IsEntry: true, IsSearch: true),

            new RibbonPanelSpec("종횡단·설계", new[]
            {
                Pick("singleprofile", "단일\n종단", RibbonItemSize.Large),
                Pick("pipecrosssection", "관로\n횡단", RibbonItemSize.Large),
                Pick("pipeplan", "평면\n관로", RibbonItemSize.Large),
                Pick("longobstacle", "종단 지장물", RibbonItemSize.Small),
                Pick("crossobstacle", "횡단 지장물", RibbonItemSize.Small),
                Pick("earthworktable", "토적표 생성", RibbonItemSize.Small),
                Pick("profilefile", "종단 엑셀", RibbonItemSize.Small),
                Pick("crossfile", "횡단 파일", RibbonItemSize.Small),
                Pick("crosspreview", "단면 규격", RibbonItemSize.Small),
            }),

            new RibbonPanelSpec("관망·진단", new[]
            {
                Pick("diag", "관망\n진단", RibbonItemSize.Large),
                Pick("nextpipe", "후속\n관로", RibbonItemSize.Large),
                Pick("xyzoom", "XY 줌", RibbonItemSize.Small),
                Pick("numberfind", "번호 찾기", RibbonItemSize.Small),
                Pick("layerfilter", "레이어 필터", RibbonItemSize.Small),
            }),

            new RibbonPanelSpec("수리·GIS", new[]
            {
                Pick("netinpmaker", "EPANET\nINP", RibbonItemSize.Large),
                Pick("swmm52", "수리\n해석", RibbonItemSize.Large),
                Pick("coordtrans", "좌표 변환", RibbonItemSize.Small),
                Pick("dwg2kml", "DWG→KML", RibbonItemSize.Small),
                Pick("shpexport", "SHP 출력", RibbonItemSize.Small),
            }),

            new RibbonPanelSpec("표·도면산출", new[]
            {
                Pick("multiplot", "스마트\n멀티출력", RibbonItemSize.Large),
                Pick("excel2table", "엑셀→표", RibbonItemSize.Large),
                Pick("table2excel", "표→엑셀", RibbonItemSize.Small),
                Pick("bundle", "종단 패키지", RibbonItemSize.Small),
                Pick("clipcopy", "클립 복사", RibbonItemSize.Small),
            }),

            new RibbonPanelSpec("독스탬프", new[]
            {
                Entry("docstamp", "독스탬프\n(DOCStamp)", DocStampCommand,
                    "엑셀·한글·워드·PDF 문서를 CAD 우측에서 바로 보고 표·텍스트·이미지로 도면에 삽입합니다."),
            }, IsUtility: true),
        };
    }

        public static IReadOnlyList<Feature> Deferred()
    {
        var onRibbon = new HashSet<string>(
            Build().Where(p => !p.IsEntry && !p.IsSearch && !p.IsUtility)
                .SelectMany(p => p.Items).Select(i => i.Key),
            StringComparer.Ordinal);
        return FeatureCatalog.Ordered.Where(f => !onRibbon.Contains(f.Key)).ToList();
    }

    public static int TotalKeys => FeatureCatalog.Ordered.Count;

        public static int PlacedFeatureCount() =>
        Build().Where(p => !p.IsEntry && !p.IsSearch && !p.IsUtility).Sum(p => p.Items.Count);

    private static RibbonItemSpec Entry(string key, string label, string command, string tip) =>
        new(key, label, command, tip, RibbonItemSize.Large,
            "ic_" + key + ".png", "ic16_" + key + ".png", FeatureLayout.Palette);
}
