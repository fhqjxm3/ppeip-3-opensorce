namespace ppiep.Core;


public static class NetinpMakerDefaults
{
        public const string HydraulicLength = "0";

        public const string Roughness = "100";

        public static double ResolveHydraulicLength(double input, double geometric)
        => input > 0 ? input : geometric;
}
