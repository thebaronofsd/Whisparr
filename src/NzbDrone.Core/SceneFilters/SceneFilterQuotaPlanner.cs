using System;
using System.Collections.Generic;
using System.Linq;

namespace NzbDrone.Core.SceneFilters
{
    // F5 library-quota planner: a PURE function over title snapshots. It plans
    // evictions; it never deletes. The PurgeService wires it only into the
    // attended preview-confirm path (never the unattended TaskManager path,
    // never directly from a delete loop).
    //
    // Safety shape (packet §F5 v3):
    // - BREAKER: threshold = max(MassDeleteAbsolute=50, scanned*25/100),
    //   mirroring SceneFilterScrubber. Exceeding it refuses the whole plan —
    //   never partial-executes.
    // - PROTECTION PRECEDENCE: PurgeOverride-kill (evictable) > favorites /
    //   PurgeExemptGenres / QuotaExempt* (shield) > oldest-first candidate.
    //   Non-override kill-list entries neither protect nor evict.
    // - Unknown size (no files, or all file sizes <= 0): kept + reported,
    //   never evicted.
    // - Titles cap is SOFT (Q3): over-quota produces a warning, not a block.
    public static class SceneFilterQuotaPlanner
    {
        public const int MassDeletePercent = 25;
        public const int MassDeleteAbsolute = 50;
        public const double BytesPerGb = 1073741824.0;

        public class QuotaTitle
        {
            public int Id { get; set; }
            public string Title { get; set; } = "";
            public DateTime Added { get; set; }
            public List<string> Genres { get; set; } = new ();
            public List<string> PerformerKeys { get; set; } = new (); // normalized names + lowercased foreign ids
            public bool HasFiles { get; set; }
            public bool CreditsUnresolvable { get; set; } // fail-closed: metadata/credits missing or unresolvable
            public long? TotalSizeBytes { get; set; } // null = unknown size
        }

        public class QuotaPlan
        {
            public List<int> EvictionIds { get; set; } = new ();
            public List<string> EvictedTitles { get; set; } = new ();
            public List<string> ProtectedTitles { get; set; } = new ();
            public List<string> UnknownSizeTitles { get; set; } = new ();
            public List<string> UnknownAddedTitles { get; set; } = new ();
            public List<string> UnresolvableCreditsTitles { get; set; } = new ();
            public bool BreakerRefused { get; set; }
            public string BreakerReason { get; set; }
            public string Warning { get; set; }
            public int Scanned { get; set; }
            public int CandidateCount { get; set; }
            public int BreakerThreshold { get; set; }
        }

        public static QuotaPlan Plan(SceneFilterSettings settings, List<QuotaTitle> titles)
        {
            var plan = new QuotaPlan { Scanned = titles?.Count ?? 0 };
            if (settings == null || !settings.QuotaEnabled || titles == null)
            {
                return plan;
            }

            var favorites = NormSet(settings.FavoritePerformers);
            var purgeExemptGenres = NormList(settings.PurgeExemptGenres);
            var quotaExemptGenres = NormList(settings.QuotaExemptGenres);
            var quotaExemptPerformers = NormSet(settings.QuotaExemptPerformers);
            var quotaExemptTitles = (settings.QuotaExemptTitles ?? new List<string>())
                .Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList();

            // PurgeOverride-kill set: the purge-flagged subset of KillList.
            var purgeOverride = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in settings.KillList ?? new List<string>())
            {
                if (SceneFilterSettings.IsPurgeFlagged(entry))
                {
                    var sep = entry.IndexOf(SceneFilterSettings.PurgeFlagSep, StringComparison.Ordinal);
                    var name = entry.Substring(0, sep);
                    if (name.Length > 0)
                    {
                        purgeOverride.Add(SceneFilterEvaluator.NormalizeName(name));
                    }
                }
            }

            bool HasPerformer(QuotaTitle t, HashSet<string> set) =>
                (t.PerformerKeys ?? new List<string>()).Any(k => set.Contains(SceneFilterEvaluator.NormalizeName(k)));

