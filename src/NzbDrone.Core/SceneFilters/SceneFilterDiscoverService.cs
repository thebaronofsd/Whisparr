using System;
using System.Collections.Generic;
using System.Linq;
using NzbDrone.Core.MediaCover;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.Movies.Performers;
using MediaCoverType = NzbDrone.Core.MediaCover.MediaCover;

namespace NzbDrone.Core.SceneFilters
{
    // F6 — TPDB-only performer discovery ("Discover Performers").
    //
    // Search is a thin, gated proxy over the EXISTING SkyHook
    // performer/search (ISearchForNewMovie.SearchForNewPerformer ->
    // SkyHookProxy.cs:1016). No IMDb provider exists in the fork and none is
    // built here. The endpoint is OFF BY DEFAULT (presence-of-config):
    // WHISPARR_SCENE_FILTER_DISCOVER_ENABLED=true enables it; otherwise every
    // action returns DiscoverDisabledException and the UI hides the panel.
    //
    // Rate-limit + cache: the fork has no shared cache helper (the closest
    // precedent is SceneFilterPerformerSuggestionService's in-memory TTL
    // cache), so this service mirrors that pattern: a 5-minute per-term
    // cache plus a sliding-window cap of 10 upstream searches / minute.
    // Cache hits never consume the rate budget.
    //
    // Actions ride EXISTING storage only (no migration, no second store):
    //   Block  -> SceneFilterSettings.KillList, deny-only (PurgeOverride
    //             FALSE). Never upgrades an existing entry to purge; never
    //             downgrades a purge-flagged entry either.
    //   Star   -> SceneFilterSettings.FavoritePerformers (purge protection)
    //             + optionally SceneFilterRule.AllowedPerformers on one
    //             named rule (add-gate allow). One storage, two projections.
    //   Purge flagging requires an explicit confirmed:true (SetPurgeFlag);
    //   a one-click Block is never a mass-delete surface.
    //
    // Identity: prefer the foreign (TPDB) id, fall back to the display name.
    // The stored key goes through the same NormalizePerformerEntry used at
    // save time (SceneFilterSettingsResource.cs:347), so reads match the
    // purge-protection / evaluator read paths exactly.
    public interface ISceneFilterDiscoverService
    {
        bool IsEnabled { get; }
        List<DiscoveredPerformer> Search(string term, int limit = 25);
        void Block(string key);
        void Unblock(string key);
        void SetPurgeFlag(string key, bool purge, bool confirmed);
        void Star(string key, int? ruleId = null);
        void Unstar(string key);
        List<SceneFilterRule> GetRules();
    }

    public class DiscoveredPerformer
    {
        public string Name { get; set; }
        public string ForeignId { get; set; }
        public string TpdbId { get; set; }
        public string ImageUrl { get; set; }
        public string Gender { get; set; }
        public string Ethnicity { get; set; }

        // Local status, computed against current settings + rules.
        public bool IsBlocked { get; set; }
        public bool IsPurgeFlagged { get; set; }
        public bool IsFavorite { get; set; }
        public List<string> AllowedInRules { get; set; } = new List<string>();
    }

    public class DiscoverDisabledException : Exception
    {
        public DiscoverDisabledException()
            : base("Scene-filter discovery is disabled. Set WHISPARR_SCENE_FILTER_DISCOVER_ENABLED=true to enable.")
        {
        }
    }

    public class DiscoverRateLimitedException : Exception
    {
        public DiscoverRateLimitedException()
            : base("Scene-filter discovery rate limit exceeded. Wait a minute and retry.")
        {
        }
    }

    public class SceneFilterDiscoverService : ISceneFilterDiscoverService
    {
        public const string EnableEnvVar = "WHISPARR_SCENE_FILTER_DISCOVER_ENABLED";
        private const int MaxUpstreamSearchesPerWindow = 10;

        private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan RateWindow = TimeSpan.FromMinutes(1);

        private readonly ISearchForNewMovie _searchProxy;
        private readonly ISceneFilterSettingsService _settingsService;
        private readonly ISceneFilterRuleService _ruleService;
        private readonly bool _enabled;

        private readonly object _lock = new object();

        // Cache stores RAW upstream Performer rows only. Local status
        // (blocked/favorite/rule-allow) is computed fresh in Map() on every
        // request, so Block/Star are visible immediately and no cached
        // DiscoveredPerformer object is shared between requests.
        private readonly Dictionary<string, (List<Performer> Raw, DateTime ExpiryUtc)> _cache =
            new Dictionary<string, (List<Performer>, DateTime)>(StringComparer.Ordinal);
        private readonly Queue<DateTime> _upstreamCallsUtc = new Queue<DateTime>();

