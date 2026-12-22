using System;
using System.IO;

namespace ppiep.Core;

public static class ReviewOutput
{
    public static string SaveNew(string path, byte[] output, byte[] receipt)
    {
        string target = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(target)
            ?? throw new ArgumentException("저장 폴더를 확인하세요.", nameof(path));
        string receiptPath = Path.Combine(directory, Path.GetFileNameWithoutExtension(target) + ".receipt.json");
        if (File.Exists(target) || File.Exists(receiptPath))
            throw new IOException("같은 이름의 결과 또는 기록 파일이 있습니다. 다른 파일 이름을 선택하세요.");

        string stagedOutput = Stage(directory, output);
        try
        {
            string stagedReceipt = Stage(directory, receipt);
            try
            {
                File.Move(stagedReceipt, receiptPath);
                try
                {
                    File.Move(stagedOutput, target);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    throw new IOException($"결과를 저장하지 못했습니다. 먼저 저장한 기록 파일의 위치는 {receiptPath}입니다.", ex);
                }
            }
            finally { File.Delete(stagedReceipt); }
        }
        finally { File.Delete(stagedOutput); }
        return receiptPath;
    }

    private static string Stage(string directory, byte[] bytes)
    {
        string path = Path.Combine(directory, ".ppiep-review-" + Guid.NewGuid().ToString("N") + ".tmp");
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            return path;
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }
}
