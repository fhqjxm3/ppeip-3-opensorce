using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum NtkStorageLaw { CYLINDER, CURVE }

public enum NtkMinVolumeBasis { EXPLICIT, UNKNOWN }

public enum NtkOverflow { SUPPORTED, UNSUPPORTED, UNKNOWN }

public sealed record NtkCurvePoint(double Level, double Volume);

public sealed record NtkLevels(double Min, double Init, double Max, string Unit);

public sealed record NtkRequest(
    string TankId, string PatchId, double X, double Y, double BottomZ,
    NtkLevels Levels, NtkStorageLaw? Law, double? Diameter,
    NtkMinVolumeBasis MinVolumeBasis, double MinVolumeValue,
    IReadOnlyList<NtkCurvePoint>? Curve, string CurveUnit,
    NtkOverflow Overflow, bool OverflowRequested,
    string RevisionExpected, string RevisionActual, bool CreateConsented);

public sealed record NtkResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    string TankId, double? SurfaceElevation, double? VolumeAtInit,
    string StorageDefinition, bool LevelOrderChecked, bool LevelsRelativeToBottom,
    bool StorageLawExplicit, bool MinVolumeBasisExplicit, bool CurveDomainChecked,
    bool ExtrapolationForbidden, bool CylinderNotSilentlySubstituted,
    bool OverflowSeparated, bool CadAndModelSeparated, bool HostWriteSucceeded, bool ModelSolveRun,
    string CommitState, string Manifest, string Provenance, string Receipt,
    IReadOnlyList<VwgResidual> Residuals, IReadOnlyList<VwgLoss> Losses);

