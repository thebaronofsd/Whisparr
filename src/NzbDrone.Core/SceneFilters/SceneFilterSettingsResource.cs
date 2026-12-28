using System;
using System.Collections.Generic;
using System.Linq;
using NzbDrone.Core.Movies.Performers;
using NzbDrone.Core.Parser;

namespace NzbDrone.Core.SceneFilters
{
    // Wire model for GET/PUT /api/v3/sceneFilterSettings/1.
    //
    // Normalization contract (save-time and match-time
    // must use the SAME primitive, or multi-word names never match):
    // - Scene-type (genre) entries: Trim + ToLowerInvariant + dedupe
    // (mirrors the evaluator's NormalizeGenre).
    // - Performer entries: TYPE-AWARE — UUID-shaped entries pass through
    // verbatim (lowercased, hyphens survive); everything else goes through
    // the fork's canonical CleanMovieTitle (the same primitive that computes
    // Performer.CleanName). This fixes the skeleton's "tori black" (save) vs
    // "toriblack" (match) mismatch.
    // - Enum strings: validated case-insensitively; unknown values -> 400.
    //
    // Validation is a PURE static method (Validate) returning error messages;
    // the controller throws BadRequestException when the list is non-empty.
    // No instance state, no error-passing hacks.
    public class SceneFilterSettingsResource
    {
        public int Id { get; set; }
        public bool Enabled { get; set; }

        public List<string> AllowedSceneTypes { get; set; } = new ();
        public List<string> DeniedSceneTypes { get; set; } = new ();

        public List<string> AllowedPerformers { get; set; } = new ();
        public List<string> DeniedPerformers { get; set; } = new ();

        // F1a: canonical kill list — the single source of truth on the wire.
        // Entries are "name" (deny-only) or "name\u0000PURGE" (deny+purge), the
        // same encoding the entity stores. When present, this field is used
        // verbatim; the legacy DeniedPerformers/OverridePerformers fields are
        // only consulted as a fallback for older clients (merged, override-wins).
        public List<string> KillList { get; set; } = new ();

        public string RequiredBreastType { get; set; }
        public int? MinimumCupRank { get; set; }

        // Flattened composition (matches entity columns; no POCO on the wire).
        public int? CompositionMinFemale { get; set; }
        public int? CompositionMaxFemale { get; set; }
        public int? CompositionMinMale { get; set; }
        public int? CompositionMaxMale { get; set; }

        public List<string> ExcludedGenders { get; set; } = new ();
        public List<string> ExcludedEthnicities { get; set; } = new ();

        // Favorites-based library purge (age curation).
        public bool PurgeEnabled { get; set; }
        public bool PurgeAutoRun { get; set; } = true;
        public int PurgeAfterMonths { get; set; } = 3;
        public List<string> FavoritePerformers { get; set; } = new ();
        public List<string> OverridePerformers { get; set; } = new ();
        public List<string> PurgeExemptGenres { get; set; } = new ();

        // F5 library quotas (migration 253). QuotaExemptGenres are
        // prefix-matched; QuotaExemptTitles are substring patterns.
        public bool QuotaEnabled { get; set; }
        public int? QuotaMaxTitles { get; set; }
        public double? QuotaMaxSizeGb { get; set; }
        public List<string> QuotaExemptGenres { get; set; } = new ();
        public List<string> QuotaExemptPerformers { get; set; } = new ();
        public List<string> QuotaExemptTitles { get; set; } = new ();

        public string UnlinkedCreditsPolicy { get; set; }
        public string UnsetAttributePolicy { get; set; }
        public string SceneTypeUnknownPolicy { get; set; }

        // ---- mappers ---------------------------------------------------------

