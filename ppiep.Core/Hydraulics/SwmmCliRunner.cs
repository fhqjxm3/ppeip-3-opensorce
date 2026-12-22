using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ppiep.Core;

public sealed record SwmmPipelineResult(
    SwmmRunResult RunResult,
    SwmmReportParseResult? ParsedReport,
    string? EngineVersionDetected,
    string? ReportPath,
    string? OutputPath,
    IReadOnlyList<string> StdOut,
    IReadOnlyList<string> StdErr)
{
    public string? VerifiedInputText { get; init; }
    public PpapRunEvidence? VerifiedEvidence { get; internal init; }
}

public static class SwmmCliRunner
{
    private static readonly object NativeLock = new();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SwmmGetVersionDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SwmmRunDelegate(IntPtr inpFile, IntPtr rptFile, IntPtr outFile);

    private const int RtldLocal = 0;
    private const int RtldNow = 2;
    private const int RtldGlobal = 0x100;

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

    public static SwmmPipelineResult Run(SwmmRunRequest req) =>
        RunAsync(req, CancellationToken.None).GetAwaiter().GetResult();

    public static async Task<SwmmPipelineResult> RunAsync(SwmmRunRequest req, CancellationToken ct = default)
    {
        if (req == null) throw new ArgumentNullException(nameof(req));

        var stdout = new List<string>();
        var stderr = new List<string>();

        SwmmRunResult plan = SwmmRunEngine.Run(req with { ProcessState = SwmmProcessState.NotStarted });
        if (plan.Errors.Count > 0 || req.Policy == SwmmExecPolicy.OpenGuiOnly)
        {
            return new SwmmPipelineResult(plan, null, null, null, null, stdout, stderr);
        }

        if (req.Policy == SwmmExecPolicy.CollectOnly)
        {
            if (!Directory.Exists(plan.RunDir))
            {
                SwmmRunResult missingRun = SwmmRunEngine.Run(req with
                {
                    ProcessState = SwmmProcessState.NotStarted,
                    CollectedArtifacts = Array.Empty<SwmmArtifact>(),
                });
                return new SwmmPipelineResult(missingRun, null, null, null, null, stdout, stderr);
            }

            var (artifacts, rptPath, outPath) = CollectRunArtifacts(plan.RunDir, req.AllowedExtensions);
            SwmmReportParseResult? parsedCollect = ReadAndParseReport(rptPath);
            SwmmRunResult collected = SwmmRunEngine.Run(req with
            {
                ProcessState = SwmmProcessState.Exited,
                ExitCode = 0,
                CollectedArtifacts = artifacts,
            }, parsedCollect);
            return new SwmmPipelineResult(
                collected, parsedCollect, parsedCollect?.Version, rptPath, outPath, stdout, stderr);
        }

        try
        {
            Directory.CreateDirectory(plan.RunDir);
            string runInp = Path.Combine(plan.RunDir, Path.GetFileName(req.InputPath));
            File.Copy(req.InputPath, runInp, overwrite: false);

            string actualInpHash = Sha256File(runInp);
            if (!string.Equals(actualInpHash, req.InputFrozenHash, StringComparison.OrdinalIgnoreCase))
            {
                SwmmRunResult changed = SwmmRunEngine.Run(req with { InputCurrentHash = actualInpHash });
                return new SwmmPipelineResult(changed, null, null, null, null, stdout, stderr);
            }

            foreach (SwmmAuxFile aux in req.AuxFiles)
            {
                string dest = Path.Combine(plan.RunDir, Path.GetFileName(aux.Path));
                File.Copy(aux.Path, dest, overwrite: false);
                string actualAuxHash = Sha256File(dest);
                if (!string.Equals(actualAuxHash, aux.FrozenHash, StringComparison.OrdinalIgnoreCase))
                {
                    var updatedAux = req.AuxFiles
                        .Select(a => a.Path == aux.Path ? a with { CurrentHash = actualAuxHash } : a)
                        .ToList();
                    SwmmRunResult auxChanged = SwmmRunEngine.Run(req with { AuxFiles = updatedAux });
                    return new SwmmPipelineResult(auxChanged, null, null, null, null, stdout, stderr);
                }
            }

            File.WriteAllText(Path.Combine(plan.RunDir, "runid.txt"), req.NewRunId, Encoding.UTF8);

            string baseName = Path.GetFileNameWithoutExtension(req.InputPath);
            string rptTarget = Path.Combine(plan.RunDir, baseName + ".rpt");
            string outTarget = Path.Combine(plan.RunDir, baseName + ".out");

            SwmmProcessState state;
            int exitCode = -1;
            string? engineVer = null;

            SwmmEngineKind kind = SwmmEngineLocator.Classify(req.EnginePath);
            if (kind == SwmmEngineKind.NativeSharedLibrary)
            {
                if (ct.IsCancellationRequested)
                {
                    state = SwmmProcessState.Cancelled;
                }
                else
                {
                    (exitCode, engineVer) = await Task.Run(
                        () => ExecuteNative(req.EnginePath, runInp, rptTarget, outTarget, stdout, stderr), ct)
                        .ConfigureAwait(false);
                    state = ct.IsCancellationRequested ? SwmmProcessState.Cancelled : SwmmProcessState.Exited;
                }
            }
            else
            {
                (state, exitCode) = await ExecuteCliAsync(
                    req.EnginePath, runInp, rptTarget, outTarget, plan.RunDir,
                    req.TimeoutSec, stdout, stderr, ct).ConfigureAwait(false);
            }

            var (artifacts, rptFound, outFound) = CollectRunArtifacts(plan.RunDir, req.AllowedExtensions);
            SwmmReportParseResult? parsed = state == SwmmProcessState.Exited
                ? ReadAndParseReport(rptFound)
                : null;
            if (engineVer == null && parsed != null && !string.IsNullOrEmpty(parsed.Version))
                engineVer = parsed.Version;

            SwmmRunResult finalRes = SwmmRunEngine.Run(req with
            {
                ProcessState = state,
                ExitCode = exitCode,
                CollectedArtifacts = artifacts,
            }, parsed);

            return new SwmmPipelineResult(finalRes, parsed, engineVer, rptFound, outFound, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            var (artifacts, rptFound, outFound) = CollectRunArtifacts(plan.RunDir, req.AllowedExtensions);
            SwmmRunResult cancelled = SwmmRunEngine.Run(req with
            {
                ProcessState = SwmmProcessState.Cancelled,
                ExitCode = -1,
                CollectedArtifacts = artifacts,
            });
            return new SwmmPipelineResult(cancelled, null, null, rptFound, outFound, stdout, stderr);
        }
        catch (Exception ex)
        {
            stderr.Add(ex.Message);
            SwmmRunResult failed = SwmmRunEngine.Run(req with
            {
                ProcessState = SwmmProcessState.NotStarted,
                ExitCode = -1,
            });
            return new SwmmPipelineResult(failed, null, null, null, null, stdout, stderr);
        }
    }

    private static async Task<(SwmmProcessState State, int ExitCode)> ExecuteCliAsync(
        string enginePath,
        string runInp,
        string rptTarget,
        string outTarget,
        string workDir,
        double timeoutSec,
        List<string> stdout,
        List<string> stderr,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = enginePath,
            Arguments = string.Join(" ", QuoteArg(runInp), QuoteArg(rptTarget), QuoteArg(outTarget)),
            WorkingDirectory = workDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var outLock = new object();
        proc.OutputDataReceived += (_, e) => { if (e.Data != null) lock (outLock) stdout.Add(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (outLock) stderr.Add(e.Data); };

        if (!proc.Start())
            throw new InvalidOperationException($"CLI 프로세스 시작 실패: {enginePath}");

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        var sw = Stopwatch.StartNew();
        while (!proc.HasExited)
        {
            if (ct.IsCancellationRequested)
            {
                TryKill(proc);
                return (SwmmProcessState.Cancelled, -1);
            }
            if (sw.Elapsed.TotalSeconds > timeoutSec)
            {
                TryKill(proc);
                return (SwmmProcessState.TimedOut, -1);
            }
            await Task.Delay(50).ConfigureAwait(false);
        }

        proc.WaitForExit();
        return (SwmmProcessState.Exited, proc.ExitCode);
    }

    private static (int ExitCode, string Version) ExecuteNative(
        string libPath,
        string inpPath,
        string rptPath,
        string outPath,
        List<string> stdout,
        List<string> stderr)
    {
        lock (NativeLock)
        {
            bool isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            if (!isWin) PreloadLinuxDependencies(libPath);

            IntPtr handle = LoadNativeLibrary(libPath, isWin);
            if (handle == IntPtr.Zero)
                throw new InvalidOperationException($"네이티브 SWMM 라이브러리 로드 실패: {libPath}");

            try
            {
                IntPtr verSym = GetNativeSymbol(handle, "swmm_getVersion", isWin);
                IntPtr runSym = GetNativeSymbol(handle, "swmm_run", isWin);
                if (verSym == IntPtr.Zero || runSym == IntPtr.Zero)
                    throw new MissingMethodException("SWMM 네이티브 라이브러리에서 swmm_getVersion/swmm_run 심볼을 찾을 수 없습니다.");

                var getVersion = Marshal.GetDelegateForFunctionPointer<SwmmGetVersionDelegate>(verSym);
                int rawVer = getVersion();
                string ver = $"{rawVer / 10000}.{(rawVer / 1000) % 10}.{rawVer % 1000}";
                stdout.Add($"native swmm_getVersion={ver} ({rawVer})");

                var swmmRun = Marshal.GetDelegateForFunctionPointer<SwmmRunDelegate>(runSym);
                IntPtr pInp = AllocUtf8(inpPath);
                IntPtr pRpt = AllocUtf8(rptPath);
                IntPtr pOut = AllocUtf8(outPath);
                try
                {
                    int rc = swmmRun(pInp, pRpt, pOut);
                    stdout.Add($"native swmm_run exit={rc}");
                    return (rc, ver);
                }
                finally
                {
                    Marshal.FreeHGlobal(pInp);
                    Marshal.FreeHGlobal(pRpt);
                    Marshal.FreeHGlobal(pOut);
                }
            }
            finally
            {
                FreeNativeLibrary(handle, isWin);
            }
        }
    }

    private static void PreloadLinuxDependencies(string libPath)
    {
        string? dir = Path.GetDirectoryName(libPath);
        if (string.IsNullOrEmpty(dir)) return;

        var searchDirs = new List<string> { dir! };
        string? parent = Path.GetDirectoryName(dir);
        if (!string.IsNullOrEmpty(parent))
        {
            string? grand = Path.GetDirectoryName(parent);
            if (!string.IsNullOrEmpty(grand))
                searchDirs.Add(Path.Combine(grand!, "swmm_toolkit.libs"));
            searchDirs.Add(Path.Combine(parent!, "swmm_toolkit.libs"));
        }

        foreach (string d in searchDirs.Where(Directory.Exists))
        {
            foreach (string gomp in Directory.GetFiles(d, "libgomp*.so*").OrderBy(x => x, StringComparer.Ordinal))
            {
                try { DlOpenAuto(gomp, RtldNow | RtldGlobal); } catch {  }
            }
        }
    }

    private static IntPtr LoadNativeLibrary(string path, bool isWin) =>
        isWin ? LoadLibraryW(path) : DlOpenAuto(path, RtldNow | RtldLocal);

    private static IntPtr GetNativeSymbol(IntPtr handle, string name, bool isWin) =>
        isWin ? GetProcAddress(handle, name) : DlSymAuto(handle, name);

    private static void FreeNativeLibrary(IntPtr handle, bool isWin)
    {
        if (handle == IntPtr.Zero) return;
        if (isWin) FreeLibrary(handle);
        else DlCloseAuto(handle);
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

    private static (List<SwmmArtifact> Artifacts, string? RptPath, string? OutPath) CollectRunArtifacts(
        string runDir,
        IReadOnlyList<string> allowedExtensions)
    {
        var list = new List<SwmmArtifact>();
        if (!Directory.Exists(runDir)) return (list, null, null);

        string markerPath = Path.Combine(runDir, "runid.txt");
        string marker = File.Exists(markerPath) ? File.ReadAllText(markerPath, Encoding.UTF8).Trim() : "";

        string? rpt = null;
        string? outp = null;
        foreach (string f in Directory.GetFiles(runDir).OrderBy(x => x, StringComparer.Ordinal))
        {
            string ext = Path.GetExtension(f).ToLowerInvariant();
            if (ext == ".txt" || !allowedExtensions.Contains(ext)) continue;
            byte[] bytes = File.ReadAllBytes(f);
            list.Add(new SwmmArtifact(f, marker, Sha256Bytes(bytes), bytes.LongLength));
            if (ext == ".rpt") rpt = f;
            else if (ext == ".out") outp = f;
        }
        return (list, rpt, outp);
    }

    private static SwmmReportParseResult? ReadAndParseReport(string? rptPath)
    {
        if (string.IsNullOrWhiteSpace(rptPath) || !File.Exists(rptPath))
            return null;
        return SwmmReportParser.Parse(File.ReadAllText(rptPath!, Encoding.UTF8));
    }

    private static void TryKill(Process proc)
    {
        try
        {
            if (!proc.HasExited) proc.Kill();
        }
        catch
        {
        }
    }

    private static string QuoteArg(string arg) =>
        "\"" + arg.Replace("\"", "\\\"") + "\"";

    public static string Sha256File(string path) => Sha256Bytes(File.ReadAllBytes(path));

    public static string Sha256Bytes(byte[] bytes)
    {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
    }
}
