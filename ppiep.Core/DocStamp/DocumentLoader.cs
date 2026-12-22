using System;
using System.Collections.Generic;
using DocStamp.Core.Hwp5;

namespace DocStamp.Core
{
        public sealed class LoadedDocument
    {
        public string Path { get; set; } = string.Empty;
        public DocKind Kind { get; set; }
        public IReadOnlyList<string> Pages { get; set; } = new List<string>();
        public string? ConvertedPath { get; set; }
        public string? Note { get; set; }
        public bool FormattingPreserved { get; set; }
        public int Tables { get; set; }

        public bool AutoConverted
        {
            get { return ConvertedPath != null; }
        }
    }

        public sealed class ViewerState
    {
        public string Folder { get; }
        public IReadOnlyList<string> Documents { get; }
        public string? CurrentPath { get; set; }
        public int CurrentPage { get; set; }
        public IReadOnlyList<string> CurrentPages { get; set; }

        public ViewerState(string folder, IReadOnlyList<string> documents)
        {
            Folder = folder ?? string.Empty;
            Documents = documents ?? new List<string>();
            CurrentPage = 1;
            CurrentPages = new List<string>();
        }

        public int PageCount
        {
            get { return CurrentPages.Count; }
        }
    }

    public static class DocumentLoader
    {
                public static LoadedDocument Load(string path, bool preserveFormatting = false)
        {
            var result = new LoadedDocument { Path = path, Kind = DocumentProbe.Detect(path) };

            switch (result.Kind)
            {
                case DocKind.Pdf:
                    result.Pages = PdfTextReader.ReadPageTexts(path);
                    break;

                case DocKind.Hwpx:
                    result.Pages = HwpxTextReader.ReadSectionTexts(path);
                    break;

                case DocKind.Docx:
                    result.Pages = new List<string> { DocxTextReader.ExtractText(path) };
                    break;

                case DocKind.Image:
                    result.Pages = new List<string> { "[도장/이미지] " + System.IO.Path.GetFileName(path) };
                    result.Note = "도장/이미지 파일 (CAD 벡터 블록 또는 래스터 삽입 가능)";
                    break;

                case DocKind.Hwp:
                {
                    try
                    {
                        Hwp5ConversionResult conv = Hwp5ToHwpxConverter.EnsureConverted(
                            path, new Hwp5ConversionOptions { PreserveFormatting = preserveFormatting });
                        result.Pages = HwpxTextReader.ReadSectionTexts(conv.HwpxPath);
                        result.ConvertedPath = conv.HwpxPath;
                        result.Note = conv.Summary;
                        result.FormattingPreserved = conv.FormattingPreserved;
                        result.Tables = conv.Tables;
                        if (result.Pages.Count == 0)
                        {
                            result.Pages = new List<string> { "(변환된 HWPX에 텍스트가 없습니다)" };
                        }
                    }
                    catch (Exception ex)
                    {
                        result.Pages = new List<string>
                        {
                            "HWP 5.0 자동 변환 실패: " + ex.Message,
                            "암호가 걸린 문서이거나 지원하지 않는 구조입니다. 한글에서 HWPX/PDF로 저장해 주세요.",
                        };
                        result.Note = "변환 실패: " + ex.GetType().Name;
                    }

                    break;
                }

                default:
                    result.Pages = new List<string>();
                    break;
            }

            return result;
        }

                public static IReadOnlyList<string> LoadPages(string path, out DocKind kind)
        {
            LoadedDocument doc = Load(path);
            kind = doc.Kind;
            return doc.Pages;
        }

        public static string Describe(DocKind kind)
        {
            switch (kind)
            {
                case DocKind.Pdf:
                    return "PDF (PdfPig, Apache-2.0)";
                case DocKind.Xlsx:
                    return "Excel (ClosedXML, MIT)";
                case DocKind.Hwpx:
                    return "HWPX/OWPML (자체 파서)";
                case DocKind.Docx:
                    return "DOCX (OpenXml SDK, MIT)";
                case DocKind.Hwp:
                    return "HWP 5.0 → HWPX 자동 변환 (자체 변환기)";
                case DocKind.Image:
                    return "도장/이미지 (PNG·JPG·BMP → CAD 객체/래스터)";
                default:
                    return "미지원 형식";
            }
        }
    }
}