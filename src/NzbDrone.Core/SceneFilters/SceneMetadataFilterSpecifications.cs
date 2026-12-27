using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.SceneFilters
{
    // Permanent gate: rejects only DEFINITIVE failures (denied genre/performer,
    // composition mismatch, attribute/exclusion violations). This spec OWNS
    // definitive rejection. Unknown-data HOLDs are deliberately NOT rejected
    // here — they are owned by the Temporary spec (see below). This is one
    // half of the two-spec split that makes a real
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

            // No definitive failure: accept here. An unknown HOLD is NOT
            // silently accepted overall — the Temporary spec owns and rejects
            // it; this spec must not double-reject it as Permanent.
            return DownloadSpecDecision.Accept();
        }
    }

    // Temporary gate: OWNS unknown-data HOLD rejection. This includes
    // abstaining unknowns whose governing policy is Accept — per Ron's B4
    // ruling, any unknown blocks accept, even under an Accept policy, so the
    // policy governs the evaluator's internal branch only, not this decision.
    // Definitive failures are never rejected here (the Permanent spec owns
    // them), so unknown data can never shadow a definitive fail — the
    // Permanent spec runs the same evaluator and would already have rejected.
    // Exactly one spec rejects a given outcome: Permanent for definitive,
    // Temporary for unknown HOLDs. Neither may both-reject nor both-accept.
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

            // Ron's B4 ruling: reject whenever an unresolved unknown exists,
            // regardless of UnknownRejects. An abstaining unknown (policy
            // Accept, UnknownRejects=false) is still a HOLD and must block.
            // The Permanent spec already handled definitive failures above.
            if (outcome.UnknownReason != null)
            {
                return DownloadSpecDecision.Reject(
                    DownloadRejectionReason.SceneMetadataFiltered,
                    outcome.UnknownReason);
            }

            // No unknown condition: accept.
            return DownloadSpecDecision.Accept();
        }
    }
}
