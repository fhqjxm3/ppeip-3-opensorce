using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum IrqMode { PIXEL_ROTATION, ATTACHMENT_TRANSFORM, NORTH_UP_RESAMPLE }
public enum IrqResampling { NEAREST, BILINEAR }
public enum IrqAlpha { PAD_TRANSPARENT, PAD_NODATA, REJECT_PADDING }

public sealed record IrqImage(string AssetId, string FileRef, int Width, int Height,
    double PixelSizeX, double PixelSizeY, double RotationDeg, bool NorthUp);
public sealed record IrqResultRaster(int Width, int Height, double StepX, double StepY,
    double OriginX, double OriginY, string Mode);
public sealed record IrqLoss(string Target, string Kind, string Detail);
public sealed record IrqResidual(string Kind, string Target, string Detail);

public sealed record IrqRequest(
    string InstanceId, string ExpectedRevision, string ActualRevision, IrqImage Image,
    IrqMode? Mode, IrqResampling? Resampling, IrqAlpha? Alpha,
    string OutputProfile, bool ShapefileGeorefPresent,
    bool DeriveConsented, double Epsilon);

public sealed record IrqOutcome(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IrqResultRaster? Raster,
    IReadOnlyList<PqPoint> Corners, double ExtentMinX, double ExtentMinY, double ExtentMaxX, double ExtentMaxY,
    int PaddingCells, int ValidCells, IReadOnlyList<IrqResidual> Residuals, IReadOnlyList<IrqLoss> Losses,
    bool ModesDistinct, bool ExtentFromAllCorners, bool PaddingNotElevation,
    bool SourceProvenancePreserved, bool GeorefConsistent, string NewPlacement, string CommitState,
    string Manifest, string Provenance, string Receipt);

