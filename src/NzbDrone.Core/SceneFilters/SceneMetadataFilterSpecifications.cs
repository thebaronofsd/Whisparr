using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.SceneFilters
{
    // Permanent gate: rejects only DEFINITIVE failures (denied genre/performer,
    // composition mismatch, attribute/exclusion violations). Unknown-data
    // conditions are deliberately NOT rejected here — they are deferred to the
    // Temporary spec. This is one half of the two-spec split that makes a real
    // Permanent/Temporary distinction possible: DownloadDecisionMaker stamps the
    // CLASS-level spec.Type onto every rejection a spec produces, so a single
    // spec cannot emit both types. By splitting, definitive fails land as
    // Permanent and unknown-data fails land as Temporary (retryable).
    //
    // Interface vintage (verified against the Whisparr-Eros clone): the fork uses
    // the OLD-style IsSatisfiedBy(RemoteMovie, SearchCriteriaBase) — NOT the newer
    // Radarr ReleaseDecisionInformation overload. Specs are DI-resolved via
    // IEnumerable<IDownloadDecisionEngineSpecification> (assembly scan); no
    // explicit registration is required.
    public class SceneMetadataFilterPermanentSpecification : IDownloadDecisionEngineSpecification
    {
        private readonly SceneFilterEvaluator _evaluator;

        public SceneMetadataFilterPermanentSpecification(SceneFilterEvaluator evaluator)
        {
            _evaluator = evaluator;
        }

        public SpecificationPriority Priority => SpecificationPriority.Default;

        public RejectionType Type => RejectionType.Permanent;

        public DownloadSpecDecision IsSatisfiedBy(RemoteMovie subject, SearchCriteriaBase searchCriteria)
        {
            var outcome = _evaluator.Evaluate(subject, searchCriteria);

            if (outcome.DefinitiveReason != null)
            {
                return DownloadSpecDecision.Reject(
                    DownloadRejectionReason.SceneMetadataFiltered,
                    outcome.DefinitiveReason);
            }

            // No definitive failure: accept (and let the Temporary spec handle any
            // unknown-data condition). Never reject unknown data as Permanent.
            return DownloadSpecDecision.Accept();
        }
    }

    // Temporary gate: rejects UNKNOWN-DATA conditions (missing metadata, unlinked
    // credits, unset attributes) ONLY when their governing policy says reject.
    // Definitive failures are never rejected here (the Permanent spec owns them),
    // so unknown data can never shadow a definitive fail — the Permanent spec runs
    // the same evaluator and would already have rejected. Policy "Accept" means
    // this gate abstains (returns Accept), NOT that the scene is accepted overall;
    // every other gate still ran inside the evaluator before this point.
    public class SceneMetadataFilterTemporarySpecification : IDownloadDecisionEngineSpecification
    {
        private readonly SceneFilterEvaluator _evaluator;

        public SceneMetadataFilterTemporarySpecification(SceneFilterEvaluator evaluator)
        {
            _evaluator = evaluator;
        }

        public SpecificationPriority Priority => SpecificationPriority.Default;

        public RejectionType Type => RejectionType.Temporary;

        public DownloadSpecDecision IsSatisfiedBy(RemoteMovie subject, SearchCriteriaBase searchCriteria)
        {
            var outcome = _evaluator.Evaluate(subject, searchCriteria);

            // A definitive failure is the Permanent spec's job — never re-reject here.
            if (outcome.DefinitiveReason != null)
            {
                return DownloadSpecDecision.Accept();
            }

            if (outcome.UnknownReason != null && outcome.UnknownRejects)
            {
                return DownloadSpecDecision.Reject(
                    DownloadRejectionReason.SceneMetadataFiltered,
                    outcome.UnknownReason);
            }

            // No unknown condition, or its policy is Accept: abstain.
            return DownloadSpecDecision.Accept();
        }
    }
}
