using System;
using System.IO;

namespace ppiep.Core;

public static class InputGuards
{
    public const long MaxXlsxBytes = 64L * 1024 * 1024;
    public const long MaxBundleZipBytes = 128L * 1024 * 1024;
    public const long MaxStationJsonBytes = 4L * 1024 * 1024;
    public const long MaxMappingJsonBytes = 1L * 1024 * 1024;

        public static byte[] ReadFileBounded(string path, long maxBytes, string label)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException($"{label} 파일을 선택하세요.");
        var fi = new FileInfo(path);
        if (!fi.Exists)
            throw new FileNotFoundException($"{label} 파일을 찾을 수 없습니다: {path}");
        if (fi.Length > maxBytes)
            throw new ArgumentException(
                $"{label} 파일이 허용 크기({maxBytes / (1024 * 1024)}MiB)를 초과했습니다: {fi.Length} bytes");
        return File.ReadAllBytes(path);
    }
}
