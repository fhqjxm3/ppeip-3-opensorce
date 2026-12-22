using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ppiep.Core;

public static class EpaNetCliRunner
{
    private static readonly object NativeLock = new();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EnGetVersionDelegate(out int version);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EnEpanetDelegate(IntPtr inpFile, IntPtr rptFile, IntPtr outFile, IntPtr pviewprog);

    private const int RtldLocal = 0;
    private const int RtldNow = 2;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string lpLibFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr hModule);

    [DllImport("libdl.so.2", EntryPoint = "dlopen", CharSet = CharSet.Ansi)]
    private static extern IntPtr DlOpen2(string filename, int flags);

    [DllImport("libdl.so.2", EntryPoint = "dlsym", CharSet = CharSet.Ansi)]
    private static extern IntPtr DlSym2(IntPtr handle, string symbol);

    [DllImport("libdl.so.2", EntryPoint = "dlclose")]
    private static extern int DlClose2(IntPtr handle);

    [DllImport("libc.so.6", EntryPoint = "dlopen", CharSet = CharSet.Ansi)]
    private static extern IntPtr DlOpenC(string filename, int flags);

    [DllImport("libc.so.6", EntryPoint = "dlsym", CharSet = CharSet.Ansi)]
    private static extern IntPtr DlSymC(IntPtr handle, string symbol);

    [DllImport("libc.so.6", EntryPoint = "dlclose")]
    private static extern int DlCloseC(IntPtr handle);

    public static string ComputeSha256(string path) => Sha256File(path);

    public static Task<Result> RunAsync(Request req, CancellationToken ct = default) =>
        Task.Run(() => Run(req), ct);
        public sealed record Request(
        string CliExePath,
        string InputInpPath,
        string ExpectedInputSha256,
        string ReportPath,
        string OutputPath,
        string WorkDir,
        int TimeoutSec);

    public enum State { NotStarted, ExitedZero, ExitedNonZero, TimedOut, Refused }

        public sealed record Result(
        State State,
        int ExitCode,
        bool ReportCreated,
        bool OutputCreated,
        long ReportBytes,
        long OutputBytes,
        string? ReportSha256,
        string? OutputSha256,
        IReadOnlyList<string> StdOut,
        IReadOnlyList<string> StdErr,
        IReadOnlyList<string> Errors,
        string Receipt);

        public static Result Run(Request req)
    {
        var errors = new List<string>();
        var stdout = new List<string>();
        var stderr = new List<string>();

        if (string.IsNullOrWhiteSpace(req.CliExePath) || !File.Exists(req.CliExePath))
            errors.Add($"ENGINE_UNAVAILABLE: CLI 실행 파일 없음 '{req.CliExePath}'.");
        if (string.IsNullOrWhiteSpace(req.InputInpPath) || !File.Exists(req.InputInpPath))
            errors.Add($"INPUT_MISSING: 입력 INP 없음 '{req.InputInpPath}'.");

        if (string.IsNullOrWhiteSpace(req.ExpectedInputSha256))
            errors.Add("INPUT_HASH_REQUIRED: 입력 해시 명시 없이는 실행 금지(stale 계산 방지).");
        else if (File.Exists(req.InputInpPath))
        {
            string actual = Sha256File(req.InputInpPath);
            if (!string.Equals(actual, req.ExpectedInputSha256, StringComparison.OrdinalIgnoreCase))
                errors.Add($"STALE_INPUT: 입력 해시 불일치(expected {Head(req.ExpectedInputSha256)} ≠ actual {Head(actual)}).");
        }

        if (string.IsNullOrWhiteSpace(req.ReportPath)) errors.Add("REPORT_PATH_REQUIRED: 보고서 경로 명시.");
        else if (File.Exists(req.ReportPath))
            errors.Add($"OUTPUT_EXISTS: 보고서 경로에 파일이 이미 있음 '{req.ReportPath}' — 새 run 경로 필요.");
        if (string.IsNullOrWhiteSpace(req.OutputPath)) errors.Add("OUTPUT_PATH_REQUIRED: 결과 경로 명시.");
        else if (File.Exists(req.OutputPath))
            errors.Add($"OUTPUT_EXISTS: 결과 경로에 파일이 이미 있음 '{req.OutputPath}' — 새 run 경로 필요.");

        if (string.IsNullOrWhiteSpace(req.WorkDir) || !Directory.Exists(req.WorkDir))
            errors.Add($"WORKDIR_MISSING: 작업 폴더 없음 '{req.WorkDir}'.");
        if (req.TimeoutSec <= 0)
            errors.Add($"TIMEOUT_REQUIRED: 타임아웃 양수 명시(현재 {req.TimeoutSec}).");

        if (errors.Count > 0)
            return Refused(errors);

        int exit = -1;
        State state;
        if (EpaNetEngineLocator.Classify(req.CliExePath) == EpaNetEngineKind.NativeSharedLibrary)
        {
            try
            {
                exit = ExecuteNative(req.CliExePath, req.InputInpPath, req.ReportPath, req.OutputPath, stdout, stderr);
                state = exit == 0 ? State.ExitedZero : State.ExitedNonZero;
                if (exit != 0)
                    errors.Add($"EXIT_NONZERO: EPANET 네이티브 exit={exit} — 보고서의 Error 코드를 확인해야 한다.");
            }
            catch (Exception ex)
            {
                return Refused(new[] { $"NATIVE_ENGINE_ERROR: {ex.GetType().Name}: {ex.Message}" });
            }
        }
        else
        {
            var psi = new ProcessStartInfo
            {
                FileName = req.CliExePath,
                WorkingDirectory = req.WorkDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.Arguments = string.Join(" ",
                Quote(req.InputInpPath), Quote(req.ReportPath), Quote(req.OutputPath));

            try
            {
                using var p = new Process { StartInfo = psi };
                if (!p.Start())
                    return Refused(new[] { "PROCESS_START_FAILED: 프로세스를 시작하지 못했다." });

                p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (stdout) stdout.Add(e.Data); };
                p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (stderr) stderr.Add(e.Data); };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();

                if (!p.WaitForExit(req.TimeoutSec * 1000))
                {
                    try { p.Kill(); } catch {  }
                    state = State.TimedOut;
                    errors.Add($"TIMED_OUT: {req.TimeoutSec}초 초과 — 프로세스 종료(부분 산출물은 폐기).");
                }
                else
                {
                    p.WaitForExit();
                    exit = p.ExitCode;
                    state = exit == 0 ? State.ExitedZero : State.ExitedNonZero;
                    if (exit != 0)
                        errors.Add($"EXIT_NONZERO: CLI exit={exit} — 보고서의 Error 코드를 확인해야 한다.");
                }
            }
            catch (Exception ex)
            {
                return Refused(new[] { $"PROCESS_ERROR: {ex.GetType().Name}: {ex.Message}" });
            }
        }

        bool reportOk = File.Exists(req.ReportPath);
        bool outOk = File.Exists(req.OutputPath);
        long rBytes = reportOk ? new FileInfo(req.ReportPath).Length : 0;
        long oBytes = outOk ? new FileInfo(req.OutputPath).Length : 0;
        if (state != State.TimedOut)
        {
            if (!reportOk) errors.Add("REPORT_MISSING: 종료 후 보고서 파일 없음 — 계산 실패로 본다.");
            else if (rBytes == 0) errors.Add("REPORT_EMPTY: 보고서 크기 0 — 계산 실패로 본다.");
        }

        return new Result(
            state, exit, reportOk, outOk, rBytes, oBytes,
            reportOk ? Sha256File(req.ReportPath) : null,
            outOk ? Sha256File(req.OutputPath) : null,
            stdout, stderr, errors,
            BuildReceipt(state, exit, reportOk, outOk, rBytes, oBytes));
    }

    private static Result Refused(IReadOnlyList<string> errors) => new(
        State.Refused, -1, false, false, 0, 0, null, null,
        Array.Empty<string>(), Array.Empty<string>(), errors,
        "state=REFUSED launched=FALSE");

    private static string BuildReceipt(State state, int exit, bool report, bool output, long rb, long ob) =>
        $"state={state} exit={exit.ToString(CultureInfo.InvariantCulture)} " +
        $"report={(report ? rb.ToString(CultureInfo.InvariantCulture) + "B" : "NONE")} " +
        $"output={(output ? ob.ToString(CultureInfo.InvariantCulture) + "B" : "NONE")}";

    private static string Head(string s) => s.Length <= 12 ? s : s.Substring(0, 12) + "…";

        private static string Quote(string s)
    {
        if (string.IsNullOrEmpty(s)) return "\"\"";
        if (s.IndexOf(' ') < 0 && s.IndexOf('\t') < 0 && s.IndexOf('"') < 0) return s;
        var sb = new StringBuilder("\"");
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '"') sb.Append('\\').Append('"');
            else sb.Append(c);
        }
        sb.Append('"');
        return sb.ToString();
    }

        private static string Sha256File(string path)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        using var fs = File.OpenRead(path);
        var hash = sha.ComputeHash(fs);
        var sb = new StringBuilder(hash.Length * 2);
        foreach (var b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    private static int ExecuteNative(
        string libPath,
        string inpPath,
        string rptPath,
        string outPath,
        List<string> stdout,
        List<string> stderr)
    {
        bool isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        lock (NativeLock)
        {
            IntPtr handle = isWin ? LoadLibraryW(libPath) : DlOpenAuto(libPath, RtldNow | RtldLocal);
            if (handle == IntPtr.Zero)
                throw new InvalidOperationException($"네이티브 EPANET 라이브러리 로드 실패: {libPath}");

            try
            {
                IntPtr verSym = isWin ? GetProcAddress(handle, "ENgetversion") : DlSymAuto(handle, "ENgetversion");
                if (verSym != IntPtr.Zero)
                {
                    var getVer = Marshal.GetDelegateForFunctionPointer<EnGetVersionDelegate>(verSym);
                    int vRc = getVer(out int rawVer);
                    if (vRc == 0)
                        stdout.Add($"native ENgetversion={rawVer / 10000}.{(rawVer / 100) % 100}.{rawVer % 100} ({rawVer})");
                }

                IntPtr runSym = isWin ? GetProcAddress(handle, "ENepanet") : DlSymAuto(handle, "ENepanet");
                if (runSym == IntPtr.Zero)
                    throw new MissingMethodException("EPANET 네이티브 라이브러리에서 ENepanet 심볼을 찾을 수 없습니다.");

                var fn = Marshal.GetDelegateForFunctionPointer<EnEpanetDelegate>(runSym);
                IntPtr pInp = AllocUtf8(inpPath);
                IntPtr pRpt = AllocUtf8(rptPath);
                IntPtr pOut = AllocUtf8(outPath);
                try
                {
                    int rc = fn(pInp, pRpt, pOut, IntPtr.Zero);
                    stdout.Add($"native ENepanet exit={rc}");
                    return rc;
                }
                finally
                {
                    Marshal.FreeHGlobal(pInp);
                    Marshal.FreeHGlobal(pRpt);
                    Marshal.FreeHGlobal(pOut);
                }
            }
            catch (Exception ex)
            {
                stderr.Add(ex.Message);
                throw;
            }
            finally
            {
                if (handle != IntPtr.Zero)
                {
                    if (isWin) FreeLibrary(handle);
                    else DlCloseAuto(handle);
                }
            }
        }
    }

    private static IntPtr DlOpenAuto(string filename, int flags)
    {
        try { return DlOpen2(filename, flags); }
        catch (DllNotFoundException) { return DlOpenC(filename, flags); }
    }

    private static IntPtr DlSymAuto(IntPtr handle, string symbol)
    {
        try { return DlSym2(handle, symbol); }
        catch (DllNotFoundException) { return DlSymC(handle, symbol); }
    }

    private static void DlCloseAuto(IntPtr handle)
    {
        try { DlClose2(handle); }
        catch (DllNotFoundException) { DlCloseC(handle); }
    }

    private static IntPtr AllocUtf8(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        IntPtr ptr = Marshal.AllocHGlobal(bytes.Length + 1);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        Marshal.WriteByte(ptr, bytes.Length, 0);
        return ptr;
    }
}