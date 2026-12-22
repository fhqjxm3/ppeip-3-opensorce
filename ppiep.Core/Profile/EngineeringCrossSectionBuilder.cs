using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ppiep.Core;

public static class EngineeringCrossSectionBuilder
{
    private const string LayerGround = "PPIEP_XSEC_GROUND";
    private const string LayerSoil = "PPIEP_XSEC_SOIL";
    private const string LayerExcav = "PPIEP_XSEC_EXCAV";
    private const string LayerPipe = "PPIEP_XSEC_PIPE";
    private const string LayerDim = "PPIEP_XSEC_DIM";
    private const string LayerText = "PPIEP_XSEC_TEXT";

    public static ShowcaseDrawingPlan BuildDrawingPlan(
        EngineeringCrossSectionResult result,
        int columns = 3,
        double cellSpacingX = 16.0,
        double cellSpacingY = 13.0,
        double originX = 0.0,
        double originY = 0.0)
    {
        if (result == null) throw new ArgumentNullException(nameof(result));
        if (result.Errors.Count > 0 || result.Stations.Count == 0)
            throw new InvalidOperationException("작도 가능한 유효 측점 횡단 결과가 없습니다.");

        int cols = Math.Max(1, columns);
        double maxTopW = result.Stations.Max(s => Math.Max(s.Shoring.TopWidthM, s.PavementRestoreWidthM));
        double maxDepth = result.Stations.Max(s => s.Shoring.ExcavationDepthM);
        double stepX = Math.Max(cellSpacingX, maxTopW + 12.0);
        double stepY = Math.Max(cellSpacingY, maxDepth + 13.5);

        var segments = new List<ShowcaseSegment2D>();
        var circles = new List<ShowcaseCircle2D>();
        var labels = new List<ShowcaseLabel2D>();
        var artifacts = new List<string>();
        var badges = new List<string>();

        for (int i = 0; i < result.Stations.Count; i++)
        {
            StationQuantityResult st = result.Stations[i];
            int col = i % cols;
            int row = i / cols;

            double cx = originX + col * stepX + stepX * 0.5;
            double gy = originY - row * stepY;

            double halfBot = st.Shoring.BottomWidthM * 0.5;
            double halfTop = st.Shoring.TopWidthM * 0.5;
            double halfGround = Math.Max(halfTop + 2.2, st.PavementRestoreWidthM * 0.5 + 1.2);
            double excDepth = st.Shoring.ExcavationDepthM;
            double by = gy - excDepth;
            double paveThick = st.PavementThicknessAppliedM;
            double soilTopY = gy - paveThick;

            segments.Add(new ShowcaseSegment2D(cx - halfGround, gy, cx + halfGround, gy, LayerGround, 2));
            if (paveThick > 1e-6)
            {
                double halfPave = st.PavementRestoreWidthM * 0.5;
                segments.Add(new ShowcaseSegment2D(cx - halfPave, soilTopY, cx + halfPave, soilTopY, LayerGround, 2));
                segments.Add(new ShowcaseSegment2D(cx - halfPave, gy, cx - halfPave, soilTopY, LayerGround, 2));
                segments.Add(new ShowcaseSegment2D(cx + halfPave, gy, cx + halfPave, soilTopY, LayerGround, 2));

                double surfT = Math.Min(paveThick, Math.Max(0.0, result.Pavement.SurfaceThicknessM));
                double baseT = Math.Min(Math.Max(0.0, paveThick - surfT), Math.Max(0.0, result.Pavement.BaseThicknessM));
                if (surfT > 1e-6 && surfT < paveThick - 1e-6)
                    segments.Add(new ShowcaseSegment2D(cx - halfPave, gy - surfT, cx + halfPave, gy - surfT, LayerGround, 8));
                if (baseT > 1e-6 && surfT + baseT < paveThick - 1e-6)
                    segments.Add(new ShowcaseSegment2D(cx - halfPave, gy - surfT - baseT, cx + halfPave, gy - surfT - baseT, LayerGround, 8));
            }

            double layerCurY = soilTopY;
            foreach (LayerAreaBreakdown lyr in st.Layers)
            {
                double nextY = layerCurY - lyr.ThicknessM;
                double halfL = Math.Max(lyr.TopWidthM * 0.5, halfGround * 0.85);
                segments.Add(new ShowcaseSegment2D(cx - halfL, nextY, cx + halfL, nextY, LayerSoil, 8));
                labels.Add(new ShowcaseLabel2D(
                    cx + halfL + 0.35,
                    (layerCurY + nextY) * 0.5,
                    $"{lyr.KoreanName}({lyr.ThicknessM:0.##}m)",
                    0.28,
                    LayerSoil,
                    8));
                layerCurY = nextY;
            }

            if (st.GroundwaterElevM.HasValue)
            {
                double gwDepth = st.Pipe.GroundElevM - st.GroundwaterElevM.Value;
                double gwY = gy - gwDepth;
                double halfGw = halfGround * 0.9;
                segments.Add(new ShowcaseSegment2D(cx - halfGw, gwY, cx + halfGw, gwY, LayerSoil, 5));
                labels.Add(new ShowcaseLabel2D(
                    cx - halfGw,
                    gwY + 0.18,
                    $"WL {st.GroundwaterElevM.Value:0.00}",
                    0.25,
                    LayerSoil,
                    5));
            }

            segments.Add(new ShowcaseSegment2D(cx - halfBot, by, cx + halfBot, by, LayerExcav, 1));
            if (st.Shoring.ResolvedMethod == ExcavationMethod.OpenCutSlope)
            {
                segments.Add(new ShowcaseSegment2D(cx - halfBot, by, cx - halfTop, soilTopY, LayerExcav, 3));
                segments.Add(new ShowcaseSegment2D(cx + halfBot, by, cx + halfTop, soilTopY, LayerExcav, 3));
                if (paveThick > 1e-6)
                {
                    segments.Add(new ShowcaseSegment2D(cx - halfTop, soilTopY, cx - halfTop, gy, LayerExcav, 3));
                    segments.Add(new ShowcaseSegment2D(cx + halfTop, soilTopY, cx + halfTop, gy, LayerExcav, 3));
                }
            }
            else
            {
                double wallTop = gy + 0.25;
                double wallBot = by - 0.50;
                const double wallThick = 0.14;
                segments.Add(new ShowcaseSegment2D(cx - halfBot, wallBot, cx - halfBot, wallTop, LayerExcav, 1));
                segments.Add(new ShowcaseSegment2D(cx - halfBot - wallThick, wallBot, cx - halfBot - wallThick, wallTop, LayerExcav, 1));
                segments.Add(new ShowcaseSegment2D(cx + halfBot, wallBot, cx + halfBot, wallTop, LayerExcav, 1));
                segments.Add(new ShowcaseSegment2D(cx + halfBot + wallThick, wallBot, cx + halfBot + wallThick, wallTop, LayerExcav, 1));

                foreach (double sd in st.Shoring.StrutDepthsM)
                {
                    double sy = gy - sd;
                    segments.Add(new ShowcaseSegment2D(cx - halfBot, sy, cx + halfBot, sy, LayerExcav, 1));
                }
            }

            double bedThick = result.Bedding.Kind == BeddingKind.None ? 0.0 : Math.Max(0.0, result.Bedding.ThicknessM);
            double pipeRadiusOut = st.Pipe.OdM * 0.5;
            double pipeRadiusIn = Math.Max(0.02, pipeRadiusOut - st.Pipe.WallThicknessM);
            double pipeCenterY = by + bedThick + pipeRadiusOut;

            circles.Add(new ShowcaseCircle2D(cx, pipeCenterY, pipeRadiusOut, LayerPipe, 4));
            circles.Add(new ShowcaseCircle2D(cx, pipeCenterY, pipeRadiusIn, LayerPipe, 4));

            if (result.Bedding.Kind != BeddingKind.None && bedThick > 0.0)
            {
                double bedTopY = result.Bedding.Kind switch
                {
                    BeddingKind.Concrete360 => pipeCenterY + pipeRadiusOut + 0.15,
                    BeddingKind.Concrete180 => pipeCenterY,
                    BeddingKind.SandCompacted => by + bedThick + pipeRadiusOut * 0.5,
                    _ => by + bedThick
                };
                double halfBed = result.Bedding.Kind == BeddingKind.Concrete180 || result.Bedding.Kind == BeddingKind.Concrete360
                    ? Math.Min(halfBot, pipeRadiusOut + result.Bedding.SideClearanceM)
                    : halfBot;
                segments.Add(new ShowcaseSegment2D(cx - halfBed, bedTopY, cx + halfBed, bedTopY, LayerPipe, 6));
                segments.Add(new ShowcaseSegment2D(cx - halfBed, by, cx - halfBed, bedTopY, LayerPipe, 6));
                segments.Add(new ShowcaseSegment2D(cx + halfBed, by, cx + halfBed, bedTopY, LayerPipe, 6));
            }

            double dimBottomY = by - 0.85;
            segments.Add(new ShowcaseSegment2D(cx - halfBot, dimBottomY, cx + halfBot, dimBottomY, LayerDim, 7));
            segments.Add(new ShowcaseSegment2D(cx - halfBot, dimBottomY - 0.18, cx - halfBot, dimBottomY + 0.18, LayerDim, 7));
            segments.Add(new ShowcaseSegment2D(cx + halfBot, dimBottomY - 0.18, cx + halfBot, dimBottomY + 0.18, LayerDim, 7));
            labels.Add(new ShowcaseLabel2D(
                cx,
                dimBottomY - 0.35,
                $"B={st.Shoring.BottomWidthM:0.00}m / T={st.Shoring.TopWidthM:0.00}m",
                0.28,
                LayerDim,
                7,
                Centered: true));

            double dimLeftX = cx - halfGround - 0.6;
            segments.Add(new ShowcaseSegment2D(dimLeftX, by, dimLeftX, gy, LayerDim, 7));
            segments.Add(new ShowcaseSegment2D(dimLeftX - 0.18, by, dimLeftX + 0.18, by, LayerDim, 7));
            segments.Add(new ShowcaseSegment2D(dimLeftX - 0.18, gy, dimLeftX + 0.18, gy, LayerDim, 7));
            labels.Add(new ShowcaseLabel2D(
                dimLeftX - 0.25,
                (gy + by) * 0.5,
                $"H={excDepth:0.00}m",
                0.28,
                LayerDim,
                7,
                Centered: true));

            double callX = cx + halfGround + 0.35;
            labels.Add(new ShowcaseLabel2D(callX, gy, $"GL {st.Pipe.GroundElevM:0.00}", 0.24, LayerText, 2));
            labels.Add(new ShowcaseLabel2D(callX, by + bedThick, $"INV {st.Pipe.OuterInvertElevM:0.00}", 0.24, LayerText, 4));
            labels.Add(new ShowcaseLabel2D(callX, by, $"저면 {st.Pipe.GroundElevM - excDepth:0.00}", 0.24, LayerText, 8));

            string methodKor = MethodKorean(st.Shoring.ResolvedMethod);
            labels.Add(new ShowcaseLabel2D(
                cx,
                gy + 1.35,
                $"{st.StationId} ({RecentSourceStore.FormatStation(st.ChainageM)}) · {methodKor}",
                0.38,
                LayerText,
                7,
                Centered: true));

            string kdsTag = st.Pipe.CoverPass ? "PASS" : "FAIL";
            short kdsColor = st.Pipe.CoverPass ? (short)3 : (short)1;
            labels.Add(new ShowcaseLabel2D(
                cx,
                gy + 0.78,
                $"EL {st.Pipe.GroundElevM:0.00} / INV {st.Pipe.OuterInvertElevM:0.00} / 토피 {st.Pipe.CoverDepthM:0.00}m [{kdsTag}]",
                0.30,
                LayerText,
                kdsColor,
                Centered: true));

            double tblW = Math.Max(7.8, st.Shoring.TopWidthM + 2.4);
            double tblL = cx - tblW * 0.5;
            double tblR = cx + tblW * 0.5;
            double tblTop = dimBottomY - 0.72;
            double tblMid = tblTop - 0.65;
            double tblBot = tblMid - 0.68;
            segments.Add(new ShowcaseSegment2D(tblL, tblTop, tblR, tblTop, LayerText, 7));
            segments.Add(new ShowcaseSegment2D(tblL, tblMid, tblR, tblMid, LayerText, 8));
            segments.Add(new ShowcaseSegment2D(tblL, tblBot, tblR, tblBot, LayerText, 7));
            string[] mHdrs = { "굴착(㎡/m)", "기초(㎡/m)", "되메움(㎡/m)", "잔토L(㎡/m)", "포장(㎡/m)" };
            string[] mVals =
            {
                $"{st.TotalGrossAreaM2:0.00}",
                $"{st.BeddingAreaM2:0.00}",
                $"{st.GeneralBackfillAreaM2:0.00}",
                $"{st.SpoilLooseAreaM2:0.00}",
                $"{st.PavementRestoreWidthM:0.00}",
            };
            double mColW = tblW / mHdrs.Length;
            for (int c = 0; c <= mHdrs.Length; c++)
            {
                double vx = tblL + c * mColW;
                segments.Add(new ShowcaseSegment2D(vx, tblTop, vx, tblBot, LayerText, c == 0 || c == mHdrs.Length ? (short)7 : (short)8));
                if (c < mHdrs.Length)
                {
                    double colCx = vx + mColW * 0.5;
                    labels.Add(new ShowcaseLabel2D(colCx, (tblTop + tblMid) * 0.5, mHdrs[c], 0.22, LayerText, 8, Centered: true));
                    labels.Add(new ShowcaseLabel2D(colCx, (tblMid + tblBot) * 0.5, mVals[c], 0.24, LayerText, 7, Centered: true));
                }
            }
        }

        var s0 = result.Summary;
        badges.Add(s0.CoverFailCount == 0
            ? $"[KDS 61] 전 측점 토피 PASS ({s0.StationCount}개소)"
            : $"[KDS 61] 토피 미달 {s0.CoverFailCount}/{s0.StationCount}개소");
        badges.Add($"[토공] 총굴착 {s0.TotalExcavationM3:0.0}㎥ · 잔토(L) {s0.SpoilLooseM3:0.0}㎥ · 포장복구 {s0.PavementRestoreAreaM2:0.0}㎡");

        string title = $"노선 {result.RouteId} 관로 횡단면도 (측점 {s0.StationCount}개 · 연장 {s0.TotalLengthM:0.##}m) | {string.Join(" | ", badges)}";
        labels.Add(new ShowcaseLabel2D(originX, originY + 3.2, title, 0.55, LayerText, 7));

        int totalRows = (result.Stations.Count + cols - 1) / cols;
        double sumTopY = originY - totalRows * stepY - 1.5;
        var sumRows = new List<(string Item, string Qty, string Unit, string Note)>
        {
            ("총 관로 연장 / 측점", $"{s0.TotalLengthM:0.##}", "m", $"{s0.StationCount}개소 (가시설 {s0.ShoringStationCount}개소)"),
            ("총 터파기 굴착량", $"{s0.TotalExcavationM3:0.00}", "m³", "포장깨기+토공 합계"),
        };
        foreach (KeyValuePair<SoilLayerKind, double> kv in s0.ExcavationBySoilM3.OrderBy(k => (int)k.Key))
        {
            if (kv.Value <= 1e-6) continue;
            string soilKor = KdsPeStandards.Preset(kv.Key).KoreanName;
            sumRows.Add(($"  └ {soilKor} 굴착", $"{kv.Value:0.00}", "m³", $"L={KdsPeStandards.Preset(kv.Key).SwellL:0.00} / C={KdsPeStandards.Preset(kv.Key).ShrinkC:0.00}"));
        }
        sumRows.Add(("관기초 (베딩)", $"{s0.BeddingM3:0.00}", "m³", $"하중계수 {result.Bedding.LoadFactor:0.1}"));
        sumRows.Add(("관주위·일반 되메움", $"{s0.CushionBackfillM3 + s0.GeneralBackfillM3:0.00}", "m³", $"부족토(반입) {s0.BorrowCompactedM3:0.00} m³"));
        sumRows.Add(("잔토 처리 (느슨 L)", $"{s0.SpoilLooseM3:0.00}", "m³", $"원지반 B={s0.SpoilBankM3:0.00} m³"));
        sumRows.Add(("포장 복구 면적", $"{s0.PavementRestoreAreaM2:0.00}", "m²", $"체적 {s0.PavementRestoreVolumeM3:0.00} m³ · 토피미달 {s0.CoverFailCount}개소"));

        const double sRowH = 0.85;
        double[] colXs = { originX, originX + 7.2, originX + 11.4, originX + 13.6, originX + 24.0 };
        double sumBotY = sumTopY - (sumRows.Count + 1) * sRowH;
        labels.Add(new ShowcaseLabel2D(originX, sumTopY + 0.55, $"[총괄 토공 수량 집계표 — 노선 {result.RouteId}]", 0.42, LayerText, 7));

        for (int r = 0; r <= sumRows.Count + 1; r++)
        {
            double ry = sumTopY - r * sRowH;
            segments.Add(new ShowcaseSegment2D(colXs[0], ry, colXs[4], ry, LayerText, r <= 1 || r == sumRows.Count + 1 ? (short)7 : (short)8));
        }
        for (int c = 0; c < colXs.Length; c++)
        {
            segments.Add(new ShowcaseSegment2D(colXs[c], sumTopY, colXs[c], sumBotY, LayerText, c == 0 || c == colXs.Length - 1 ? (short)7 : (short)8));
        }

        string[] hdrNames = { "공종 · 항목", "수량", "단위", "설계 기준 · 비고" };
        for (int c = 0; c < 4; c++)
        {
            labels.Add(new ShowcaseLabel2D((colXs[c] + colXs[c + 1]) * 0.5, sumTopY - sRowH * 0.5, hdrNames[c], 0.28, LayerText, 4, Centered: true));
        }
        for (int r = 0; r < sumRows.Count; r++)
        {
            double ryMid = sumTopY - (r + 1.5) * sRowH;
            var sr = sumRows[r];
            labels.Add(new ShowcaseLabel2D((colXs[0] + colXs[1]) * 0.5, ryMid, sr.Item, 0.26, LayerText, 7, Centered: true));
            labels.Add(new ShowcaseLabel2D((colXs[1] + colXs[2]) * 0.5, ryMid, sr.Qty, 0.26, LayerText, 7, Centered: true));
            labels.Add(new ShowcaseLabel2D((colXs[2] + colXs[3]) * 0.5, ryMid, sr.Unit, 0.26, LayerText, 8, Centered: true));
            labels.Add(new ShowcaseLabel2D((colXs[3] + colXs[4]) * 0.5, ryMid, sr.Note, 0.24, LayerText, 8, Centered: true));
        }

        return new ShowcaseDrawingPlan(
            result.RouteId,
            title,
            segments,
            circles,
            labels,
            artifacts,
            badges);
    }

    private static string MethodKorean(ExcavationMethod method) => method switch
    {
        ExcavationMethod.OpenCutSlope => "사면굴착",
        ExcavationMethod.TimberLagging => "토류판가시설",
        ExcavationMethod.HPileLagging => "H-Pile토류판",
        ExcavationMethod.SheetPile => "시트파일",
        _ => method.ToString()
    };
}
