using System;
using System.Collections.Generic;

namespace ppiep.Core;

public enum FeatureRouteKind
{
        Command,
        TablePage,
        PilotPage,
}

public sealed record FeatureRoute(
    FeatureRouteKind Kind, string Key, string Command,
    TablePageDefinition? Table, PageDefinition? Pilot, string Reason)
{
        public bool IsCommand => Kind == FeatureRouteKind.Command;
}

public static class FeatureRouter
{
    private static readonly IReadOnlyDictionary<string, string> CommandAliases =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PPPROBE"] = "PPDIAG",
        };

    private static readonly HashSet<string> PageEntryKeys = new(StringComparer.Ordinal);

        public static string Canonical(string? command)
        => command != null && CommandAliases.TryGetValue(command, out var canonical) ? canonical : command ?? "";

        public static IReadOnlyDictionary<string, string> Aliases => CommandAliases;

        public static IReadOnlyCollection<string> PromotedPageKeys => PageEntryKeys;

        public static FeatureRoute For(string featureKey)
    {
        if (string.IsNullOrWhiteSpace(featureKey))
            throw new ArgumentException("기능 키가 비었습니다.", nameof(featureKey));

        foreach (var f in FeatureCatalog.Ordered)
            if (string.Equals(f.Key, featureKey, StringComparison.Ordinal)) return For(f);

        throw new ArgumentException($"카탈로그에 없는 기능 키: {featureKey}", nameof(featureKey));
    }

        public static FeatureRoute For(Feature feature)
    {
        if (feature == null) throw new ArgumentNullException(nameof(feature));
        string command = Canonical(feature.Command);

        if (PageEntryKeys.Contains(feature.Key))
        {
            var promotedTable = TablePageCatalog.Find(feature.Key);
            if (promotedTable != null)
                return new FeatureRoute(FeatureRouteKind.TablePage, feature.Key, command, promotedTable, null,
                    "PageEntryKeys 승격 — 표 창이 진입점");
            var promotedPilot = PilotPages.Find(feature.Key);
            if (promotedPilot != null)
                return new FeatureRoute(FeatureRouteKind.PilotPage, feature.Key, command, null, promotedPilot,
                    "PageEntryKeys 승격 — 작업 창이 진입점");
            return new FeatureRoute(FeatureRouteKind.Command, feature.Key, command, null, null,
                "PageEntryKeys 에 있으나 페이지 정의 없음 — 커맨드로 대체(승격 표시 오류)");
        }

        return new FeatureRoute(FeatureRouteKind.Command, feature.Key, command, null, null,
            HasGeneratedPage(feature.Key)
                ? "생성 페이지만 존재(메타데이터) — 셸 페이지를 띄우지 않고 커맨드로 직행"
                : "페이지 정의 없음 — 커맨드로 직행");
    }

        public static bool HasGeneratedPage(string featureKey) => FeaturePages.Find(featureKey) != null;

        public static bool IsAlias(string command) => CommandAliases.ContainsKey(command);

        public static (int Table, int Pilot, int Command, int WithGeneratedPage) Audit()
    {
        int table = 0, pilot = 0, command = 0, generated = 0;
        foreach (var f in FeatureCatalog.Ordered)
        {
            var r = For(f);
            if (r.Kind == FeatureRouteKind.TablePage) table++;
            else if (r.Kind == FeatureRouteKind.PilotPage) pilot++;
            else command++;
            if (HasGeneratedPage(f.Key)) generated++;
        }
        return (table, pilot, command, generated);
    }
}