using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ppiep.Core;

public static class LocalErrorLog
{
    private static readonly object Gate = new();
    private static int _installed;

        public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ppiep", "logs");

        public static string? Record(string where, Exception? ex, string? detail = null, string? directory = null)
    {
        try
        {
            string dir = string.IsNullOrWhiteSpace(directory) ? DefaultDirectory : directory!;
            Directory.CreateDirectory(dir);
            DateTime now = DateTime.Now;
            string path = Path.Combine(dir, "error-" + now.ToString("yyyyMMdd") + ".log");

            var sb = new StringBuilder();
            sb.Append('[').Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append("] ").AppendLine(where);
            if (!string.IsNullOrWhiteSpace(detail))
            {
                sb.Append("  상세: ").AppendLine(detail);
            }

            if (ex != null)
            {
                sb.AppendLine(ex.ToString());
            }

            sb.AppendLine();

            lock (Gate)
            {
                File.AppendAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            return path;
        }
        catch
        {
            return null;
        }
    }

        public static void Install()
    {
        if (Interlocked.Exchange(ref _installed, 1) != 0)
        {
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Exception? ex = e.ExceptionObject as Exception;
            Record("미처리 예외(AppDomain)", ex, ex == null ? e.ExceptionObject?.ToString() : "IsTerminating=" + e.IsTerminating);
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Record("감시되지 않은 작업 예외(TaskScheduler)", e.Exception);
        };
    }
}
