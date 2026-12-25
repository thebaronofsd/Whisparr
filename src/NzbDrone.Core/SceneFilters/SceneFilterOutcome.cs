namespace NzbDrone.Core.SceneFilters
{
    // Neutral result of one scene-filter evaluation. The evaluator never decides
    // Permanent vs Temporary — that interpretation belongs to the two thin specs
    // (each fixes its own RejectionType, which DownloadDecisionMaker stamps onto
    // every rejection it produces). This split is what makes a real
    // Permanent/Temporary distinction possible at all.
    public class SceneFilterOutcome
    {
        public bool IsAccepted { get; private set; }

        // Definitive failure (denied genre/performer, composition mismatch, etc.).
        // Always classified Permanent by the Permanent spec.
        public string DefinitiveReason { get; private set; }

        // Unknown-data condition (missing metadata, unlinked credits, unset
        // attribute). Classified Temporary by the Temporary spec when its policy
        // is Reject; otherwise the gate abstains and evaluation continues.
        public string UnknownReason { get; private set; }

        // Whether the governing unknown-data policy rejects (vs accepts/abstains).
        // The evaluator resolves the specific policy enum to this bool, so the
        // Temporary spec need not know which of the three policies applied.
        public bool UnknownRejects { get; private set; }

        public static SceneFilterOutcome Accepted(string detail) =>
            new () { IsAccepted = true };

        public static SceneFilterOutcome Definitive(string reason) =>
            new () { DefinitiveReason = reason };

        public static SceneFilterOutcome Unknown(string reason, bool rejects) =>
            new () { UnknownReason = reason, UnknownRejects = rejects };
    }
}