            bool GenreHit(List<string> genres, List<string> targets) =>
                genres != null && targets.Any(target => genres.Any(g =>
                    !string.IsNullOrWhiteSpace(g) && SceneFilterEvaluator.GenreMatches(g.Trim().ToLowerInvariant(), target)));

            var candidates = new List<QuotaTitle>();
            foreach (var t in titles)
            {
                // 0. Absolute keep/report guards — run BEFORE any candidate
                // insertion (including PurgeOverride). Unknown size shields even
                // a PurgeOverride-kill title (packet §F5:280).
                if (!t.HasFiles || !t.TotalSizeBytes.HasValue || t.TotalSizeBytes.Value <= 0)
                {
                    plan.UnknownSizeTitles.Add(t.Title);
                    continue;
                }

                if (t.Added == default || t.Added == DateTime.MinValue)
                {
                    plan.UnknownAddedTitles.Add(t.Title);
                    continue;
                }

                if (t.CreditsUnresolvable)
                {
                    plan.UnresolvableCreditsTitles.Add(t.Title);
                    continue;
                }

                // 1. PurgeOverride-kill: evictable regardless of protections.
                if (HasPerformer(t, purgeOverride))
                {
                    candidates.Add(t);
                    continue;
                }

                // 2. Protections shield.
                if (HasPerformer(t, favorites) || HasPerformer(t, quotaExemptPerformers) ||
                    GenreHit(t.Genres, purgeExemptGenres) || GenreHit(t.Genres, quotaExemptGenres) ||
                    (t.Title != null && quotaExemptTitles.Any(p => t.Title.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0)))
                {
                    plan.ProtectedTitles.Add(t.Title);
                    continue;
                }

                candidates.Add(t);
            }

            // Oldest-first (Q4). Unknown Added (default) sorts first only when
            // it is the real anchor; callers pass Movie.Added as-is.
            candidates.Sort((a, b) => a.Added.CompareTo(b.Added));
            plan.CandidateCount = candidates.Count;

            // Determine how many oldest candidates to evict to satisfy caps.
            var remaining = candidates.ToList();
            var evict = new List<QuotaTitle>();
            if (settings.QuotaMaxTitles.HasValue)
            {
                var excess = Math.Max(0, plan.Scanned - settings.QuotaMaxTitles.Value);
                evict.AddRange(remaining.Take(excess));
                remaining = remaining.Skip(excess).ToList();
            }

            if (settings.QuotaMaxSizeGb.HasValue)
            {
                var capBytes = settings.QuotaMaxSizeGb.Value * BytesPerGb;
                var knownTotal = titles.Where(t => t.TotalSizeBytes.HasValue && t.TotalSizeBytes.Value > 0)
                    .Sum(t => (double)t.TotalSizeBytes.Value);

                // FIX-7: if protected/kept bytes alone exceed the cap, the GB
                // target is unreachable — evict nothing on the GB axis (titles
                // cap above still applies).
                var candidateKnown = candidates.Where(t => t.TotalSizeBytes.HasValue && t.TotalSizeBytes.Value > 0)
                    .Sum(t => (double)t.TotalSizeBytes.Value);
                var protectedBytes = knownTotal - candidateKnown;
                if (protectedBytes > capBytes)
                {
                    plan.Warning = $"Quota GB cap unreachable: protected titles alone use {protectedBytes / BytesPerGb:0.0} GB, above the {settings.QuotaMaxSizeGb.Value} GB cap. No GB-axis evictions.";
                }
                else
                {
                // Size freed by already-selected evictions counts.
                var freed = evict.Where(t => t.TotalSizeBytes.HasValue).Sum(t => (double)t.TotalSizeBytes.Value);
                var still = knownTotal - freed;
                foreach (var c in remaining.Where(t => t.TotalSizeBytes.HasValue && t.TotalSizeBytes.Value > 0))
                {
                    if (still <= capBytes)
                    {
                        break;
                    }

                    evict.Add(c);
                    still -= c.TotalSizeBytes.Value;
                }
                }
            }

