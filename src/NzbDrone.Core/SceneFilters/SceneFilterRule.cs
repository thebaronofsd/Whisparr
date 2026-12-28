#pragma warning disable SA1107, SA1501, SA1502, SA1503, SA1513, SA1515, SA1520, SA1136, SA1127, SA1117, SA1119, IDE0007
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Movies.Performers;

namespace NzbDrone.Core.SceneFilters
{
    // F1: one named custom rule. Stored in the SceneFilterRules TABLE
    // (migration 252). Allow predicates + exclusions define acceptance;
    // Denied* lists are the rule's deny list. A rule with NO allow/exclusion
    // predicates is deny-only: it never accepts, only definitively rejects
    // on a deny-list match and abstains otherwise.
    // Global vetoes (SceneFilterSettings.DeniedSceneTypes + KillList) are
    // NOT stored here — they are evaluated before every rule, terminally.
    public class SceneFilterRule : ModelBase
    {
        public string Name { get; set; } = string.Empty;
        public bool Enabled { get; set; } = true;

        public List<string> AllowedSceneTypes { get; set; } = new ();
        public List<string> AllowedPerformers { get; set; } = new ();
        public List<string> AllowedGenders { get; set; } = new (); // F1b: empty = all
        public List<string> ExcludedGenders { get; set; } = new ();
        public List<string> ExcludedEthnicities { get; set; } = new ();
        // F2: performer identifiers exempt from THIS rule's ethnicity exclusion only.
        public List<string> EthnicityOverrides { get; set; } = new ();

        public string RequiredBreastType { get; set; }
        public int? MinimumCupRank { get; set; }
        public int? CompositionMinFemale { get; set; }
        public int? CompositionMaxFemale { get; set; }
        public int? CompositionMinMale { get; set; }
        public int? CompositionMaxMale { get; set; }

        // Deny list (per-rule veto on match).
        public List<string> DeniedSceneTypes { get; set; } = new ();
        public List<string> DeniedPerformers { get; set; } = new ();

        // Per-rule unknown policies; null = inherit global settings.
        public string UnlinkedCreditsPolicy { get; set; }
        public string UnsetAttributePolicy { get; set; }
        public string SceneTypeUnknownPolicy { get; set; }

        public CompositionRule RequiredComposition => new ()
        {
            MinFemale = CompositionMinFemale,
            MaxFemale = CompositionMaxFemale,
            MinMale = CompositionMinMale,
            MaxMale = CompositionMaxMale
        };

        public List<Gender> AllowedGenderValues => ParseList<Gender>(AllowedGenders);
        public List<Gender> ExcludedGenderValues => ParseList<Gender>(ExcludedGenders);
        public List<Ethnicity> ExcludedEthnicityValues => ParseList<Ethnicity>(ExcludedEthnicities);

        public bool HasAllowPredicates =>
            (AllowedSceneTypes?.Count ?? 0) > 0 || (AllowedPerformers?.Count ?? 0) > 0 ||
            (AllowedGenders?.Count ?? 0) > 0 || (ExcludedGenders?.Count ?? 0) > 0 ||
            (ExcludedEthnicities?.Count ?? 0) > 0 ||
            RequiredBreastTypeValue != BreastTypeRequirement.Any || MinimumCupRank.HasValue ||
            !SceneFilterEvaluator.IsInertRule(RequiredComposition);

        public bool IsDenyOnly => !HasAllowPredicates;

        public UnlinkedCreditsPolicy UnlinkedCreditsPolicyValue =>
            string.IsNullOrWhiteSpace(UnlinkedCreditsPolicy)
                ? NzbDrone.Core.SceneFilters.UnlinkedCreditsPolicy.RejectTemporary
                : ParsePolicy(UnlinkedCreditsPolicy, NzbDrone.Core.SceneFilters.UnlinkedCreditsPolicy.RejectTemporary);

        public UnsetAttributePolicy UnsetAttributePolicyValue =>
            string.IsNullOrWhiteSpace(UnsetAttributePolicy)
                ? NzbDrone.Core.SceneFilters.UnsetAttributePolicy.RejectTemporary
                : ParsePolicy(UnsetAttributePolicy, NzbDrone.Core.SceneFilters.UnsetAttributePolicy.RejectTemporary);