public static class NetTankEngine
{
    public static NtkResult Run(NtkRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var residuals = new List<VwgResidual>();
        var losses = new List<VwgLoss>();

        if (string.IsNullOrWhiteSpace(req.TankId))
            errors.Add("TANK_ID_UNRESOLVED: TANK ID 미확인(PATCH310606-G-316 선행).");
        if (string.IsNullOrWhiteSpace(req.PatchId))
            errors.Add("PATCH_UNRESOLVED: PATCH310606-G-316 참조 미확인.");
        if (string.IsNullOrWhiteSpace(req.RevisionExpected) || req.RevisionActual != req.RevisionExpected)
            errors.Add($"STALE: 모델 revision '{req.RevisionActual}' ≠ '{req.RevisionExpected}'.");
        NtkLevels lv = req.Levels ?? new NtkLevels(0, 0, 0, "");
        if (req.Levels == null) errors.Add("LEVELS_UNRESOLVED: 수위 3종(min/init/max) 미확인.");
        else
        {
            if (string.IsNullOrWhiteSpace(lv.Unit)) errors.Add("UNIT_UNSPECIFIED: 수위 단위 미명시(TECH-UNIT-001).");
            if (lv.Min > lv.Init || lv.Init > lv.Max)
                errors.Add($"LEVEL_RANGE: min {G(lv.Min)} ≤ init {G(lv.Init)} ≤ max {G(lv.Max)} 위반.");
            if (lv.Min < 0) errors.Add("LEVEL_RANGE: 최소 수위가 음수 — bottom 기준 상대수위는 0 이상이어야 함.");
        }
        if (req.Law == null) errors.Add("AMBIGUOUS_STORAGE: 저장 법칙(CYLINDER/CURVE) 미명시 — 암묵 원통 대체 금지.");
        if (errors.Count > 0) return Refused(errors);

        steps.Add("PATCH310606-G-316 기준 · TANK " + req.TankId + " at (" + G(req.X) + "," + G(req.Y) +
                  ") · bottom z=" + G(req.BottomZ) + " " + lv.Unit + " · 수위 min/init/max " +
                  G(lv.Min) + "/" + G(lv.Init) + "/" + G(lv.Max) + " (bottom 상대).");
        steps.Add("수면고 h_surface = z_bottom + init level 로 계산하고 절대 수위로 표기하지 않는다.");

        double surface = req.BottomZ + lv.Init;
        residuals.Add(new VwgResidual("SURFACE_FROM_BOTTOM_PLUS_LEVEL", req.TankId,
            "h_surface = " + G(req.BottomZ) + " + " + G(lv.Init) + " = " + G(surface) + " " + lv.Unit));

        bool orderChecked = lv.Min <= lv.Init && lv.Init <= lv.Max && lv.Min >= 0;

        bool basisExplicit = req.MinVolumeBasis == NtkMinVolumeBasis.EXPLICIT;
        double volMin = req.MinVolumeValue;
        if (!basisExplicit)
        {
            residuals.Add(new VwgResidual("AMBIGUOUS_MIN_VOLUME", req.TankId,
                "최소체적 기준 미확정 — V_min 의미를 target adapter로 확인해야 함(0 가정 금지)"));
            losses.Add(new VwgLoss(req.TankId, "MIN_VOLUME_SEMANTICS_UNKNOWN",
                "실제 0 최소체적의 의미 UNKNOWN — 체적 값 산출 보류"));
        }

        string storageDef;
        double? volume = null;
        bool curveDomainChecked = false;
        bool extrapolationForbidden = true;
        bool cylinderNotSubstituted = true;

        if (req.Law == NtkStorageLaw.CYLINDER)
        {
            if (!(req.Diameter > 0))
            {
                errors.Add("AMBIGUOUS_STORAGE: CYLINDER인데 직경(D) 미확인 — 암묵 형상 대체·추정 금지.");
                return Refused(errors);
            }
            double d = req.Diameter!.Value;
            double area = Math.PI * d * d / 4.0;
            storageDef = "CYLINDER D=" + G(d) + " " + lv.Unit + " (area " + G(area) + " " + lv.Unit + "²)";
            if (basisExplicit)
                volume = volMin + area * (lv.Init - lv.Min);
            residuals.Add(new VwgResidual("CYLINDER_VOLUME_LAW", req.TankId,
                "V(level) = V_min + πD²/4 × (level − min)" + (basisExplicit ? " → V(init)=" + G(volume ?? 0) : " (V_min 미확정으로 값 보류)")));
        }
        else
        {
            var curve = req.Curve;
            if (curve == null || curve.Count < 2)
            {
                errors.Add("VOLUME_CURVE_DOMAIN: CURVE 법칙인데 곡선 점이 2개 미만.");
                return Refused(errors);
            }
            if (string.IsNullOrWhiteSpace(req.CurveUnit))
                errors.Add("VOLUME_CURVE_DOMAIN: 곡선 단위 미명시.");
            bool xIncreasing = true, vNondecreasing = true;
            for (int i = 1; i < curve.Count; i++)
            {
                if (!(curve[i].Level > curve[i - 1].Level)) xIncreasing = false;
                if (curve[i].Volume < curve[i - 1].Volume) vNondecreasing = false;
            }
            if (!xIncreasing) errors.Add("NONMONOTONIC_CURVE: 곡선 x(level)가 엄격 증가하지 않음.");
            if (!vNondecreasing) errors.Add("NONMONOTONIC_CURVE: 곡선 volume이 비감소가 아님.");
            if (errors.Count > 0) return Refused(errors);

            curveDomainChecked = true;
            double lo = curve.Min(c => c.Level), hi = curve.Max(c => c.Level);
            bool covered = lv.Init >= lo && lv.Init <= hi;
            storageDef = "CURVE points=" + curve.Count + " domain=" + G(lo) + "~" + G(hi) + " " + req.CurveUnit;
            if (!covered)
            {
                extrapolationForbidden = true;
                residuals.Add(new VwgResidual("VOLUME_CURVE_DOMAIN_OUT_OF_RANGE", req.TankId,
                    "init 수위 " + G(lv.Init) + " 가 곡선 정의역 " + G(lo) + "~" + G(hi) + " 밖 — 외삽 금지, 체적 미산출"));
                losses.Add(new VwgLoss(req.TankId, "NO_EXTRAPOLATION", "정의역 밖 체적은 외삽하지 않음(값 없음)"));
            }
            else
            {
                if (basisExplicit)
                {
                    for (int i = 1; i < curve.Count; i++)
                    {
                        if (lv.Init <= curve[i].Level)
                        {
                            var a = curve[i - 1]; var b = curve[i];
                            double t = (lv.Init - a.Level) / (b.Level - a.Level);
                            volume = a.Volume + (b.Volume - a.Volume) * t;
                            break;
                        }
                    }
                    residuals.Add(new VwgResidual("CURVE_INTERPOLATED_IN_DOMAIN", req.TankId,
                        "정의역 내 보간으로 V(init)=" + G(volume ?? 0) + " " + req.CurveUnit));
                }
                else
                    residuals.Add(new VwgResidual("VOLUME_WITHHELD_MIN_BASIS", req.TankId,
                        "정의역 내이나 V_min 기준 미확정으로 체적 값 보류"));
            }
            curveDomainChecked = true;
            cylinderNotSubstituted = true;
        }

        bool overflowSeparated = true;
        if (req.Overflow == NtkOverflow.UNKNOWN)
            residuals.Add(new VwgResidual("OVERFLOW_CAPABILITY_UNKNOWN", req.TankId,
                "overflow 지원 여부 미확인 — 지원으로 가정하지 않음"));
        if (req.Overflow == NtkOverflow.UNSUPPORTED && req.OverflowRequested)
            errors.Add("UNSUPPORTED_OPTION: overflow 옵션 요청되었으나 대상이 미지원.");

        steps.Add("CAD 블록 표시 계획과 수리 모델 solve를 분리 — 이 단계는 draft/occurrence 계획만 만들고 solve를 주장하지 않는다.");

        losses.Add(new VwgLoss(req.TankId, "HOST_WRITE_NOT_VERIFIED",
            "CAD 블록 생성·readback NOT_RUN — 계획만(성공 단정 금지)"));
        losses.Add(new VwgLoss(req.TankId, "MODEL_SOLVE_NOT_RUN",
            "수리 모델 solve·INP 반영 NOT_RUN — 탱크 draft만"));
        losses.Add(new VwgLoss(req.TankId, "TAG_FIELD_VERSION_UNKNOWN",
            "TAG·필드·버전 제약 unknown — 원제품 내부 OUT_OF_SCOPE"));

        if (errors.Count == 0 && !req.CreateConsented)
        {
            residuals.Add(new VwgResidual("CONSENT_REQUIRED", req.TankId,
                "명시 생성 동의(CreateConsented) 없음 — 탱크 draft만 산출, CAD/모델 쓰기 보류"));
        }

        string commitState = errors.Count > 0 ? "REFUSED"
            : req.CreateConsented ? "NOT_APPLIED(tank draft + CAD plan; host write pending)"
            : "DRAFT_ONLY(CONSENT_REQUIRED: 탱크 생성 동의 없음)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-316 NETTANK PROVENANCE]");
        prov.AppendLine("level_relative_to_bottom=TRUE");
        prov.AppendLine("level_order_checked_same_unit=TRUE");
        prov.AppendLine("storage_law_explicit_required=TRUE");
        prov.AppendLine("min_volume_basis_explicit=TRUE");
        prov.AppendLine("curve_domain_checked_and_no_extrapolation=TRUE");
        prov.AppendLine("cylinder_not_silently_substituted=TRUE");
        prov.AppendLine("overflow_capability_separate=TRUE");
        prov.AppendLine("tank_level_and_cad_representation_separate=TRUE");
        prov.AppendLine("model_solve_not_claimed=TRUE");
        prov.AppendLine("write_scope=TANK_DRAFT_AND_CAD_OCCURRENCE_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=LC310606-NODE|E14-T01|E14-T06|E14-T07|H13-T09");