            // Re-sort the final eviction set oldest-first (caps may have
            // appended in two passes).
            evict = evict.OrderBy(t => t.Added).ToList();

            // BREAKER: refuse the whole plan, execute none.
            plan.BreakerThreshold = Math.Max(MassDeleteAbsolute, plan.Scanned * MassDeletePercent / 100);
            if (evict.Count > plan.BreakerThreshold)
            {
                plan.BreakerRefused = true;
                plan.BreakerReason =
                    $"Quota eviction refused: {evict.Count} titles exceed the mass-delete breaker " +
                    $"threshold of {plan.BreakerThreshold} (max({MassDeleteAbsolute}, {MassDeletePercent}% of {plan.Scanned} scanned)). " +
                    $"No titles were evicted. Raise the quota or trim manually.";
                plan.Warning = BuildOvershootWarning(settings, titles);
                return plan;
            }

            plan.EvictionIds = evict.Select(t => t.Id).ToList();
            plan.EvictedTitles = evict.Select(t => t.Title).ToList();

            // SOFT (Q3): over-quota is warned about, never blocked. Warn when
            // the cap is still exceeded after eviction (e.g. protections held
            // the rest) or when evictions were needed at all.
            if ((evict.Count > 0 || IsOverQuota(settings, titles)) && string.IsNullOrEmpty(plan.Warning))
            {
                plan.Warning = BuildOvershootWarning(settings, titles)
                               ?? $"Library over quota ({plan.Scanned} titles); quota eviction is warn-and-continue (Q3=SOFT).";
            }

            return plan;
        }

        private static bool IsOverQuota(SceneFilterSettings s, List<QuotaTitle> titles)
        {
            if (s.QuotaMaxTitles.HasValue && titles.Count > s.QuotaMaxTitles.Value)
            {
                return true;
            }

            if (s.QuotaMaxSizeGb.HasValue)
            {
                var total = titles.Where(t => t.TotalSizeBytes.HasValue && t.TotalSizeBytes.Value > 0)
                    .Sum(t => (double)t.TotalSizeBytes.Value);
                return total > s.QuotaMaxSizeGb.Value * BytesPerGb;
            }

            return false;
        }

        private static string BuildOvershootWarning(SceneFilterSettings s, List<QuotaTitle> titles)
        {
            double? pct = null;
            if (s.QuotaMaxTitles.HasValue && s.QuotaMaxTitles.Value > 0 && titles.Count > s.QuotaMaxTitles.Value)
            {
                pct = (titles.Count - s.QuotaMaxTitles.Value) * 100.0 / s.QuotaMaxTitles.Value;
            }

            if (s.QuotaMaxSizeGb.HasValue && s.QuotaMaxSizeGb.Value > 0)
            {
                var totalGb = titles.Where(t => t.TotalSizeBytes.HasValue && t.TotalSizeBytes.Value > 0)
                    .Sum(t => (double)t.TotalSizeBytes.Value) / BytesPerGb;
                if (totalGb > s.QuotaMaxSizeGb.Value)
                {
                    var gbPct = (totalGb - s.QuotaMaxSizeGb.Value) * 100.0 / s.QuotaMaxSizeGb.Value;
                    pct = pct.HasValue ? Math.Max(pct.Value, gbPct) : gbPct;
                }
            }

            return pct.HasValue
                ? $"library {pct.Value:0}% over quota; enable purge or trim."
                : null;
        }

        private static HashSet<string> NormSet(IEnumerable<string> values) =>
            new ((values ?? new List<string>()).Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => SceneFilterEvaluator.NormalizeName(v))
                .Where(k => k.Length > 0), StringComparer.Ordinal);

        private static List<string> NormList(IEnumerable<string> values) =>
            (values ?? new List<string>()).Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => v.Trim().ToLowerInvariant()).Distinct().ToList();
    }
}