        public SceneTypeUnknownPolicy SceneTypeUnknownPolicyValue =>
            string.IsNullOrWhiteSpace(SceneTypeUnknownPolicy)
                ? NzbDrone.Core.SceneFilters.SceneTypeUnknownPolicy.RejectTemporary
                : ParsePolicy(SceneTypeUnknownPolicy, NzbDrone.Core.SceneFilters.SceneTypeUnknownPolicy.RejectTemporary);

        public BreastTypeRequirement RequiredBreastTypeValue =>
            ParsePolicy(RequiredBreastType, BreastTypeRequirement.Any);

        private static T ParsePolicy<T>(string value, T fallback)
            where T : struct, Enum =>
            !string.IsNullOrWhiteSpace(value) && Enum.TryParse<T>(value.Trim(), ignoreCase: true, out var p) ? p : fallback;

        private static List<T> ParseList<T>(List<string> values)
            where T : struct, Enum
        {
            var r = new List<T>();
            if (values == null)
            {
                return r;
            }

            foreach (var v in values)
            {
                if (!string.IsNullOrWhiteSpace(v) && Enum.TryParse<T>(v.Trim(), ignoreCase: true, out var p))
                {
                    r.Add(p);
                }
            }

            return r.Distinct().ToList();
        }

        // Synthesis fallback: rules table empty -> build the legacy singleton
        // into one rule named "Default". Global veto fields (DeniedSceneTypes,
        // KillList) stay on the settings row and are evaluated globally.
        public static SceneFilterRule SynthesizeFrom(SceneFilterSettings s) => new ()
        {
            Name = "Default",
            Enabled = true,
            AllowedSceneTypes = s?.AllowedSceneTypes?.ToList() ?? new List<string>(),
            AllowedPerformers = s?.AllowedPerformers?.ToList() ?? new List<string>(),
            AllowedGenders = new List<string>(),
            ExcludedGenders = s?.ExcludedGenders?.ToList() ?? new List<string>(),
            ExcludedEthnicities = s?.ExcludedEthnicities?.ToList() ?? new List<string>(),
            RequiredBreastType = s?.RequiredBreastType,
            MinimumCupRank = s?.MinimumCupRank,
            CompositionMinFemale = s?.CompositionMinFemale,
            CompositionMaxFemale = s?.CompositionMaxFemale,
            CompositionMinMale = s?.CompositionMinMale,
            CompositionMaxMale = s?.CompositionMaxMale
        };

        public static List<SceneFilterRule> EffectiveRules(SceneFilterSettings s, List<SceneFilterRule> stored)
        {
            // No rules stored -> synthesize legacy. Rules stored but all
            // disabled -> empty (disable-all must NOT resurrect Default).
            if (stored == null || stored.Count == 0)
            {
                return new List<SceneFilterRule> { SynthesizeFrom(s) };
            }

            return stored.Where(r => r.Enabled).ToList();
        }
    }

    public interface ISceneFilterRuleRepository : IBasicRepository<SceneFilterRule>
    {
    }

    public class SceneFilterRuleRepository : BasicRepository<SceneFilterRule>, ISceneFilterRuleRepository
    {
        public SceneFilterRuleRepository(IMainDatabase database, IEventAggregator eventAggregator)
            : base(database, eventAggregator)
        {
        }
    }

    public interface ISceneFilterRuleService
    {
        List<SceneFilterRule> GetAll();
        SceneFilterRule Get(int id);
        SceneFilterRule Save(SceneFilterRule rule);
        void Delete(int id);
        List<SceneFilterRule> GetEffective(SceneFilterSettings settings);
    }

    public class SceneFilterRuleService : ISceneFilterRuleService
    {
        private readonly ISceneFilterRuleRepository _repository;
        public SceneFilterRuleService(ISceneFilterRuleRepository repository) => _repository = repository;
        public List<SceneFilterRule> GetAll() => _repository.All().OrderBy(r => r.Id).ToList();
        public SceneFilterRule Get(int id) => _repository.Find(id);
        public SceneFilterRule Save(SceneFilterRule rule)
        {
            rule.AllowedSceneTypes ??= new List<string>();
            rule.AllowedPerformers ??= new List<string>();
            rule.AllowedGenders ??= new List<string>();
            rule.ExcludedGenders ??= new List<string>();
            rule.ExcludedEthnicities ??= new List<string>();
            rule.EthnicityOverrides ??= new List<string>();
            rule.DeniedSceneTypes ??= new List<string>();
            rule.DeniedPerformers ??= new List<string>();
            if (rule.Id == 0)
            {
                _repository.Insert(rule);
            }
            else
            {
                _repository.Update(rule);
            }

            return rule;
        }
        public void Delete(int id) => _repository.Delete(id);
        public List<SceneFilterRule> GetEffective(SceneFilterSettings settings) =>
            SceneFilterRule.EffectiveRules(settings, GetAll());
    }

