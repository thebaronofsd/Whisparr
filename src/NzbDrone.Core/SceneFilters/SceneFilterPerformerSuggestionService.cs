using System;
using System.Collections.Generic;
using System.Linq;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Movies.Credits;
using NzbDrone.Core.Movies.Performers;
using NzbDrone.Core.Parser;

namespace NzbDrone.Core.SceneFilters
{
    // Library-backed performer suggestions for the settings autocomplete.
    //
    // The user wants the favorites list (and the denied/exclusions list) to
    // auto-populate as they type, sourced from performers who actually appear in
    // the LOCAL library (scenes that have downloaded files) — not the full 2,600+
    // performer table. This service joins:
    // MovieFiles (local files) -> Movies -> Credits -> Performers
    // and returns the distinct performers present in those scenes, each with a
    // scene count, filtered by an optional search term.
    //
    // Empty term => the most frequent performers (top by scene count). This gives
    // a useful "popular in your library" list before the user types anything.
    public interface ISceneFilterPerformerSuggestionService
    {
        List<PerformerSuggestion> GetSuggestions(string term, int limit);
    }

    public class PerformerSuggestion
    {
        public string Name { get; set; }
        public string CleanName { get; set; }
        public string ForeignId { get; set; }
        public int SceneCount { get; set; }
    }

    public class SceneFilterPerformerSuggestionService : ISceneFilterPerformerSuggestionService
    {
        private readonly IMediaFileService _mediaFileService;
        private readonly IMovieRepository _movieRepository;
        private readonly ICreditRepository _creditRepository;
        private readonly IPerformerRepository _performerRepository;

        // the candidate join (files -> movies -> credits ->
        // performers) is expensive (full-table scans). The term filter is pure
        // in-memory work, so cache the FULL candidate list and serve keystrokes
        // from it. TTL bounds staleness; the frontend also debounces at 200ms.
        private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);
        private readonly object _cacheLock = new object();
        private List<PerformerSuggestion> _cachedCandidates;
        private DateTime _cacheExpiryUtc;

        public SceneFilterPerformerSuggestionService(IMediaFileService mediaFileService,
                                                     IMovieRepository movieRepository,
                                                     ICreditRepository creditRepository,
                                                     IPerformerRepository performerRepository)
        {
            _mediaFileService = mediaFileService;
            _movieRepository = movieRepository;
            _creditRepository = creditRepository;
            _performerRepository = performerRepository;
        }

        public List<PerformerSuggestion> GetSuggestions(string term, int limit)
        {
            if (limit <= 0 || limit > 100)
            {
                limit = 25;
            }

            var candidates = GetCachedCandidates();
            var normalizedTerm = term?.Trim().ToLowerInvariant() ?? string.Empty;

            IEnumerable<PerformerSuggestion> results = candidates;
            if (normalizedTerm.Length > 0)
            {
                results = results.Where(p =>
                    (p.Name ?? string.Empty).ToLowerInvariant().Contains(normalizedTerm) ||
                    (p.CleanName ?? string.Empty).ToLowerInvariant().Contains(normalizedTerm));
            }

            // Most frequent first, then alphabetical.
            return results
                .OrderByDescending(r => r.SceneCount)
                .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
                .ToList();
        }

        // Cached candidate list (term-filtering happens per-request, not here).
        private List<PerformerSuggestion> GetCachedCandidates()
        {
            lock (_cacheLock)
            {
                if (_cachedCandidates != null && DateTime.UtcNow < _cacheExpiryUtc)
                {
                    return _cachedCandidates;
                }

                _cachedCandidates = BuildCandidates();
                _cacheExpiryUtc = DateTime.UtcNow.Add(CacheTtl);
                return _cachedCandidates;
            }
        }

        private List<PerformerSuggestion> BuildCandidates()
        {
            // 1. Scenes that have at least one local file.
            var files = _mediaFileService.GetAllMovieFiles();
            var movieIdsWithFiles = files.Select(f => f.MovieId).Distinct().ToList();
            if (movieIdsWithFiles.Count == 0)
            {
                return new List<PerformerSuggestion>();
            }

            // 2. Those scenes' metadata ids (credits are keyed by metadata id).
            var movies = _movieRepository.FindByIds(movieIdsWithFiles).ToList();
            var metadataIdSet = movies
                .Where(m => m.MovieMetadataId > 0)
                .Select(m => m.MovieMetadataId)
                .ToHashSet();

            if (metadataIdSet.Count == 0)
            {
                return new List<PerformerSuggestion>();
            }

            // 3. All credits, filtered to scenes-with-files. Count scenes per
            // performer (distinct metadata id) for popularity ordering.
            var allCredits = _creditRepository.All();
            var relevant = allCredits
                .Where(c => metadataIdSet.Contains(c.MovieMetadataId))
                .GroupBy(c => c.PerformerForeignId ?? c.Performer?.Name ?? string.Empty)
                .Where(g => !string.IsNullOrEmpty(g.Key))
                .Select(g => new
                {
                    Key = g.Key,
                    SceneCount = g.Select(c => c.MovieMetadataId).Distinct().Count()
                })
                .ToList();

            if (relevant.Count == 0)
            {
                return new List<PerformerSuggestion>();
            }

            // 4. Resolve performer records (name + foreign id) for the keys.
            // Keys are foreign ids where available; resolve those in bulk via
            // the foreign-id lookup, and name-only keys via clean-name exact.
            var allForeignIds = _performerRepository.AllPerformerForeignIds()
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToList();
            var performersByForeignId = _performerRepository
                .FindByForeignIds(allForeignIds)
                .ToLookup(p => p.ForeignId, StringComparer.Ordinal);

            var results = new List<PerformerSuggestion>();

            foreach (var rel in relevant)
            {
                Performer performer = null;

                // Try foreign-id resolution first (keys that look like ids).
                if (!string.IsNullOrWhiteSpace(rel.Key) &&
                    performersByForeignId[rel.Key].FirstOrDefault() is { } byId)
                {
                    performer = byId;
                }
                else if (!string.IsNullOrWhiteSpace(rel.Key))
                {
                    // Name-only key: canonical clean-name exact lookup.
                    var cleanKey = rel.Key.CleanMovieTitle();
                    if (!string.IsNullOrEmpty(cleanKey))
                    {
                        performer = _performerRepository.FindByCleanNameExact(cleanKey);
                    }
                }

                if (performer == null)
                {
                    continue;
                }

                var displayName = performer.Name ?? performer.CleanName;
                if (string.IsNullOrWhiteSpace(displayName))
                {
                    continue;
                }

                results.Add(new PerformerSuggestion
                {
                    Name = displayName,
                    CleanName = performer.CleanName,
                    ForeignId = performer.ForeignId,
                    SceneCount = rel.SceneCount
                });
            }

            return results;
        }
    }
}
