using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;
using D = DocumentFormat.OpenXml.Drawing;

namespace ppiep.Core;

public enum PptxRenderingMode { Editable, Raster, Hybrid }
public enum AxisDirX { Right, Left }
public enum AxisDirY { Up, Down }
public enum DegeneratePolicy { Reject, SkipWithLoss }
public enum PptxUnit { Millimeter, Inch }

public sealed record PptxLossEntry(string Kind, string Detail);

public sealed record DwgLineEntity(string Id, double X1, double Y1, double X2, double Y2, string ColorRgb);
public sealed record DwgTextEntity(string Id, double X, double Y, string Content, double Height, string ColorRgb, string FontName);
public sealed record SourceBounds(double MinX, double MinY, double MaxX, double MaxY);

public sealed record Dwg2PptxRequest(
    IReadOnlyList<DwgLineEntity> Lines, IReadOnlyList<DwgTextEntity> Texts,
    SourceBounds Bounds, double SlideWidth, double SlideHeight, double Margin, PptxUnit Unit,
    AxisDirX DirX, AxisDirY DirY, DegeneratePolicy Degenerate, PptxRenderingMode Mode,
    bool IncludeFrame, string SourceRevision, string TargetPath, TargetConflictPolicy? Conflict);

public sealed record PptxResult(
    IReadOnlyList<string> Errors, IReadOnlyList<PptxLossEntry> Losses,
    string MainPath, string MainReceipt, string MapPath, string MapReceipt, string Preview);

public static class Dwg2PptxEngine
{

    public static PptxResult Plan(Dwg2PptxRequest req) => Run(req, export: false, rasterImage: null);

        public static PptxResult Export(Dwg2PptxRequest req, Func<byte[]>? rasterImage) => Run(req, export: true, rasterImage);