    // F1 canonical settings hash: ONE schema for scrubber AND purge.
    // Field->hash-coverage table (asserted by SceneFilterSettingsHashTests):
    //   Enabled, AllowedSceneTypes, DeniedSceneTypes(global veto), AllowedPerformers,
    //   KillList+flags, RequiredBreastType, MinimumCupRank, ExcludedGenders,
    //   ExcludedEthnicities, EthnicityOverrides(per rule), AllowedGenders(per rule),
    //   composition scalars, unknown-data policies, PurgeEnabled, PurgeAutoRun,
    //   PurgeAfterMonths, FavoritePerformers, PurgeExemptGenres, rule-set content
    //   (name/enabled/all predicates/deny lists/per-rule policies),
    //   QuotaEnabled, QuotaMaxTitles, QuotaMaxSizeGb, QuotaExemptGenres,
    //   QuotaExemptPerformers, QuotaExemptTitles.
    // Adding a field changes the hash at upgrade -> outstanding preview tokens
    // fail closed (safe). Mid-run rechecks call Compute again.
    public static class SceneFilterSettingsHash
    {
        public static string Compute(SceneFilterSettings s, List<SceneFilterRule> rules = null)
        {
            var effective = rules ?? new List<SceneFilterRule>();
            var parts = new List<string>
            {
                s.Enabled.ToString(),
                Join(s.AllowedSceneTypes), Join(s.DeniedSceneTypes), Join(s.AllowedPerformers),
                Join(s.KillList), s.RequiredBreastType ?? "", s.MinimumCupRank?.ToString() ?? "",
                Join(s.ExcludedGenders), Join(s.ExcludedEthnicities),
                s.UnlinkedCreditsPolicy ?? "", s.UnsetAttributePolicy ?? "", s.SceneTypeUnknownPolicy ?? "",
                Comp(s.RequiredComposition),
                s.PurgeEnabled.ToString(), s.PurgeAutoRun.ToString(), s.PurgeAfterMonths.ToString(),
                Join(s.FavoritePerformers), Join(s.PurgeExemptGenres),
                // F5 quota fields (migration 253): null scalars hash as "".
                s.QuotaEnabled.ToString(), s.QuotaMaxTitles?.ToString() ?? "", s.QuotaMaxSizeGb?.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? "",
                Join(s.QuotaExemptGenres), Join(s.QuotaExemptPerformers), Join(s.QuotaExemptTitles),
            };
            foreach (var r in effective.OrderBy(r => r.Id))
            {
                parts.Add(string.Join("~", new[]
                {
                    r.Id.ToString(), r.Name ?? "", r.Enabled.ToString(),
                    Join(r.AllowedSceneTypes), Join(r.AllowedPerformers), Join(r.AllowedGenders),
                    Join(r.ExcludedGenders), Join(r.ExcludedEthnicities), Join(r.EthnicityOverrides),
                    r.RequiredBreastType ?? "", r.MinimumCupRank?.ToString() ?? "",
                    Comp(r.RequiredComposition), Join(r.DeniedSceneTypes), Join(r.DeniedPerformers),
                    r.UnlinkedCreditsPolicy ?? "", r.UnsetAttributePolicy ?? "", r.SceneTypeUnknownPolicy ?? ""
                }));
            }
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", parts))));
        }
        // Length-prefixed: unambiguous even when values contain the separator
        // (["a,b"] != ["a","b"]).
        private static string Join(List<string> v) =>
            string.Join(",", (v ?? new List<string>()).OrderBy(x => x, StringComparer.Ordinal)
                .Select(x => $"{(x?.Length ?? 0)}:{x ?? string.Empty}"));
        private static string Comp(CompositionRule r) => r == null
            ? "" : $"{r.MinFemale}..{r.MaxFemale}/{r.MinMale}..{r.MaxMale}";
    }
}