        public static SceneFilterSettingsResource ToResource(SceneFilterSettings entity) =>
            new ()
            {
                Id = entity.Id,
                Enabled = entity.Enabled,
                AllowedSceneTypes = entity.AllowedSceneTypes.ToList(),
                DeniedSceneTypes = entity.DeniedSceneTypes.ToList(),
                AllowedPerformers = entity.AllowedPerformers.ToList(),
                DeniedPerformers = entity.DeniedPerformers.ToList(),

                // F1a: canonical kill list (entries "name" / "name\u0000PURGE").
                // DeniedPerformers/OverridePerformers above remain as derived
                // legacy fields for older clients.
                KillList = entity.KillList.ToList(),
                RequiredBreastType = entity.RequiredBreastType,
                MinimumCupRank = entity.MinimumCupRank,
                CompositionMinFemale = entity.CompositionMinFemale,
                CompositionMaxFemale = entity.CompositionMaxFemale,
                CompositionMinMale = entity.CompositionMinMale,
                CompositionMaxMale = entity.CompositionMaxMale,
                ExcludedGenders = entity.ExcludedGenders.ToList(),
                ExcludedEthnicities = entity.ExcludedEthnicities.ToList(),
                PurgeEnabled = entity.PurgeEnabled,
                PurgeAutoRun = entity.PurgeAutoRun,
                PurgeAfterMonths = entity.PurgeAfterMonths,
                FavoritePerformers = entity.FavoritePerformers.ToList(),
                OverridePerformers = entity.OverridePerformers.ToList(),
                PurgeExemptGenres = entity.PurgeExemptGenres.ToList(),
                QuotaEnabled = entity.QuotaEnabled,
                QuotaMaxTitles = entity.QuotaMaxTitles,
                QuotaMaxSizeGb = entity.QuotaMaxSizeGb,
                QuotaExemptGenres = entity.QuotaExemptGenres.ToList(),
                QuotaExemptPerformers = entity.QuotaExemptPerformers.ToList(),
                QuotaExemptTitles = entity.QuotaExemptTitles.ToList(),
                UnlinkedCreditsPolicy = entity.UnlinkedCreditsPolicy,
                UnsetAttributePolicy = entity.UnsetAttributePolicy,
                SceneTypeUnknownPolicy = entity.SceneTypeUnknownPolicy
            };

        // Pure mapping: normalizes per the contract above. Assumes Validate()
        // passed (the controller enforces that ordering).
        public SceneFilterSettings ToModel() =>
            new ()
            {
                Id = 1, // singleton
                Enabled = Enabled,

                AllowedSceneTypes = NormalizeGenreList(AllowedSceneTypes),
                DeniedSceneTypes = NormalizeGenreList(DeniedSceneTypes),

                AllowedPerformers = NormalizePerformerList(AllowedPerformers),

                // F1a: the canonical KillList wire field is the source of truth
                // when present. Legacy DeniedPerformers/OverridePerformers are a
                // backward-compat fallback (merged, override-wins) for older
                // clients. Entries are normalized type-aware, preserving the
                // \u0000PURGE flag through normalization.
                KillList = KillList != null && KillList.Count > 0
                    ? NormalizeKillList(KillList)
                    : SceneFilterSettings.EncodeKillList(NormalizePerformerList(DeniedPerformers),
                                                          NormalizePerformerList(OverridePerformers)),

                RequiredBreastType = string.IsNullOrWhiteSpace(RequiredBreastType)
                    ? null
                    : RequiredBreastType.Trim(),

                MinimumCupRank = MinimumCupRank,

                CompositionMinFemale = CompositionMinFemale,
                CompositionMaxFemale = CompositionMaxFemale,
                CompositionMinMale = CompositionMinMale,
                CompositionMaxMale = CompositionMaxMale,

                ExcludedGenders = NormalizeEnumList<Gender>(ExcludedGenders),
                ExcludedEthnicities = NormalizeEnumList<Ethnicity>(ExcludedEthnicities),

                PurgeEnabled = PurgeEnabled,
                PurgeAutoRun = PurgeAutoRun,
                PurgeAfterMonths = PurgeAfterMonths > 0 ? PurgeAfterMonths : 3,
                FavoritePerformers = NormalizePerformerList(FavoritePerformers),
                PurgeExemptGenres = NormalizeGenreList(PurgeExemptGenres),
                QuotaEnabled = QuotaEnabled,
                QuotaMaxTitles = QuotaMaxTitles,
                QuotaMaxSizeGb = QuotaMaxSizeGb,
                QuotaExemptGenres = NormalizeGenreList(QuotaExemptGenres),
                QuotaExemptPerformers = NormalizePerformerList(QuotaExemptPerformers),
                QuotaExemptTitles = Dedupe((QuotaExemptTitles ?? new List<string>())
                    .Select(v => v?.Trim()).Where(v => !string.IsNullOrEmpty(v))),

                UnlinkedCreditsPolicy = UnlinkedCreditsPolicy?.Trim(),
                UnsetAttributePolicy = UnsetAttributePolicy?.Trim(),
                SceneTypeUnknownPolicy = SceneTypeUnknownPolicy?.Trim()
            };

