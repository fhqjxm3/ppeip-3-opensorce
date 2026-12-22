using System.Globalization;

namespace ppiep.Core;

public static class ApplyReceipt
{
        public static string Format(string featureKey, string command, string layer,
        int added, int removed, string readback, bool readbackOk)
    {
        return "[APPLY RECEIPT] " + featureKey + " " + command + "\n" +
               "entities_added=" + added.ToString(CultureInfo.InvariantCulture) + "\n" +
               "entities_removed=" + removed.ToString(CultureInfo.InvariantCulture) + "\n" +
               "layer=" + (layer ?? "UNKNOWN") + "\n" +
               "readback_ok=" + (readbackOk ? "TRUE" : "FALSE") + "\n" +
               "readback=" + (string.IsNullOrEmpty(readback) ? "NONE" : readback) + "\n" +
               "model_solve_run=FALSE\n" +
               "write_scope=PLANNED_ENTITIES_ONLY\n" +
               "commit_state=" + (readbackOk ? "APPLIED_VERIFIED" : "APPLIED_UNVERIFIED");
    }

        public static string Rollback(string featureKey, string command, int removed)
    {
        return "[APPLY RECEIPT] " + featureKey + " " + command + "\n" +
               "entities_removed=" + removed.ToString(CultureInfo.InvariantCulture) + "\n" +
               "readback_ok=FALSE\n" +
               "commit_state=ROLLED_BACK\n" +
               "model_solve_run=FALSE";
    }

        public static string Refused(string featureKey, string command, string reason)
    {
        return "[APPLY RECEIPT] " + featureKey + " " + command + "\n" +
               "commit_state=REFUSED\n" +
               "reason=" + (reason ?? "UNKNOWN") + "\n" +
               "write_scope=NONE\n" +
               "model_solve_run=FALSE";
    }
}