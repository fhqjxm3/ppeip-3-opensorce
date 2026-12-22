using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;

public sealed record PageParam(string Key, string Label, string Value, bool Advanced, string? Source = null);

public sealed record PageDefinition(
    string FeatureKey, string Title, string Command, string Badge, string Subtitle,
    FeatureLayout Layout, IReadOnlyList<PageParam> Params, IReadOnlyList<string> Inspections,
    IReadOnlyList<string> Modes)
{
    public int BasicCount
    {
        get
        {
            int n = 0;
            foreach (var p in Params) if (!p.Advanced) n++;
            return n;
        }
    }
}

public static class PilotPages
{
    private static string G(double v) => v.ToString("G9", CultureInfo.InvariantCulture);

    public static readonly IReadOnlyList<PageDefinition> All = new[]
    {
        new PageDefinition("nettank", "탱크생성", "PPNETTANK", "수리 · CREATE",
            "bottom 기준 수위 · 저장법칙 · 최소체적 기준", FeatureLayout.WorkPage,
            new List<PageParam>
            {
                new("tank_id", "TANK ID", "TNK-1", false),
                new("bottom_z", "bottom z (m)", "50.000", false),
                new("level_init", "초기 수위 (m)", "2.500", false),
                new("law", "저장 법칙", "CYLINDER", false),
                new("diameter", "직경 D (m)", "2.000", true),
                new("vmin_basis", "V_min 기준", "미확정", true),
                new("overflow", "overflow", "UNKNOWN", true),
            },
            new List<string>
            {
                "수위 순서 min ≤ init ≤ max",
                "h_surface = z_bottom + init",
                "암묵 원통 대체 없음",
            },
        new List<string> { "M1 · 탱크 형상", "M2 · +수위 라벨", "3단계 · +검사표" }),

        new PageDefinition("netpipe", "관로생성", "PPNETPIPE", "수리 · CREATE",
            "내경·수력연장·조도 typed", FeatureLayout.WorkPage,
            new List<PageParam>
            {
                new("diameter", "관경 (mm)", "300", false),
                new("hydraulic_length", "수력 연장 (m)", "120.500", false),
                new("roughness_law", "조도 법칙", "HAZEN_WILLIAMS_C", false),
                new("start", "시작 절점", "N-1", false),
                new("end", "종점 절점", "N-2", true),
                new("drawing_length", "도면 길이 (m)", "130.000", true),
                new("minor_loss", "부차손실", "미입력", true),
            },
            new List<string>
            {
                "내경 역할(HYDRAULIC_INNER)만 수력 값",
                "수력/도면 길이 분리",
                "부차손실 미입력은 결손 유지",
            },
        new List<string> { "M1 · 중심선", "M2 · +라벨", "3단계 · +검사표" }),

        new PageDefinition("netpump", "펌프생성", "PPNETPUMP", "수리 · CREATE",
            "curve/power 모드 명시 · 관측점 raw", FeatureLayout.WorkPage,
            new List<PageParam>
            {
                new("link_id", "link ID", "PM-1", false),
                new("mode", "사양 모드", "CURVE", false),
                new("power_kw", "power (kW)", "15.0", false),
                new("speed", "상대 속도", "미입력", true),
                new("pattern", "pattern", "NONE", true),
            },
            new List<string>
            {
                "모드 미명시는 PUMP_MODE_UNKNOWN",
                "곡선 flow▲·head▼ 단조 검사",
                "관측 Flow/HEAD는 raw 보존",
            },
        new List<string> { "M1 · 펌프 심볼", "M2 · +곡선 라벨", "3단계 · +검사표" }),

        new PageDefinition("netvalve", "밸브생성", "PPNETVALVE", "수리 · CREATE",
            "kind별 setting 역할 결속", FeatureLayout.WorkPage,
            new List<PageParam>
            {
                new("link_id", "link ID", "VV-1", false),
                new("kind", "밸브 종류", "PRV", false),
                new("setting", "setting 값", "45.5", false),
                new("unit", "setting 단위", "m", false),
                new("curve_ref", "curve 참조(GPV)", "없음", true),
            },
            new List<string>
            {
                "PRV/PSV/PBV=PRESSURE|HEAD · TCV=손실계수",
                "'Vlave Dia' 표기 충돌 보존",
                "인접 노드·제어 불변",
            },
        new List<string> { "M1 · 밸브 심볼", "M2 · +설정 라벨", "3단계 · +검사표" }),

        new PageDefinition("conduitedit", "관로XData편집", "PPCONDUITEDIT", "수리 · EDIT",
            "CONDUITS 소유 field만 · 단차 모드 명시", FeatureLayout.WorkPage,
            new List<PageParam>
            {
                new("link_id", "link ID", "CP-1", false),
                new("offset_mode", "단차 모드", "DEPTH", false),
                new("offset", "단차 값", "0.25", false),
                new("node_invert", "node invert", "10.5", false),
                new("end_invert", "end invert", "10.75", true),
                new("roughness", "조도 n", "0.013", true),
            },
            new List<string>
            {
                "DEPTH는 상대 단차(end − node)",
                "공차 밖 중복값은 수정 없이 충돌",
                "결과 재작성 없음 · metric stale",
            },
        new List<string> { "M1 · 변경 없음", "M2 · +변경 프리뷰", "3단계 · +검사표" }),

        new PageDefinition("netmodelbuilder", "모델작성", "PPNETMODELBUILDER", "수리 · DRAFT",
            "폴리선 → 후보 topology · lineage", FeatureLayout.WorkPage,
            new List<PageParam>
            {
                new("patch", "PATCH", "PATCH310606-G-313", false),
                new("tolerance", "tolerance", "0.010", false),
                new("crs", "CRS", "EPSG:5186", false),
                new("crossing", "교차 정책", "SPLIT_AT_CROSSING", true),
                new("endpoint", "endpoint 정책", "JOIN_WITHIN_TOLERANCE", true),
                new("cluster", "cluster 정책", "COMPLETE_LINK", true),
            },
            new List<string>
            {
                "tolerance는 명시값(도면 기본값 금지)",
                "평면 근접을 3D로 승격하지 않음",
                "기존 절점은 유일 후보만 결속",
            },
        new List<string> { "M1 · 후보 절점", "M2 · +링크 라벨", "3단계 · +검사표" }),
    };

