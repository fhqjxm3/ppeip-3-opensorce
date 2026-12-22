using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PPAP.Swmm
{
    public sealed class InpDocument
    {
        private readonly string text;
        private readonly Dictionary<string,List<string[]>> sections = new Dictionary<string,List<string[]>>(StringComparer.OrdinalIgnoreCase);
        public const int MaxChars = 8 * 1024 * 1024;
        public const int MaxRows=200000, MaxTokens=1000000, MaxRowChars=65536, MaxTokenChars=4096;
        public InpDocument(string source)
        {
            if(source==null || source.Length>MaxChars || source.IndexOf('\0')>=0) throw new InvalidDataException("Invalid INP text length/content.");
            text=source; List<string[]>? rows=null;
            using(var reader=new StringReader(text))
            {
                string? line;int rowCount=0,tokenCount=0;
                while((line=reader.ReadLine())!=null)
                {
                    if(line.Length>MaxRowChars)throw new InvalidDataException("INP row character limit exceeded.");
                    int comment=line.IndexOf(';');var body=(comment<0?line:line.Substring(0,comment)).Trim(); if(body.Length==0) continue;
                    if(body.StartsWith("[",StringComparison.Ordinal))
                    {
                        if(!Regex.IsMatch(body,@"^\[[A-Za-z0-9_]+\]$")) throw new InvalidDataException("Malformed section: "+body);
                        var name=body.Substring(1,body.Length-2);
                        if(sections.ContainsKey(name)) throw new InvalidDataException("Duplicate section: "+name);
                        rows=new List<string[]>(); sections.Add(name,rows); continue;
                    }
                    if(rows==null) throw new InvalidDataException("Data before section.");
                    if(++rowCount>MaxRows)throw new InvalidDataException("INP row count limit exceeded.");
                    var tokens=Regex.Split(body,@"\s+");if(tokens.Any(x=>x.Length>MaxTokenChars)||tokens.Length>MaxTokens-tokenCount)throw new InvalidDataException("INP token limit exceeded.");tokenCount+=tokens.Length;rows.Add(tokens);
                }
            }
        }
        public string Text=>text;
        public IReadOnlyList<string> SectionNames=>sections.Keys.ToArray();
        public string[][] Rows(string name)=>sections.TryGetValue(name,out var rows)?rows.Select(x=>(string[])x.Clone()).ToArray():Array.Empty<string[]>();
        private string[][] ValidationRows(string name)=>sections.TryGetValue(name,out var rows)?rows.ToArray():Array.Empty<string[]>();
        public InpDocument ReplaceSection(string name,IEnumerable<string> rows)
        {
            if(!Regex.IsMatch(name??"",@"^[A-Za-z0-9_]+$")) throw new ArgumentException("Invalid section name.");
            if(rows==null)throw new ArgumentNullException(nameof(rows));
            var replacement=new List<string>();long chars=0;
            foreach(var row in rows){if(row==null||row.Length>MaxRowChars||row.IndexOfAny(new[]{'\r','\n','\0'})>=0||row.TrimStart().StartsWith("[",StringComparison.Ordinal))throw new ArgumentException("Invalid section row.");chars+=row.Length+Environment.NewLine.Length;if(replacement.Count>=MaxRows||chars>MaxChars)throw new InvalidDataException("Replacement section limit exceeded.");replacement.Add(row);}
            var sb=new StringBuilder(); bool skip=false, found=false;
            void Append(string line){if((long)sb.Length+line.Length+Environment.NewLine.Length>MaxChars)throw new InvalidDataException("Replacement INP length limit exceeded.");sb.AppendLine(line);}
            using(var r=new StringReader(text)){string? line;while((line=r.ReadLine())!=null){var body=line.Split(';')[0].Trim(); if(body.StartsWith("[",StringComparison.Ordinal)){skip=string.Equals(body,"["+name+"]",StringComparison.OrdinalIgnoreCase);if(skip){found=true;Append("["+name+"]");foreach(var row in replacement)Append(row);}} if(!skip)Append(line);}}
            if(!found){Append("["+name+"]");foreach(var row in replacement)Append(row);}
            return new InpDocument(sb.ToString());
        }
        private static readonly HashSet<string> AllowedSections=new HashSet<string>("TITLE OPTIONS JUNCTIONS OUTFALLS CONDUITS XSECTIONS SUBCATCHMENTS SUBAREAS INFILTRATION RAINGAGES TIMESERIES REPORT COORDINATES VERTICES POLYGONS INFLOWS DWF PATTERNS MAP LABELS BACKDROP TAGS SYMBOLS".Split(' '),StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> AllowedOptions=new HashSet<string>("FLOW_UNITS INFILTRATION FLOW_ROUTING LINK_OFFSETS MIN_SLOPE ALLOW_PONDING SKIP_STEADY_STATE START_DATE START_TIME REPORT_START_DATE REPORT_START_TIME END_DATE END_TIME SWEEP_START SWEEP_END DRY_DAYS REPORT_STEP WET_STEP DRY_STEP ROUTING_STEP RULE_STEP INERTIAL_DAMPING NORMAL_FLOW_LIMITED FORCE_MAIN_EQUATION VARIABLE_STEP LENGTHENING_STEP MIN_SURFAREA MAX_TRIALS HEAD_TOLERANCE SYS_FLOW_TOL LAT_FLOW_TOL MINIMUM_STEP THREADS IGNORE_RAINFALL IGNORE_SNOWMELT IGNORE_GROUNDWATER IGNORE_RDII IGNORE_ROUTING IGNORE_QUALITY COMPATIBILITY".Split(' '),StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> EditorSections = new HashSet<string>(
            new[] { "MAP", "LABELS", "BACKDROP", "TAGS", "SYMBOLS" }, StringComparer.OrdinalIgnoreCase);
        public static bool ValidId(string s)=>Regex.IsMatch(s??"",@"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,30}\z");
        public static DateTime ParseDateTime(string date, string time)
        {
            if (!DateTime.TryParseExact(date + " " + time, new[] { "M/d/yyyy H:mm:ss", "M/d/yyyy H:mm" },
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var stamp))
                throw new InvalidDataException("Invalid SWMM calendar date/time: " + date + " " + time);
            return stamp;
        }
        public static int RainIntervalSeconds(string token)
        {
            if(double.TryParse(token,NumberStyles.Float,CultureInfo.InvariantCulture,out var hours))
            {var sec=hours*3600;if(!double.IsNaN(sec)&&!double.IsInfinity(sec)&&sec>=1&&sec<86400&&Math.Abs(sec-Math.Round(sec))<1e-7)return (int)Math.Round(sec);}
            if(TimeSpan.TryParseExact(token,new[]{@"hh\:mm\:ss",@"hh\:mm",@"h\:mm\:ss",@"h\:mm"},CultureInfo.InvariantCulture,out var span)&&span.TotalSeconds>=1&&span.TotalSeconds<86400)return (int)span.TotalSeconds;
            throw new InvalidDataException("Unsupported rainfall recording interval: "+token);
        }
        public InpExpectation ValidateForRun()
        {
            if(text.Any(c=>c>127 || (c<32 && c!='\t' && c!='\n' && c!='\r'))) throw new InvalidDataException("Only ASCII INP is supported by this runner.");
            foreach(var name in SectionNames)
            {
                if(!AllowedSections.Contains(name)) throw new InvalidDataException("Unsupported section: "+name);
                if(name.Equals("TITLE",StringComparison.OrdinalIgnoreCase) || EditorSections.Contains(name)) continue;
                foreach(var row in ValidationRows(name)) if(row.Any(t=>t.IndexOfAny(new[]{'"','\'','/','\\',':'})>=0 && !Regex.IsMatch(t,@"^\d{1,3}:\d{2}(:\d{2}(\.\d+)?)?$") && !Regex.IsMatch(t,@"^\d{1,2}/\d{1,2}/\d{4}$")) || row.Any(t=>string.Equals(t,"FILE",StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("External/quoted token blocked in "+name);
            }
            var options=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach(var row in ValidationRows("OPTIONS")) { if(row.Length!=2||!AllowedOptions.Contains(row[0])||options.ContainsKey(row[0]))throw new InvalidDataException("Unsupported/duplicate option.");options.Add(row[0],row[1]); }
            string Opt(string key)=>options.TryGetValue(key,out var val)?val:throw new InvalidDataException("Missing option: "+key);
            var flow=Array.IndexOf(new[]{"CFS","GPM","MGD","CMS","LPS","MLD"},Opt("FLOW_UNITS").ToUpperInvariant()); if(flow<0)throw new InvalidDataException("Unknown flow units.");
            if(!new[]{"STEADY","KINWAVE","DYNWAVE","DW","KW"}.Contains(Opt("FLOW_ROUTING").ToUpperInvariant()))throw new InvalidDataException("Unsupported routing.");
            if(options.TryGetValue("COMPATIBILITY", out var compatibility) && !new[]{"3","4","5"}.Contains(compatibility))
                throw new InvalidDataException("Unsupported COMPATIBILITY option.");
            if(options.TryGetValue("IGNORE_ROUTING",out var ignore)&&!ignore.Equals("NO",StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Routing disabled.");
            if(options.TryGetValue("IGNORE_RAINFALL",out var ignoreRain)&&!ignoreRain.Equals("NO",StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Rainfall disabled or invalid; unsupported run profile.");
            if(!new[]{"HORTON","MODIFIED_HORTON","GREEN_AMPT","MODIFIED_GREEN_AMPT","CURVE_NUMBER"}.Contains(Opt("INFILTRATION").ToUpperInvariant()))throw new InvalidDataException("Unsupported infiltration.");
            DateTime Date(string prefix) => ParseDateTime(Opt(prefix + "_DATE"), Opt(prefix + "_TIME"));
            var start=Date("START"); var end=Date("END"); var report=Date("REPORT_START");
            if(report!=start)throw new InvalidDataException("C04 requires report start = simulation start.");
            if(!TimeSpan.TryParseExact(Opt("REPORT_STEP"),@"hh\:mm\:ss",CultureInfo.InvariantCulture,out var step)||step.TotalSeconds<=0||end<=start)throw new InvalidDataException("Invalid report interval/window.");
            var periods=(end-start).TotalSeconds/step.TotalSeconds;
            if(periods<1||periods>1000000||periods!=Math.Floor(periods))throw new InvalidDataException("Window must contain whole reporting periods.");
            string[] Ids(params string[] names){var ids=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var list=new List<string>();foreach(var name in names)foreach(var row in ValidationRows(name)){if(!ValidId(row[0])||!ids.Add(row[0]))throw new InvalidDataException("Invalid/duplicate ID in "+name);list.Add(row[0]);}return list.ToArray();}
            var ns=Ids("JUNCTIONS","OUTFALLS");var ls=Ids("CONDUITS");var ss=Ids("SUBCATCHMENTS");var gs=Ids("RAINGAGES");var xs=Ids("XSECTIONS");
            if(ns.Length<2||ls.Length<1||ValidationRows("OUTFALLS").Length==0||!new HashSet<string>(xs,StringComparer.OrdinalIgnoreCase).SetEquals(ls))throw new InvalidDataException("Incomplete hydraulic network.");
            var nodeSet=new HashSet<string>(ns,StringComparer.OrdinalIgnoreCase);
            bool PositiveFinite(string value)=>double.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out double n)&&!double.IsNaN(n)&&!double.IsInfinity(n)&&n>0;
            foreach(var row in ValidationRows("CONDUITS")) {
                if(row.Length<7||row.Length>9||!nodeSet.Contains(row[1])||!nodeSet.Contains(row[2])||row[1].Equals(row[2],StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Invalid conduit row/endpoints.");
                if(!PositiveFinite(row[3])||!PositiveFinite(row[4]))throw new InvalidDataException("CONDUIT_LENGTH_OR_ROUGHNESS_INVALID");
            }
            foreach(var row in ValidationRows("RAINGAGES"))if(row.Length!=6||!row[4].Equals("TIMESERIES",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Only inline rainfall series supported.");
            if(ss.Length>0){if(!new HashSet<string>(Ids("SUBAREAS"),StringComparer.OrdinalIgnoreCase).SetEquals(ss)||!new HashSet<string>(Ids("INFILTRATION"),StringComparer.OrdinalIgnoreCase).SetEquals(ss))throw new InvalidDataException("Missing subarea/infiltration rows.");var gset=new HashSet<string>(gs,StringComparer.OrdinalIgnoreCase);var outlets=new HashSet<string>(ns.Concat(ss),StringComparer.OrdinalIgnoreCase);foreach(var row in ValidationRows("SUBCATCHMENTS"))if(row.Length<8||!gset.Contains(row[1])||!outlets.Contains(row[2]))throw new InvalidDataException("Invalid catchment references.");}
            if(nodeSet.Overlaps(ss))throw new InvalidDataException("Ambiguous node/catchment SWMM name.");
            var catchmentSet=new HashSet<string>(ss,StringComparer.OrdinalIgnoreCase);
            var catchmentOutlets=ValidationRows("SUBCATCHMENTS").ToDictionary(r=>r[0],r=>r[2],StringComparer.OrdinalIgnoreCase);
            var checkedCatchments=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var root in ss)
            {
                var path=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var current=root;
                while(catchmentSet.Contains(current)&&!checkedCatchments.Contains(current))
                {
                    if(!path.Add(current))throw new InvalidDataException("Catchment outlet cycle: "+root);
                    current=catchmentOutlets[current];
                }
                checkedCatchments.UnionWith(path);
            }
            foreach(var name in new[]{"DWF","INFLOWS"})foreach(var row in ValidationRows(name))
                if(row.Length<3||!nodeSet.Contains(row[0]))throw new InvalidDataException("Invalid inflow node/row in "+name);
            var times=new Dictionary<string,DateTime>(StringComparer.OrdinalIgnoreCase);
            var seriesTimes=new Dictionary<string,List<DateTime>>(StringComparer.OrdinalIgnoreCase);
            var rainfallIds=new HashSet<string>(ValidationRows("RAINGAGES").Select(r=>r[5]),StringComparer.OrdinalIgnoreCase);
            var elapsedSeries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in ValidationRows("TIMESERIES"))
            {
                if (row.Length < 3 || row.Length > 4 || !ValidId(row[0]))
                    throw new InvalidDataException("Only explicit dated inline time-series values supported.");
                string id = row[0];
                bool isRainfall = rainfallIds.Contains(id);
                bool elapsed = row.Length == 3;
                DateTime stamp;
                if (elapsed)
                {
                    if (isRainfall || !double.TryParse(row[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double hours)
                        || !(hours >= 0 && hours < (DateTime.MaxValue - DateTime.MinValue).TotalHours - 1))
                        throw new InvalidDataException("Only explicit dated inline time-series values supported.");
                    stamp = DateTime.MinValue.AddHours(hours);
                }
                else if (!DateTime.TryParseExact(row[1]+" "+row[2],new[]{"M/d/yyyy H:mm:ss","M/d/yyyy H:mm"},
                    CultureInfo.InvariantCulture,DateTimeStyles.None,out stamp))
                    throw new InvalidDataException("Only explicit dated inline time-series values supported.");

                if (!double.TryParse(row[row.Length - 1], NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
                    || double.IsNaN(value) || double.IsInfinity(value))
                    throw new InvalidDataException("Invalid inline time-series value: " + id);
                if (isRainfall && value < 0) throw new InvalidDataException("Negative rainfall: " + id);
                if (times.TryGetValue(id, out var previous))
                {
                    if (elapsedSeries.Contains(id) != elapsed)
                        throw new InvalidDataException("Mixed elapsed and dated time series: " + id);
                    if (stamp <= previous) throw new InvalidDataException("Non-increasing time series: " + id);
                }
                if (elapsed) elapsedSeries.Add(id);
                times[id] = stamp;
                if (!seriesTimes.TryGetValue(id, out var stamps))
                {
                    stamps = new List<DateTime>();
                    seriesTimes.Add(id, stamps);
                }
                stamps.Add(stamp);
            }
            var gages=ValidationRows("RAINGAGES");
            if(gages.Length>0)
            {
                if(!TimeSpan.TryParseExact(Opt("WET_STEP"),@"hh\:mm\:ss",CultureInfo.InvariantCulture,out var wet)||wet.TotalSeconds<=0)throw new InvalidDataException("Explicit valid wet step required for rainfall.");
                foreach(var row in gages)
                {
                    if(!new[]{"INTENSITY","VOLUME","CUMULATIVE"}.Contains(row[1].ToUpperInvariant()))throw new InvalidDataException("Invalid rainfall type.");
                    var interval=RainIntervalSeconds(row[2]);
                    if(wet.TotalSeconds>interval)throw new InvalidDataException("Wet step exceeds rainfall interval.");
                    if(!seriesTimes.TryGetValue(row[5],out var stamps)||stamps.Count<2)throw new InvalidDataException("Missing or incomplete rain time series.");
                    if(stamps[0]>start||stamps[stamps.Count-1]<end)throw new InvalidDataException("Rain series must cover simulation window.");
                    for(int i=1;i<stamps.Count;i++)if((stamps[i]-stamps[i-1]).TotalSeconds!=interval)throw new InvalidDataException("Irregular rain interval: "+row[5]);
                }
            }
            var reportOptions=ValidationRows("REPORT");
            foreach(var row in reportOptions)if(row.Length!=2||!new[]{"INPUT","CONTINUITY","FLOWSTATS","CONTROLS","AVERAGES","NODES","LINKS","SUBCATCHMENTS"}.Contains(row[0].ToUpperInvariant()))throw new InvalidDataException("Unsupported REPORT row.");
            if(reportOptions.GroupBy(r=>r[0],StringComparer.OrdinalIgnoreCase).Any(g=>g.Count()>1))throw new InvalidDataException("Duplicate REPORT option.");
            if(reportOptions.Any(r=>r[0].Equals("CONTINUITY",StringComparison.OrdinalIgnoreCase)&&!r[1].Equals("YES",StringComparison.OrdinalIgnoreCase)))throw new InvalidDataException("Continuity report required.");foreach(var k in new[]{"NODES","LINKS","SUBCATCHMENTS"})if(reportOptions.Count(r=>r.Length==2&&r[0].Equals(k,StringComparison.OrdinalIgnoreCase)&&r[1].Equals("ALL",StringComparison.OrdinalIgnoreCase))!=1||reportOptions.Count(r=>r[0].Equals(k,StringComparison.OrdinalIgnoreCase))!=1)throw new InvalidDataException("Explicit REPORT ALL required for "+k);
            if(reportOptions.Any(r=>r[0].Equals("AVERAGES",StringComparison.OrdinalIgnoreCase)&&!r[1].Equals("NO",StringComparison.OrdinalIgnoreCase)))throw new InvalidDataException("Only REPORT AVERAGES NO is supported.");
            return new InpExpectation(flow,ns,ls,ss,start,end,(int)step.TotalSeconds,(int)periods);
        }
    }
    public sealed class InpExpectation
    {
        internal InpExpectation(int flow,string[] n,string[] l,string[] s,DateTime start,DateTime end,int step,int periods){FlowUnit=flow;Nodes=Array.AsReadOnly(n);Links=Array.AsReadOnly(l);Catchments=Array.AsReadOnly(s);Start=start;End=end;StepSeconds=step;Periods=periods;}
        public string ReportingMode=>"SWMM_REPORT_TIME_NOT_AVERAGED";
        public int FlowUnit{get;} public IReadOnlyList<string> Nodes{get;} public IReadOnlyList<string> Links{get;} public IReadOnlyList<string> Catchments{get;} public DateTime Start{get;} public DateTime End{get;} public int StepSeconds{get;} public int Periods{get;}
    }
}
