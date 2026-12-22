using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace PPAP.Results
{
    public enum ReportUnitSystem { Unknown, US, SI }
    public sealed class RptReport
    {
        public string Raw{get;}
        public IReadOnlyList<string> Errors{get;}
        public IReadOnlyList<string> Warnings{get;}
        public IReadOnlyDictionary<string,double> ContinuityPercent{get;}
        public bool HasUnambiguousContinuity{get;}
        public ReportUnitSystem UnitSystem{get;}
        public bool MatchesFlowUnit(int code)=>code>=0&&code<=5&&UnitSystem==(code<3?ReportUnitSystem.US:ReportUnitSystem.SI);
        private static bool TryFinite(string token,out double n)=>double.TryParse(token,NumberStyles.Float,CultureInfo.InvariantCulture,out n)&&!double.IsNaN(n)&&!double.IsInfinity(n);
        public bool HasBuildMarker{get;} public bool HasEndMarker{get;} public bool HasOptions{get;} public bool HasStartMarker{get;} public bool HasOrderedRunMarkers{get;}
        public DateTime? StartedLocal{get;} public DateTime? EndedLocal{get;}
        private static DateTime? ParseClock(string line,string prefix)
        {
            var value=Regex.Replace(line.Substring(prefix.Length).Trim(),@"\s+"," ");
            if(DateTime.TryParseExact(value,new[]{"ddd MMM d HH:mm:ss yyyy","ddd MMM dd HH:mm:ss yyyy"},CultureInfo.InvariantCulture,DateTimeStyles.None,out var time))return time;
            return null;
        }
        public RptReport(string text)
        {
            Raw=text??throw new ArgumentNullException(nameof(text));
            var lines=text.Split('\n').Select(x=>x.Trim()).ToArray();
            Errors=Array.AsReadOnly(lines.Where(x=>Regex.IsMatch(x,@"^ERROR\b",RegexOptions.IgnoreCase)).ToArray());
            Warnings=Array.AsReadOnly(lines.Where(x=>Regex.IsMatch(x,@"^WARNING\b",RegexOptions.IgnoreCase)).ToArray());
            const string build="EPA STORM WATER MANAGEMENT MODEL - VERSION 5.2 (Build 5.2.4)", start="Analysis begun on:", end="Analysis ended on:";
            var builds=Enumerable.Range(0,lines.Length).Where(i=>lines[i].Equals(build,StringComparison.OrdinalIgnoreCase)).ToArray();
            var options=Enumerable.Range(0,lines.Length).Where(i=>lines[i].Equals("Analysis Options",StringComparison.OrdinalIgnoreCase)).ToArray();
            var starts=Enumerable.Range(0,lines.Length).Where(i=>lines[i].StartsWith(start,StringComparison.OrdinalIgnoreCase)).ToArray();
            var ends=Enumerable.Range(0,lines.Length).Where(i=>lines[i].StartsWith(end,StringComparison.OrdinalIgnoreCase)).ToArray();
            HasBuildMarker=builds.Length==1;HasOptions=options.Length==1;
            StartedLocal=starts.Length==1?ParseClock(lines[starts[0]],start):null;EndedLocal=ends.Length==1?ParseClock(lines[ends[0]],end):null;
            HasStartMarker=StartedLocal.HasValue;HasEndMarker=EndedLocal.HasValue;
            HasOrderedRunMarkers=HasStartMarker&&HasEndMarker&&starts[0]<ends[0]&&EndedLocal!.Value>=StartedLocal!.Value&&HasBuildMarker&&HasOptions&&builds[0]<options[0]&&options[0]<starts[0];
            var values=new Dictionary<string,double>(StringComparer.Ordinal);string? section=null;var headers=new HashSet<string>();bool invalid=false,separator=false,finalRow=false;
            const string num=@"[-+]?\d+(?:\.\d+)?(?:[Ee][-+]?\d+)?";
            var routingRows=new HashSet<string>("Dry Weather Inflow|Wet Weather Inflow|Groundwater Inflow|RDII Inflow|External Inflow|External Outflow|Flooding Loss|Evaporation Loss|Exfiltration Loss|Initial Stored Volume|Final Stored Volume".Split('|'),StringComparer.OrdinalIgnoreCase);
            var runoffRequired=new HashSet<string>("Total Precipitation|Evaporation Loss|Infiltration Loss|Surface Runoff|Final Storage".Split('|'),StringComparer.OrdinalIgnoreCase);
            var runoffRows=new HashSet<string>(runoffRequired,StringComparer.OrdinalIgnoreCase);runoffRows.UnionWith("Initial LID Storage|Initial Snow Cover|Outfall Runon|LID Drainage|Snow Removed|Final Snow Cover".Split('|'));
            var seenRows=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            const string header=@"^(Runoff Quantity|Flow Routing) Continuity\s+(hectare-m\s+(?:mm|10\^6 ltr)|acre-feet\s+(?:inches|10\^6 gal))$";
            var unitSystem=ReportUnitSystem.Unknown;
            for(int i=0;i<lines.Length;i++)
            {
                var line=lines[i];var match=Regex.Match(line,header,RegexOptions.IgnoreCase);
                if(match.Success)
                {
                    if(section!=null)invalid=true;
                    section=match.Groups[1].Value.ToUpperInvariant();separator=false;finalRow=false;seenRows.Clear();
                    bool runoff=section=="RUNOFF QUANTITY";
                    var unit=match.Groups[2].Value.StartsWith("hectare-m",StringComparison.OrdinalIgnoreCase)?ReportUnitSystem.SI:ReportUnitSystem.US;
                    if(unitSystem!=ReportUnitSystem.Unknown&&unitSystem!=unit)invalid=true;
                    unitSystem=unit;
                    if(!headers.Add(section)||!HasOrderedRunMarkers||i<=options[0]||i>=starts[0]||i==0||!Regex.IsMatch(lines[i-1],runoff?@"^\*+\s+Volume\s+Depth$":@"^\*+\s+Volume\s+Volume$",RegexOptions.IgnoreCase)||!Regex.IsMatch(line,runoff?@"(?:mm|inches)$":@"10\^6 (?:ltr|gal)$",RegexOptions.IgnoreCase))invalid=true;
                    continue;
                }
                if(Regex.IsMatch(line,@"^(Runoff Quantity|Flow Routing|Groundwater|Runoff Quality|Quality Routing) Continuity\b",RegexOptions.IgnoreCase)){invalid=true;section=null;continue;}
                if(section==null){if(line.StartsWith("Continuity Error",StringComparison.OrdinalIgnoreCase))invalid=true;continue;}
                if(!separator){separator=Regex.IsMatch(line,@"^\*+\s+-+\s+-+$");if(!separator){invalid=true;section=null;}continue;}
                if(line.StartsWith("Continuity Error",StringComparison.OrdinalIgnoreCase))
                {
                    var val=Regex.Match(line,@"^Continuity Error \(%\)\s*\.+\s*("+num+@")\s*$",RegexOptions.IgnoreCase);
                    if(!finalRow||!(section=="FLOW ROUTING"?routingRows:runoffRequired).IsSubsetOf(seenRows)||!val.Success||!double.TryParse(val.Groups[1].Value,NumberStyles.Float,CultureInfo.InvariantCulture,out var n)||double.IsNaN(n)||double.IsInfinity(n)||values.ContainsKey(section))invalid=true;
                    else values.Add(section,n);
                    section=null;continue;
                }
                var row=Regex.Match(line,@"^([A-Za-z][A-Za-z ]*?)\s*\.+\s*("+num+@")\s+("+num+@")$");
                if(finalRow||!row.Success||!TryFinite(row.Groups[2].Value,out _)||!TryFinite(row.Groups[3].Value,out _)){invalid=true;section=null;continue;}
                var label=row.Groups[1].Value.Trim();
                if(!(section=="FLOW ROUTING"?routingRows:runoffRows).Contains(label)||!seenRows.Add(label)){invalid=true;section=null;continue;}
                finalRow=label.Equals(section=="FLOW ROUTING"?"Final Stored Volume":"Final Storage",StringComparison.OrdinalIgnoreCase);
            }
            HasUnambiguousContinuity=!invalid&&section==null;
            UnitSystem=HasUnambiguousContinuity?unitSystem:ReportUnitSystem.Unknown;
            ContinuityPercent=new System.Collections.ObjectModel.ReadOnlyDictionary<string,double>(values);
        }
        public bool HasRequiredEvidence(bool catchments)=>HasBuildMarker&&HasOptions&&HasStartMarker&&HasEndMarker&&HasOrderedRunMarkers&&HasUnambiguousContinuity&&Errors.Count==0&&ContinuityPercent.ContainsKey("FLOW ROUTING")&&(!catchments||ContinuityPercent.ContainsKey("RUNOFF QUANTITY"));
    }
    public enum ContinuityQuality { NotEvaluated, MissingEvidence, PolicyMissing, ExceedsLimit, WarningReviewRequired, WithinLimits }
    public sealed class ContinuityPolicy
    {
        public double RoutingLimitPercent{get;}
        public double? RunoffLimitPercent{get;}
        public string Evidence{get;}
        public ContinuityPolicy(double routingLimitPercent,double? runoffLimitPercent,string evidence)
        {
            bool valid(double v)=>!double.IsNaN(v)&&!double.IsInfinity(v)&&v>=0;
            if(!valid(routingLimitPercent)||(runoffLimitPercent.HasValue&&!valid(runoffLimitPercent.Value))||string.IsNullOrWhiteSpace(evidence))throw new ArgumentException("Finite nonnegative thresholds and policy evidence required.");
            RoutingLimitPercent=routingLimitPercent;RunoffLimitPercent=runoffLimitPercent;Evidence=evidence;
        }
        public ContinuityQuality Evaluate(RptReport report,bool catchments)
        {
            if(report==null||!report.HasRequiredEvidence(catchments))return ContinuityQuality.MissingEvidence;
            if(catchments&&!RunoffLimitPercent.HasValue)return ContinuityQuality.PolicyMissing;
            if(Math.Abs(report.ContinuityPercent["FLOW ROUTING"])>RoutingLimitPercent||(catchments&&Math.Abs(report.ContinuityPercent["RUNOFF QUANTITY"])>RunoffLimitPercent!.Value))return ContinuityQuality.ExceedsLimit;
            if(report.Warnings.Count>0||report.ContinuityPercent.Keys.Any(k=>k!="FLOW ROUTING"&&k!="RUNOFF QUANTITY")||(!catchments&&report.ContinuityPercent.ContainsKey("RUNOFF QUANTITY")))return ContinuityQuality.WarningReviewRequired;
            return ContinuityQuality.WithinLimits;
        }
    }
    public enum ComparisonState { BlockedReference, BlockedTolerance, InvalidData, ComparedFail, ComparedPass, BlockedProvenance, SeriesMatch, SeriesMismatch }

    public static class NumericComparison
    {
        public static ComparisonState Compare(IReadOnlyList<double>? actual,IReadOnlyList<double>? reference,double? atol,double? rtol)
        {
            if(reference==null)return ComparisonState.BlockedReference;
            if(!atol.HasValue||!rtol.HasValue)return ComparisonState.BlockedTolerance;
            bool finite(double x)=>!double.IsNaN(x)&&!double.IsInfinity(x);
            if(actual==null||actual.Count!=reference.Count||actual.Count==0||!finite(atol.Value)||!finite(rtol.Value)||atol<0||rtol<0)return ComparisonState.InvalidData;
            bool failed=false;for(int i=0;i<actual.Count;i++){var a=actual[i];var b=reference[i];var limit=atol.Value+rtol.Value*Math.Abs(b);var delta=Math.Abs(a-b);if(!finite(a)||!finite(b)||!finite(limit)||!finite(delta))return ComparisonState.InvalidData;if(delta>limit)failed=true;}return failed?ComparisonState.ComparedFail:ComparisonState.ComparedPass;
        }
    }
}
