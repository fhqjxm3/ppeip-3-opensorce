using System;
using System.Collections.Generic;

namespace DocStamp.Core
{
        public readonly struct VectorRun
    {
        public double X0 { get; }
        public double X1 { get; }
        public double Y { get; }
        public double Height { get; }
        public byte R { get; }
        public byte G { get; }
        public byte B { get; }

        public VectorRun(double x0, double x1, double y, double height, byte r, byte g, byte b)
        {
            X0 = x0;
            X1 = x1;
            Y = y;
            Height = height;
            R = r;
            G = g;
            B = b;
        }
    }

        public sealed class VectorStampData
    {
        public double WidthMm { get; }
        public double HeightMm { get; }
        public int SourcePixelWidth { get; }
        public int SourcePixelHeight { get; }
        public IReadOnlyList<VectorRun> Runs { get; }
        public string BlockNameHint { get; }

        public VectorStampData(
            double widthMm,
            double heightMm,
            int sourcePixelWidth,
            int sourcePixelHeight,
            IReadOnlyList<VectorRun> runs,
            string blockNameHint)
        {
            WidthMm = widthMm;
            HeightMm = heightMm;
            SourcePixelWidth = sourcePixelWidth;
            SourcePixelHeight = sourcePixelHeight;
            Runs = runs;
            BlockNameHint = blockNameHint;
        }
    }

        public static class StampVectorTracer
    {
        public static VectorStampData TraceFromBgra32(
            byte[] bgraPixels,
            int width,
            int height,
            string? blockNameHint = null,
            double targetWidthMm = 60.0,
            int maxGrid = 140)
        {
            if (width <= 0 || height <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(width), "이미지 크기는 0보다 커야 합니다.");
            }

            if (bgraPixels == null || bgraPixels.Length < width * height * 4)
            {
                throw new ArgumentException("BGRA32 픽셀 버퍼 크기가 이미지 해상도보다 작습니다.", nameof(bgraPixels));
            }

            double safeTargetWidth = targetWidthMm > 1.0 ? targetWidthMm : 60.0;
            int safeGrid = Math.Max(16, Math.Min(maxGrid, 240));
            int gridW = width >= height ? safeGrid : Math.Max(16, (int)Math.Round(safeGrid * (double)width / height));
            int gridH = height >= width ? safeGrid : Math.Max(16, (int)Math.Round(safeGrid * (double)height / width));

            double modelWidth = safeTargetWidth;
            double modelHeight = safeTargetWidth * height / width;
            double cellW = modelWidth / gridW;
            double cellH = modelHeight / gridH;
            double stripHeight = cellH * 1.05;

            var runs = new List<VectorRun>();
            var cellActive = new bool[gridW];
            var cellR = new byte[gridW];
            var cellG = new byte[gridW];
            var cellB = new byte[gridW];

            for (int gy = 0; gy < gridH; gy++)
            {
                int py0 = gy * height / gridH;
                int py1 = Math.Max(py0 + 1, (gy + 1) * height / gridH);

                for (int gx = 0; gx < gridW; gx++)
                {
                    int px0 = gx * width / gridW;
                    int px1 = Math.Max(px0 + 1, (gx + 1) * width / gridW);

                    long sumA = 0;
                    long sumWeightedR = 0;
                    long sumWeightedG = 0;
                    long sumWeightedB = 0;
                    int count = 0;

                    for (int py = py0; py < py1; py++)
                    {
                        int rowBase = py * width * 4;
                        for (int px = px0; px < px1; px++)
                        {
                            int idx = rowBase + px * 4;
                            byte b = bgraPixels[idx];
                            byte g = bgraPixels[idx + 1];
                            byte r = bgraPixels[idx + 2];
                            byte a = bgraPixels[idx + 3];
                            sumA += a;
                            sumWeightedR += r * a;
                            sumWeightedG += g * a;
                            sumWeightedB += b * a;
                            count++;
                        }
                    }

                    if (count == 0 || sumA == 0)
                    {
                        cellActive[gx] = false;
                        continue;
                    }

                    double avgA = (double)sumA / count;
                    double rVal = (double)sumWeightedR / sumA;
                    double gVal = (double)sumWeightedG / sumA;
                    double bVal = (double)sumWeightedB / sumA;
                    double lum = 0.299 * rVal + 0.587 * gVal + 0.114 * bVal;

                    if (avgA >= 96.0 && lum < 235.0)
                    {
                        cellActive[gx] = true;
                        cellR[gx] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(rVal)));
                        cellG[gx] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(gVal)));
                        cellB[gx] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(bVal)));
                    }
                    else
                    {
                        cellActive[gx] = false;
                    }
                }

                double yCenter = (gridH - 1 - gy + 0.5) * cellH;
                int x = 0;
                while (x < gridW)
                {
                    if (!cellActive[x])
                    {
                        x++;
                        continue;
                    }

                    int start = x;
                    long accR = cellR[x];
                    long accG = cellG[x];
                    long accB = cellB[x];
                    int len = 1;
                    x++;

                    while (x < gridW && cellActive[x])
                    {
                        byte curR = (byte)(accR / len);
                        byte curG = (byte)(accG / len);
                        byte curB = (byte)(accB / len);
                        if (Math.Abs(cellR[x] - curR) > 24 || Math.Abs(cellG[x] - curG) > 24 || Math.Abs(cellB[x] - curB) > 24)
                        {
                            break;
                        }

                        accR += cellR[x];
                        accG += cellG[x];
                        accB += cellB[x];
                        len++;
                        x++;
                    }

                    runs.Add(new VectorRun(
                        start * cellW,
                        x * cellW,
                        yCenter,
                        stripHeight,
                        (byte)(accR / len),
                        (byte)(accG / len),
                        (byte)(accB / len)));
                }
            }

            string hint = string.IsNullOrWhiteSpace(blockNameHint) ? "DOCSTAMP_SEAL" : blockNameHint!;
            return new VectorStampData(modelWidth, modelHeight, width, height, runs, hint);
        }
    }
}