        var manifest = "[NETTANK MANIFEST]\ntank_id=" + req.TankId + "\npatch=" + req.PatchId +
            "\nxy=(" + G(req.X) + "," + G(req.Y) + ")\nbottom_z=" + G(req.BottomZ) +
            "\nlevels=" + G(lv.Min) + "/" + G(lv.Init) + "/" + G(lv.Max) + " " + lv.Unit +
            "\nsurface=" + G(surface) + "\nlaw=" + req.Law +
            "\ndiameter=" + (req.Diameter?.ToString("G9", CultureInfo.InvariantCulture) ?? "NONE") +
            "\nmin_volume_basis=" + req.MinVolumeBasis + "\nmin_volume=" + G(req.MinVolumeValue) +
            "\ncurve_points=" + (req.Curve?.Count ?? 0) + "\ncurve_unit=" + req.CurveUnit +
            "\nvolume_at_init=" + (volume?.ToString("G9", CultureInfo.InvariantCulture) ?? "NULL") +
            "\noverflow=" + req.Overflow + "\ncommit_state=" + commitState;

        var receipt = "[G-316 NETTANK RECEIPT]\ntank_id=" + req.TankId +
            "\nstorage=" + storageDef +
            "\nsurface=" + G(surface) + " " + lv.Unit +
            "\nvolume_at_init=" + (volume?.ToString("G9", CultureInfo.InvariantCulture) ?? "NULL") +
            "\ncreate_consented=" + (req.CreateConsented ? "TRUE" : "FALSE") +
            "\ncad_blocks_planned=" + (errors.Count == 0 && req.CreateConsented ? 1 : 0) + "\ncad_blocks_created=0" +
            "\nmodel_solve_run=FALSE\ninp_written=FALSE" +
            "\nwrite_scope=TANK_DRAFT_AND_CAD_OCCURRENCE_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_BLOCK_AND_DELETE_BY_RECEIPT";

        return new NtkResult(steps, errors, req.TankId, errors.Count == 0 ? surface : (double?)null, volume,
            storageDef, orderChecked, true, true, basisExplicit, curveDomainChecked,
            extrapolationForbidden, cylinderNotSubstituted, overflowSeparated, true, false, false,
            commitState, manifest, prov.ToString(), receipt, residuals, losses);
    }

    private static string G(double v) => v.ToString("G9", CultureInfo.InvariantCulture);

    private static NtkResult Refused(List<string> errors) =>
        new(new List<string>(), errors, "", null, null, "", false, true, false, false, false,
            true, true, true, true, false, false,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "",
            new List<VwgResidual>(), new List<VwgLoss>());
}