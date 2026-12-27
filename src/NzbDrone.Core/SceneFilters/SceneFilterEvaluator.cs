#pragma warning disable SA1107, SA1501, SA1502, SA1503, SA1513, SA1515, SA1520, SA1136, SA1127, SA1117, SA1119, IDE0007
using System;
using System.Collections.Generic;
using System.Linq;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Movies.Credits;
using NzbDrone.Core.Movies.Performers;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.SceneFilters
{
    // Shared evaluation engine for the scene-metadata filter. BOTH the Permanent and
    // Temporary decision specs delegate to this evaluator; it returns a neutral
    // SceneFilterOutcome that each spec interprets according to its RejectionType.
    //
    // Design:
    // - Policy "Accept" is NON-TERMINAL: an unknown-data condition routes to its
    // policy, and Accept means "this gate abstains, keep evaluating" — it never
    // short-circuits to an overall accept that would skip later gates (crit #2).
    // - Amend-4 order: unevaluable veto -> terminal HOLD; any unknown
    // (rejecting or abstaining) holds BEFORE accept; then accept;
    // then E(a) allow-carrying definitive reject; deny-only all-abstain -> HOLD.
    // - IsLinked(c) => Resolve(c) != null: a credit resolved by exact clean-name
    // (the primary TPDB path, G3) counts as linked, not unlinked (crit #3).
    // - Allow/deny matching uses RESOLVED entities / verified foreign ids only;
    // unresolved credits are routed to the unlinked-credit policy, never matched
    // on raw PersonName (crit #5).
    // - BreastType is non-nullable {Natural=0,Fake,NA}; unknown is BreastTypeEnum.NA,
    // NOT null (the skeleton's `== null` was dead code). Residual: if upstream
    // mapping leaves BreastType at its Natural default, unknown is indistinguishable
    // from Natural — flagged in REVIEW-NOTES.
    public class SceneFilterEvaluator
    {
        private readonly ICreditService _creditService;
        private readonly IPerformerRepository _performerRepository;
        private readonly ISceneFilterSettingsService _settingsService;

        private readonly ISceneFilterRuleService _ruleService;

        public SceneFilterEvaluator(
            ICreditService creditService,
            IPerformerRepository performerRepository,
            ISceneFilterSettingsService settingsService,
            ISceneFilterRuleService ruleService = null)
        {
            _creditService = creditService;
            _performerRepository = performerRepository;
            _settingsService = settingsService;
            _ruleService = ruleService;
        }

        // F1 merge algebra (packet §B/F1 steps 0-5, dgx amend-4):
        //  A global veto (positive, evaluable) TERMINAL -> definitive reject.
        //  veto-UNEVALUABLE -> terminal HOLD (before B) [amend-4].
        //  C rejecting unknown (any rule, or veto unevaluable) -> hold.
        //     (accept + rule-unknown => hold: unknown precedence [amend-4].)
        //  B any rule accepts -> accept.
        //  D deny-match (deny-only or allow-carrying) -> definitive reject.
        //  E(a) allow-carrying set, no accept/unknown/reject -> definitive reject.
        //  E(b) deny-only set, all abstain -> HOLD (unknown, rejects).
        // Scrub deletes only on A/D/E(a) (Definitive outcomes).
        public SceneFilterOutcome Evaluate(RemoteMovie subject, SearchCriteriaBase searchCriteria)
        {
            var settings = _settingsService.GetSettings();
            var rules = _ruleService != null
                ? _ruleService.GetEffective(settings)
                : SceneFilterRule.EffectiveRules(settings, null);
            if (!settings.Enabled)
            {
                return SceneFilterOutcome.Accepted("filter inert");
            }

            var anyConfigured = (settings.DeniedSceneTypes?.Count ?? 0) > 0 || (settings.KillList?.Count ?? 0) > 0 ||
                rules.Any(r => r.HasAllowPredicates || (r.DeniedSceneTypes?.Count ?? 0) > 0 || (r.DeniedPerformers?.Count ?? 0) > 0);
            if (!anyConfigured)
            {
                return SceneFilterOutcome.Accepted("filter inert");
            }

            var metadata = subject.Movie?.MovieMetadata.Value;
            if (metadata == null)
            {
                // Veto unevaluable (no genres, no credits): terminal hold.
                // Declared delta 1: deny-only metadata-absent no longer accepts.
                return SceneFilterOutcome.Unknown("scene metadata not yet enriched", true);
            }

            var genreTokens = (metadata.Genres ?? new List<string>())
                .Select(g => g.Trim().ToLowerInvariant()).Where(g => g.Length > 0).ToHashSet();

            // Global veto A (genre arm — evaluable from metadata alone).
            var deniedGenre = genreTokens.FirstOrDefault(g =>
                settings.DeniedSceneTypes.Select(NormalizeGenre).Any(d => GenreMatches(g, d)));
            if (deniedGenre != null)
            {
                return SceneFilterOutcome.Definitive($"denied scene type: {deniedGenre}");
            }

            // B3/C1: genre-arm veto unevaluable (no genres populated) -> terminal
            // HOLD regardless of policy; a rule accept must not bypass it.
            if ((settings.DeniedSceneTypes?.Count ?? 0) > 0 && genreTokens.Count == 0)
            {
                return SceneFilterOutcome.Unknown("global veto unevaluable - genres not populated", true);
            }

            // Resolve credits once (same carriers as legacy evaluator).
            var credits = metadata.Id == 0 && metadata.Credits != null && metadata.Credits.Count > 0
                ? metadata.Credits
                : _creditService.GetAllCreditsForMovieMetadata(metadata.Id) ?? new List<Credit>();
            var linkedIds = credits.Select(c => c.PerformerForeignId)
                .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
            var performersByForeignId = _performerRepository.FindByForeignIds(linkedIds)
                .ToLookup(p => p.ForeignId, StringComparer.Ordinal);
            var performersByName = new Dictionary<string, Performer>(StringComparer.Ordinal);
            foreach (var credit in credits)
            {
                if (HasForeignId(credit) || string.IsNullOrWhiteSpace(credit.Performer?.Name)) continue;
                var key = NormalizeName(credit.Performer?.Name);
                if (key.Length == 0 || performersByName.ContainsKey(key)) continue;
                var found = _performerRepository.FindByCleanNameExact(key);
                if (found != null) performersByName[key] = found;
            }

            Performer Resolve(Credit c)
            {
                if (HasForeignId(c) && performersByForeignId[c.PerformerForeignId].FirstOrDefault() is { } byId) return byId;
                if (!string.IsNullOrWhiteSpace(c.Performer?.Name) &&
                    performersByName.TryGetValue(NormalizeName(c.Performer?.Name), out var byName)) return byName;
                return null;
            }

            bool IsLinked(Credit c) => Resolve(c) != null;
            bool AnyUnlinked() => credits.Any(c => !IsLinked(c));

            // Global veto A (kill-list arm). Positive match -> terminal.
            if (settings.KillList?.Count > 0)
            {
                foreach (var credit in credits)
                {
                    if (MatchesList(Resolve(credit), credit.PerformerForeignId, settings.DeniedPerformers))
                    {
                        return SceneFilterOutcome.Definitive(
                            $"denied performer in scene: {DisplayName(Resolve(credit), credit)}");
                    }
                }
            }

            // Veto unevaluable: kill list active but credits absent/unlinked.
            if ((settings.KillList?.Count ?? 0) > 0 && (credits.Count == 0 || AnyUnlinked()))
            {
                return SceneFilterOutcome.Unknown("global veto unevaluable - credits not linked", true);
            }

            var anyAccept = false; var anyRejectingUnknown = false; string unknownReason = null;
            var anyAbstainingUnknown = false; string abstainingUnknownReason = null;
            var anyDefinitive = false; string definitiveReason = null;
            bool anyAllowCarrying = rules.Any(r => !r.IsDenyOnly);

            foreach (var rule in rules)
            {
                var (kind, reason, rejects) = EvaluateRule(rule, genreTokens, credits, Resolve, AnyUnlinked, settings);
                if (kind == RuleVerdict.Accept) anyAccept = true;
                else if (kind == RuleVerdict.Unknown && rejects && !anyRejectingUnknown)
                { anyRejectingUnknown = true; unknownReason = reason; }
                else if (kind == RuleVerdict.Unknown && !rejects && !anyAbstainingUnknown)
                { anyAbstainingUnknown = true; abstainingUnknownReason = reason; }
                else if (kind == RuleVerdict.DefinitiveReject && !anyDefinitive)
                { anyDefinitive = true; definitiveReason = reason; }
            }

            // Amend-4 / Ron B4 ruling: ANY unknown (rejecting or abstaining)
            // holds BEFORE accept — amend-4 "never silently accept on
            // incomplete data" controls over the literal B->C branch order.
            // An abstaining unknown still beats definitive-reject. C2 strict
            // E(b): veto-only / deny-only with no match -> HOLD, never
            // auto-accept.
            if (anyRejectingUnknown) return SceneFilterOutcome.Unknown(unknownReason, true);
            if (anyAbstainingUnknown) return SceneFilterOutcome.Unknown(abstainingUnknownReason, false);
            if (anyAccept) return SceneFilterOutcome.Accepted("a rule accepted");
            if (anyDefinitive) return SceneFilterOutcome.Definitive(definitiveReason);
            if (anyAllowCarrying) return SceneFilterOutcome.Definitive("no rule accepted");
            return SceneFilterOutcome.Unknown("no rule accepted (deny-only set)", true); // E(b) hold
        }

        private enum RuleVerdict
        {
            Accept,
            Abstain,
            DefinitiveReject,
            Unknown
        }

        private (RuleVerdict, string, bool) EvaluateRule(SceneFilterRule rule, HashSet<string> genreTokens,
            List<Credit> credits, Func<Credit, Performer> resolve, Func<bool> anyUnlinked, SceneFilterSettings global)
        {
            // Deny list first (both deny-only and allow-carrying rules).
            var deniedGenre = genreTokens.FirstOrDefault(g =>
                (rule.DeniedSceneTypes ?? new List<string>()).Select(NormalizeGenre).Any(d => GenreMatches(g, d)));
            if (deniedGenre != null) return (RuleVerdict.DefinitiveReject, $"denied scene type (rule {rule.Name}): {deniedGenre}", false);
            foreach (var credit in credits)
            {
                if (MatchesList(resolve(credit), credit.PerformerForeignId, rule.DeniedPerformers))
                    return (RuleVerdict.DefinitiveReject, $"denied performer in scene (rule {rule.Name}): {DisplayName(resolve(credit), credit)}", false);
            }

            if (rule.IsDenyOnly) return (RuleVerdict.Abstain, null, false);

            var unsetRejects = rule.UnsetAttributePolicy != null
                ? rule.UnsetAttributePolicyValue != UnsetAttributePolicy.Accept
                : global.UnsetAttribute != UnsetAttributePolicy.Accept;
            var unlinkedRejects = rule.UnlinkedCreditsPolicy != null
                ? rule.UnlinkedCreditsPolicyValue != UnlinkedCreditsPolicy.Accept
                : global.UnlinkedCredits != UnlinkedCreditsPolicy.Accept;
            var sceneRejects = rule.SceneTypeUnknownPolicy != null
                ? rule.SceneTypeUnknownPolicyValue != SceneTypeUnknownPolicy.Accept
                : global.SceneTypeUnknown != SceneTypeUnknownPolicy.Accept;

            if ((rule.AllowedSceneTypes?.Count ?? 0) > 0)
            {
                if (genreTokens.Count == 0) return (RuleVerdict.Unknown, "scene genres not yet populated", sceneRejects);
                if (!genreTokens.Any(g => rule.AllowedSceneTypes.Select(NormalizeGenre).Any(a => GenreMatches(g, a))))
                    return (RuleVerdict.Abstain, null, false);
            }

            if (credits.Count == 0 && ((rule.AllowedPerformers?.Count ?? 0) > 0 || !IsInertRule(rule.RequiredComposition) ||
                rule.RequiredBreastTypeValue != BreastTypeRequirement.Any || rule.MinimumCupRank.HasValue ||
                (rule.AllowedGenderValues?.Count ?? 0) > 0 || (rule.ExcludedGenderValues?.Count ?? 0) > 0 ||
                (rule.ExcludedEthnicityValues?.Count ?? 0) > 0))
            {
                return (RuleVerdict.Unknown, "no credits - scene cannot be verified", unsetRejects);
            }

            if ((rule.AllowedPerformers?.Count ?? 0) > 0)
            {
                if (!credits.Any(c => MatchesList(resolve(c), c.PerformerForeignId, rule.AllowedPerformers)))
                {
                    if (anyUnlinked()) return (RuleVerdict.Unknown, "credits not linked - cannot verify allow-list", unlinkedRejects);
                    return (RuleVerdict.Abstain, null, false);
                }
            }

            if (!IsInertRule(rule.RequiredComposition))
            {
                if (anyUnlinked()) return (RuleVerdict.Unknown, "credits not linked - composition unverifiable", unlinkedRejects);
                var (female, male) = CountByGender(credits, resolve);
                if (!CompositionSatisfies(female, male, rule.RequiredComposition))
                    return (RuleVerdict.Abstain, null, false);
            }

            // Gender allow + exclusions (known genders only; Unknown -> policy).
            var resolved = credits.Select(resolve).Where(p => p != null).ToList();
            if (resolved.Any(p => p.Gender == Gender.Unknown) &&
                ((rule.AllowedGenderValues?.Count ?? 0) > 0 || (rule.ExcludedGenderValues?.Count ?? 0) > 0))
            {
                return (RuleVerdict.Unknown, "performer gender unknown", unsetRejects);
            }

            if ((rule.AllowedGenderValues?.Count ?? 0) > 0 &&
                resolved.Any(p => p.Gender != Gender.Unknown && !rule.AllowedGenderValues.Contains(p.Gender)))
            {
                return (RuleVerdict.Abstain, null, false);
            }

            if ((rule.ExcludedGenderValues?.Count ?? 0) > 0 &&
                resolved.Any(p => rule.ExcludedGenderValues.Contains(p.Gender)))
            {
                return (RuleVerdict.DefinitiveReject, $"excluded gender in scene (rule {rule.Name})", false);
            }

            // Ethnicity exclusions, F2 overrides beat exclusion only.
            if ((rule.ExcludedEthnicityValues?.Count ?? 0) > 0)
            {
                string unknownEth = null;
                foreach (var p in resolved)
                {
                    if (p.Ethnicity.HasValue && rule.ExcludedEthnicityValues.Contains(p.Ethnicity.Value) &&
                        !MatchesList(p, p.ForeignId, rule.EthnicityOverrides ?? new List<string>()))
                    {
                        return (RuleVerdict.DefinitiveReject, $"excluded ethnicity in scene (rule {rule.Name}): {p.Name}", false);
                    }

                    if (!p.Ethnicity.HasValue) unknownEth ??= $"ethnicity unknown, cannot verify exclusion: {p.Name}";
                }

                if (anyUnlinked() && unlinkedRejects) return (RuleVerdict.Unknown, "credits not linked - cannot verify ethnicity exclusion", unlinkedRejects);
                if (unknownEth != null) return (RuleVerdict.Unknown, unknownEth, unsetRejects);
                if (anyUnlinked()) return (RuleVerdict.Unknown, "credits not linked - cannot verify ethnicity exclusion", unlinkedRejects);
            }

            // Breast/cup not stored by eros -> unknown for female credits.
            if ((rule.RequiredBreastTypeValue != BreastTypeRequirement.Any || rule.MinimumCupRank.HasValue) &&
                resolved.Any(p => IsFemale(p.Gender)))
            {
                return (RuleVerdict.Unknown, "breast type/cup unknown (not stored by eros)", unsetRejects);
            }

            if (credits.Any(c => resolve(c) == null) &&
                (rule.RequiredBreastTypeValue != BreastTypeRequirement.Any || rule.MinimumCupRank.HasValue ||
                 (rule.ExcludedGenderValues?.Count ?? 0) > 0 || (rule.ExcludedEthnicityValues?.Count ?? 0) > 0))
            {
                return (RuleVerdict.Unknown, "credits not linked - cannot verify attributes", unlinkedRejects);
            }

            return (RuleVerdict.Accept, null, false);
        }

        // ---- helpers --------------------------------------------------------

        private static bool HasForeignId(Credit c) =>
            !string.IsNullOrWhiteSpace(c.PerformerForeignId);

        // Public: the scrubber's inert-config guard must use the SAME
        // "is anything configured" test as the evaluator , so a
        // divergent definition can never re-emerge.
        public static bool HasAnyCriterion(SceneFilterSettings s) => HasAnyCriterion(s, null);

        // Rules-aware: a rules-only config (no legacy columns) is active.
        // Must agree with the evaluator's anyConfigured definition.
        public static bool HasAnyCriterion(SceneFilterSettings s, System.Collections.Generic.IEnumerable<SceneFilterRule> rules)
        {
            if (s == null) return false;
            if ((s.AllowedSceneTypes?.Count ?? 0) > 0 || (s.DeniedSceneTypes?.Count ?? 0) > 0 ||
                (s.AllowedPerformers?.Count ?? 0) > 0 || (s.KillList?.Count ?? 0) > 0 ||
                s.RequiredBreastTypeValue != BreastTypeRequirement.Any ||
                s.MinimumCupRank.HasValue ||
                (s.ExcludedGenders?.Count ?? 0) > 0 || (s.ExcludedEthnicities?.Count ?? 0) > 0 ||
                !IsInertRule(s.RequiredComposition))
            {
                return true;
            }

            return rules != null && rules.Any(r => r.HasAllowPredicates ||
                (r.DeniedSceneTypes?.Count ?? 0) > 0 || (r.DeniedPerformers?.Count ?? 0) > 0);
        }

        public static bool IsInertRule(CompositionRule r) =>
            r == null ||
            (!r.MinFemale.HasValue && !r.MaxFemale.HasValue &&
             !r.MinMale.HasValue && !r.MaxMale.HasValue);

        private static bool IsFemale(Gender g) => g == Gender.Female || g == Gender.TransFemale;

        private static (int Female, int Male) CountByGender(
            List<Credit> credits, Func<Credit, Performer> resolve)
        {
            var female = 0;
            var male = 0;
            foreach (var c in credits)
            {
                var p = resolve(c);
                if (p == null)
                {
                    continue; // caller already routed unlinked to policy
                }

                if (IsFemale(p.Gender))
                {
                    female++;
                }
                else if (p.Gender == Gender.Male || p.Gender == Gender.TransMale)
                {
                    male++;
                }

                // Intersex/NonBinary: uncounted (spec 6b).
            }

            return (female, male);
        }

        private static bool CompositionSatisfies(int female, int male, CompositionRule rule) =>
            (!rule.MinFemale.HasValue || female >= rule.MinFemale.Value) &&
            (!rule.MaxFemale.HasValue || female <= rule.MaxFemale.Value) &&
            (!rule.MinMale.HasValue || male >= rule.MinMale.Value) &&
            (!rule.MaxMale.HasValue || male <= rule.MaxMale.Value);

        // Cup rank generated programmatically: 1-letter A=1..Z=26; 2-letter AA=27,
        // AB=28, ... (the skeleton's hand table had JJ=10 and missed II and all
        // above-JJ cups).
        public static int? ParseCupRank(string cupSize)
        {
            if (string.IsNullOrWhiteSpace(cupSize))
            {
                return null;
            }

            var letters = new string(cupSize.Trim().ToUpperInvariant()
                .Where(char.IsLetter).ToArray());

            if (letters.Length == 0)
            {
                return null;
            }

            if (letters.Length == 1)
            {
                return letters[0] - 'A' + 1;
            }

            // Two-letter: AA=27 .. ZZ=702. rank = 27 + (first-'A')*26 + (second-'A').
            if (letters.Length == 2)
            {
                return 27 + ((letters[0] - 'A') * 26) + (letters[1] - 'A');
            }

            return null;
        }

        private static string NormalizeGenre(string g) => g.Trim().ToLowerInvariant();

        // Prefix-aware genre match: "threesome (lesbian)" matches "threesome",
        // and exact "threesome" matches "threesome". TPDB uses qualified subtypes
        // like "Threesome (BBG)" that exact-match would miss.
        public static bool GenreMatches(string normalizedGenre, string normalizedTarget)
        {
            if (string.IsNullOrEmpty(normalizedTarget))
            {
                return false;
            }

            return normalizedGenre == normalizedTarget ||
                   normalizedGenre.StartsWith(normalizedTarget + " ", StringComparison.Ordinal) ||
                   normalizedGenre.StartsWith(normalizedTarget + "(", StringComparison.Ordinal);
        }

        // Name normalization delegates to the fork's canonical CleanMovieTitle
        // (the same primitive that computes Performer.CleanName). UUID-shaped
        // entries pass through verbatim (lowercased) so hyphens survive.
        public static string NormalizeName(string s)
        {
            if (string.IsNullOrWhiteSpace(s))
            {
                return string.Empty;
            }

            var trimmed = s.Trim();
            if (Guid.TryParse(trimmed, out _))
            {
                return trimmed.ToLowerInvariant();
            }

            return trimmed.CleanMovieTitle();
        }

        private static string DisplayName(Performer performer, Credit credit) =>
            performer?.Name ?? credit?.Performer?.Name ?? "unknown";

        // Equality-only matching against RESOLVED entities / verified foreign ids.
        // Unresolved credits (performer == null) never match — they are routed to
        // the unlinked-credit policy by the caller, never matched on raw PersonName.
        private static bool MatchesList(Performer performer, string foreignId, List<string> list)
        {
            if (list == null || list.Count == 0)
            {
                return false;
            }

            if (performer == null)
            {
                return false;
            }

            var normalizedClean = NormalizeName(performer.CleanName ?? performer.Name);
            var normalizedForeign = foreignId?.Trim().ToLowerInvariant();

            return list.Any(entry =>
            {
                if (string.IsNullOrWhiteSpace(entry))
                {
                    return false;
                }

                var normalizedEntry = NormalizeName(entry);

                // Identity arms first: a stored entry that IS a foreign id (the
                // typeahead stores verified ids; C-2/C-7) must match
                // the performer's id under the SAME normalization the save path
                // applied — otherwise non-GUID ids (save normalizes, match
                // lowercases raw) would silently miss (C-3 symmetry arm).
                if (!string.IsNullOrEmpty(normalizedForeign) &&
                    normalizedEntry == normalizedForeign)
                {
                    return true;
                }

                if (!string.IsNullOrEmpty(performer.ForeignId) &&
                    normalizedEntry == NormalizeName(performer.ForeignId))
                {
                    return true;
                }

                return normalizedEntry == normalizedClean;
            });
        }
    }
}
