using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DocStamp.Core;

namespace DocStamp.Gui
{
    public sealed record RenderedDocImage(
        string ImagePath,
        int PixelWidth,
        int PixelHeight,
        BitmapSource Bitmap);

        public static class DocStampImageRenderer
    {
        private const double PageWidthDip = 794.0;
        private const double PageHeightDip = 1123.0;

        public static string OutputDirectory
        {
            get
            {
                string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(root))
                {
                    root = Path.GetTempPath();
                }

                return Path.Combine(root, "ppiep", "DocStampImages");
            }
        }

                public static RenderedDocImage LoadExistingImage(string imagePath)
        {
            if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            {
                throw new FileNotFoundException("이미지 파일을 찾을 수 없습니다.", imagePath);
            }

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(imagePath, UriKind.Absolute);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();

            return new RenderedDocImage(imagePath, bmp.PixelWidth, bmp.PixelHeight, bmp);
        }

                public static VectorStampData TraceImageToVectorStamp(
            string imagePath,
            double targetWidthMm = 60.0,
            int maxGrid = 140)
        {
            if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            {
                throw new FileNotFoundException("추적할 이미지 파일을 찾을 수 없습니다.", imagePath);
            }

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(imagePath, UriKind.Absolute);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();

            var converted = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
            int w = converted.PixelWidth;
            int h = converted.PixelHeight;
            int stride = w * 4;
            var pixels = new byte[stride * h];
            converted.CopyPixels(pixels, stride, 0);

            string hint = Path.GetFileNameWithoutExtension(imagePath) ?? "DOCSTAMP_SEAL";
            return StampVectorTracer.TraceFromBgra32(pixels, w, h, hint, targetWidthMm, maxGrid);
        }

        public static RenderedDocImage RenderToPng(
            string sourcePath,
            bool preserveFormatting,
            string? sheetName,
            int pageIndex,
            int dpi = 200)
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            {
                throw new FileNotFoundException("렌더링할 문서 파일을 찾을 수 없습니다.", sourcePath);
            }

            DocumentContent content = DocumentContentBuilder.Build(sourcePath, preserveFormatting, sheetName);
            FlowDocument flow = BuildPrintableDocument(content);

            IDocumentPaginatorSource paginatorSource = flow;
            DocumentPaginator paginator = paginatorSource.DocumentPaginator;
            paginator.PageSize = new Size(PageWidthDip, PageHeightDip);

            int pageCount = Math.Max(1, paginator.PageCount);
            int targetPage = Math.Max(0, Math.Min(pageIndex, pageCount - 1));

            using DocumentPage page = paginator.GetPage(targetPage);
            Size size = page.Size;
            double dipW = size.Width > 1 ? size.Width : PageWidthDip;
            double dipH = size.Height > 1 ? size.Height : PageHeightDip;

