using System.Collections.Generic;
using System.Linq;

namespace ppiep.Core;


public static class NetinpGraphBuilder
{
        public static (string From, string To) ResolveEndpoints(
        IReadOnlyList<(double X, double Y, string Raw)> nodePts,
        double x0, double y0, double xN, double yN)
    {
        string from = nodePts.FirstOrDefault(p => p.X == x0 && p.Y == y0).Raw ?? "";
        string to = nodePts.FirstOrDefault(p => p.X == xN && p.Y == yN).Raw ?? "";
        return (from, to);
    }
}