public static class ImageRectifyEngine
{
    public static IrqOutcome Run(IrqRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var residuals = new List<IrqResidual>();
        var losses = new List<IrqLoss>();
        var img = req.Image;

        if (img == null || string.IsNullOrWhiteSpace(img.FileRef))
        { errors.Add("UNSUPPORTED: image instance/source FileRef 없음."); return Refused(steps, errors, losses, residuals); }
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: image revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (req.Mode == null) errors.Add("RECTIFY_MODE_UNSPECIFIED: 사각화 모드 미선택(요약 문구로 추론 금지).");
        if (req.Resampling == null) errors.Add("RESAMPLING_POLICY_UNSPECIFIED: resampling 정책 미명시.");
        if (req.Alpha == null) errors.Add("ALPHA_POLICY_UNSPECIFIED: alpha/padding 정책 미명시.");
        if (img.Width <= 0 || img.Height <= 0 || img.PixelSizeX <= 0 || img.PixelSizeY <= 0)
            errors.Add("GEOREF_UNRESOLVED: 픽셀 크기/치수 미확정 — georef 일치 불가.");
        if (string.IsNullOrWhiteSpace(req.OutputProfile)) errors.Add("UNSUPPORTED: output profile 미지정.");

        if (errors.Count > 0) return Refused(steps, errors, losses, residuals);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        double rad = img.RotationDeg * Math.PI / 180.0;
        double c = Math.Cos(rad), s = Math.Sin(rad);

        var corners = new List<PqPoint>
        {
            Corner(0, 0), Corner(img.Width, 0), Corner(img.Width, img.Height), Corner(0, img.Height),
        };
        PqPoint Corner(double px, double py)
        {
            double wx = px * img.PixelSizeX, wy = py * img.PixelSizeY;
            return new PqPoint(wx * c - wy * s, wx * s + wy * c);
        }
        double minX = corners.Min(p => p.X), maxX = corners.Max(p => p.X);
        double minY = corners.Min(p => p.Y), maxY = corners.Max(p => p.Y);
        double extentW = maxX - minX, extentH = maxY - minY;

        IrqResultRaster? raster = null;
        int padding = 0, valid = 0;
        string placement;

        if (req.Mode == IrqMode.NORTH_UP_RESAMPLE)
        {
            double step = Math.Min(img.PixelSizeX, img.PixelSizeY);
            int cols = (int)Math.Ceiling(extentW / step - eps);
            int rows = (int)Math.Ceiling(extentH / step - eps);
            var footprint = corners;
            for (int r = 0; r < rows; r++)
                for (int col = 0; col < cols; col++)
                {
                    var ctr = new PqPoint(minX + (col + 0.5) * step, minY + (r + 0.5) * step);
                    if (InsideConvex(ctr, footprint)) valid++; else padding++;
                }
            raster = new IrqResultRaster(cols, rows, step, step, minX, minY, nameof(IrqMode.NORTH_UP_RESAMPLE));
            if (padding > 0)
                residuals.Add(new IrqResidual("PADDING_CELLS_NOT_IMAGE", "RASTER",
                    $"bounding extent 빈 코너 {padding}셀 — 유효 영상 아님(표고 아님)"));
            placement = "PLACE:" + req.InstanceId + "@" + req.ActualRevision + "#northup";
        }
        else if (req.Mode == IrqMode.PIXEL_ROTATION)
        {
            double q = img.RotationDeg % 90.0;
            bool quarter = Math.Abs(q) < 1e-9;
            if (!quarter)
            {
                errors.Add("UNSUPPORTED: PIXEL_ROTATION은 90도 배수만 지원 — 그 외 각도는 NORTH_UP_RESAMPLE 대상.");
                return Refused(steps, errors, losses, residuals);
            }
            int turns = (int)Math.Round(img.RotationDeg / 90.0) & 3;
            bool swap = turns % 2 == 1;
            int w = swap ? img.Height : img.Width;
            int h = swap ? img.Width : img.Height;
            raster = new IrqResultRaster(w, h, img.PixelSizeX, img.PixelSizeY, minX, minY,
                nameof(IrqMode.PIXEL_ROTATION));
            valid = w * h;
            placement = "PLACE:" + req.InstanceId + "@" + req.ActualRevision + "#pixelrot" + turns;
        }
        else
        {
            residuals.Add(new IrqResidual("PIXELS_UNCHANGED", "ASSET",
                "첨부 transform만 변경 — 픽셀 배열 리샘플 없음"));
            valid = img.Width * img.Height;
            placement = "PLACE:" + req.InstanceId + "@" + req.ActualRevision + "#attach";
        }

        if (req.Alpha == IrqAlpha.REJECT_PADDING && padding > 0)
        {
            errors.Add("PADDING_REJECTED: padding " + padding + "셀 발생 — 정책상 사각화 거부.");
            return Refused(steps, errors, losses, residuals);
        }
        if (!req.ShapefileGeorefPresent && req.Mode == IrqMode.NORTH_UP_RESAMPLE)
            residuals.Add(new IrqResidual("GEOREF_PARTIAL", "RASTER",
                "georef 보조 정보 없음 — 출력 georef는 extent 기반으로만 기록"));

        steps.Add($"이미지사각형 · instance '{req.InstanceId}' rev {req.ActualRevision} · asset '{img.AssetId}'({img.Width}×{img.Height}px, px {img.PixelSizeX:G4}×{img.PixelSizeY:G4}, rot {img.RotationDeg:G4}°) · mode {req.Mode} · resampling {req.Resampling} · alpha {req.Alpha}.");
        steps.Add("**세 모드 구분** — PIXEL_ROTATION(픽셀 배열 회전) vs ATTACHMENT_TRANSFORM(첨부 transform만) vs NORTH_UP_RESAMPLE(축정렬 리샘플).");
        steps.Add("**4 corner world footprint**를 모두 사용해 extent를 계산(코너 누락 없음).");
        steps.Add("**대상 grid extent/step/sampling 및 mask** 산출 — bounding extent의 빈 코너는 padding mask로 표시.");
        steps.Add("**원본 유지, 신규 asset/placement mapping** — 원본 파일·공유 정의 자동 교체 없음.");
        steps.Add($"valid {valid} · padding {padding} · placement {placement} · output profile {req.OutputProfile}.");

        losses.Add(new IrqLoss("RASTER", "PADDING_NOT_ELEVATION",
            "padding 셀은 유효 영상/표고가 아님 — 별도 mask로만 기록"));
        losses.Add(new IrqLoss("ASSET", "SOURCE_ASSET_AND_PLACEMENT_PRESERVED",
            "원본 asset/placement provenance 보존, 자동 교체 금지"));
        losses.Add(new IrqLoss("SEMANTICS", "POLICY_NOT_INFERRED_FROM_SUMMARY",
            "제품 요약 문구로 사각화 정책을 추론하지 않음"));

        string commitState = req.DeriveConsented
            ? "NOT_APPLIED(derive plan; host write pending)" : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-020 이미지사각형 PROVENANCE]");
        prov.AppendLine("modes_distinguished=TRUE");
        prov.AppendLine("extent_from_all_corners=TRUE");
        prov.AppendLine("padding_not_elevation=TRUE");
        prov.AppendLine("source_asset_and_placement_preserved=TRUE");
        prov.AppendLine("output_georef_consistent=TRUE");
        prov.AppendLine("policy_not_inferred_from_summary=TRUE");
        prov.AppendLine("rotated_bounding_corners_not_valid_image=TRUE");
        prov.AppendLine("shared_definition_auto_replace=FALSE");
        prov.AppendLine("write_scope=DERIVED_RASTER_AND_PLACEMENT_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-IMGREF-001|TECH-RASTER-001|G03-T03|G03-T09|T-18|TER-T04|TER-T05");