            int safeDpi = Math.Max(96, Math.Min(dpi, 300));
            int pixelW = Math.Max(1, (int)Math.Ceiling(dipW * safeDpi / 96.0));
            int pixelH = Math.Max(1, (int)Math.Ceiling(dipH * safeDpi / 96.0));

            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, dipW, dipH));
                if (page.Visual != null)
                {
                    var brush = new VisualBrush(page.Visual)
                    {
                        Stretch = Stretch.None,
                        AlignmentX = AlignmentX.Left,
                        AlignmentY = AlignmentY.Top,
                    };
                    dc.DrawRectangle(brush, null, new Rect(0, 0, dipW, dipH));
                }
            }

            var rtb = new RenderTargetBitmap(pixelW, pixelH, safeDpi, safeDpi, PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();

            Directory.CreateDirectory(OutputDirectory);
            string stem = StampNaming.Sanitize(Path.GetFileNameWithoutExtension(sourcePath) ?? "doc");
            if (stem.Length == 0) stem = "doc";
            if (stem.Length > 32) stem = stem.Substring(0, 32);
            string hash = ShortHash(sourcePath + "|" + sheetName + "|" + targetPage + "|" + preserveFormatting);
            string filePath = Path.Combine(OutputDirectory, $"{stem}_p{targetPage + 1}_{hash}.png");

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using (FileStream fs = File.Create(filePath))
            {
                encoder.Save(fs);
            }

            return new RenderedDocImage(filePath, pixelW, pixelH, rtb);
        }

        private static FlowDocument BuildPrintableDocument(DocumentContent content)
        {
            var doc = new FlowDocument
            {
                PageWidth = PageWidthDip,
                PageHeight = PageHeightDip,
                ColumnWidth = PageWidthDip,
                PagePadding = new Thickness(44),
                Background = Brushes.White,
                Foreground = Brushes.Black,
                FontFamily = new FontFamily("Malgun Gothic, Segoe UI"),
                FontSize = 12,
            };

            var header = new Paragraph(new Run(content.FileName))
            {
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(0x1F, 0x23, 0x28)),
                Margin = new Thickness(0, 0, 0, 10),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xD0, 0xD7, 0xDE)),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 0, 0, 4),
            };
            doc.Blocks.Add(header);

            foreach (RichBlock block in content.Blocks)
            {
                if (block is RichParaBlock pb)
                {
                    var para = new Paragraph { Margin = new Thickness(0, 0, 0, 3) };
                    para.TextAlignment = pb.Paragraph.Align switch
                    {
                        1 => TextAlignment.Left,
                        2 => TextAlignment.Right,
                        3 => TextAlignment.Center,
                        _ => TextAlignment.Left,
                    };

                    foreach (RichRun r in pb.Paragraph.Runs)
                    {
                        var run = new Run(r.Text ?? string.Empty);
                        if (r.Bold) run.FontWeight = FontWeights.Bold;
                        if (r.Italic) run.FontStyle = FontStyles.Italic;
                        if (r.Underline) run.TextDecorations = TextDecorations.Underline;
                        if (r.FontSizePt > 0) run.FontSize = Math.Max(8, r.FontSizePt * 1.333);
                        if (!string.IsNullOrEmpty(r.ColorHex) && r.ColorHex != "#000000")
                        {
                            try
                            {
                                if (new BrushConverter().ConvertFromString(r.ColorHex) is Brush brush)
                                {
                                    run.Foreground = brush;
                                }
                            }
                            catch (FormatException)
                            {
                            }
                        }

                        para.Inlines.Add(run);
                    }

                    doc.Blocks.Add(para);
                }
                else if (block is RichTableBlock tb)
                {
                    doc.Blocks.Add(BuildTable(tb.Table));
                }
            }

            return doc;
        }

        private static Table BuildTable(RichTable source)
        {
            var table = new Table
            {
                CellSpacing = 0,
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x66, 0x6E, 0x7A)),
                BorderThickness = new Thickness(0.8),
                Margin = new Thickness(0, 6, 0, 8),
            };

            int cols = Math.Max(1, source.Columns);
            for (int c = 0; c < cols; c++)
            {
                table.Columns.Add(new TableColumn());
            }

            var group = new TableRowGroup();
            int maxRows = Math.Min(source.Rows.Count, 120);
            for (int r = 0; r < maxRows; r++)
            {
                List<string> row = source.Rows[r];
                var tr = new TableRow();
                if (r == 0)
                {
                    tr.Background = new SolidColorBrush(Color.FromRgb(0xF0, 0xF3, 0xF7));
                }

                for (int c = 0; c < cols; c++)
                {
                    string text = c < row.Count ? (row[c] ?? string.Empty) : string.Empty;
                    var p = new Paragraph(new Run(text))
                    {
                        Margin = new Thickness(0),
                        FontSize = 11,
                        FontWeight = r == 0 ? FontWeights.SemiBold : FontWeights.Normal,
                        TextAlignment = TextAlignment.Center,
                    };
                    tr.Cells.Add(new TableCell(p)
                    {
                        BorderBrush = new SolidColorBrush(Color.FromRgb(0xA8, 0xB1, 0xBD)),
                        BorderThickness = new Thickness(0.5),
                        Padding = new Thickness(4, 3, 4, 3),
                    });
                }

                group.Rows.Add(tr);
            }

            table.RowGroups.Add(group);
            return table;
        }

        private static string ShortHash(string key)
        {
            using SHA256 sha = SHA256.Create();
            byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(key));
            var sb = new StringBuilder(8);
            for (int i = 0; i < 4; i++)
            {
                sb.Append(bytes[i].ToString("x2"));
            }

            return sb.ToString();
        }
    }
}
