using System;
using System.Collections.Generic;
using System.Linq;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Movies.Performers;

namespace NzbDrone.Core.SceneFilters
{
    // Singleton scene-filter configuration (spec §2). One row, Id=1.
    //
    // Persistence (verified against the Whisparr-Eros clone's
    // TableMapping.cs): the fork serializes complex columns via
    // EmbeddedDocumentConverter<T> registered with SqlMapper.AddTypeHandler, and
    // List<string> already has a generic handler. To match that convention with
    // the SMALLEST footprint (no new converter registrations, no TableMapping
    // edits — important for PR mergeability):
    //
    // - String lists (scene types, performer entries) stay List<string>
    // (generic EmbeddedDocumentConverter<List<string>> handles them).
    // - Exclusion lists store enum NAMES as List<string>; the typed accessors
    // map them to List<Gender>/List<Ethnicity> at read time (case-insensitive
    // parse, unknown values dropped). This avoids registering converters for
    // List<Gender>/List<Ethnicity>.
    // - CompositionRule is FLATTENED to four nullable int columns (MinFemale,
    // MaxFemale, MinMale, MaxMale) — pure scalars, no converter at all.
    // - Policy enums and RequiredBreastType are stored as strings and parsed at
    // the API boundary (400 on unknown), matching the "enums as strings"
    // decision; the entity keeps them as nullable string columns.
    //
    // No settings cache: the service reads this row fresh per decision run (the
    // fork has no SettingsUpdatedEvent to invalidate against — G2).
    public class SceneFilterSettings : ModelBase
    {
        public bool Enabled { get; set; }

        // Scene-type gate (genres; normalized strings).
        public List<string> AllowedSceneTypes { get; set; } = new ();

        public List<string> DeniedSceneTypes { get; set; } = new ();

        // Performer lists (foreign ids and/or names; normalized at save).
        public List<string> AllowedPerformers { get; set; } = new ();

        // ---- Canonical kill list (F1a, migration 251) -----------------------
        // Single source of truth for blocked performers. Each entry is either
        //   "name"            -> deny-only (scene rejected, file kept)
        //   "name\u0000PURGE"  -> deny + purge (kill: purged regardless of
        //                         favorites / genre exemptions / age)
        // Stored as List<string> via the existing EmbeddedDocumentConverter
        // (no new converter / TableMapping edit — see file header). The legacy
        // DeniedPerformers / OverridePerformers are now COMPUTED projections
        // over this list (get-only, so BasicRepository excludes them from column
        // mapping); every consumer is unchanged. Kill list is the global floor
        // no per-rule filter can weaken.
        public List<string> KillList { get; set; } = new ();

        // Computed projection: all blocked performer names (deny + purge).
        public List<string> DeniedPerformers =>
            KillList.Select(DecodeKillListName).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();

        // Computed projection: names flagged for purge (the "kill" subset).
        public List<string> OverridePerformers =>
            KillList.Where(IsPurgeFlagged).Select(DecodeKillListName).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();

        // ---- kill-list encode/decode (F1a) ----------------------------------
        // Entry format: "name" (deny-only) or "name\u0000PURGE" (deny+purge).
        // The \u0000 separator cannot occur in normalized performer names or
        // UUIDs, so the split is unambiguous. Newtonsoft escapes \u0000 correctly
        // when serializing the List<string> column.

        internal const string PurgeFlagSep = "\u0000";
        internal const string PurgeFlagSuffix = "PURGE";

        private static string DecodeKillListName(string entry)
        {
            if (string.IsNullOrEmpty(entry))
            {
                return string.Empty;
            }

            var sep = entry.IndexOf(PurgeFlagSep, StringComparison.Ordinal);
            return sep >= 0 ? entry.Substring(0, sep) : entry;
        }

        internal static bool IsPurgeFlagged(string entry) =>
            !string.IsNullOrEmpty(entry) &&
            entry.IndexOf(PurgeFlagSep, StringComparison.Ordinal) >= 0 &&
            entry.EndsWith(PurgeFlagSuffix, StringComparison.Ordinal);

