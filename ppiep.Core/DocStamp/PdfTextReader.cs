using System;
using System.Collections.Generic;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace DocStamp.Core
{
    public static class PdfTextReader
    {
        public static int PageCount(string path)
        {
            try
            {
                using (PdfDocument doc = PdfDocument.Open(path))
                {
                    return doc.NumberOfPages;
                }
            }
            catch (Exception)
            {
                return 0;
            }
        }

        public static string ReadPageText(string path, int pageNumber)
        {
            try
            {
                using (PdfDocument doc = PdfDocument.Open(path))
                {
                    if (pageNumber < 1 || pageNumber > doc.NumberOfPages)
                    {
                        return string.Empty;
                    }

                    return ExtractFormatted(doc.GetPage(pageNumber));
                }
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        public static IReadOnlyList<string> ReadPageTexts(string path)
        {
            var pages = new List<string>();
            try
            {
                using (PdfDocument doc = PdfDocument.Open(path))
                {
                    for (int i = 1; i <= doc.NumberOfPages; i++)
                    {
                        pages.Add(ExtractFormatted(doc.GetPage(i)));
                    }
                }
            }
            catch (Exception)
            {
            }

            return pages;
        }

        private static string ExtractFormatted(Page page)
        {
            string? ordered = ContentOrderTextExtractor.GetText(page);
            if (!string.IsNullOrWhiteSpace(ordered))
            {
                return ordered.Trim();
            }

            return page.Text ?? string.Empty;
        }
    }
}
