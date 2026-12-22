using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using PPAP.Swmm;

namespace PPAP.Results
{
    public enum OutObjectKind { Catchment, Node, Link, System }
    public sealed class OutFile
    {
        public const int Magic=516114522, Version=52004, MaxBytes=64*1024*1024;
        private readonly byte[] data;
        private readonly string[][] ids;
        private readonly Dictionary<string,int>[] indices;
        private readonly int[] variableOffsets=new int[4];
        private readonly int[] counts={8,6,5,15};
        private readonly int offset, stride;
        private readonly DateTime[] dates;
        public string MetadataSha256{get;}
        public string OutputSha256{get;}
        public string? LocalInputSha256{get;private set;}
        public string? LocalEngineSha256{get;private set;}
        public string? LocalRunId{get;private set;}
        public string ReportingMode{get;private set;}="UNKNOWN_UNBOUND";
        private static string Hash(byte[] bytes,int start,int count)
        {using(var sha=System.Security.Cryptography.SHA256.Create())return BitConverter.ToString(sha.ComputeHash(bytes,start,count)).Replace("-","").ToLowerInvariant();}
        internal void BindLocalRun(string runId,string inputHash,string engineHash,string outputHash,string reportingMode)
        {
            if(LocalRunId!=null||string.IsNullOrWhiteSpace(runId)||!System.Text.RegularExpressions.Regex.IsMatch(inputHash??"",@"^[a-f0-9]{64}$")||!System.Text.RegularExpressions.Regex.IsMatch(engineHash??"",@"^[a-f0-9]{64}$")||outputHash!=OutputSha256||reportingMode!="SWMM_REPORT_TIME_NOT_AVERAGED")throw new InvalidDataException("Invalid local run evidence.");
            LocalRunId=runId;LocalInputSha256=inputHash;LocalEngineSha256=engineHash;ReportingMode=reportingMode;
        }
        public int FlowUnitCode{get;} public int Periods=>dates.Length; public int StepSeconds{get;}
        public DateTime BaseDate{get;}
        public string FlowUnitName=>new[]{"CFS","GPM","MGD","CMS","LPS","MLD"}[FlowUnitCode];
        public string? UnitName(OutObjectKind kind,int code)
        {
            int k=Kind(kind);if(code<0||code>=counts[k])throw new ArgumentOutOfRangeException(nameof(code));
            string len=FlowUnitCode<3?"ft":"m",vol=FlowUnitCode<3?"ft³":"m³";
            if(kind==OutObjectKind.Node)return code<2?len:code==2?vol:FlowUnitName;
            if(kind==OutObjectKind.Link)return code==0?FlowUnitName:code==1?len:code==2?len+"/s":code==3?vol:"ratio_or_setting";
            if(kind==OutObjectKind.System)return code>=4&&code<=11?FlowUnitName:code==12?vol:null;
            return code==4||code==5?FlowUnitName:null;
        }
        public IReadOnlyList<string> ObjectIds(OutObjectKind kind)=>Array.AsReadOnly(ids[Kind(kind)]);
        private static int Kind(OutObjectKind kind){int k=(int)kind;if(k<0||k>3)throw new ArgumentOutOfRangeException(nameof(kind));return k;}
        public DateTime DateAt(int period){if(period<0||period>=Periods)throw new ArgumentOutOfRangeException(nameof(period));return dates[period];}
        public float Read(int period,OutObjectKind kind,string id,int variableCode)
        {
            var k=Kind(kind);if(period<0||period>=Periods||variableCode<0||variableCode>=counts[k])throw new ArgumentOutOfRangeException();
            int index=VariableIndex(k,id,variableCode);
            using(var reader=new BinaryReader(new MemoryStream(data,false)))return ReadAt(reader,period,index);
        }
        private int VariableIndex(int k,string id,int code)
        {
            if(code<0||code>=counts[k])throw new ArgumentOutOfRangeException(nameof(code));
            if(id==null||!indices[k].TryGetValue(id,out int i))throw new ArgumentException("Unknown exact object ID.");
            return checked(variableOffsets[k]+i*counts[k]+code);
        }
        private float ReadAt(BinaryReader reader,int period,int index){reader.BaseStream.Position=offset+(long)period*stride+8+4L*index;return reader.ReadSingle();}
        public IReadOnlyList<float> Series(OutObjectKind kind,string id,int variableCode,int startInclusive,int endExclusive)
        {
            if(startInclusive<0||endExclusive>Periods||startInclusive>=endExclusive)throw new ArgumentOutOfRangeException();
            int index=VariableIndex(Kind(kind),id,variableCode);var values=new float[endExclusive-startInclusive];using(var reader=new BinaryReader(new MemoryStream(data,false))){for(int i=0;i<values.Length;i++)values[i]=ReadAt(reader,startInclusive+i,index);}return Array.AsReadOnly(values);
        }
        public static ComparisonState CompareAligned(OutFile actual,OutFile? reference,OutObjectKind kind,string id,int variableCode,double? atol,double? rtol)
        {
            if(reference==null)return ComparisonState.BlockedReference;
            if(!atol.HasValue||!rtol.HasValue)return ComparisonState.BlockedTolerance;
            if(actual==null)return ComparisonState.InvalidData;
            if(actual.LocalRunId==null||reference.LocalRunId==null)return ComparisonState.BlockedProvenance;
            if(actual.LocalRunId==reference.LocalRunId||actual.LocalInputSha256!=reference.LocalInputSha256||actual.LocalEngineSha256!=reference.LocalEngineSha256||actual.ReportingMode!=reference.ReportingMode)return ComparisonState.InvalidData;
            var state=CompareSeriesAligned(actual,reference,kind,id,variableCode,atol,rtol);
            return state==ComparisonState.SeriesMatch?ComparisonState.ComparedPass:state==ComparisonState.SeriesMismatch?ComparisonState.ComparedFail:state;
        }
        public static ComparisonState CompareSeriesAligned(OutFile actual,OutFile? reference,OutObjectKind kind,string id,int variableCode,double? atol,double? rtol)
        {
            if(reference==null)return ComparisonState.BlockedReference;
            if(!atol.HasValue||!rtol.HasValue)return ComparisonState.BlockedTolerance;
            if(actual==null||actual.MetadataSha256!=reference.MetadataSha256||actual.FlowUnitCode!=reference.FlowUnitCode||actual.Periods!=reference.Periods||actual.StepSeconds!=reference.StepSeconds||actual.BaseDate!=reference.BaseDate)return ComparisonState.InvalidData;
            try
            {
                foreach(var k in new[]{OutObjectKind.Catchment,OutObjectKind.Node,OutObjectKind.Link})if(!ExactSet(actual.ObjectIds(k),reference.ObjectIds(k)))return ComparisonState.InvalidData;
                for(int i=0;i<actual.Periods;i++)if(actual.DateAt(i)!=reference.DateAt(i))return ComparisonState.InvalidData;
                if(actual.UnitName(kind,variableCode)==null||actual.UnitName(kind,variableCode)=="ratio_or_setting"||actual.UnitName(kind,variableCode)!=reference.UnitName(kind,variableCode))return ComparisonState.InvalidData;
                var state=NumericComparison.Compare(actual.Series(kind,id,variableCode,0,actual.Periods).Select(x=>(double)x).ToArray(),reference.Series(kind,id,variableCode,0,reference.Periods).Select(x=>(double)x).ToArray(),atol,rtol);
                return state==ComparisonState.ComparedPass?ComparisonState.SeriesMatch:state==ComparisonState.ComparedFail?ComparisonState.SeriesMismatch:state;
            }catch(ArgumentException){return ComparisonState.InvalidData;}
        }
        private static void Check(bool ok,string message){if(!ok)throw new InvalidDataException(message);}
        private static bool Finite(double d)=>!double.IsNaN(d)&&!double.IsInfinity(d);
        private static DateTime Date(double d){Check(Finite(d)&&d>=0&&d<2958466,"Invalid date serial.");return DateTime.FromOADate(d);}
        public static int ReadEngineError(byte[] bytes)
        {
            if(bytes==null||bytes.Length<52||bytes.Length>MaxBytes)throw new InvalidDataException("OUT length out of bounds.");
            using(var r=new BinaryReader(new MemoryStream(bytes,false))){Check(r.ReadInt32()==Magic&&r.ReadInt32()==Version,"OUT magic/version mismatch.");r.BaseStream.Position=bytes.Length-8;int error=r.ReadInt32();Check(r.ReadInt32()==Magic&&error>=0,"Invalid OUT footer.");return error;}
        }
        public OutFile(byte[] bytes,InpExpectation? expected=null):this(bytes,expected,false,default){}
        internal static OutFile FromOwnedBuffer(byte[] bytes,InpExpectation expected,System.Threading.CancellationToken token)=>new OutFile(bytes,expected,true,token);
        private OutFile(byte[] bytes,InpExpectation? expected,bool takeOwnership,System.Threading.CancellationToken token)
        {
            if(bytes==null||bytes.Length<52||bytes.Length>MaxBytes)throw new InvalidDataException("OUT length out of bounds.");
            token.ThrowIfCancellationRequested();data=takeOwnership?bytes:(byte[])bytes.Clone();OutputSha256=Hash(data,0,data.Length);
            using(var r=new BinaryReader(new MemoryStream(data,false)))
            {
                var s=r.BaseStream;Check(r.ReadInt32()==Magic&&r.ReadInt32()==Version,"OUT magic/version mismatch.");FlowUnitCode=r.ReadInt32();Check(FlowUnitCode>=0&&FlowUnitCode<=5,"Invalid flow unit.");
                var n=new[]{r.ReadInt32(),r.ReadInt32(),r.ReadInt32(),r.ReadInt32()};Check(n.All(x=>x>=0&&x<=100000)&&n[3]==0,"Invalid count or unsupported pollutants.");
                s.Position=data.Length-24;var idStart=r.ReadInt32();var inputStart=r.ReadInt32();offset=r.ReadInt32();var periods=r.ReadInt32();int error=r.ReadInt32();Check(r.ReadInt32()==Magic,"Invalid footer magic.");
                Check(error==0,"Engine error footer: "+error);Check(idStart==28&&inputStart>=idStart&&offset>inputStart&&offset<=data.Length-24&&periods>0&&periods<=1000000,"Invalid offsets/period count.");
                var width=8L+4L*(n[0]*8L+n[1]*6L+n[2]*5L+15);Check(width<=int.MaxValue&&offset+width*periods==data.Length-24L,"Result length mismatch.");stride=(int)width;
                s.Position=idStart;ids=new string[4][];
                for(int k=0;k<3;k++)
                {
                    Check(5L*n[k]<=inputStart-s.Position,"ID section too short.");ids[k]=new string[n[k]];var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for(int i=0;i<n[k];i++){Check(s.Position+4<=inputStart,"Truncated ID length.");var len=r.ReadInt32();Check(len>0&&len<=31&&s.Position+len<=inputStart,"Invalid ID length.");var b=r.ReadBytes(len);Check(b.Length==len&&b.All(x=>x<128),"Invalid ID encoding.");var id=Encoding.ASCII.GetString(b);Check(InpDocument.ValidId(id)&&seen.Add(id),"Invalid/duplicate ID.");ids[k][i]=id;}
                }
                ids[3]=new[]{"SYSTEM"};Check(s.Position==inputStart,"ID end mismatch.");
                indices=new Dictionary<string,int>[4];int baseIndex=0;
                for(int k=0;k<4;k++){token.ThrowIfCancellationRequested();variableOffsets[k]=baseIndex;indices[k]=new Dictionary<string,int>(ids[k].Length,StringComparer.Ordinal);for(int i=0;i<ids[k].Length;i++)indices[k].Add(ids[k][i],i);baseIndex=checked(baseIndex+ids[k].Length*counts[k]);}
                void Int(int expectedCode){Check(s.Position+4<=offset-12&&r.ReadInt32()==expectedCode,"Invalid metadata code/length.");}
                float Real(){Check(s.Position+4<=offset-12,"Truncated metadata number.");var v=r.ReadSingle();Check(Finite(v),"Invalid metadata number.");return v;}
                Int(1);Int(1);for(int i=0;i<n[0];i++)Check(Real()>=0,"Invalid catchment area.");
                Int(3);Int(0);Int(2);Int(3);for(int i=0;i<n[1];i++){IntType(r,offset,0,3);Real();Check(Real()>=0,"Invalid node maximum depth.");}
                Int(5);Int(0);Int(4);Int(4);Int(3);Int(5);for(int i=0;i<n[2];i++){
                    int type=IntType(r,offset,0,4);Real();Real();Check(Real()>=0,"Invalid link maximum depth.");var length=Real();
                    Check(type==0?length>0:length==0,"Invalid link length.");
                }
                for(int k=0;k<4;k++){Int(counts[k]);for(int j=0;j<counts[k];j++)Int(j);}
                Check(s.Position==offset-12,"Metadata length mismatch.");MetadataSha256=Hash(data,0,offset-12);BaseDate=Date(r.ReadDouble());StepSeconds=r.ReadInt32();Check(StepSeconds>0,"Invalid report step.");
                dates=new DateTime[periods];var count=(stride-8)/4;
                for(int i=0;i<periods;i++){token.ThrowIfCancellationRequested();dates[i]=Date(r.ReadDouble());if(i>0)Check(dates[i]>dates[i-1]&&Math.Abs((dates[i]-dates[i-1]).TotalSeconds-StepSeconds)<=.002,"Nonmonotonic/irregular report times.");for(int j=0;j<count;j++)Check(Finite(r.ReadSingle()),"Nonfinite result.");}
                if(expected!=null){Check(expected.FlowUnit==FlowUnitCode&&expected.Periods==Periods&&expected.StepSeconds==StepSeconds,"INP/OUT unit/period mismatch.");Check(ExactSet(ids[0],expected.Catchments)&&ExactSet(ids[1],expected.Nodes)&&ExactSet(ids[2],expected.Links),"INP/OUT ID mismatch.");Check(Math.Abs((BaseDate-expected.Start).TotalSeconds)<=.002,"Report base date mismatch.");for(int i=0;i<periods;i++)Check(Math.Abs((dates[i]-expected.Start.AddSeconds((i+1L)*StepSeconds)).TotalSeconds)<=.002,"INP/OUT timestamp mismatch.");}
            }
        }
        private static int IntType(BinaryReader r,int offset,int min,int max){Check(r.BaseStream.Position+4<=offset-12,"Truncated object type.");var t=r.ReadInt32();Check(t>=min&&t<=max,"Unknown object type.");return t;}
        private static bool ExactSet(IEnumerable<string> a,IEnumerable<string> b)=>new HashSet<string>(a,StringComparer.Ordinal).SetEquals(b);
    }
}
