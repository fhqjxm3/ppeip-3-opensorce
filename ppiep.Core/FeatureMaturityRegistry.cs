using System;
using System.Collections.Generic;

namespace ppiep.Core;

public enum FeatureMaturity
{
    DirectCad,
    ExportDiag,
    ReviewPlan
}

public static class FeatureMaturityRegistry
{
    private static readonly HashSet<string> DirectCadKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "arctoline", "areasum", "attmatch", "attribute2text", "atttextoutput",
        "blockdedup", "blocklayermerge", "blockleader", "blocknestededit", "blockredefine", "blockrename",
        "blocktable", "borderinsert", "bordernumber", "breakpoint", "calculator",
        "centermark", "circlediv", "conduitnumber", "contour", "copypaste", "crossobstacle", "curvereverse",
        "diminput", "drawingcleanup", "earthworktable", "entity2block", "epanet22", "excel2table", "excel2text",
        "excel2att",
        "fel", "gpsimage", "groundel", "labeloff", "layercmd",
        "leader", "leaderselect", "leaderxy", "longobstacle",
        "maplayers", "multijoin", "multiplot", "multiprofile", "netinpdrawing", "objectlayerchange",
        "outline", "pipecrosssection", "pipeplan", "pipesection", "poly2d", "poly3d",
        "polybuffer", "polyconvert", "polycross", "polyline3ddraw", "polyoutline", "quicktext",
        "rebar", "rebar_mat", "rotateobj", "routeoff", "selectdim", "singleprofile", "slopeanalysis",
        "stationcreate", "surfacebuild", "surfaceelev", "swmm52", "tableupdate", "text2attribute", "textcopy", "textfinder",
        "textframe", "textnumbering", "textoffset", "textstylereplace", "tracepoly", "txtnumvariation",
        "vportcoord", "xdata", "xdata2layer",
    };

    private static readonly HashSet<string> ExportDiagKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "addresstolocation", "block2excel", "bundle", "cadastreexport", "cadtable2excel", "clipcopy", "conduitedit", "coordtrans", "crossconfig", "crossfile",
        "crosspreview", "devtemplate", "diag", "drainageexport", "dwg2kml", "dwg2pptx",
        "epanet20", "epanet2kml", "epanet2kmlexcel", "excel2googleearth", "find2excel",
        "googleearth", "inp2excel", "layerfilter", "layerfilterobs", "layerfilterpave", "netbrowser", "netinpmaker", "nextpipe",
        "numbercapture", "numbercapturetext", "numberfind", "numberplot", "odtableexport", "pointexport",
        "profilefile", "profilepalette", "quickprofile", "screenshot", "shpexport", "stationcell",
        "stationexplorer", "stationfile", "surface2tin", "table2csv", "table2excel", "textexport",
        "vertex2excel", "vwsectionform", "wblockentity", "wblockout", "weblocation", "webroadview",
        "worldfile", "xyzoom",
    };

    public static int DirectCadCount => DirectCadKeys.Count;
    public static int ExportDiagCount => ExportDiagKeys.Count;
    public static int ProductionCount => DirectCadKeys.Count + ExportDiagKeys.Count;
    public static int ReviewPlanCount => FeatureCatalog.Ordered.Count - ProductionCount;

    public static FeatureMaturity Get(string? key)
    {
        if (string.IsNullOrEmpty(key)) return FeatureMaturity.ReviewPlan;
        if (DirectCadKeys.Contains(key!)) return FeatureMaturity.DirectCad;
        if (ExportDiagKeys.Contains(key!)) return FeatureMaturity.ExportDiag;
        return FeatureMaturity.ReviewPlan;
    }

    public static bool IsProduction(string? key) => Get(key) != FeatureMaturity.ReviewPlan;

    public static string BadgeText(FeatureMaturity maturity)
    {
        switch (maturity)
        {
            case FeatureMaturity.DirectCad: return "실작도";
            case FeatureMaturity.ExportDiag: return "산출·진단";
            default: return "검토전용";
        }
    }

    public static string BadgeText(string? key) => BadgeText(Get(key));
}