        public SceneFilterDiscoverService(ISearchForNewMovie searchProxy,
                                          ISceneFilterSettingsService settingsService,
                                          ISceneFilterRuleService ruleService,
                                          bool? enabledOverride = null)
        {
            _searchProxy = searchProxy;
            _settingsService = settingsService;
            _ruleService = ruleService;
            _enabled = enabledOverride ?? string.Equals(
                Environment.GetEnvironmentVariable(EnableEnvVar), "true", StringComparison.OrdinalIgnoreCase);
        }

        public bool IsEnabled => _enabled;

        public List<DiscoveredPerformer> Search(string term, int limit = 25)
        {
            EnsureEnabled();

            if (string.IsNullOrWhiteSpace(term))
            {
                return new List<DiscoveredPerformer>();
            }

            if (limit <= 0 || limit > 100)
            {
                limit = 25;
            }

            var cacheKey = term.Trim().ToLowerInvariant();
            List<Performer> raw = null;

            lock (_lock)
            {
                if (_cache.TryGetValue(cacheKey, out var cached) && DateTime.UtcNow < cached.ExpiryUtc)
                {
                    // Cache hit: serve without consuming rate budget, and
                    // Map() below recomputes local status from current state.
                    raw = cached.Raw;
                }
                else
                {
                    // Sliding-window rate limit over upstream calls only.
                    while (_upstreamCallsUtc.Count > 0 && DateTime.UtcNow - _upstreamCallsUtc.Peek() >= RateWindow)
                    {
                        _upstreamCallsUtc.Dequeue();
                    }

                    if (_upstreamCallsUtc.Count >= MaxUpstreamSearchesPerWindow)
                    {
                        throw new DiscoverRateLimitedException();
                    }

                    _upstreamCallsUtc.Enqueue(DateTime.UtcNow);
                }
            }

            if (raw == null)
            {
                raw = _searchProxy.SearchForNewPerformer(term.Trim());

                lock (_lock)
                {
                    // Prune expired entries on insert to bound growth.
                    var now = DateTime.UtcNow;
                    foreach (var expiredKey in _cache.Where(kv => now >= kv.Value.ExpiryUtc).Select(kv => kv.Key).ToList())
                    {
                        _cache.Remove(expiredKey);
                    }

                    _cache[cacheKey] = (raw, now.Add(CacheTtl));
                }
            }

            // Resolve local state once per Search, not once per row.
            var settings = _settingsService.GetSettings();
            var rules = _ruleService.GetAll();
            return raw.Select(p => Map(p, settings, rules)).Take(limit).ToList();
        }

        public void Block(string key)
        {
            EnsureEnabled();
            var normalized = NormalizeKey(key);
            if (string.IsNullOrEmpty(normalized))
            {
                return;
            }

            var settings = _settingsService.GetSettings();

            // NormalizeKillList preserves an existing PURGE flag and never
            // upgrades a deny-only entry: adding the key unflagged is exactly
            // Block's contract (PurgeOverride = FALSE by default).
            settings.KillList = SceneFilterSettingsResource.NormalizeKillList(
                (settings.KillList ?? new List<string>()).Concat(new[] { normalized }).ToList());
            _settingsService.Save(settings);
        }

        public void Unblock(string key)
        {
            EnsureEnabled();
            var normalized = NormalizeKey(key);
            if (string.IsNullOrEmpty(normalized))
            {
                return;
            }

            var settings = _settingsService.GetSettings();
            settings.KillList = SceneFilterSettingsResource.NormalizeKillList(
                (settings.KillList ?? new List<string>())
                    .Where(e => DecodeName(e) != normalized)
                    .ToList());
            _settingsService.Save(settings);
        }

        public void SetPurgeFlag(string key, bool purge, bool confirmed)
        {
            EnsureEnabled();

            if (!confirmed)
            {
                throw new InvalidOperationException(
                    "Enabling or changing the purge flag requires explicit confirmation (confirmed:true).");
            }

            var normalized = NormalizeKey(key);
            if (string.IsNullOrEmpty(normalized))
            {
                return;
            }

            var settings = _settingsService.GetSettings();
            var killList = settings.KillList ?? new List<string>();
            var present = killList.Any(e => DecodeName(e) == normalized);
            if (!present)
            {
                // Flagging a non-blocked performer is a Block first (deny-only
                // baseline), then the confirmed flag applies.
                Block(normalized);
                settings = _settingsService.GetSettings();
                killList = settings.KillList ?? new List<string>();
            }

            settings.KillList = killList.Select(e => DecodeName(e) == normalized
                ? (purge ? normalized + SceneFilterSettings.PurgeFlagSep + SceneFilterSettings.PurgeFlagSuffix : normalized)
                : e).ToList();
            _settingsService.Save(settings);
        }