    public static PageDefinition? Find(string featureKey)
    {
        foreach (var p in All) if (p.FeatureKey == featureKey) return p;
        return null;
    }

        public static PageDefinition? FindAny(string featureKey)
        => Find(featureKey) ?? FeaturePages.Find(featureKey)?.ToPage();

        public static string RunPreview(string featureKey)
    {
        var sb = new StringBuilder();
        switch (featureKey)
        {
            case "nettank":
            {
                var r = NetTankEngine.Run(new NtkRequest("TNK-1", "PATCH310606-G-316", 100, 200, 50,
                    new NtkLevels(0, 2.5, 5, "m"), NtkStorageLaw.CYLINDER, 2.0, NtkMinVolumeBasis.UNKNOWN,
            0, null, "m³", NtkOverflow.UNKNOWN, false, "rT1", "rT1", true));
                sb.AppendLine("수면고 " + (r.SurfaceElevation?.ToString("0.000") ?? "NULL") + " m");
                sb.AppendLine("V(init) " + (r.VolumeAtInit?.ToString("0.000") ?? "보류(V_min 미확정)") + " m³");
                sb.AppendLine(r.Errors.Count == 0 ? "오류 0" : string.Join(" / ", r.Errors));
                sb.AppendLine(r.Receipt.Replace("\n", " · "));
                break;
            }
            case "netpipe":
            {
                var r = NetPipeEngine.Run(new NtpRequest("MODEL-A", "rP1", "rP1", "P-20", "UUID-P20",
                    "N-1", "N-2", new List<NtpEndpoint> { new("N-1", true), new("N-2", true) }, false,
                    300, NtpDiameterRole.HYDRAULIC_INNER, "mm", 120.5, 130.0, "m",
                    NtpRoughnessLaw.HAZEN_WILLIAMS_C, 100, "-", null, NtpPipeStatus.OPEN, 0.8, false,
                    new List<NtpExistingLink>(), "PATCH310606-G-317", false));
                sb.AppendLine("내경역할 " + r.DiameterRoleResolved + " · 길이분리 " + r.LengthSeparatedFromDrawing);
                sb.AppendLine(r.Errors.Count == 0 ? "오류 0" : string.Join(" / ", r.Errors));
                sb.AppendLine(r.Receipt.Replace("\n", " · "));
                break;
            }
            case "netpump":
            {
                var r = NetPumpEngine.Run(new NpmRequest("MODEL-A", "rU1", "rU1", "PM-1", "UUID-PM1",
                    "N-1", "N-2", new List<NpmEndpoint> { new("N-1", true), new("N-2", true) }, false,
                    NpmSpecMode.CURVE, new List<NpmCurvePoint> { new(10, 40), new(20, 30), new(30, 18) },
                    "L/s", "m", null, null, null, null, NpmPumpStatus.ON, "PMP", 20, 30,
                    new List<NpmExistingLink>(), "PATCH310606-G-318", false));
                sb.AppendLine("모드 " + r.SpecModeExplicit + " · 곡선순서 " + r.CurveOrderValidated);
                sb.AppendLine(r.Errors.Count == 0 ? "오류 0" : string.Join(" / ", r.Errors));
                sb.AppendLine(r.Receipt.Replace("\n", " · "));
                break;
            }
            case "netvalve":
            {
                var nodes = new List<NvvEndpoint>
                {
                    new("N-1", true, NvvNodeKind.JUNCTION), new("N-2", true, NvvNodeKind.JUNCTION),
                };
                var r = NetValveEngine.Run(new NvvRequest("MODEL-A", "rV1", "rV1", "VV-1", "UUID-VV1",
                    "N-1", "N-2", nodes, false, NvvValveKind.PRV, 200, NtpDiameterRole.HYDRAULIC_INNER, "mm",
                    45.5, NvvSettingRole.PRESSURE, "m", null, null,
                    new List<(NvvNodeKind, NvvNodeKind)>(), NvvValveStatus.ACTIVE, "VLV",
                    new List<NvvExistingLink>(), "PATCH310606-G-319", false));
                sb.AppendLine("kind " + r.KindExplicit + " · setting역할 " + r.SettingRoleBound);
                sb.AppendLine(r.Errors.Count == 0 ? "오류 0" : string.Join(" / ", r.Errors));
                sb.AppendLine(r.Receipt.Replace("\n", " · "));
                break;
            }
            case "conduitedit":
            {
                var owned = new List<CdeOwnedField>
                {
                    new(0, "ID", "CP-1"), new(1, "OFFSET", "0.2"),
                };
                var r = ConduitEditEngine.Run(new CdeRequest("CP-1", "rC1", "rC1", "CONDUITS-v1",
                    owned, new List<CdeFieldPatch> { new("OFFSET", 0.25, null) }, CdeOffsetMode.DEPTH,
                    0.25, 10.5, 10.75, "EL.m", "EL.m", "m", "m", 100, 0.013, 0.01,
                    CdeShapeSchema.CIRCULAR, null, null,
                    new List<string> { "MH1", "MH2" }, new List<string> { "CP-1" },
                    false, false, false));
                sb.AppendLine("offset모드 " + r.OffsetModeExplicit + " · 결과재작성 " + (!r.ResultsNotRewritten ? "TRUE" : "FALSE"));
                sb.AppendLine(r.Errors.Count == 0 ? "오류 0" : string.Join(" / ", r.Errors));
                sb.AppendLine(r.Receipt.Replace("\n", " · "));
                break;
            }
            case "netmodelbuilder":
            {
                var segs = new List<NmbSegment>
                {
                    new("S1", "PIPE", new List<NmbPoint> { new(0, 0, null), new(10, 0, null) }),
                    new("S2", "PIPE", new List<NmbPoint> { new(10, 0, null), new(20, 0, null) }),
                };
                var r = NetModelBuilderEngine.Run(new NmbRequest(segs,
                    new List<NmbExistingNode> { new("N-A", 0, 0, null) }, new List<string> { "PIPE" },
                    "b1", "b1", "EPSG:5186", "m", "m", "TOL-A", 0.01, null, "EL.m",
                    NmbCrossingPolicy.SPLIT_AT_CROSSING, NmbEndpointPolicy.JOIN_WITHIN_TOLERANCE,
                    NmbClusterPolicy.COMPLETE_LINK, true, false, false, "PATCH310606-G-313", true));
                sb.AppendLine("절점 " + r.NodeCount + " · 링크 " + r.LinkCount);
                sb.AppendLine(r.Errors.Count == 0 ? "오류 0" : string.Join(" / ", r.Errors));
                sb.AppendLine(r.Receipt.Replace("\n", " · "));
                break;
            }
            default:
                sb.AppendLine("파일럿 페이지 아님 — 기존 PT 명령으로 실행하세요.");
                break;
        }
        return sb.ToString().TrimEnd();
    }
}