    private static PptxResult Run(Dwg2PptxRequest req, bool export, Func<byte[]>? rasterImage)
    {
        req = req with
        {
            Lines = req.Lines ?? Array.Empty<DwgLineEntity>(),
            Texts = req.Texts ?? Array.Empty<DwgTextEntity>(),
        };
        var errors = new List<string>();
        var losses = new List<PptxLossEntry> { new PptxLossEntry("GENERATION_OPEN_SEPARATE", "생성 완료≠호스트 열기 검증 — 실제 PowerPoint 열기는 최종 일괄(미단정)."),
            new PptxLossEntry("ARC_CLIP_UNSUPPORTED", "원호/클립 입력 스키마 부재 — 선/텍스트만 범위(범위 기록).") };
        string empty = "";
        if (string.IsNullOrWhiteSpace(req.TargetPath)) errors.Add("대상 경로 필수.");
        if (!req.TargetPath.EndsWith(".pptx", StringComparison.OrdinalIgnoreCase)) errors.Add("오도 확장자 금지 — .pptx 필수.");
        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("SourceRevision 필수(STALE 판정·버전 보존).");
        if (req.SlideWidth <= 0 || req.SlideHeight <= 0 || req.Margin < 0) errors.Add("슬라이드 크기/여백 명시(양수/0이상).");
        if (req.Lines.Count == 0 && req.Texts.Count == 0) errors.Add("선택된 선/텍스트 없음 — NOT_APPLIED.");
        double srcW = req.Bounds.MaxX - req.Bounds.MinX, srcH = req.Bounds.MaxY - req.Bounds.MinY;
        bool degenerate = srcW <= 0 || srcH <= 0;
        if (degenerate)
        {
            if (req.Degenerate == DegeneratePolicy.Reject) errors.Add("퇴화 도곽(0폭/높이) — Reject 정책 거절.");
            else losses.Add(new PptxLossEntry("DEGENERATE_FRAME", "0폭/높이 — SkipWithLoss 정책·배치 생략(0 나눗셈 경로 부재)."));
        }
        if (export && (req.Mode == PptxRenderingMode.Raster || req.Mode == PptxRenderingMode.Hybrid) && rasterImage == null)
            errors.Add("Raster/Hybrid 모드 — 이미지 콜백 부재(추론 대체 금지).");
        foreach (var t in req.Texts)
            if (string.IsNullOrWhiteSpace(t.FontName)) losses.Add(new PptxLossEntry("FONT_SUBSTITUTION", $"[{t.Id}] 폰트 미지정 — 호스트 가용 미검증."));
        if (req.Texts.Count > 0) losses.Add(new PptxLossEntry("TEXT_METRICS_ESTIMATED", "폰트 메트릭 미확정 — 폭 추정(높이×글자수×0.6) 기록."));
        if (req.Lines.Any(l => string.IsNullOrWhiteSpace(l.ColorRgb)) || req.Texts.Any(t => string.IsNullOrWhiteSpace(t.ColorRgb)))
            losses.Add(new PptxLossEntry("COLOR_MAPPING", "색 미지정 — 기본 흑색+원장(추론 아님·명시 기록)."));
        if (errors.Count > 0) return new PptxResult(errors, losses, empty, empty, empty, empty, empty);

        double emuPerUnit = req.Unit == PptxUnit.Millimeter ? 36000.0 : 914400.0;
        long slideW = (long)(req.SlideWidth * emuPerUnit), slideH = (long)(req.SlideHeight * emuPerUnit);
        long margin = (long)(req.Margin * emuPerUnit);
        double scale = degenerate ? 0 : Math.Min((slideW - 2.0 * margin) / srcW, (slideH - 2.0 * margin) / srcH);

        long MapX(double x)
        {
            double d = (x - req.Bounds.MinX) * scale;
            return req.DirX == AxisDirX.Right ? margin + (long)d : slideW - margin - (long)d;
        }
        long MapY(double y)
        {
            double d = (y - req.Bounds.MinY) * scale;
            return req.DirY == AxisDirY.Up ? slideH - margin - (long)d : margin + (long)d;
        }

        var map = new List<string> { "EntityId,Kind,ShapeId" };
        uint shapeId = 1;
        var tree = new ShapeTree(
            new NonVisualGroupShapeProperties(new NonVisualDrawingProperties { Id = 0, Name = "" },
                new NonVisualGroupShapeDrawingProperties(), new ApplicationNonVisualDrawingProperties()),
            new GroupShapeProperties(new D.Transform2D()));

        if (!degenerate)
        {
            if (req.IncludeFrame)
            {
                long fx = MapX(req.Bounds.MinX), fy = MapY(req.Bounds.MaxY);
                long fw = Math.Abs(MapX(req.Bounds.MaxX) - fx), fh = Math.Abs(MapY(req.Bounds.MinY) - fy);
                tree.Append(RectShape(shapeId, "도곽", fx, fy, Math.Max(fw, 1), Math.Max(fh, 1), "808080"));
                map.Add($"FRAME,rect,{shapeId}"); shapeId++;
            }
            if (req.Mode != PptxRenderingMode.Raster)
            {
                foreach (var l in req.Lines)
                {
                    long x1 = MapX(l.X1), y1 = MapY(l.Y1), x2 = MapX(l.X2), y2 = MapY(l.Y2);
                    long dx = x2 - x1, dy = y2 - y1;
                    var color = string.IsNullOrWhiteSpace(l.ColorRgb) ? "000000" : l.ColorRgb;
                    var sp = new Shape(
                        new NonVisualShapeProperties(new NonVisualDrawingProperties { Id = shapeId, Name = "L" + l.Id },
                            new NonVisualShapeDrawingProperties(), new ApplicationNonVisualDrawingProperties()),
                        new ShapeProperties(
                            new D.Transform2D(new D.Offset { X = Math.Min(x1, x2), Y = Math.Min(y1, y2) },
                                new D.Extents { Cx = Math.Max(Math.Abs(dx), 1), Cy = Math.Max(Math.Abs(dy), 1) })
                            { HorizontalFlip = dx < 0, VerticalFlip = dy < 0 },
                            new D.PresetGeometry(new D.ShapeGuideList()) { Preset = D.ShapeTypeValues.Line },
                            new D.Outline(new D.SolidFill(new D.RgbColorModelHex { Val = color })) { Width = 12700 }));
                    tree.Append(sp);
                    map.Add($"{l.Id},line,{shapeId}"); shapeId++;
                }
            }
            if (req.Mode == PptxRenderingMode.Editable)
            {
                foreach (var t in req.Texts)
                {
                    long tx = MapX(t.X), ty = MapY(t.Y);
                    long hEmu = Math.Max((long)(t.Height * scale), 12700);
                    long wEmu = Math.Max(hEmu, (long)(t.Content.Length * hEmu * 0.6));
                    var color = string.IsNullOrWhiteSpace(t.ColorRgb) ? "000000" : t.ColorRgb;
                    int fontPt100 = Math.Max((int)(hEmu / 12700.0 * 100), 100);
                    var sp = new Shape(
                        new NonVisualShapeProperties(new NonVisualDrawingProperties { Id = shapeId, Name = "T" + t.Id },
                            new NonVisualShapeDrawingProperties(), new ApplicationNonVisualDrawingProperties()),
                        new ShapeProperties(
                            new D.Transform2D(new D.Offset { X = tx, Y = ty - hEmu }, new D.Extents { Cx = wEmu, Cy = hEmu }),
                            new D.PresetGeometry(new D.ShapeGuideList()) { Preset = D.ShapeTypeValues.Rectangle },
                            new D.NoFill()),
                        new TextBody(
                            new D.BodyProperties { Wrap = D.TextWrappingValues.None },
                            new D.ListStyle(),
                            new D.Paragraph(new D.Run(
                                new D.RunProperties(new D.SolidFill(new D.RgbColorModelHex { Val = color }),
                                    new D.LatinFont { Typeface = string.IsNullOrWhiteSpace(t.FontName) ? "Arial" : t.FontName })
                                { Language = "ko-KR", FontSize = fontPt100 },
                                new D.Text(t.Content)))));
                    tree.Append(sp);
                    map.Add($"{t.Id},text,{shapeId}"); shapeId++;
                }
            }
        }

        string preview = $"모드 {req.Mode} · 선 {req.Lines.Count} · 텍스트 {req.Texts.Count} · 슬라이드 {req.SlideWidth}×{req.SlideHeight}{req.Unit} · 여백 {req.Margin} · 방향 X:{req.DirX} Y:{req.DirY} · scale {scale.ToString("0.####", CultureInfo.InvariantCulture)}";
        if (!export) return new PptxResult(errors, losses, empty, empty, empty, empty, preview);

        byte[]? png = null;
        if (req.Mode != PptxRenderingMode.Editable)
        {
            png = rasterImage!();
            if (png == null || png.Length < 8) return new PptxResult(new[] { "이미지 콜백 결과 부재/불완전 — NOT_APPLIED." }, losses, empty, empty, empty, empty, empty);
            losses.Add(new PptxLossEntry("RASTER_SOURCE_LIMIT", "이미지는 어댑터 명시 영역 화면 캡처 — 실 CAD 렌더 동일성 미보장."));
        }

        string mainPath = req.TargetPath;
        string mapPath = mainPath + ".map.csv";
        foreach (string t in new[] { mainPath, mapPath })
            if (File.Exists(t) && req.Conflict == null)
                return new PptxResult(new[] { $"STALE: 기존 대상 '{Path.GetFileName(t)}' 존재 — SeparateName/Replace 명시 선택 필수." }, losses, empty, empty, empty, empty, empty);
        if (req.Conflict == TargetConflictPolicy.SeparateName)
        {
            mainPath = Separate(mainPath);
            mapPath = Separate(mapPath);
        }

        var staging = mainPath + ".staging-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var doc = PresentationDocument.Create(staging, PresentationDocumentType.Presentation))
            {
                var presPart = doc.AddPresentationPart();
                presPart.Presentation = new Presentation(
                    new SlideMasterIdList(), new SlideIdList(),
                    new SlideSize { Cx = (int)slideW, Cy = (int)slideH, Type = SlideSizeValues.Custom });
                var masterPart = presPart.AddNewPart<SlideMasterPart>();
                masterPart.SlideMaster = new SlideMaster(
                    new CommonSlideData(new ShapeTree(
                        new NonVisualGroupShapeProperties(new NonVisualDrawingProperties { Id = 0, Name = "" },
                            new NonVisualGroupShapeDrawingProperties(), new ApplicationNonVisualDrawingProperties()),
                        new GroupShapeProperties(new D.Transform2D()))),
                    new SlideLayoutIdList(), new ColorMap());
                var layoutPart = masterPart.AddNewPart<SlideLayoutPart>();
                layoutPart.SlideLayout = new SlideLayout(new CommonSlideData(new ShapeTree(
                    new NonVisualGroupShapeProperties(new NonVisualDrawingProperties { Id = 0, Name = "" },
                        new NonVisualGroupShapeDrawingProperties(), new ApplicationNonVisualDrawingProperties()),
                    new GroupShapeProperties(new D.Transform2D()))));
                masterPart.SlideMaster.SlideLayoutIdList!.Append(new SlideLayoutId { Id = 1U, RelationshipId = masterPart.GetIdOfPart(layoutPart) });
                presPart.Presentation.SlideMasterIdList!.Append(new SlideMasterId { Id = 1U, RelationshipId = presPart.GetIdOfPart(masterPart) });
                var slidePart = presPart.AddNewPart<SlidePart>();
                if (png != null)
                {
                    var imagePart = slidePart.AddImagePart(ImagePartType.Png);
                    using (var ms = new MemoryStream(png)) imagePart.FeedData(ms);
                    string relId = slidePart.GetIdOfPart(imagePart);
                    tree.Append(new Picture(
                        new NonVisualPictureProperties(new NonVisualDrawingProperties { Id = shapeId, Name = "RASTER" },
                            new NonVisualPictureDrawingProperties(), new ApplicationNonVisualDrawingProperties()),
                        new BlipFill(new D.Blip { Embed = relId }, new D.Stretch(new D.FillRectangle())),
                        new ShapeProperties(new D.Transform2D(new D.Offset { X = 0, Y = 0 },
                            new D.Extents { Cx = slideW, Cy = slideH }),
                            new D.PresetGeometry(new D.ShapeGuideList()) { Preset = D.ShapeTypeValues.Rectangle })));
                    map.Add($"RASTER,picture,{shapeId}"); shapeId++;
                }
                slidePart.Slide = new Slide(new CommonSlideData(tree));
                slidePart.AddPart(layoutPart);
                presPart.Presentation.SlideIdList!.Append(new SlideId { Id = 256U, RelationshipId = presPart.GetIdOfPart(slidePart) });
                presPart.Presentation.Save();
            }
            int readShapes;
            using (var check = PresentationDocument.Open(staging, false))
            {
                var sp = check.PresentationPart!.SlideParts.First();
                readShapes = sp.Slide.CommonSlideData!.ShapeTree!.Elements<Shape>().Count()
                    + sp.Slide.CommonSlideData.ShapeTree.Elements<Picture>().Count();
            }
            int expected = degenerate ? 0 : (req.IncludeFrame ? 1 : 0)
                + (req.Mode != PptxRenderingMode.Raster ? req.Lines.Count : 0)
                + (req.Mode == PptxRenderingMode.Editable ? req.Texts.Count : 0)
                + (req.Mode != PptxRenderingMode.Editable ? 1 : 0);
            if (readShapes != expected)
            {
                File.Delete(staging);
                return new PptxResult(new[] { $"재읽기 구조 불일치(예상 {expected}·실제 {readShapes}) — staging 폐기·대상 무변경." }, losses, empty, empty, empty, empty, empty);
            }
            var hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(staging));
            if (File.Exists(mainPath)) File.Replace(staging, mainPath, null);
            else File.Move(staging, mainPath);
            if (SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(mainPath)) != hash)
                return new PptxResult(new[] { "UNKNOWN_EFFECT: 재읽기 해시 불일치 — 부분 효과 가능·자동 재시도 금지." }, losses, empty, empty, empty, empty, empty);
            var sb = new StringBuilder();
            foreach (var m in map) sb.Append(m).Append('\n');
            string mapHash;
            try { mapHash = WriteAtomic(mapPath, Encoding.UTF8.GetBytes(sb.ToString())); }
            catch (Exception me)
            { return new PptxResult(new[] { "PPTX 생성 성공·map 실패(부분 효과 보존·자동 rollback 금지): " + me.Message }, losses, mainPath, $"PPTX VERIFIED SHA256={hash} shapes={readShapes}", empty, empty, empty); }
        string receipt = $"PPTX VERIFIED SHA256={hash} shapes={readShapes} mode={req.Mode} 단위={req.Unit} 방향=X:{req.DirX},Y:{req.DirY} 생성완료(호스트열기검증별도) 원본 도면 유지";
            return new PptxResult(Array.Empty<string>(), losses, mainPath, receipt, mapPath, $"MAP VERIFIED SHA256={mapHash}", empty);
        }
        catch (Exception e)
        {
            if (File.Exists(staging)) File.Delete(staging);
            return new PptxResult(new[] { "UNKNOWN_EFFECT: " + e.Message + " — staging 폐기·자동 재시도 금지." }, losses, empty, empty, empty, empty, empty);
        }
    }

    private static Shape RectShape(uint id, string name, long x, long y, long cx, long cy, string color) =>
        new Shape(
            new NonVisualShapeProperties(new NonVisualDrawingProperties { Id = id, Name = name },
                new NonVisualShapeDrawingProperties(), new ApplicationNonVisualDrawingProperties()),
            new ShapeProperties(
                new D.Transform2D(new D.Offset { X = x, Y = y }, new D.Extents { Cx = cx, Cy = cy }),
                new D.PresetGeometry(new D.ShapeGuideList()) { Preset = D.ShapeTypeValues.Rectangle },
                new D.NoFill(),
                new D.Outline(new D.SolidFill(new D.RgbColorModelHex { Val = color })) { Width = 12700 }));

    private static string Separate(string path)
    {
        string dir = Path.GetDirectoryName(path) ?? ".";
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        int n = 1;
        string candidate;
        do { candidate = Path.Combine(dir, $"{name}-{n}{ext}"); n++; } while (File.Exists(candidate));
        return candidate;
    }

    private static string WriteAtomic(string target, byte[] bytes)
    {
        string staging = target + ".staging-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(staging, bytes);
        string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(staging));
        if (hash != SwmmSnapshotParser.Sha256Hex(bytes))
        {
            File.Delete(staging);
            throw new IOException("스테이징 다시 읽기 해시 불일치 — 폐기.");
        }
        if (File.Exists(target)) File.Replace(staging, target, null);
        else File.Move(staging, target);
        return SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(target));
    }
}