        // Build the canonical KillList from a deny set and a purge set. A name
        // in both is encoded once with the PURGE flag (override wins); order is
        // denied-first then purge-only, matching migration 251's backfill.
        // Inputs are expected normalized (the API resource normalizes before calling).
        public static List<string> EncodeKillList(IEnumerable<string> denied, IEnumerable<string> purge)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var entries = new List<string>();
            var purgeSet = new HashSet<string>(purge ?? Enumerable.Empty<string>(), StringComparer.Ordinal);

            foreach (var name in denied ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(name) || !seen.Add(name))
                {
                    continue;
                }

                entries.Add(purgeSet.Contains(name)
                    ? name + PurgeFlagSep + PurgeFlagSuffix
                    : name);
            }

            foreach (var name in purge ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(name) || !seen.Add(name))
                {
                    continue;
                }

                entries.Add(name + PurgeFlagSep + PurgeFlagSuffix);
            }

            return entries;
        }

        // Attribute criteria (female credits only).
        public string RequiredBreastType { get; set; } // BreastTypeRequirement name or null

        public int? MinimumCupRank { get; set; }

        // Composition predicate — flattened to scalars (no Dapper converter).
        public int? CompositionMinFemale { get; set; }

        public int? CompositionMaxFemale { get; set; }

        public int? CompositionMinMale { get; set; }

        public int? CompositionMaxMale { get; set; }

        // Attribute exclusions (separable module). Stored as enum-name strings.
        public List<string> ExcludedGenders { get; set; } = new ();

        public List<string> ExcludedEthnicities { get; set; } = new ();

        // ---- Favorites-based library purge (age curation) -------------------
        // Keep the library fresh: scenes whose file has been in the library
        // longer than PurgeAfterMonths AND contain none of the FavoritePerformers
        // get deleted (file + scene record + import exclusion). Scenes whose
        // genres match PurgeExemptGenres (seasonal content: christmas, holiday,
        // thanksgiving...) are never purged regardless of age.
        public bool PurgeEnabled { get; set; }

        // Whether the DAILY SCHEDULED purge runs. When false, the feature only
        // acts via the manual trigger (scan → confirm button in the UI) — for
        // users who'd rather push the button themselves than let it run auto.
        // Defaults true so enabling the feature does the expected automatic thing.
        public bool PurgeAutoRun { get; set; } = true;

        // Age threshold in months before a file becomes purge-eligible.
        public int PurgeAfterMonths { get; set; } = 3;

        // Performers whose presence in a scene exempts it from purging
        // (names and/or foreign ids; normalized at save, same as other lists).
        public List<string> FavoritePerformers { get; set; } = new ();

        // Override ("kill list") performers now live in the canonical KillList
        // above (F1a, migration 251) with a per-entry purge flag. The
        // OverridePerformers computed projection (near KillList) exposes the
        // purge-flagged subset. If ANY kill-list performer appears in a scene,
        // the scene is purged regardless of favorites, genre exemptions, or age
        // — the strongest delete signal, evaluated first.

        // Genres that are never purged (seasonal/holiday content you want to
        // keep around year over year). Normalized lowercase, prefix-aware match.
        public List<string> PurgeExemptGenres { get; set; } = new ();

        // ---- Library quotas (F5, migration 253) ------------------------------
        // Library-wide planner caps. QuotaEnabled gates the planner; caps are
        // nullable (null = no cap on that axis). QuotaExemptGenres use
        // prefix-match (SceneFilterEvaluator.GenreMatches); QuotaExemptTitles
        // are case-insensitive substring patterns over the title. String lists
        // persist via the existing EmbeddedDocumentConverter (see header) —
        // no new converter / TableMapping edit.
        public bool QuotaEnabled { get; set; }

        public int? QuotaMaxTitles { get; set; }

        public double? QuotaMaxSizeGb { get; set; }

        public List<string> QuotaExemptGenres { get; set; } = new ();

        public List<string> QuotaExemptPerformers { get; set; } = new ();

        public List<string> QuotaExemptTitles { get; set; } = new ();

        // ---- Reverse import (F4, migration 254) ------------------------------
        public bool ReverseImportEnabled { get; set; }
        public DateTime? ReverseImportLastScanUtc { get; set; }

        // Unknown-data policies (stored as enum names).
        // NOTE: these string property names intentionally collide with the enum
        // type names below; defaults therefore use string literals, and the typed
        // accessors reference the enum via its fully-qualified name to avoid the
        // C# member-vs-type binding trap.
        public string UnlinkedCreditsPolicy { get; set; } = "RejectTemporary";

        public string UnsetAttributePolicy { get; set; } = "RejectTemporary";

        public string SceneTypeUnknownPolicy { get; set; } = "RejectTemporary";

        // Convenience: rebuild the CompositionRule the evaluator consumes.
        public CompositionRule RequiredComposition => new ()
        {
            MinFemale = CompositionMinFemale,
            MaxFemale = CompositionMaxFemale,
            MinMale = CompositionMinMale,
            MaxMale = CompositionMaxMale
        };

        // ---- typed accessors over the string columns -------------------------
        // The entity stores these as strings (persistence); the evaluator consumes
        // typed values. Parsing is case-insensitive; unknown values fall back to a
        // safe default (Any / RejectTemporary) rather than crashing.

        public BreastTypeRequirement RequiredBreastTypeValue =>
            ParsePolicy(RequiredBreastType, BreastTypeRequirement.Any);

        public UnlinkedCreditsPolicy UnlinkedCredits =>
            ParsePolicy(UnlinkedCreditsPolicy, NzbDrone.Core.SceneFilters.UnlinkedCreditsPolicy.RejectTemporary);

        public UnsetAttributePolicy UnsetAttribute =>
            ParsePolicy(UnsetAttributePolicy, NzbDrone.Core.SceneFilters.UnsetAttributePolicy.RejectTemporary);

        public SceneTypeUnknownPolicy SceneTypeUnknown =>
            ParsePolicy(SceneTypeUnknownPolicy, NzbDrone.Core.SceneFilters.SceneTypeUnknownPolicy.RejectTemporary);

        public List<Gender> ExcludedGenderValues =>
            ParseList<Gender>(ExcludedGenders);

        public List<Ethnicity> ExcludedEthnicityValues =>
            ParseList<Ethnicity>(ExcludedEthnicities);

        private static T ParsePolicy<T>(string value, T fallback)
            where T : struct, Enum =>
            !string.IsNullOrWhiteSpace(value) &&
            Enum.TryParse<T>(value.Trim(), ignoreCase: true, out var parsed)
                ? parsed
                : fallback;

        private static List<TEnum> ParseList<TEnum>(List<string> values)
            where TEnum : struct, Enum
        {
            var result = new List<TEnum>();
            if (values == null)
            {
                return result;
            }

            foreach (var v in values)
            {
                if (!string.IsNullOrWhiteSpace(v) &&
                    Enum.TryParse<TEnum>(v.Trim(), ignoreCase: true, out var parsed))
                {
                    result.Add(parsed);
                }
            }

            return result.Distinct().ToList();
        }
    }

    public enum BreastTypeRequirement
    {
        Any,
        Natural,
        Fake
    }

    public enum UnlinkedCreditsPolicy
    {
        RejectTemporary,
        Accept
    }

    public enum UnsetAttributePolicy
    {
        RejectTemporary,
        Accept
    }

    public enum SceneTypeUnknownPolicy
    {
        RejectTemporary,
        Accept
    }

    public class CompositionRule
    {
        public int? MinFemale { get; set; }

        public int? MaxFemale { get; set; }

        public int? MinMale { get; set; }

        public int? MaxMale { get; set; }

        // Examples:
        // MFF = { MinFemale: 2, MaxFemale: 2, MinMale: 1, MaxMale: 1 }
        // FF = { MinFemale: 2, MaxFemale: 2, MinMale: 0, MaxMale: 0 }
        // FFF = { MinFemale: 3, MaxFemale: 3, MinMale: 0, MaxMale: 0 }
        // foursome+ = { MinFemale: 4 } (males unbounded)
        // any group = { MinFemale: 1 } or { MinMale: 1 } as needed
    }
}
