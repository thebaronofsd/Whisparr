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
    // - Two-pass: ALL definitive failures are collected before any unknown-data
    // policy rejection, so unknown data can never shadow a definitive fail (H3).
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

        public SceneFilterEvaluator(
            ICreditService creditService,
            IPerformerRepository performerRepository,
            ISceneFilterSettingsService settingsService)
        {
            _creditService = creditService;
            _performerRepository = performerRepository;
            _settingsService = settingsService;
        }

        public SceneFilterOutcome Evaluate(RemoteMovie subject, SearchCriteriaBase searchCriteria)
        {
            var settings = _settingsService.GetSettings();

            // 1. Inert: disabled or nothing configured -> accept, evaluate nothing.
            if (!settings.Enabled || !HasAnyCriterion(settings))
            {
                return SceneFilterOutcome.Accepted("filter inert");
            }

            // Pending unknown-data condition. Unknown/abstain conditions do NOT
            // short-circuit: evaluation continues through every remaining gate so
            // definitive fails (denies, composition, attributes, exclusions) are
            // never shadowed by an earlier abstain. At the end a definitive fail
            // wins; otherwise the pending unknown is reported with its policy.
            string pendingUnknownReason = null;
            var pendingUnknownRejects = false;

            void RecordUnknown(string reason, bool rejects)
            {
                // Keep the first unknown, but upgrade to a rejecting one if found.
                if (pendingUnknownReason == null || (rejects && !pendingUnknownRejects))
                {
                    pendingUnknownReason = reason;
                    pendingUnknownRejects = rejects;
                }
            }

            var metadata = subject.Movie?.MovieMetadata.Value;

            // 2. Metadata absent. Policy-dependent, never unconditional.
            if (metadata == null)
            {
                if (IsDenyOnly(settings))
                {
                    return SceneFilterOutcome.Accepted("no metadata, deny-only config");
                }

                return SceneFilterOutcome.Unknown("scene metadata not yet enriched",
                    settings.SceneTypeUnknown != SceneTypeUnknownPolicy.Accept);
            }

            // Null-guard genres (NRE fix).
            var genreTokens = (metadata.Genres ?? new List<string>())
                .Select(g => g.Trim().ToLowerInvariant())
                .Where(g => g.Length > 0)
                .ToHashSet();

            // 3. Scene-type deny gate (definitive). Prefix-aware so denied
            // "anal" also catches "anal (lesbian)" etc.
            var deniedGenre = genreTokens.FirstOrDefault(g =>
                settings.DeniedSceneTypes.Select(NormalizeGenre).Any(d => GenreMatches(g, d)));
            if (deniedGenre != null)
            {
                return SceneFilterOutcome.Definitive($"denied scene type: {deniedGenre}");
            }

            // 3b. Scene-type allow gate. Empty genre set is "unknown", not "unset".
            // Abstain (record unknown) and CONTINUE — a denied performer later must
            // still be caught even when the scene-type gate abstains.
            // Uses prefix-aware matching so TPDB subtypes ("threesome (lesbian)")
            // match the base allowed type ("threesome").
            if (settings.AllowedSceneTypes.Count > 0)
            {
                if (genreTokens.Count == 0)
                {
                    RecordUnknown("scene genres not yet populated",
                        settings.SceneTypeUnknown != SceneTypeUnknownPolicy.Accept);
                }
                else if (!genreTokens.Any(g => settings.AllowedSceneTypes
                    .Select(NormalizeGenre)
                    .Any(a => GenreMatches(g, a))))
                {
                    return SceneFilterOutcome.Definitive("scene type not in allowed list");
                }
            }

            // 4. Credits resolution (batched once per decision; no N+1).
            // At ADD time the metadata is not yet persisted (Id == 0) and no
            // credits exist in the DB yet — the Skyhook-fetched credits ride
            // on the metadata (MovieMetadata.Credits, the same carrier
            // RefreshMovieService uses). For persisted metadata the DB is the
            // source of truth.
            var credits = metadata.Id == 0 && metadata.Credits != null && metadata.Credits.Count > 0
                ? metadata.Credits
                : _creditService.GetAllCreditsForMovieMetadata(metadata.Id) ?? new List<Credit>();

            var linkedIds = credits.Select(c => c.PerformerForeignId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct()
                .ToList();

            // ToLookup + First: a duplicate ForeignId must not throw (ToDictionary would).
            var performersByForeignId = _performerRepository
                .FindByForeignIds(linkedIds)
                .ToLookup(p => p.ForeignId, StringComparer.Ordinal);

            // Name resolution for credits without a usable foreign id. Resolve EVERY
            // such credit (not just blank-foreignId ones) via exact clean-name equality.
            // Never SearchPerformers (Contains() too loose; null-foreignId arm matches
            // every null-ForeignId performer — G3 trap).
            var performersByName = new Dictionary<string, Performer>(StringComparer.Ordinal);
            foreach (var credit in credits)
            {
                if (HasForeignId(credit) || string.IsNullOrWhiteSpace(credit.Performer?.Name))
                {
                    continue;
                }

                var key = NormalizeName(credit.Performer?.Name);
                if (key.Length == 0 || performersByName.ContainsKey(key))
                {
                    continue;
                }

                var found = _performerRepository.FindByCleanNameExact(key);
                if (found != null)
                {
                    performersByName[key] = found;
                }
            }

            Performer Resolve(Credit c)
            {
                if (HasForeignId(c) &&
                    performersByForeignId[c.PerformerForeignId].FirstOrDefault() is { } byId)
                {
                    return byId;
                }

                if (!string.IsNullOrWhiteSpace(c.Performer?.Name) &&
                    performersByName.TryGetValue(NormalizeName(c.Performer?.Name), out var byName))
                {
                    return byName;
                }

                return null;
            }

            // IsLinked is now "Resolve succeeded" — a name-resolved credit is linked.
            bool IsLinked(Credit c) => Resolve(c) != null;
            bool AnyUnlinked() => credits.Any(c => !IsLinked(c));

            // Zero credits: NO credit-dependent criterion can be verified — do not
            // infer a definitive failure (or a clean pass) from zero rows. Every
            // active criterion that cannot be verified routes to the unknown-data
            // policy (UnsetAttribute governs — the B-6a precedent for "no credits
            // at all"; UnlinkedCredits governs credits that exist but don't resolve).
            // The deny-list gate, allow-list gate, composition predicate, attribute
            // gate, and exclusion checker all read the same empty list; each one
            // previously produced a different wrong answer (definitive reject,
            // definitive mismatch, or silent accept). One honest outcome: unknown.
            if (credits.Count == 0 &&
                (settings.AllowedPerformers.Count > 0 ||
                 settings.DeniedPerformers.Count > 0 ||
                 !IsInertRule(settings.RequiredComposition) ||
                 settings.RequiredBreastTypeValue != BreastTypeRequirement.Any ||
                 settings.MinimumCupRank.HasValue ||
                 settings.ExcludedGenderValues.Count > 0 ||
                 settings.ExcludedEthnicityValues.Count > 0))
            {
                // Route through RecordUnknown so a pending rejecting unknown
                // (e.g. gate 3b scene-type under RejectTemporary) is NOT
                // demoted by this abstaining zero-credit unknown — the
                // keep-the-rejecting merge, same doctrine as step 8.
                RecordUnknown(
                    "no credits - scene cannot be verified",
                    settings.UnsetAttribute != UnsetAttributePolicy.Accept);
                return SceneFilterOutcome.Unknown(pendingUnknownReason, pendingUnknownRejects);
            }

            // 5. Performer deny-list — resolved entities / verified ids only.
            foreach (var credit in credits)
            {
                var performer = Resolve(credit);
                if (MatchesList(performer, credit.PerformerForeignId, settings.DeniedPerformers))
                {
                    return SceneFilterOutcome.Definitive(
                        $"denied performer in scene: {DisplayName(performer, credit)}");
                }
            }

            // 6. Performer allow-list. Unlinked credits cannot satisfy it -> policy.
            if (settings.AllowedPerformers.Count > 0)
            {
                var anyMatch = credits.Any(c =>
                    MatchesList(Resolve(c), c.PerformerForeignId, settings.AllowedPerformers));

                if (!anyMatch)
                {
                    if (AnyUnlinked())
                    {
                        RecordUnknown("credits not linked - cannot verify allow-list",
                            settings.UnlinkedCredits != UnlinkedCreditsPolicy.Accept);
                    }
                    else
                    {
                        return SceneFilterOutcome.Definitive("no allowed performer credited");
                    }
                }
            }

            // 6b. Composition predicate from resolved credits (G1: counting is exact).
            if (!IsInertRule(settings.RequiredComposition))
            {
                if (AnyUnlinked())
                {
                    RecordUnknown("credits not linked - composition unverifiable",
                        settings.UnlinkedCredits != UnlinkedCreditsPolicy.Accept);
                }
                else
                {
                    var (female, male) = CountByGender(credits, Resolve);
                    if (!CompositionSatisfies(female, male, settings.RequiredComposition))
                    {
                        return SceneFilterOutcome.Definitive(
                            $"composition {female}F/{male}M does not match required rule");
                    }
                }
            }

            // 7. Attribute criteria (female credits, resolved entities only).
            // Two-pass: collect definitive attribute fails AND unknown conditions;
            // definitive wins.
            string attributeDefinitive = null;
            string attributeUnknown = null;

            // B-4: resolved-attribute unknowns must keep the UnsetAttribute policy;
            // unlinked-credit unknowns keep the UnlinkedCredits policy. A single
            // string bound the FIRST-encountered policy, so an unrelated unlinked
            // credit under UnlinkedCredits=Accept could erase a resolved credit's
            // breast-type unknown that UnsetAttribute=RejectTemporary should reject.
            string resolvedAttributeUnknown = null;

            foreach (var credit in credits)
            {
                var performer = Resolve(credit);
                if (performer == null)
                {
                    // Unlinked credit under an ACTIVE attribute gate cannot be
                    // evaluated — route to the UnlinkedCredits policy instead of
                    // silently passing (C4). Deny-only / inert configs never reach
                    // here (HasAnyCriterion guard), so this is always "active".
                    attributeUnknown ??= "credits not linked - cannot verify attributes";
                    continue;
                }

                if (!IsFemale(performer.Gender))
                {
                    continue;
                }

                // BreastType / cup-size criteria: eros's Performer model carries
                // neither field (removed upstream), so these criteria can never
                // be verified. Route to the resolved-attribute unknown (governed
                // by UnsetAttribute) instead of a definitive pass/fail.
                if (settings.RequiredBreastTypeValue != BreastTypeRequirement.Any)
                {
                    resolvedAttributeUnknown ??= $"breast type unknown (not stored by eros): {performer.Name}";
                }

                if (settings.MinimumCupRank.HasValue)
                {
                    resolvedAttributeUnknown ??= $"cup size unknown (not stored by eros): {performer.Name}";
                }
            }

            if (attributeDefinitive != null)
            {
                return SceneFilterOutcome.Definitive(attributeDefinitive);
            }

            // B-4: each unknown class keeps its OWN policy. An unlinked-credit
            // unknown routes to UnlinkedCredits; a resolved-but-unset attribute
            // routes to UnsetAttribute. The old single-string binding let the
            // first-encountered unknown (e.g. an unrelated unlinked credit under
            // UnlinkedCredits=Accept) erase a resolved credit's breast-type
            // unknown that UnsetAttribute=RejectTemporary should reject.
            if (attributeUnknown != null)
            {
                RecordUnknown(attributeUnknown,
                    settings.UnlinkedCredits != UnlinkedCreditsPolicy.Accept);
            }

            if (resolvedAttributeUnknown != null)
            {
                RecordUnknown(resolvedAttributeUnknown,
                    settings.UnsetAttribute != UnsetAttributePolicy.Accept);
            }

            // 8. Attribute exclusions (gender/ethnicity) — resolved entities only.
            var exclusion = PerformerAttributeExclusionChecker.Check(credits, Resolve, settings);
            if (exclusion != null)
            {
                if (exclusion.DefinitiveReason != null)
                {
                    return exclusion;
                }

                // UNKNOWN outcome: merge into the pending unknown with the
                // keep-the-rejecting rule. Returning the checker's outcome
                // verbatim let an abstaining unknown (e.g. unknown ethnicity)
                // DEMOTE a pending rejecting unknown (e.g. rejecting
                // UnlinkedCredits policy) — a fail-open via policy combination.
                RecordUnknown(exclusion.UnknownReason, exclusion.UnknownRejects);
            }

            // 9. No definitive fail fired. Report a pending unknown-data condition
            // recorded by an earlier abstaining gate; otherwise accept.
            if (pendingUnknownReason != null)
            {
                return SceneFilterOutcome.Unknown(pendingUnknownReason, pendingUnknownRejects);
            }

            return SceneFilterOutcome.Accepted("all gates passed");
        }

        // ---- helpers --------------------------------------------------------

        private static bool HasForeignId(Credit c) =>
            !string.IsNullOrWhiteSpace(c.PerformerForeignId);

        // Public: the scrubber's inert-config guard must use the SAME
        // "is anything configured" test as the evaluator , so a
        // divergent definition can never re-emerge.
        public static bool HasAnyCriterion(SceneFilterSettings s) =>
            s.AllowedSceneTypes.Count > 0 || s.DeniedSceneTypes.Count > 0 ||
            s.AllowedPerformers.Count > 0 || s.DeniedPerformers.Count > 0 ||
            s.RequiredBreastTypeValue != BreastTypeRequirement.Any ||
            s.MinimumCupRank.HasValue ||
            s.ExcludedGenders.Count > 0 || s.ExcludedEthnicities.Count > 0 ||
            !IsInertRule(s.RequiredComposition);

        private static bool IsDenyOnly(SceneFilterSettings s) =>
            s.AllowedSceneTypes.Count == 0 &&
            s.AllowedPerformers.Count == 0 &&
            s.RequiredBreastTypeValue == BreastTypeRequirement.Any &&
            !s.MinimumCupRank.HasValue &&
            s.ExcludedGenders.Count == 0 &&
            s.ExcludedEthnicities.Count == 0 &&
            IsInertRule(s.RequiredComposition);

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
            if (list.Count == 0)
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

    // Separable module (spec step 8): gender/ethnicity exclusions. Ships with or
    // without the PR. Resolved entities only; unknown ethnicity routes to policy
    // rather than silently passing an active exclusion.
    public static class PerformerAttributeExclusionChecker
    {
        public static SceneFilterOutcome Check(
            List<Credit> credits,
            Func<Credit, Performer> resolve,
            SceneFilterSettings settings)
        {
            if (settings.ExcludedGenders.Count == 0 && settings.ExcludedEthnicities.Count == 0)
            {
                return null;
            }

            // two-pass doctrine INSIDE the checker. The old
            // single pass returned Unknown on the FIRST unknown ethnicity, so a
            // later performer carrying a DEFINITIVE exclusion was never examined
            // and the scene passed under UnsetAttribute=Accept. Definitive
            // exclusions now always win over unknown-ethnicity abstention.
            string unknownEthnicity = null;

            foreach (var credit in credits)
            {
                var performer = resolve(credit);
                if (performer == null)
                {
                    // Unlinked: cannot evaluate; the caller's unlinked policies govern.
                    continue;
                }

                if (settings.ExcludedGenderValues.Contains(performer.Gender))
                {
                    return SceneFilterOutcome.Definitive(
                        $"excluded gender in scene: {performer.Name}");
                }

                if (settings.ExcludedEthnicities.Count > 0)
                {
                    if (!performer.Ethnicity.HasValue)
                    {
                        // TPDB coverage partial: unknown must not silently pass —
                        // but DEFER it; keep scanning for definitive exclusions.
                        unknownEthnicity ??=
                            $"ethnicity unknown, cannot verify exclusion: {performer.Name}";
                        continue;
                    }

                    if (settings.ExcludedEthnicityValues.Contains(performer.Ethnicity.Value))
                    {
                        return SceneFilterOutcome.Definitive(
                            $"excluded ethnicity in scene: {performer.Name}");
                    }
                }
            }

            if (unknownEthnicity != null)
            {
                return SceneFilterOutcome.Unknown(
                    unknownEthnicity,
                    settings.UnsetAttribute != UnsetAttributePolicy.Accept);
            }

            return null;
        }
    }
}
