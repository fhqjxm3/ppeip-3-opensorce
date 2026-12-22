using System;
using System.Collections.Generic;
using System.IO;

namespace DocStamp.Core
{
    public enum DocKind
    {
        Unknown = 0,
        Pdf = 1,
        Xlsx = 2,
        Hwpx = 3,
        Docx = 4,
        Hwp = 5,
        Image = 6,
    }

    public enum StampMode
    {
        Table = 0,
        Vector = 1,
        Image = 2,
    }

    public sealed class DocumentSummary
    {
        public string Path { get; }
        public DocKind Kind { get; }
        public int Pages { get; }
        public long SizeBytes { get; }

        public string FileName
        {
            get { return System.IO.Path.GetFileName(Path); }
        }

        public DocumentSummary(string path, DocKind kind, int pages, long sizeBytes)
        {
            Path = path;
            Kind = kind;
            Pages = pages;
            SizeBytes = sizeBytes;
        }

        public override string ToString()
        {
            return FileName + " (" + Kind + ", " + Pages + "p)";
        }
    }

    public static class DocumentProbe
    {
        private static readonly byte[] PdfMagic = { 0x25, 0x50, 0x44, 0x46 };
        private static readonly byte[] ZipMagic = { 0x50, 0x4B };
        private static readonly byte[] CfbMagic = { 0xD0, 0xCF, 0x11, 0xE0 };
        private static readonly byte[] PngMagic = { 0x89, 0x50, 0x4E, 0x47 };
        private static readonly byte[] JpgMagic = { 0xFF, 0xD8, 0xFF };
        private static readonly byte[] BmpMagic = { 0x42, 0x4D };

        public static DocKind Detect(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return DocKind.Unknown;
            }

            byte[] head = ReadHead(path, 8);
            if (StartsWith(head, PdfMagic))
            {
                return DocKind.Pdf;
            }

            if (StartsWith(head, CfbMagic))
            {
                return DocKind.Hwp;
            }

            if (StartsWith(head, PngMagic) || StartsWith(head, JpgMagic) || StartsWith(head, BmpMagic))
            {
                return DocKind.Image;
            }

            string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            if (ext == ".hwpx")
            {
                return DocKind.Hwpx;
            }

            if (ext == ".xlsx" || ext == ".xlsm")
            {
                return DocKind.Xlsx;
            }

            if (ext == ".docx")
            {
                return DocKind.Docx;
            }

            if (ext == ".pdf")
            {
                return DocKind.Pdf;
            }

            if (ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".bmp")
            {
                return DocKind.Image;
            }

            if (StartsWith(head, ZipMagic))
            {
                if (HasEntry(path, "mimetype") && HasEntry(path, "Contents/content.hpf"))
                {
                    return DocKind.Hwpx;
                }
            }

            return DocKind.Unknown;
        }

        public static IReadOnlyList<string> ListDocuments(string folder, bool recursive)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                return result;
            }

            var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            foreach (string p in Directory.EnumerateFiles(folder, "*.*", option))
            {
                string ext = System.IO.Path.GetExtension(p).ToLowerInvariant();
                if (ext == ".pdf" || ext == ".xlsx" || ext == ".xlsm" || ext == ".docx" || ext == ".hwpx" || ext == ".hwp"
                    || ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".bmp")
                {
                    result.Add(p);
                }
            }

            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        public static DocumentSummary Inspect(string path)
        {
            DocKind kind = Detect(path);
            int pages = 1;
            long size = 0;
            try
            {
                size = new FileInfo(path).Length;
            }
            catch (IOException)
            {
                size = 0;
            }

            if (size == 0 || (IsZipKind(kind) && !IsZipContainer(path)))
            {
                return new DocumentSummary(path, DocKind.Unknown, 0, size);
            }

            if (kind == DocKind.Pdf)
            {
                pages = PdfTextReader.PageCount(path);
            }
            else if (kind == DocKind.Xlsx)
            {
                pages = XlsxReader.SheetNames(path).Count;
                if (pages < 1)
                {
                    pages = 1;
                }
            }
            else if (kind == DocKind.Hwpx)
            {
                pages = HwpxTextReader.CountSections(path);
                if (pages < 1)
                {
                    pages = 1;
                }
            }

            return new DocumentSummary(path, kind, pages, size);
        }

        private static bool IsZipKind(DocKind kind)
        {
            return kind == DocKind.Xlsx || kind == DocKind.Hwpx || kind == DocKind.Docx;
        }

                private static bool IsZipContainer(string path)
        {
            try
            {
                using (var stream = OpenSharedRead(path))
                using (var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Read))
                {
                    return zip.Entries.Count > 0;
                }
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

                private static bool HasEntry(string zipPath, string entryName)
        {
            try
            {
                using (var stream = OpenSharedRead(zipPath))
                using (var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Read))
                {
                    foreach (var e in zip.Entries)
                    {
                        if (string.Equals(e.FullName, entryName, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
            }
            catch (InvalidDataException)
            {
                return false;
            }

            return false;
        }

        private static bool StartsWith(byte[] data, byte[] magic)
        {
            if (data.Length < magic.Length)
            {
                return false;
            }

            for (int i = 0; i < magic.Length; i++)
            {
                if (data[i] != magic[i])
                {
                    return false;
                }
            }

            return true;
        }

                private static FileStream OpenSharedRead(string path)
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }

        private static byte[] ReadHead(string path, int count)
        {
            using (var fs = OpenSharedRead(path))
            {
                var buffer = new byte[count];
                int read = fs.Read(buffer, 0, count);
                if (read == count)
                {
                    return buffer;
                }

                var trimmed = new byte[read];
                Array.Copy(buffer, trimmed, read);
                return trimmed;
            }
        }
    }
}