        public void Star(string key, int? ruleId = null)
        {
            EnsureEnabled();
            var normalized = NormalizeKey(key);
            if (string.IsNullOrEmpty(normalized))
            {
                return;
            }

            // Validate the rule BEFORE any write: an unknown ruleId must not
            // leave a partial favorite behind (Star is atomic w.r.t. validation).
            //
            // ACCEPTED RESIDUAL (dgx CONCERN-1, Ron's ruling): Star is
            // validation-atomic but not write-atomic. FavoritePerformers is
            // saved before _ruleService.Save(rule) below, so a mid-write DB
            // fault between the two saves leaves the favorite persisted while
            // the rule allow is not applied. The failure direction is safe
            // (adds purge-protection, deletes nothing), the trigger is a rare
            // infra failure, and the two-row write matches every other write
            // path in the fork. Deliberately no transaction/rollback here.
            SceneFilterRule rule = null;
            if (ruleId.HasValue)
            {
                rule = _ruleService.Get(ruleId.Value);
                if (rule == null)
                {
                    throw new InvalidOperationException($"Scene-filter rule {ruleId.Value} not found.");
                }
            }

            var settings = _settingsService.GetSettings();
            settings.FavoritePerformers = SceneFilterSettingsResource.NormalizePerformerList(
                (settings.FavoritePerformers ?? new List<string>()).Concat(new[] { normalized }).ToList());
            _settingsService.Save(settings);

            if (rule != null)
            {
                rule.AllowedPerformers = SceneFilterSettingsResource.NormalizePerformerList(
                    (rule.AllowedPerformers ?? new List<string>()).Concat(new[] { normalized }).ToList());
                _ruleService.Save(rule);
            }
        }

        public void Unstar(string key)
        {
            EnsureEnabled();
            var normalized = NormalizeKey(key);
            if (string.IsNullOrEmpty(normalized))
            {
                return;
            }

            var settings = _settingsService.GetSettings();
            settings.FavoritePerformers = SceneFilterSettingsResource.NormalizePerformerList(
                (settings.FavoritePerformers ?? new List<string>())
                    .Where(v => SceneFilterSettingsResource.NormalizePerformerEntry(v) != normalized)
                    .ToList());
            _settingsService.Save(settings);
        }

        public List<SceneFilterRule> GetRules()
        {
            EnsureEnabled();
            return _ruleService.GetAll();
        }

        private void EnsureEnabled()
        {
            if (!_enabled)
            {
                throw new DiscoverDisabledException();
            }
        }

        internal static string NormalizeKey(string key) =>
            string.IsNullOrWhiteSpace(key) ? string.Empty : SceneFilterSettingsResource.NormalizePerformerEntry(key.Trim());

        private static string DecodeName(string entry)
        {
            var sep = entry.IndexOf(SceneFilterSettings.PurgeFlagSep, StringComparison.Ordinal);
            return sep >= 0 ? entry.Substring(0, sep) : entry;
        }

        private DiscoveredPerformer Map(Performer p, SceneFilterSettings settings, List<SceneFilterRule> rules)
        {
            var normalizedKey = NormalizeKey(string.IsNullOrWhiteSpace(p.ForeignId) ? p.Name : p.ForeignId);
            var normalizedName = NormalizeKey(p.Name);

            var killEntry = (settings.KillList ?? new List<string>())
                .FirstOrDefault(e => DecodeName(e) == normalizedKey || DecodeName(e) == normalizedName);
            var favoriteKeys = (settings.FavoritePerformers ?? new List<string>())
                .Select(v => SceneFilterSettingsResource.NormalizePerformerEntry(v)).ToHashSet(StringComparer.Ordinal);

            return new DiscoveredPerformer
            {
                Name = p.Name,
                ForeignId = p.ForeignId,
                TpdbId = p.TpdbId,
                ImageUrl = p.Images?.OfType<MediaCoverType>()
                    .FirstOrDefault(c => c.CoverType == MediaCoverTypes.Headshot)?.RemoteUrl
                    ?? p.Images?.OfType<MediaCoverType>().FirstOrDefault()?.RemoteUrl,
                Gender = p.Gender.ToString(),
                Ethnicity = p.Ethnicity?.ToString(),
                IsBlocked = killEntry != null,
                IsPurgeFlagged = killEntry != null && SceneFilterSettings.IsPurgeFlagged(killEntry),
                IsFavorite = favoriteKeys.Contains(normalizedKey) || favoriteKeys.Contains(normalizedName),
                AllowedInRules = rules
                    .Where(r => (r.AllowedPerformers ?? new List<string>())
                        .Any(v => SceneFilterSettingsResource.NormalizePerformerEntry(v) == normalizedKey
                               || SceneFilterSettingsResource.NormalizePerformerEntry(v) == normalizedName))
                    .Select(r => r.Name)
                    .ToList()
            };
        }
    }
}
