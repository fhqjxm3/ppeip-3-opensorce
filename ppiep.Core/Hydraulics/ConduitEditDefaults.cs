using System.Globalization;

namespace ppiep.Core;

public sealed record ConduitEditDefaults(
    string PublishId, string StartNode, string EndNode, string Length, string Roughness,
    string Width, string Height, string InletOffset, string OutletOffset,
    string StartInvert, string EndInvert, string Datum, string Tolerance)
{
    public static ConduitEditDefaults For(ConduitInpReview model)
    {
        var c = model.Conduit;
        return new ConduitEditDefaults(
            model.CurrentPublishedLinkId,
            c.Link.FromNode,
            c.Link.ToNode,
            Num(c.Length),
            Num(c.Roughness),
            Num(model.Width),
            c.Shape == "CIRCULAR" ? "" : Num(model.Height),
            Num(c.InletOffset),
            Num(c.OutletOffset),
            Num(model.InitialEndInvert),
            Num(model.FinalEndInvert),
            model.SavedDatum.Length > 0 ? model.SavedDatum : "KVD2002",
            "0.005");
    }

    private static string Num(double? value) =>
        value.HasValue ? value.Value.ToString("G9", CultureInfo.InvariantCulture) : "";
}
