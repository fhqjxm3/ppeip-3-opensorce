using System;
using System.IO;
using ClosedXML.Excel;

namespace ppiep.Core;

public static class SafeExcelWorkbook
{
        public static byte[] ReadAllBytesShared(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("엑셀 파일 경로가 비어 있습니다.", nameof(path));
        if (!File.Exists(path))
            throw new FileNotFoundException($"엑셀 파일을 찾을 수 없습니다: {path}", path);

        try
        {
            using var fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream(fs.CanSeek && fs.Length > 0 && fs.Length < int.MaxValue ? (int)fs.Length : 4096);
            fs.CopyTo(ms);
            return ms.ToArray();
        }
        catch (FileNotFoundException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new IOException($"엑셀 파일을 열 수 없습니다 ({Path.GetFileName(path)}): {ex.Message}", ex);
        }
    }

        public static XLWorkbook OpenReadOnly(string path)
    {
        byte[] bytes = ReadAllBytesShared(path);
        var ms = new MemoryStream(bytes, writable: false);
        try
        {
            return new XLWorkbook(ms);
        }
        catch (Exception ex)
        {
            ms.Dispose();
            throw new InvalidDataException($"엑셀 파일을 열 수 없습니다 ({Path.GetFileName(path)} — 파일 형식이 손상되었거나 암호로 보호되어 있을 수 있습니다): {ex.Message}", ex);
        }
    }
}
