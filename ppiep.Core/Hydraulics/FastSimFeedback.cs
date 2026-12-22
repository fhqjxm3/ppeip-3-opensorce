namespace ppiep.Core;


public static class FastSimFeedback
{
    public enum Outcome { Complete, PartialWithResults, Refused }

        public static Outcome Classify(FastSimResult res)
    {
        if (res.Errors.Count == 0) return Outcome.Complete;
        bool hasResults = res.Stats != null || res.QFullNormal != null || res.Scenario.Count > 0;
        return hasResults ? Outcome.PartialWithResults : Outcome.Refused;
    }
}