        // ---- validation (pure; controller throws on non-empty result) --------

        public static List<string> Validate(SceneFilterSettingsResource r)
        {
            var errors = new List<string>();

            ValidateEnumField<BreastTypeRequirement>(r.RequiredBreastType, nameof(r.RequiredBreastType), errors, allowEmpty: true);
            ValidateEnumField<UnlinkedCreditsPolicy>(r.UnlinkedCreditsPolicy, nameof(r.UnlinkedCreditsPolicy), errors, allowEmpty: false);
            ValidateEnumField<UnsetAttributePolicy>(r.UnsetAttributePolicy, nameof(r.UnsetAttributePolicy), errors, allowEmpty: false);
            ValidateEnumField<SceneTypeUnknownPolicy>(r.SceneTypeUnknownPolicy, nameof(r.SceneTypeUnknownPolicy), errors, allowEmpty: false);

            ValidateEnumListField<Gender>(r.ExcludedGenders, nameof(r.ExcludedGenders), errors);
            ValidateEnumListField<Ethnicity>(r.ExcludedEthnicities, nameof(r.ExcludedEthnicities), errors);

            if (r.MinimumCupRank.HasValue && r.MinimumCupRank.Value < 0)
            {
                errors.Add("MinimumCupRank must be >= 0");
            }

            // Composition bounds must not be inverted.
            CheckBounds(r.CompositionMinFemale, r.CompositionMaxFemale, "Female", errors);
            CheckBounds(r.CompositionMinMale, r.CompositionMaxMale, "Male", errors);

            // Purge age threshold must be a positive number of months.
            if (r.PurgeAfterMonths < 1)
            {
                errors.Add("PurgeAfterMonths must be >= 1");
            }

            // F5 quota validation: caps, when present, must be positive.
            if (r.QuotaMaxTitles.HasValue && r.QuotaMaxTitles.Value < 1)
            {
                errors.Add("QuotaMaxTitles must be >= 1");
            }

            if (r.QuotaMaxSizeGb.HasValue && r.QuotaMaxSizeGb.Value <= 0)
            {
                errors.Add("QuotaMaxSizeGb must be > 0");
            }

            return errors;
        }

        private static void ValidateEnumField<TEnum>(string value,
                                                    string field,
                                                    List<string> errors,
                                                    bool allowEmpty)
            where TEnum : struct, Enum
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                if (!allowEmpty)
                {
                    errors.Add($"{field} is required");
                }

                return;
            }

