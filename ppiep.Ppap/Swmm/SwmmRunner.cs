using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PPAP.Results;

namespace PPAP.Swmm
{
    public enum RunState { NotRun, BlockedEnvironment, InvalidInput, Timeout, Cancelled, ProcessFailed, EngineFailed, OutputInvalid, OutputAcceptedCandidate, OutputQualityUnassessed, OutputQualityRejected, OutputWarningReview, ResourceLimitExceeded }
    public sealed class RunRequest
    {
        public InpDocument? Input{get;set;}
        public string? EnginePath{get;set;}
        public string? ExpectedEngineSha256{get;set;}
        public int ExpectedEngineVersion{get;set;}
        public string? WorkRoot{get;set;}
        public TimeSpan Timeout{get;set;}=TimeSpan.FromMinutes(5);
        public ContinuityPolicy? QualityPolicy{get;set;}
        public long MaxPrivateBytes{get;set;}=512L*1024*1024;
        internal RunRequest Snapshot()=>(RunRequest)MemberwiseClone();
    }
    public sealed class RunResult
    {
        public string RunId{get;internal set;}="";
        public string? DirectoryPath{get;internal set;}
        public string? EnginePath{get;internal set;}
        public string? EngineSha256{get;internal set;}
        public int? ExpectedEngineVersion{get;internal set;}
        public string? InputSha256{get;internal set;}
        public string? RptSha256{get;internal set;}
        public string? OutSha256{get;internal set;}
        public string? StdoutSha256{get;internal set;}
        public string? StderrSha256{get;internal set;}
        public DateTimeOffset? StartedUtc{get;internal set;}
        public DateTimeOffset? EndedUtc{get;internal set;}
        public int? ExitCode{get;internal set;}
        public int? EngineErrorCode{get;internal set;}
        public bool? DirectProcessExited{get;internal set;}
        public bool LogTruncated{get;internal set;}
        public bool? LogCaptureComplete{get;internal set;}
        public long? ConfiguredPrivateBytesLimit{get;internal set;}
        public double? ConfiguredProcessTimeoutSeconds{get;internal set;}
        public int? ConfiguredRptBytesLimit{get;internal set;}
        public int? ConfiguredOutBytesLimit{get;internal set;}
        public int? ConfiguredLogCharsLimit{get;internal set;}
        public static RunResult NotExecuted(RunState state,string detail)
        {
            if(state!=RunState.NotRun&&state!=RunState.BlockedEnvironment&&state!=RunState.Cancelled)throw new ArgumentException("Not-executed state required.",nameof(state));
            if(string.IsNullOrWhiteSpace(detail))throw new ArgumentException("Diagnostic required.",nameof(detail));
            return new RunResult{RunId=Guid.NewGuid().ToString("N"),State=state,Detail=detail};
        }
        public string? ResourceLimitReason{get;internal set;}
        public RunState State{get;internal set;}=RunState.NotRun;
        public string Detail{get;internal set;}="";
        public RptReport? Report{get;internal set;}
        public bool StructuralEvidenceAccepted{get;internal set;}
        public string? OutputMetadataSha256{get;internal set;}
        public ContinuityQuality Quality{get;internal set;}=ContinuityQuality.NotEvaluated;
        public ContinuityPolicy? AppliedQualityPolicy{get;internal set;}
        public string? ReportingMode{get;internal set;}
        public OutFile? Output{get;internal set;}
        public ComparisonState OfficialComparison=>ComparisonState.BlockedReference;
        public bool IsDesignApproved=>false;
        public string Arguments=>"model.inp result.rpt result.out";
    }
    public interface ISwmmRunner { RunResult Run(RunRequest request,CancellationToken cancellationToken=default); }
    public sealed class SwmmRunner : ISwmmRunner
    {
        private static readonly SemaphoreSlim ExecutionSlot=new SemaphoreSlim(1,1);
        private const int MaxLogChars=2*1024*1024;
        private const int MaxRptBytes=16*1024*1024;
        private static string Hex(byte[] bytes)=>BitConverter.ToString(bytes).Replace("-","").ToLowerInvariant();
        private static string Hash(byte[] bytes){using(var sha=SHA256.Create())return Hex(sha.ComputeHash(bytes));}
        private static string HashFile(string path){using(var sha=SHA256.Create())using(var f=File.OpenRead(path))return Hex(sha.ComputeHash(f));}
        private static void Require(bool condition,string message){if(!condition)throw new InvalidDataException(message);}
        private static void NoReparse(string path)
        {
            var current=Path.GetFullPath(path);
            while(true){Require((File.GetAttributes(current)&FileAttributes.ReparsePoint)==0,"Reparse point blocked: "+current);var parent=Path.GetDirectoryName(current);if(string.IsNullOrEmpty(parent)||parent==current)break;current=parent;}
        }
        private static string Absolute(string? path)
        {
            Require(!string.IsNullOrWhiteSpace(path)&&Path.IsPathRooted(path!),"Absolute path required.");
            var full=Path.GetFullPath(path!);Require(!full.StartsWith(@"\\",StringComparison.Ordinal),"UNC/device path not supported.");return full;
        }
        private static byte[] ReadBounded(string path,int limit,CancellationToken token)
        {
            NoReparse(path);using(var f=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
            {long length=f.Length;Require(length>=0&&length<=limit,"File exceeds bound: "+Path.GetFileName(path));var bytes=new byte[(int)length];int at=0;while(at<bytes.Length){token.ThrowIfCancellationRequested();int n=f.Read(bytes,at,Math.Min(8192,bytes.Length-at));Require(n>0,"File shrank during read.");at+=n;}token.ThrowIfCancellationRequested();Require(f.ReadByte()==-1&&f.Length==length,"File grew during read.");return bytes;}
        }
        private sealed class Capture { public string Text="";public bool Truncated; }
        private sealed class LogSignal { public int Exceeded; }
        public static long MinimumOutputBytes(InpExpectation expected)
        {
            if(expected==null)throw new ArgumentNullException(nameof(expected));
            return checked(52L+(8L+4L*(8L*expected.Catchments.Count+6L*expected.Nodes.Count+5L*expected.Links.Count+15L))*expected.Periods);
        }
        private static string? FileLimit(string path,long limit)
        {
            if(!File.Exists(path))return null;
            NoReparse(path);return new FileInfo(path).Length>limit?Path.GetFileName(path)+" exceeded byte limit":null;
        }
        private static async Task<Capture> Drain(StreamReader reader,LogSignal signal)
        {
            var b=new char[8192];var s=new StringBuilder();bool truncated=false;int n;
            while((n=await reader.ReadAsync(b,0,b.Length).ConfigureAwait(false))>0){var take=Math.Min(n,MaxLogChars-s.Length);if(take>0)s.Append(b,0,take);if(take<n){truncated=true;Interlocked.Exchange(ref signal.Exceeded,1);}}
            return new Capture{Text=s.ToString(),Truncated=truncated};
        }
        private static string WriteNew(string path,byte[] bytes)
        {using(var f=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))f.Write(bytes,0,bytes.Length);return Hash(bytes);}
        public RunResult Run(RunRequest request,CancellationToken cancellationToken=default)
        {
            RunResult Reject(RunState state,string detail)=>new RunResult{RunId=Guid.NewGuid().ToString("N"),State=state,Detail=detail};
            if(cancellationToken.IsCancellationRequested)return Reject(RunState.Cancelled,"Cancelled before acquiring execution slot.");
            if(request==null)return Reject(RunState.InvalidInput,"No run request.");
            if(!ExecutionSlot.Wait(0))return Reject(RunState.ResourceLimitExceeded,"Another PPAP execution is active in this assembly load context; retry explicitly.");
            try{return RunCore(request.Snapshot(),cancellationToken);}finally{ExecutionSlot.Release();}
        }
        private RunResult RunCore(RunRequest request,CancellationToken cancellationToken)
        {
            var result=new RunResult{RunId=Guid.NewGuid().ToString("N")};
            RunResult Fail(RunState state,string detail){result.State=state;result.Detail=detail;result.Output=null;return result;}
            if(cancellationToken.IsCancellationRequested)return Fail(RunState.Cancelled,"Cancelled before input validation.");
            InpExpectation expectation; InpDocument input; long maxPrivate; TimeSpan timeout;
            try{input=request?.Input??throw new InvalidDataException("No INP input.");expectation=input.ValidateForRun();result.AppliedQualityPolicy=request!.QualityPolicy;result.ReportingMode=expectation.ReportingMode;maxPrivate=request.MaxPrivateBytes;timeout=request.Timeout;}catch(Exception e){return Fail(RunState.InvalidInput,e.Message);}
            if(cancellationToken.IsCancellationRequested)return Fail(RunState.Cancelled,"Cancelled before start.");
            if(maxPrivate<16L*1024*1024||maxPrivate>8L*1024*1024*1024)return Fail(RunState.InvalidInput,"Private memory limit out of range (16 MiB–8 GiB).");
            if(MinimumOutputBytes(expectation)>OutFile.MaxBytes){result.ResourceLimitReason="Minimum projected OUT exceeds supported size.";return Fail(RunState.ResourceLimitExceeded,result.ResourceLimitReason);}
            result.ConfiguredPrivateBytesLimit=maxPrivate;result.ConfiguredProcessTimeoutSeconds=timeout.TotalSeconds;
            result.ConfiguredRptBytesLimit=MaxRptBytes;result.ConfiguredOutBytesLimit=OutFile.MaxBytes;result.ConfiguredLogCharsLimit=MaxLogChars;
            string engine,dir,inp,rpt,outp;
            try
            {
                Require(System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows)&&System.Runtime.InteropServices.RuntimeInformation.OSArchitecture==System.Runtime.InteropServices.Architecture.X64,"Windows x64 runtime required.");
                Require(request.ExpectedEngineVersion==OutFile.Version,"Expected engine version 52004 required.");
                Require(request.ExpectedEngineSha256!=null&&System.Text.RegularExpressions.Regex.IsMatch(request.ExpectedEngineSha256,@"^[A-Fa-f0-9]{64}$"),"Expected engine SHA256 required.");
                Require(timeout>TimeSpan.Zero&&timeout<=TimeSpan.FromHours(24),"Timeout out of range.");
                engine=Absolute(request.EnginePath);NoReparse(engine);Require(File.Exists(engine),"Engine missing.");
                Require(Path.GetExtension(engine).Equals(".exe",StringComparison.OrdinalIgnoreCase),"Windows .exe expected.");
                result.EnginePath=engine;result.ExpectedEngineVersion=request.ExpectedEngineVersion;result.EngineSha256=HashFile(engine);
                Require(string.Equals(result.EngineSha256,request.ExpectedEngineSha256,StringComparison.OrdinalIgnoreCase),"Engine SHA256 mismatch.");
                var root=Absolute(request.WorkRoot);NoReparse(root);Require(Directory.Exists(root),"Work root must already exist.");
                dir=Path.Combine(root,"ppap-"+result.RunId);Require(!Directory.Exists(dir)&&!File.Exists(dir),"Run directory collision.");Directory.CreateDirectory(dir);NoReparse(dir);Require(Directory.GetFileSystemEntries(dir).Length==0,"Run directory not empty.");result.DirectoryPath=dir;
                inp=Path.Combine(dir,"model.inp");rpt=Path.Combine(dir,"result.rpt");outp=Path.Combine(dir,"result.out");
                result.InputSha256=WriteNew(inp,Encoding.ASCII.GetBytes(input.Text));Require(result.InputSha256==HashFile(inp),"Input copy mismatch.");
            }
            catch(Exception e){return Fail(RunState.BlockedEnvironment,e.Message);}
            if(cancellationToken.IsCancellationRequested)return Fail(RunState.Cancelled,"Cancelled before process launch.");
            RunState? terminal=null;
            try
            {
                var info=new ProcessStartInfo{FileName=engine,Arguments=result.Arguments,WorkingDirectory=dir,UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
                using(var p=new Process{StartInfo=info})
                {
                    result.StartedUtc=DateTimeOffset.UtcNow;
                    if(!p.Start())return Fail(RunState.ProcessFailed,"Process failed to start.");
                    var sw=Stopwatch.StartNew();var signal=new LogSignal();Task<Capture>? stdout=null,stderr=null;
                    try
                    {
                        stdout=Drain(p.StandardOutput,signal);stderr=Drain(p.StandardError,signal);
                        while(true)
                        {
                            bool exited=p.WaitForExit(50);
                            if(cancellationToken.IsCancellationRequested){terminal=RunState.Cancelled;break;}
                            if(sw.Elapsed>=timeout){terminal=RunState.Timeout;break;}
                            string? reason=FileLimit(rpt,MaxRptBytes)??FileLimit(outp,OutFile.MaxBytes);
                            if(Volatile.Read(ref signal.Exceeded)!=0)reason="Captured process log exceeded character limit.";
                            if(!exited){p.Refresh();try{if(p.PrivateMemorySize64>maxPrivate)reason="Direct process exceeded private memory polling limit.";}catch(InvalidOperationException){if(!p.HasExited)throw;}}
                            if(reason!=null){result.ResourceLimitReason=reason;terminal=RunState.ResourceLimitExceeded;break;}
                            if(exited)break;
                        }
                    }
                    finally
                    {
                        if(!p.HasExited){try{p.Kill();}catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}}
                        result.DirectProcessExited=p.WaitForExit(5000);
                        if(result.DirectProcessExited==true)result.ExitCode=p.ExitCode;
                    }
                    bool logs=false;try{if(stdout!=null&&stderr!=null)logs=Task.WaitAll(new Task[]{stdout,stderr},5000);}catch(AggregateException){}
                    if(logs)
                    {
                        var capturedStdout=stdout!.Result;
                        var capturedStderr=stderr!.Result;
                        result.LogTruncated=capturedStdout.Truncated||capturedStderr.Truncated;
                        result.LogCaptureComplete=!result.LogTruncated;
                        result.StdoutSha256=WriteNew(Path.Combine(dir,"stdout.txt"),Encoding.UTF8.GetBytes(capturedStdout.Text));
                        result.StderrSha256=WriteNew(Path.Combine(dir,"stderr.txt"),Encoding.UTF8.GetBytes(capturedStderr.Text));
                    }
                    else {result.LogTruncated=true;result.LogCaptureComplete=false;}
                }
            }
            catch(Exception e){return Fail(terminal??RunState.ProcessFailed,e.Message);}
            finally{result.EndedUtc=DateTimeOffset.UtcNow;}
            if(terminal.HasValue)return Fail(terminal.Value,(result.ResourceLimitReason??"Timeout/cancellation")+"; direct process exit status recorded, descendant cleanup not guaranteed.");
            if(result.DirectProcessExited!=true||result.ExitCode==null)return Fail(RunState.ProcessFailed,"No confirmed direct process exit.");
            if(result.LogTruncated)return Fail(RunState.OutputInvalid,"Incomplete captured process log.");
            if(cancellationToken.IsCancellationRequested)return Fail(RunState.Cancelled,"Cancelled before result validation.");
            try
            {
                Require(HashFile(engine)==result.EngineSha256,"Engine changed during execution.");NoReparse(inp);Require(HashFile(inp)==result.InputSha256,"Input changed during execution.");
                byte[]? rb=null,ob=null;if(File.Exists(rpt)){rb=ReadBounded(rpt,MaxRptBytes,cancellationToken);result.RptSha256=Hash(rb);result.Report=new RptReport(Encoding.UTF8.GetString(rb));}
                if(File.Exists(outp)){ob=ReadBounded(outp,OutFile.MaxBytes,cancellationToken);result.OutSha256=Hash(ob);try{result.EngineErrorCode=OutFile.ReadEngineError(ob);}catch(InvalidDataException){}}
                if((result.Report?.Errors.Count??0)>0||(result.EngineErrorCode.HasValue&&result.EngineErrorCode.Value!=0))return Fail(RunState.EngineFailed,"RPT or OUT contains engine error evidence.");
                if(result.ExitCode!=0)return Fail(RunState.ProcessFailed,"Nonzero process exit.");
                Require(rb!=null&&ob!=null&&result.EngineErrorCode==0,"Missing report, OUT or engine status.");
                Require(result.Report!.HasRequiredEvidence(expectation.Catchments.Count>0),"Required report evidence absent.");
                var parsed=OutFile.FromOwnedBuffer(ob!,expectation,cancellationToken);
                Require(result.Report!.MatchesFlowUnit(expectation.FlowUnit)&&result.Report.MatchesFlowUnit(parsed.FlowUnitCode),"RPT/INP/OUT unit system mismatch.");
                parsed.BindLocalRun(result.RunId,result.InputSha256!,result.EngineSha256!,result.OutSha256!,expectation.ReportingMode);
                result.OutputMetadataSha256=parsed.MetadataSha256;result.StructuralEvidenceAccepted=true;
                if(cancellationToken.IsCancellationRequested)return Fail(RunState.Cancelled,"Cancelled after structural validation, before quality evaluation.");
                result.Quality=result.AppliedQualityPolicy?.Evaluate(result.Report!,expectation.Catchments.Count>0)??ContinuityQuality.PolicyMissing;
                if(result.Quality==ContinuityQuality.ExceedsLimit)return Fail(RunState.OutputQualityRejected,"Structural evidence accepted; absolute continuity error exceeds caller policy.");
                if(result.Quality==ContinuityQuality.WarningReviewRequired)return Fail(RunState.OutputWarningReview,"Structural evidence accepted; warnings or unclassified continuity sections require review.");
                if(result.Quality!=ContinuityQuality.WithinLimits)return Fail(RunState.OutputQualityUnassessed,"Structural evidence accepted; continuity quality is unassessed.");
                if(cancellationToken.IsCancellationRequested)return Fail(RunState.Cancelled,"Cancelled during result validation.");
                result.Output=parsed;result.State=RunState.OutputAcceptedCandidate;result.Detail="Structural and caller continuity-policy candidate only; official reference and engineering review pending.";return result;
            }
            catch(OperationCanceledException) when(cancellationToken.IsCancellationRequested){return Fail(RunState.Cancelled,"Cancelled during result read/validation.");}
            catch(Exception e){return Fail(RunState.OutputInvalid,e.Message);}
        }
    }
}
