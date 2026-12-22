using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace DocStamp.Core
{
        public static class DocStampSamples
    {
        private const string ResourcePrefix = "ppiep.Core.Samples.DocStamp.";

        public static IReadOnlyList<string> FileNames { get; } = new[]
        {
            "견적서_최종.xlsx",
            "현장_시방서.pdf",
            "공문_발주요청.hwpx",
            "계약서_초안.docx",
            "legacy_품셈.hwp",
            "검토확인_도장.png",
        };

                public static string DefaultDirectory
        {
            get
            {
                string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(root))
                {
                    root = Path.GetTempPath();
                }

                return Path.Combine(root, "ppiep", "DocStampSamples");
            }
        }

                public static byte[] ReadResourceBytes(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                throw new ArgumentNullException(nameof(fileName));
            }

            Assembly asm = typeof(DocStampSamples).Assembly;
            string resourceName = ResourcePrefix + fileName;
            using Stream? stream = asm.GetManifestResourceStream(resourceName);
            if (stream == null)
            {
                throw new InvalidOperationException("내장 샘플 리소스를 찾을 수 없습니다: " + resourceName);
            }

            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }

                public static string EnsureExtracted(string? targetDirectory = null)
        {
            string dir = string.IsNullOrWhiteSpace(targetDirectory) ? DefaultDirectory : targetDirectory!;
            Directory.CreateDirectory(dir);

            foreach (string name in FileNames)
            {
                string path = Path.Combine(dir, name);
                if (File.Exists(path) && new FileInfo(path).Length > 0)
                {
                    continue;
                }

                byte[] bytes = ReadResourceBytes(name);
                File.WriteAllBytes(path, bytes);
            }

            return dir;
        }
    }
}