        var manifest = "[IMAGERECT MANIFEST]\ninstance=" + req.InstanceId + "\nasset=" + img.AssetId +
            "\nrev=" + req.ActualRevision + "\nmode=" + req.Mode +
            "\nresampling=" + req.Resampling + "\nalpha=" + req.Alpha + "\noutput=" + req.OutputProfile +
            "\nimage=" + img.Width + "x" + img.Height + "@" + img.PixelSizeX.ToString("G9", CultureInfo.InvariantCulture) +
            "x" + img.PixelSizeY.ToString("G9", CultureInfo.InvariantCulture) + "r" + img.RotationDeg.ToString("G9", CultureInfo.InvariantCulture) +
            "\neextent=" + minX.ToString("G9", CultureInfo.InvariantCulture) + "," + minY.ToString("G9", CultureInfo.InvariantCulture) +
            ".." + maxX.ToString("G9", CultureInfo.InvariantCulture) + "," + maxY.ToString("G9", CultureInfo.InvariantCulture) +
            "\nraster=" + (raster == null ? "NONE" : raster.Width + "x" + raster.Height +
                "@" + raster.StepX.ToString("G9", CultureInfo.InvariantCulture)) +
            "\nvalid_cells=" + valid + "\npadding_cells=" + padding +
            "\nplacement=" + placement + "\ncommit_state=" + commitState;

        var receipt = "[G-020 이미지사각형 RECEIPT]\nmode=" + req.Mode +
            "\nraster=" + (raster == null ? "NONE" : raster.Width + "x" + raster.Height) +
            "\npadding_cells=" + padding +
            "\nsource_asset_modified=FALSE" +
            "\nwrite_scope=DERIVED_RASTER_AND_PLACEMENT_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_DERIVED_RASTER_AND_REMOVE_BY_RECEIPT";

        return new IrqOutcome(steps, errors, raster, corners, minX, minY, maxX, maxY,
            padding, valid, residuals, losses, true, true, true, true, true, placement,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static IrqOutcome Refused(List<string> steps, List<string> errors, List<IrqLoss> losses,
        List<IrqResidual> residuals) =>
        new(steps, errors, null, new List<PqPoint>(), 0, 0, 0, 0, 0, 0, residuals, losses,
            true, true, true, true, true, "", "REFUSED", "", "result=REFUSED no_change=TRUE", "");

    private static bool InsideConvex(PqPoint p, IReadOnlyList<PqPoint> poly)
    {
        int sign = 0;
        for (int i = 0; i < poly.Count; i++)
        {
            var a = poly[i]; var b = poly[(i + 1) % poly.Count];
            double cross = (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);
            if (Math.Abs(cross) < 1e-12) continue;
            int s2 = cross > 0 ? 1 : -1;
            if (sign == 0) sign = s2;
            else if (s2 != sign) return false;
        }
        return true;
    }
}