            if (!Enum.TryParse<TEnum>(value.Trim(), ignoreCase: true, out _))
            {
                errors.Add($"{field}: unknown value '{value}' " +
                          $"(expected one of {string.Join(", ", Enum.GetNames<TEnum>())})");
            }
        }

        private static void ValidateEnumListField<TEnum>(List<string> values,
                                                         string field,
                                                         List<string> errors)
            where TEnum : struct, Enum
        {
            foreach (var v in values ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(v))
                {
                    continue;
                }

                if (!Enum.TryParse<TEnum>(v.Trim(), ignoreCase: true, out _))
                {
                    errors.Add($"{field}: unknown value '{v}' " +
                              $"(expected one of {string.Join(", ", Enum.GetNames<TEnum>())})");
                }
            }
        }

        private static void CheckBounds(int? min, int? max, string label, List<string> errors)
        {
            // negative bounds pass the old inversion-only check
            // (min=null, max=-1) and then reject EVERY resolved scene — which the
            // daily scrubber would delete. Bounds must be nonnegative.
            if (min.HasValue && min.Value < 0)
            {
                errors.Add($"CompositionMin{label} must be >= 0");
            }

            if (max.HasValue && max.Value < 0)
            {
                errors.Add($"CompositionMax{label} must be >= 0");
            }

            if (min.HasValue && max.HasValue && min.Value > max.Value)
            {
                errors.Add($"Composition{label}: min ({min.Value}) cannot exceed max ({max.Value})");
            }
        }

        // ---- normalization (mirror the evaluator's match-time logic) ---------

        public static List<string> NormalizeGenreList(List<string> values) =>
            Dedupe((values ?? new List<string>())
                .Select(v => v?.Trim().ToLowerInvariant())
                .Where(v => !string.IsNullOrEmpty(v)));

        public static List<string> NormalizePerformerList(List<string> values) =>
            Dedupe((values ?? new List<string>())
                .Select(NormalizePerformerEntry)
                .Where(v => v.Length > 0));

        // F1a: normalize canonical KillList wire entries. Each entry is
        // "name" or "name\u0000PURGE"; the name portion goes through the same
        // type-aware normalization as other performer fields, and the PURGE
        // flag is preserved. Dedupes on the decoded name with OVERRIDE-WINS semantics (a purge-flagged
        // duplicate upgrades a deny-only entry), matching EncodeKillList's output shape.
        public static List<string> NormalizeKillList(List<string> entries)
        {
            // Override-wins dedupe (matches EncodeKillList): track each normalized
            // name's index in the result so a later purge-flagged duplicate can
            // UPGRADE an existing deny-only entry instead of being silently dropped.
            // First-wins (the prior behavior) lost the purge flag when a deny-only
            // and a purge entry for the same performer both arrived.
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            var result = new List<string>();

            foreach (var entry in entries ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(entry))
                {
                    continue;
                }

                var sep = entry.IndexOf(SceneFilterSettings.PurgeFlagSep, StringComparison.Ordinal);
                var namePart = sep >= 0 ? entry.Substring(0, sep) : entry;
                var isPurge = sep >= 0 && entry.EndsWith(SceneFilterSettings.PurgeFlagSuffix, StringComparison.Ordinal);

                var normalizedName = NormalizePerformerEntry(namePart);
                if (string.IsNullOrEmpty(normalizedName))
                {
                    continue;
                }

                if (seen.TryGetValue(normalizedName, out var existingIndex))
                {
                    // Already present: a purge-flagged duplicate upgrades a
                    // deny-only entry; a deny-only duplicate never downgrades.
                    if (isPurge && !SceneFilterSettings.IsPurgeFlagged(result[existingIndex]))
                    {
                        result[existingIndex] = normalizedName + SceneFilterSettings.PurgeFlagSep + SceneFilterSettings.PurgeFlagSuffix;
                    }

                    continue;
                }

                seen[normalizedName] = result.Count;
                result.Add(isPurge
                    ? normalizedName + SceneFilterSettings.PurgeFlagSep + SceneFilterSettings.PurgeFlagSuffix
                    : normalizedName);
            }

            return result;
        }

        // Type-aware: UUID-shaped entries pass through verbatim (lowercased so
        // hyphens/case survive); names go through CleanMovieTitle — the fork's
        // canonical primitive (same one that computes Performer.CleanName).
        public static string NormalizePerformerEntry(string entry)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                return string.Empty;
            }

            var trimmed = entry.Trim();
            return Guid.TryParse(trimmed, out _)
                ? trimmed.ToLowerInvariant()
                : trimmed.CleanMovieTitle();
        }

        private static List<string> NormalizeEnumList<TEnum>(List<string> values)
            where TEnum : struct, Enum =>
            Dedupe((values ?? new List<string>())
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v =>
                {
                    Enum.TryParse<TEnum>(v.Trim(), ignoreCase: true, out var parsed);
                    return parsed.ToString();
                }));

        private static List<string> Dedupe(IEnumerable<string> values) =>
            values.Distinct(StringComparer.Ordinal).ToList();
    }
}
