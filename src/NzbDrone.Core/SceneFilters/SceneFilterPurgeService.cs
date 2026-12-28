#pragma warning disable IDE0005
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Movies.Credits;
using NzbDrone.Core.Movies.Performers;
using NzbDrone.Core.SceneFilters.Commands;

namespace NzbDrone.Core.SceneFilters
{
    // Favorites-based library purge (age curation) — HARDENED.
    //
    // Goal: keep the library fresh and curated. A scene whose file has been in the
    // library longer than PurgeAfterMonths AND contains none of the FavoritePerformers
    // is deleted: its files from disk, its scene record, and an import exclusion.
    //
    // Decision order (each a hard gate):
    // 0. Override performers ("kill list") — if ANY present, PURGE regardless of
    // everything else (age gate still applies). Strongest delete signal.
    // 1. PurgeExemptGenres — seasonal/holiday content is never purged (but an
    // override match beats this exemption).
    // 2. FavoritePerformers — any scene containing a favorite is kept.
    // 3. Otherwise, if old enough → purge.
    //
    // SAFETY (fixes):
    // - FAIL CLOSED: missing metadata, missing/unresolvable credits, or unknown
    // age ⇒ KEEP (never delete on incomplete information). Mirrors the strict
    // "reject if credits don't resolve cleanly" doctrine.
    // - FILE-LEVEL deletion via IDeleteMediaFiles.DeleteMovieFile (never recycles
    // a folder), plus a full-library path validation that refuses parent/
    // shared paths — the old DeleteMovies(deleteFiles:true) folder-recycle path
    // had a dead safety guard and could wipe sibling scenes.
    // - PREVIEW BINDING: a dry run mints a PreviewId over the exact movie-id set +
    // settings hash; a real run must present that id and is refused if settings
    // changed or a target no longer qualifies. Confirm can only delete a subset
    // of what the human reviewed.
    // - SINGLE-FLIGHT: an Interlocked guard serializes purge runs (manual vs scheduled).
    // - AGE CLOCK: uses the stable scene-level Movie.Added (not per-file DateAdded,
    // which resets on file replacement); unknown age ⇒ keep.

    public enum PurgeDecision
    {
        Purge,
        PurgeViaOverride,
        KeepFavorite,
        KeepExemptGenre,
        SkipNoMetadata,
        SkipNoCredits,
        SkipUnresolvedCredits,
        SkipUnknownAge,
    }

    public class PurgeReport
    {
        public int FilesScanned { get; set; }
        public int ScenesEligible { get; set; } // age-eligible (old) scenes examined
        public int KeptFavorite { get; set; } // contains a favorite
        public int KeptExemptGenre { get; set; } // seasonal/holiday exemption
        public int PurgedOverride { get; set; } // killed by the override list
        public int WouldPurge { get; set; } // scenes matching purge criteria
        public int Purged { get; set; } // actually deleted (real runs only)
        public int Errors { get; set; } // evaluation errors (surfaced in UI)
        public int SkippedNoMetadata { get; set; } // fail-closed: no metadata
        public int SkippedNoCredits { get; set; } // fail-closed: no credits
        public int SkippedUnresolvedCredits { get; set; } // fail-closed: credits unresolvable
        public int SkippedUnknownAge { get; set; } // fail-closed: age unknown
        public int BlockedPath { get; set; } // refused: unsafe/shared/root path
        public int SkippedNoFiles { get; set; } // fail-closed: eligible but no file rows (pending import)
        public int SkippedIdentityChanged { get; set; } // real run only: row identity changed under the id between re-read and delete — replacement survived
        public bool DryRun { get; set; }
        public string PreviewId { get; set; } // run token (set on dry run)
        public string SettingsHash { get; set; }
        public bool AlreadyRunning { get; set; } // single-flight refusal
        public string RefusalReason { get; set; } // why a real run was refused
        public List<int> MovieIds { get; set; } = new (); // exact reviewed set
        public List<string> PurgedTitles { get; set; } = new ();
        public List<string> ExemptTitles { get; set; } = new ();
        public List<string> FavoriteTitles { get; set; } = new ();
        public List<string> OverrideTitles { get; set; } = new ();
        public List<string> BlockedPathTitles { get; set; } = new ();

        // F5 quota (attended preview-confirm only; never the unattended path).
        public int QuotaScanned { get; set; }
        public int QuotaWouldEvict { get; set; }
        public int QuotaEvicted { get; set; }
        public bool QuotaBreakerRefused { get; set; }
        public string QuotaWarning { get; set; }
        public List<string> QuotaUnknownSizeTitles { get; set; } = new ();
        public List<string> QuotaProtectedTitles { get; set; } = new ();
        public List<string> QuotaUnknownAddedTitles { get; set; } = new ();
        public List<string> QuotaUnresolvableCreditsTitles { get; set; } = new ();
        public int QuotaFilesScanned { get; set; } // distinct from age-path FilesScanned meaning
        public string QuotaNote { get; set; } // e.g. quota-only dispatch surfacing
    }

    public interface ISceneFilterPurgeService
    {
        PurgeReport Purge(bool dryRun = false, string previewId = null);

        // Attended-only variant (API manual trigger). When quota is enabled
        // the quota planner runs instead of the age purge; the unattended
        // TaskManager path uses the 2-arg overload and never evicts for quota.
        PurgeReport PurgeAttended(bool dryRun = false, string previewId = null);
    }

    public class SceneFilterPurgeService : ISceneFilterPurgeService, IExecute<SceneFilterPurgeCommand>
    {
        private const int PreviewTtlMinutes = 15;
        private const int MaxPreviewTitles = 500;
        private const int MaxListedTitles = 30;

        private readonly IMovieService _movieService;
        private readonly IMovieRepository _movieRepository;
        private readonly IMovieMetadataRepository _metadataRepository;
        private readonly ICreditService _creditService;
        private readonly IPerformerRepository _performerRepository;
        private readonly IMediaFileService _mediaFileService;
        private readonly IDeleteMediaFiles _deleteMediaFiles;
        private readonly ISceneFilterSettingsService _settingsService;
        private readonly ISceneFilterRuleService _ruleService;
        private readonly Logger _logger;

        // In-memory preview store binding a confirm to an exact reviewed set.
        // Lost on restart (acceptable — the operator re-scans); per-process is fine
        // for a single-instance app.
        private readonly ConcurrentDictionary<string, PreviewEntry> _previews = new ();

        // Single-flight guard: 0 = idle, 1 = running.
        private int _running;

        private class PreviewEntry
        {
            public List<int> MovieIds = new ();
            public string SettingsHash = "";
            public DateTime CreatedUtc;

            // bind the FILE SET too, not just movie ids.
            // movieId -> the file ids that existed at scan time. Confirm deletes
            // ONLY these files and refuses a scene whose file set grew (a new
            // import landing between scan and confirm must not be
            // deleted unreviewed).
            public Dictionary<int, HashSet<int>> FileIdsByMovie = new ();

            // movieId -> fileId -> (Size, RelativePath) at scan time. Confirm
            // refuses a title whose previewed files were replaced in place
            // (same id, different size/path) — the id-only guard misses that.
            public Dictionary<int, Dictionary<int, FileFingerprint>> FileFingerprintsByMovie = new ();

            public sealed class FileFingerprint
            {
                public long Size;
                public string RelativePath;
            }

            public bool IsQuota; // F5: preview minted by the quota planner
        }

        public SceneFilterPurgeService(IMovieService movieService,
                                       IMovieRepository movieRepository,
                                       IMovieMetadataRepository metadataRepository,
                                       ICreditService creditService,
                                       IPerformerRepository performerRepository,
                                       IMediaFileService mediaFileService,
                                       IDeleteMediaFiles deleteMediaFiles,
                                       ISceneFilterSettingsService settingsService,
                                       Logger logger,
                                       ISceneFilterRuleService ruleService = null)
        {
            _movieService = movieService;
            _movieRepository = movieRepository;
            _metadataRepository = metadataRepository;
            _creditService = creditService;
            _performerRepository = performerRepository;
            _mediaFileService = mediaFileService;
            _deleteMediaFiles = deleteMediaFiles;
            _settingsService = settingsService;
            _logger = logger;
            _ruleService = ruleService;
        }

        public PurgeReport Purge(bool dryRun = false, string previewId = null)
        {
            // Unattended / legacy entry: age purge only. Quota eviction is
            // manual-only (F5) and rides PurgeAttended.
            return PurgeCoreInternal(report: new PurgeReport { DryRun = dryRun }, dryRun, previewId, attended: false);
        }

        public PurgeReport PurgeAttended(bool dryRun = false, string previewId = null)
        {
            return PurgeCoreInternal(report: new PurgeReport { DryRun = dryRun }, dryRun, previewId, attended: true);
        }

        private PurgeReport PurgeCoreInternal(PurgeReport report, bool dryRun, string previewId, bool attended)
        {
            if (Interlocked.Exchange(ref _running, 1) == 1)
            {
                report.AlreadyRunning = true;
                report.RefusalReason = "A purge is already running; try again when it finishes.";
                _logger.Warn("Scene filter purge: refused — another purge is already running.");
                return report;
            }

            try
            {
                if (attended)
                {
                    var s = _settingsService.GetSettings();
                    if (s.Enabled && s.QuotaEnabled)
                    {
                        report.QuotaNote = "quota active; manual age-purge suspended while QuotaEnabled";
                        return QuotaPurgeCore(report, dryRun, previewId);
                    }
                }

                return PurgeCore(report, dryRun, previewId);
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        }

        // F5 quota path — ATTENDED ONLY (called solely from PurgeAttended).
        // Decoupled from FavoritePerformers / age rails; protected by the
        // planner breaker + this preview-token + settings-hash gate.
        private PurgeReport QuotaPurgeCore(PurgeReport report, bool dryRun, string previewId)
        {
            var settings = _settingsService.GetSettings();
            if (!settings.Enabled || !settings.QuotaEnabled)
            {
                report.RefusalReason = "Scene filter or quota is disabled.";
                return report;
            }

            if (!dryRun && !settings.PurgeEnabled)
            {
                // PurgeEnabled is the master kill-switch: real eviction refused,
                // but a dry-run scan below still reports. Build inputs first so
                // the report is populated, then refuse before any token work.
                var snapshotOff = BuildQuotaInputs();
                var planOff = SceneFilterQuotaPlanner.Plan(settings, snapshotOff.Titles);
                report.QuotaScanned = planOff.Scanned;
                report.QuotaWouldEvict = planOff.EvictionIds.Count;
                report.QuotaWarning = planOff.Warning ?? "Purge is disabled (PurgeEnabled=false); quota eviction refused — dry-run scan only.";
                report.QuotaUnknownSizeTitles = planOff.UnknownSizeTitles;
                report.QuotaProtectedTitles = planOff.ProtectedTitles;
                report.RefusalReason = "Purge is disabled (PurgeEnabled=false) — quota eviction refused.";
                return report;
            }

            PreviewEntry preview = null;
            if (!dryRun)
            {
                if (string.IsNullOrWhiteSpace(previewId))
                {
                    report.RefusalReason = "A real quota purge requires a preview id from a dry-run scan. Run a scan first.";
                    return report;
                }

                if (!_previews.TryRemove(previewId, out preview) || preview == null || !preview.IsQuota ||
                    (DateTime.UtcNow - preview.CreatedUtc).TotalMinutes > PreviewTtlMinutes)
                {
                    report.RefusalReason = "Preview expired or not found — run a fresh scan before confirming.";
                    return report;
                }
            }

            var snapshot = BuildQuotaInputs();
            var inputs = snapshot.Titles;
            var plan = SceneFilterQuotaPlanner.Plan(settings, inputs);
            report.QuotaScanned = plan.Scanned;
            report.QuotaWouldEvict = plan.EvictionIds.Count;
            report.QuotaWarning = plan.Warning;
            report.QuotaUnknownSizeTitles = plan.UnknownSizeTitles;
            report.QuotaProtectedTitles = plan.ProtectedTitles;
            report.QuotaFilesScanned = inputs.Sum(t => t.HasFiles ? 1 : 0);
            report.QuotaUnknownAddedTitles = plan.UnknownAddedTitles;
            report.QuotaUnresolvableCreditsTitles = plan.UnresolvableCreditsTitles;
            if (!settings.QuotaMaxTitles.HasValue && !settings.QuotaMaxSizeGb.HasValue)
            {
                report.QuotaNote = string.IsNullOrEmpty(report.QuotaNote) ? "quotas are enabled but no cap is set" : report.QuotaNote + "; quotas are enabled but no cap is set";
                report.QuotaWarning = report.QuotaWarning ?? "quotas are enabled but no cap is set";
            }

            if (plan.BreakerRefused)
            {
                report.QuotaBreakerRefused = true;
                report.RefusalReason = plan.BreakerReason;
                report.QuotaWarning = plan.Warning;
                return report;
            }

            var settingsHash = ComputeSettingsHash(settings);
            if (dryRun)
            {
                var newPreviewId = Guid.NewGuid().ToString("N");
                PrunePreviews();
                _previews[newPreviewId] = new PreviewEntry
                {
                    MovieIds = plan.EvictionIds.ToList(),
                    SettingsHash = settingsHash,
                    CreatedUtc = DateTime.UtcNow,
                    IsQuota = true,
                    FileIdsByMovie = BuildQuotaFileIdsFromSnapshot(snapshot.FilesByMovie, plan.EvictionIds),
                    FileFingerprintsByMovie = BuildQuotaFileFingerprintsFromSnapshot(snapshot.FilesByMovie, plan.EvictionIds)
                };
                report.PreviewId = newPreviewId;
                report.SettingsHash = settingsHash;
                report.MovieIds = plan.EvictionIds.ToList();
                _logger.Info("Scene filter quota (DRY RUN): would evict {0} of {1} scanned ({2} protected, {3} unknown-size). PreviewId={4}",
                    plan.EvictionIds.Count,
                    plan.Scanned,
                    plan.ProtectedTitles.Count,
                    plan.UnknownSizeTitles.Count,
                    newPreviewId);
                return report;
            }

            if (preview == null)
            {
                report.RefusalReason = "Preview expired or not found — run a fresh scan before confirming.";
                return report;
            }

            try
            {
                if (preview.SettingsHash != settingsHash)
                {
                    report.RefusalReason = "Settings changed since the scan — run a fresh scan before confirming.";
                    return report;
                }

                // Re-plan fresh and intersect with the reviewed set.
                var reviewSet = preview.MovieIds.Where(plan.EvictionIds.Contains).ToList();
                var allMoviePaths = _movieRepository.All()
                    .Where(m => !string.IsNullOrWhiteSpace(m.Path))
                    .ToDictionary(m => m.Id, m => m.Path);
                var deleted = 0;
                foreach (var movieId in reviewSet)
                {
                    try
                    {
                    if (ComputeSettingsHash(_settingsService.GetSettings()) != preview.SettingsHash)
                    {
                        report.RefusalReason = "Settings changed during the run — remaining titles were not evicted.";
                        break;
                    }

                    var movie = _movieRepository.Find(movieId);
                    if (movie == null)
                    {
                        continue;
                    }

                    if (!IsPathSafeToDelete(movie.Path, movieId, allMoviePaths, report))
                    {
                        continue;
                    }

                    if (!preview.FileIdsByMovie.TryGetValue(movie.Id, out var previewedIds))
                    {
                        report.Errors++;
                        continue;
                    }

                    var currentFiles = _mediaFileService.GetFilesByMovie(movie.Id);
                    if (currentFiles.Select(f => f.Id).Any(id => !previewedIds.Contains(id)))
                    {
                        report.Errors++;
                        continue;
                    }

                    // Same-ID replacement guard: previewed files must still match
                    // their scan-time size + relative path.
                    if (preview.FileFingerprintsByMovie.TryGetValue(movie.Id, out var fingerprints))
                    {
                        var changed = fingerprints.Any(kv =>
                        {
                            var current = currentFiles.FirstOrDefault(f => f.Id == kv.Key);
                            return current == null || current.Size != kv.Value.Size ||
                                !string.Equals(current.RelativePath, kv.Value.RelativePath, StringComparison.Ordinal);
                        });
                        if (changed)
                        {
                            report.Errors++;
                            continue;
                        }
                    }

                    if (!DeleteSceneFilesAndRecord(movie, previewedIds))
                    {
                        report.SkippedIdentityChanged++;
                        continue;
                    }

                    deleted++;
                    }
                    catch (Exception ex)
                    {
                        report.Errors++;
                        _logger.Error("Scene filter quota: failed to evict title {0}: {1}", movieId, ex.Message);
                    }
                }

                report.QuotaEvicted = deleted;
                report.Purged = deleted;
                return report;
            }
            finally
            {
                _previews.TryRemove(previewId, out _);
            }
        }

        private sealed class QuotaSnapshot
        {
            public List<SceneFilterQuotaPlanner.QuotaTitle> Titles { get; set; } = new ();
            public Dictionary<int, List<MovieFile>> FilesByMovie { get; set; } = new ();
        }

        // Single file snapshot: the same GetAllMovieFiles() read sizes the plan
        // and binds the token's file set — no second snapshot can drift.
        private QuotaSnapshot BuildQuotaInputs()
        {
            var allFiles = _mediaFileService.GetAllMovieFiles();
            var filesByMovie = allFiles.GroupBy(f => f.MovieId).ToDictionary(g => g.Key, g => g.ToList());
            var movies = _movieRepository.All().ToList();
            var metadataIds = movies.Where(m => m.MovieMetadataId > 0).Select(m => m.MovieMetadataId).Distinct().ToList();
            var metadataLookup = metadataIds.Count == 0
                ? new Dictionary<int, MovieMetadata>()
                : _metadataRepository.Get(metadataIds).ToDictionary(m => m.Id);
            var result = new List<SceneFilterQuotaPlanner.QuotaTitle>();
            foreach (var movie in movies)
            {
                var keys = new List<string>();
                var creditsUnresolvable = false;
                if (movie.MovieMetadataId <= 0 || !metadataLookup.TryGetValue(movie.MovieMetadataId, out var meta))
                {
                    creditsUnresolvable = true; // fail closed: no metadata
                }
                else
                {
                    List<Credit> credits = null;
                    try
                    {
                        credits = _creditService.GetAllCreditsForMovieMetadataRaw(meta.Id);
                    }
                    catch
                    {
                        credits = null;
                    }

                    if (credits == null || credits.Count == 0 || !CreditsAllResolve(credits))
                    {
                        creditsUnresolvable = true; // fail closed: no/unresolvable credits
                    }
                    else
                    {
                        foreach (var credit in credits)
                        {
                            if (!string.IsNullOrWhiteSpace(credit.Performer?.Name))
                            {
                                keys.Add(SceneFilterEvaluator.NormalizeName(credit.Performer.Name));
                            }

                            if (!string.IsNullOrWhiteSpace(credit.PerformerForeignId))
                            {
                                keys.Add(credit.PerformerForeignId.ToLowerInvariant());
                            }
                        }
                    }
                }

                filesByMovie.TryGetValue(movie.Id, out var files);
                result.Add(new SceneFilterQuotaPlanner.QuotaTitle
                {
                    Id = movie.Id,
                    Title = movie.Title,
                    Added = movie.Added,
                    Genres = metadataLookup.TryGetValue(movie.MovieMetadataId, out var md) ? md.Genres : new List<string>(),
                    PerformerKeys = keys,
                    HasFiles = files != null && files.Count > 0,
                    CreditsUnresolvable = creditsUnresolvable,
                    TotalSizeBytes = files == null || files.Count == 0 ? (long?)null : files.Sum(f => f.Size)
                });
            }

            return new QuotaSnapshot { Titles = result, FilesByMovie = filesByMovie };
        }

        private Dictionary<int, HashSet<int>> BuildQuotaFileIdsFromSnapshot(Dictionary<int, List<MovieFile>> filesByMovie, List<int> movieIds)
        {
            return filesByMovie.Where(kv => movieIds.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value.Select(f => f.Id).ToHashSet());
        }

        private Dictionary<int, Dictionary<int, PreviewEntry.FileFingerprint>> BuildQuotaFileFingerprintsFromSnapshot(Dictionary<int, List<MovieFile>> filesByMovie, List<int> movieIds)
        {
            return filesByMovie.Where(kv => movieIds.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value.ToDictionary(f => f.Id, f => new PreviewEntry.FileFingerprint { Size = f.Size, RelativePath = f.RelativePath }));
        }

        private PurgeReport PurgeCore(PurgeReport report, bool dryRun, string previewId)
        {
            var settings = _settingsService.GetSettings();

            if (!settings.Enabled || !settings.PurgeEnabled)
            {
                _logger.Info("Scene filter purge: disabled, skipping.");
                report.RefusalReason = "Scene filter or purge is disabled.";
                return report;
            }

            // SAFETY RAIL: require at least one NON-BLANK favorite. A blank-only
            // list (Count>0 but all whitespace) must not authorize a mass delete.
            var favorites = EffectiveList(settings.FavoritePerformers);
            if (favorites.Count == 0)
            {
                _logger.Warn("Scene filter purge: FavoritePerformers has no usable entries — refusing to purge.");
                report.RefusalReason = "No favorite performers configured — purge refused (would delete everything old).";
                return report;
            }

            var overrideList = EffectiveList(settings.OverridePerformers);
            var exemptGenres = (settings.PurgeExemptGenres ?? new List<string>())
                .Where(g => !string.IsNullOrWhiteSpace(g))
                .Select(g => g.Trim().ToLowerInvariant())
                .ToList();

            var allFiles = _mediaFileService.GetAllMovieFiles();
            report.FilesScanned = allFiles.Count;

            var cutoff = DateTime.UtcNow.AddMonths(-Math.Max(1, settings.PurgeAfterMonths));

            // Age signal: stable scene-level Movie.Added. Fall back to the oldest
            // VALID file DateAdded only when Movie.Added is unset. default(DateTime)/
            // MinValue are treated as unknown (fail closed), never as "instantly old".
            var moviesById = _movieRepository.All().ToDictionary(m => m.Id);
            var oldestValidFileByMovie = allFiles
                .Where(f => f.DateAdded != default && f.DateAdded != DateTime.MinValue)
                .GroupBy(f => f.MovieId)
                .ToDictionary(g => g.Key, g => g.Min(f => f.DateAdded));

            var eligibleMovieIds = new List<int>();
            foreach (var movie in moviesById.Values)
            {
                DateTime ageAnchor;
                if (movie.Added != default && movie.Added != DateTime.MinValue)
                {
                    ageAnchor = movie.Added;
                }
                else if (oldestValidFileByMovie.TryGetValue(movie.Id, out var fileDate))
                {
                    ageAnchor = fileDate;
                }
                else
                {
                    continue; // unknown age — not eligible, and never purged
                }

                if (ageAnchor < cutoff)
                {
                    eligibleMovieIds.Add(movie.Id);
                }
            }

            report.ScenesEligible = eligibleMovieIds.Count;

            // a real run consumes its preview token ATOMICALLY
            // UP FRONT — before the scan, before every refusal gate (zero-anchor,
            // scan-error, hash-mismatch). repro: a real run refused on scan
            // errors left the token alive; restoring the credits let the SAME
            // token purge. One real-run attempt = one token, consumed or burned.
            PreviewEntry preview = null;
            if (!dryRun)
            {
                if (string.IsNullOrWhiteSpace(previewId))
                {
                    report.RefusalReason = "A real purge requires a preview id from a dry-run scan. Run a scan first.";
                    _logger.Warn("Scene filter purge: real run refused — no preview id supplied.");
                    return report;
                }

                if (!_previews.TryRemove(previewId, out preview) || preview.IsQuota ||
                    (DateTime.UtcNow - preview.CreatedUtc).TotalMinutes > PreviewTtlMinutes)
                {
                    report.RefusalReason = "Preview expired or not found — run a fresh scan before confirming.";
                    _logger.Warn("Scene filter purge: real run refused — preview {0} expired/missing.", previewId);
                    return report;
                }
            }

            if (eligibleMovieIds.Count == 0)
            {
                _logger.Info("Scene filter purge: no scenes older than {0} months. Nothing to do.", settings.PurgeAfterMonths);
                return report;
            }

            // Load movies + metadata in bulk.
            var movies = _movieRepository.FindByIds(eligibleMovieIds).ToList();
            var metadataIds = movies
                .Where(m => m.MovieMetadataId > 0)
                .Select(m => m.MovieMetadataId)
                .Distinct()
                .ToList();
            var metadataLookup = _metadataRepository.Get(metadataIds).ToDictionary(m => m.Id);

            // 1089 of 1404 scenes are fileless PENDING IMPORTS — a whole-run
            // refusal would make the feature permanently unusable on this library.
            // Correct fail-closed semantics: a scene with no file rows is NEVER
            // purged (no disk cleanup would happen, and the DB record + import
            // exclusion would vanish while pending state survives). Skip those
            // scenes per-scene; they become purge-eligible naturally once their
            // files land.
            var filelessEligible = movies
                .Where(m => !allFiles.Any(f => f.MovieId == m.Id))
                .ToList();
            if (filelessEligible.Count > 0)
            {
                report.SkippedNoFiles = filelessEligible.Count;
                _logger.Info("Scene filter purge: {0} eligible scenes have no file records (pending imports) — skipped, never purged.",
                    filelessEligible.Count);
                movies = movies.Where(m => filelessEligible.All(f => f.Id != m.Id)).ToList();
            }

            // snapshot movieId -> file ids at scan time so the
            // confirm deletes ONLY the reviewed files (see PreviewEntry).
            var fileIdsByMovie = allFiles
                .GroupBy(f => f.MovieId)
                .ToDictionary(g => g.Key, g => g.Select(f => f.Id).ToHashSet());

            var settingsHash = ComputeSettingsHash(settings);
            var toPurge = new List<int>();
            var favoriteMatched = false;

            foreach (var movie in movies)
            {
                try
                {
                    var decision = Evaluate(movie, metadataLookup, favorites, overrideList, exemptGenres, out var favoriteHit);

                    switch (decision)
                    {
                        case PurgeDecision.PurgeViaOverride:
                            report.PurgedOverride++;
                            favoriteMatched |= favoriteHit; // anchor signal even when override wins
                            AddCapped(report.OverrideTitles, movie.Title, MaxListedTitles);
                            AddCapped(report.PurgedTitles, movie.Title, MaxPreviewTitles);
                            toPurge.Add(movie.Id);
                            break;
                        case PurgeDecision.Purge:
                            AddCapped(report.PurgedTitles, movie.Title, MaxPreviewTitles);
                            toPurge.Add(movie.Id);
                            break;
                        case PurgeDecision.KeepFavorite:
                            report.KeptFavorite++;
                            favoriteMatched = true;
                            AddCapped(report.FavoriteTitles, movie.Title, MaxListedTitles);
                            break;
                        case PurgeDecision.KeepExemptGenre:
                            report.KeptExemptGenre++;
                            AddCapped(report.ExemptTitles, movie.Title, MaxListedTitles);
                            break;
                        case PurgeDecision.SkipNoMetadata:
                            report.SkippedNoMetadata++;
                            break;
                        case PurgeDecision.SkipNoCredits:
                            report.SkippedNoCredits++;
                            break;
                        case PurgeDecision.SkipUnresolvedCredits:
                            report.SkippedUnresolvedCredits++;
                            break;
                        case PurgeDecision.SkipUnknownAge:
                            report.SkippedUnknownAge++;
                            break;
                    }
                }
                catch (Exception ex)
                {
                    report.Errors++;
                    _logger.Warn("Scene filter purge: error evaluating '{0}': {1}", movie.Title, ex.Message);
                }
            }

            // the favorites rail checked PRESENCE, not
            // validity — a typo'd or dummy UUID passes non-blank, matches no
            // scene, and would authorize deleting the entire old library.
            // If NONE of the favorites matched any eligible scene, the list is
            // suspect: refuse instead of mass-delete. (A library where favorites
            // genuinely appear nowhere is also refused — safe direction; the
            // operator adds a favorite that exists and re-scans.)
            if (!favoriteMatched && toPurge.Count > 0)
            {
                report.RefusalReason = "None of your favorite performers appear in any old scene — check the favorites list for typos before deleting.";
                _logger.Error("Scene filter purge: refusing — no favorite performer matched any eligible scene (favorites may be invalid).");
                return report;
            }

            // the real run's OWN scan can surface evaluation
            // errors the dry scan never saw (transient credit-service failures). A
            // confirmed/unattended run must never act on an incomplete current scan.
            // (Dry runs still report errors so the UI can gate Confirm on them.)
            if (!dryRun && report.Errors > 0)
            {
                report.RefusalReason = $"The run's scan hit {report.Errors} evaluation error(s) — re-scan before confirming.";
                _logger.Error("Scene filter purge: real run refused — {0} evaluation errors in the current scan.", report.Errors);
                return report;
            }

            report.WouldPurge = toPurge.Count;

            // --- DRY RUN: mint a preview token over the exact set + settings hash. ---
            if (dryRun)
            {
                var newPreviewId = Guid.NewGuid().ToString("N");
                PrunePreviews();
                _previews[newPreviewId] = new PreviewEntry
                {
                    MovieIds = toPurge.ToList(),
                    SettingsHash = settingsHash,
                    CreatedUtc = DateTime.UtcNow,

                    // bind the exact file set reviewed. Only
                    // previewed files may be deleted at confirm; a scene whose
                    // file set grew since the scan is refused, not partially
                    // deleted.
                    FileIdsByMovie = fileIdsByMovie
                        .Where(kv => toPurge.Contains(kv.Key))
                        .ToDictionary(kv => kv.Key, kv => new HashSet<int>(kv.Value)),
                };

                report.PreviewId = newPreviewId;
                report.SettingsHash = settingsHash;
                report.MovieIds = toPurge.ToList();

                _logger.Info(
                    "Scene filter purge (DRY RUN): would purge {0} of {1} eligible ({2} override, kept {3} favorite, {4} exempt; skipped {5} no-meta/{6} no-credits/{7} unresolved/{8} unknown-age; {9} errors). PreviewId={10}",
                    toPurge.Count,
                    report.ScenesEligible,
                    report.PurgedOverride,
                    report.KeptFavorite,
                    report.KeptExemptGenre,
                    report.SkippedNoMetadata,
                    report.SkippedNoCredits,
                    report.SkippedUnresolvedCredits,
                    report.SkippedUnknownAge,
                    report.Errors,
                    newPreviewId);
                return report;
            }

            // --- REAL RUN: token already consumed atomically up front (B-3). ---
            if (preview == null)
            {
                // Unreachable via the API (the up-front gate returns first); kept
                // as a fail-closed belt-and-braces.
                report.RefusalReason = "Preview expired or not found — run a fresh scan before confirming.";
                _logger.Warn("Scene filter purge: real run refused — preview missing.");
                return report;
            }

            try
            {
                if (preview.SettingsHash != settingsHash)
                {
                    report.RefusalReason = "Settings changed since the scan — run a fresh scan before confirming.";
                    _logger.Warn("Scene filter purge: real run refused — settings hash changed since preview.");
                    return report;
                }

                // Delete EXACTLY the reviewed set, re-validating each id still qualifies.
                // File-level deletion only — never recycle a folder.
                var allMoviePaths = _movieRepository.All()
                    .Where(m => !string.IsNullOrWhiteSpace(m.Path))
                    .ToDictionary(m => m.Id, m => m.Path);

                // intersect the previewed set with the CURRENT
                // age-eligible set. Evaluate() re-checks credits/genres but not age;
                // without this, a SQLite rowid reuse inside the 15-min TTL could hand
                // us a different scene that was never previewed.
                var eligibleSet = eligibleMovieIds.ToHashSet();
                var reviewSet = preview.MovieIds.Where(eligibleSet.Contains).ToList();

                var deleted = 0;
                foreach (var movieId in reviewSet)
                {
                    try
                    {
                        // settings can change MID-RUN (a PUT
                        // while earlier scenes delete). Single-flight guards purge
                        // vs purge, not purge vs settings edits. Re-hash the live
                        // settings every iteration; any drift aborts the remainder.
                        var liveSettings = _settingsService.GetSettings();
                        if (ComputeSettingsHash(liveSettings) != preview.SettingsHash)
                        {
                            report.RefusalReason = "Settings changed during the run — remaining scenes were not deleted.";
                            _logger.Error("Scene filter purge: settings changed mid-run — aborting remaining deletions.");
                            break;
                        }

                        // FRESH per-candidate reads — never the scan-time
                        // snapshot: a scene swapped under the same id between
                        // scan and confirm must be re-evaluated against ITS
                        // OWN current row. A stale snapshot can authorize
                        // deletion of the replacement (rowid reuse).
                        var movie = _movieRepository.Find(movieId);
                        if (movie == null)
                        {
                            continue; // scene vanished since scan — nothing to delete
                        }

                        // Re-validate: still meets purge criteria under current settings.
                        var currentMetadata = movie.MovieMetadataId > 0
                            ? _metadataRepository.Get(movie.MovieMetadataId)
                            : null;
                        var currentMetadataLookup = currentMetadata == null
                            ? new Dictionary<int, MovieMetadata>()
                            : new Dictionary<int, MovieMetadata> { [currentMetadata.Id] = currentMetadata };
                        var recheck = Evaluate(movie, currentMetadataLookup, favorites, overrideList, exemptGenres, out _);
                        if (recheck != PurgeDecision.Purge && recheck != PurgeDecision.PurgeViaOverride)
                        {
                            _logger.Info("Scene filter purge: '{0}' no longer qualifies ({1}) — skipped.", movie.Title, recheck);
                            continue;
                        }

                        // Path safety against the FULL library (defense in depth; the
                        // file-level delete never recurses, but refuse ambiguous roots).
                        if (!IsPathSafeToDelete(movie.Path, movieId, allMoviePaths, report))
                        {
                            continue;
                        }

                        // delete ONLY the files that were
                        // previewed. If the scene's file set GREW since the scan
                        // (a new import landed between scan and confirm), refuse
                        // the scene entirely — never delete unreviewed files.
                        if (!preview.FileIdsByMovie.TryGetValue(movie.Id, out var previewedIds))
                        {
                            report.Errors++;
                            _logger.Error("Scene filter purge: '{0}' has no previewed file set — refusing.", movie.Title);
                            continue;
                        }

                        var currentFileIds = _mediaFileService.GetFilesByMovie(movie.Id).Select(f => f.Id).ToList();
                        if (currentFileIds.Any(id => !previewedIds.Contains(id)))
                        {
                            report.Errors++;
                            _logger.Error("Scene filter purge: '{0}' file set changed since the preview — refusing to delete (unreviewed files present).", movie.Title);
                            continue;
                        }

                        if (!DeleteSceneFilesAndRecord(movie, previewedIds))
                        {
                            report.SkippedIdentityChanged++;
                            _logger.Info("Scene filter purge: '{0}' skipped at delete time — row identity changed under the id.", movie.Title);
                            continue;
                        }

                        deleted++;
                    }
                    catch (Exception ex)
                    {
                        report.Errors++;
                        _logger.Error("Scene filter purge: failed to delete scene {0}: {1}", movieId, ex.Message);
                    }
                }

                report.Purged = deleted;

                _logger.Info(
                    "Scene filter purge: purged {0} scenes ({1} via override; {2} blocked-path; {3} errors; {4} identity-changed).",
                    report.Purged,
                    report.PurgedOverride,
                    report.BlockedPath,
                    report.Errors,
                    report.SkippedIdentityChanged);

                return report;
            }
            finally
            {
                // one-shot guaranteed on every post-lookup exit.
                _previews.TryRemove(previewId, out _);
            }
        }

        // Evaluate one scene against the current settings. FAILS CLOSED: any
        // incomplete information yields a Keep/Skip decision, never Purge.
        // favoritePresent: true when the scene contains at least one favorite
        // (computed regardless of the decision outcome — override-purged scenes
        // still register the anchor signal for the zero-anchor gate).
        private PurgeDecision Evaluate(Movie movie,
                                       Dictionary<int, MovieMetadata> metadataLookup,
                                       List<string> favorites,
                                       List<string> overrideList,
                                       List<string> exemptGenres,
                                       out bool favoritePresent)
        {
            favoritePresent = false;

            if (movie.MovieMetadataId <= 0 ||
                !metadataLookup.TryGetValue(movie.MovieMetadataId, out var metadata))
            {
                return PurgeDecision.SkipNoMetadata;
            }

            var credits = _creditService.GetAllCreditsForMovieMetadata(metadata.Id);
            if (credits == null || credits.Count == 0)
            {
                // Can't verify absence of favorites/override → keep.
                return PurgeDecision.SkipNoCredits;
            }

            // Strict credit resolution: if ANY credit fails to resolve to a
            // performer, we cannot verify the scene's favorites/override status
            // → keep (mirrors the scrubber's "reject if credits don't resolve").
            if (!CreditsAllResolve(credits))
            {
                return PurgeDecision.SkipUnresolvedCredits;
            }

            // compute the favorite match INDEPENDENT
            // of the decision order, so an override-purged scene that also
            // contains a favorite still registers as a zero-anchor "favorite is
            // real" signal. Without this, an override-heavy library with valid
            // favorites would false-refuse the run.
            favoritePresent = SceneContainsPerformer(credits, new HashSet<string>(favorites, StringComparer.Ordinal));

            // Override ("kill list") FIRST — beats favorites and exemptions.
            if (overrideList.Count > 0 &&
                SceneContainsPerformer(credits, new HashSet<string>(overrideList, StringComparer.Ordinal)))
            {
                return PurgeDecision.PurgeViaOverride;
            }

            // Exempt genres: only meaningful when genres are known.
            if (exemptGenres.Count > 0)
            {
                // MovieMetadata.Genres initializes to an
                // EMPTY list (never null in practice), and the shared evaluator
                // treats an empty genre set as UNKNOWN (SceneFilterEvaluator.cs:106).
                // Rejecting only null let empty-list scenes bypass every exemption
                // and get purged. Null OR empty with exemptions configured => keep.
                if (metadata.Genres == null || metadata.Genres.Count == 0)
                {
                    return PurgeDecision.SkipNoMetadata;
                }

                var genres = metadata.Genres
                    .Where(g => !string.IsNullOrWhiteSpace(g))
                    .Select(g => g.Trim().ToLowerInvariant())
                    .ToList();

                if (genres.Any(g => exemptGenres.Any(e => SceneFilterEvaluator.GenreMatches(g, e))))
                {
                    return PurgeDecision.KeepExemptGenre;
                }
            }

            // Favorites.
            if (favoritePresent)
            {
                return PurgeDecision.KeepFavorite;
            }

            return PurgeDecision.Purge;
        }

        // True if every credit resolves to a performer (by foreign id or clean name).
        private bool CreditsAllResolve(List<Credit> credits)
        {
            var foreignIds = credits
                .Select(c => c.PerformerForeignId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct()
                .ToList();

            var byForeignId = _performerRepository.FindByForeignIds(foreignIds)
                .ToLookup(p => p.ForeignId, StringComparer.Ordinal);

            foreach (var credit in credits)
            {
                if (!string.IsNullOrWhiteSpace(credit.PerformerForeignId) &&
                    byForeignId[credit.PerformerForeignId].Any())
                {
                    continue; // resolved by id
                }

                if (!string.IsNullOrWhiteSpace(credit.Performer?.Name))
                {
                    var key = SceneFilterEvaluator.NormalizeName(credit.Performer?.Name);
                    if (key.Length > 0 && _performerRepository.FindByCleanNameExact(key) != null)
                    {
                        continue; // resolved by name
                    }
                }

                return false; // this credit resolves to nothing → unresolvable
            }

            return true;
        }

        // Path safety: refuse to delete a scene whose folder is a parent of another
        // scene's path or equals another scene's path. (File-level delete never
        // recurses, so this is defense in depth + a malformed-data guard.)
        // Returns false (and counts BlockedPath) if unsafe.
        private bool IsPathSafeToDelete(string path,
                                        int movieId,
                                        Dictionary<int, string> allMoviePaths,
                                        PurgeReport report)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                report.BlockedPath++;
                return false;
            }

            foreach (var kv in allMoviePaths)
            {
                if (kv.Key == movieId)
                {
                    continue;
                }

                var other = kv.Value;
                if (string.IsNullOrWhiteSpace(other))
                {
                    continue;
                }

                if (path.IsParentPath(other) || path.PathEquals(other))
                {
                    report.BlockedPath++;
                    AddCapped(report.BlockedPathTitles, $"blocked: '{path}' overlaps another scene", MaxListedTitles);
                    _logger.Error("Scene filter purge: refusing '{0}' — path overlaps another scene or is a parent.", path);
                    return false;
                }
            }

            return true;
        }

        // Delete one scene: its files (per-file, never folder-recycled) then its
        // record + import exclusion (deleteFiles:false so no folder recycle).
        //
        // use the (Movie, MovieFile) overload — it resolves
        // the absolute path from movie.Path + RelativePath and computes a RELATIVE
        // recycle-bin subfolder. The single-arg (MovieFile) overload resolves
        // OriginalFilePath (RELATIVE for imported files) against the process CWD,
        // which throws Conflict on a healthy library (purge = silent no-op) and,
        // with a recycle bin configured, renames files in place instead of moving
        // them (absolute Path.Combine segment). The fork itself only uses the
        // single-arg overload for UNMAPPED files (MovieFileController).
        private bool DeleteSceneFilesAndRecord(Movie movie, HashSet<int> previewedFileIds)
        {
            var files = _mediaFileService.GetFilesByMovie(movie.Id);

            // RelativePath is a nullable DB column and is
            // NEVER validated for containment by the delete path. Path.Combine
            // DISCARDS the first argument when the second is rooted, so a
            // malformed/legacy row (RelativePath="/other/scene/victim.mp4") would
            // make this scene's purge delete ANOTHER scene's file. Validate every
            // file BEFORE deleting anything: rooted, empty, or escaping RelativePath
            // aborts the whole scene (fail-closed — DB row survives, file untouched).
            var movieFullPath = Path.GetFullPath(movie.Path);
            foreach (var file in files)
            {
                var rel = file.RelativePath;
                if (string.IsNullOrWhiteSpace(rel) || Path.IsPathRooted(rel))
                {
                    throw new InvalidOperationException(
                        $"Refusing to purge '{movie.Title}': file RelativePath is empty or rooted ('{rel}') — cannot verify containment.");
                }

                // "."/".." segments are lexical no-ops that the
                // prefix check would otherwise wave through (combined == movieFullPath).
                // Reject any dot segment outright — a real file is never named "." or "..".
                var segments = rel.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
                if (segments.Any(s => s == "." || s == ".."))
                {
                    throw new InvalidOperationException(
                        $"Refusing to purge '{movie.Title}': RelativePath contains a dot segment ('{rel}') — not a real file path.");
                }

                var combined = Path.GetFullPath(Path.Combine(movie.Path, rel));
                if (!combined.StartsWith(movieFullPath + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Refusing to purge '{movie.Title}': file path '{combined}' escapes the scene folder '{movie.Path}'.");
                }

                // lexical containment is not filesystem containment —
                // a symlink/junction INSIDE the scene folder passes every check above, but
                // the physical delete follows the link to the target. Resolve the link chain
                // segment-by-segment (bounded) and require the RESOLVED path to stay inside
                // the scene folder. Fail closed: unresolvable links abort the scene.
                var resolved = ResolveLinkChain(movieFullPath, rel, movie.Title);
                if (!resolved.StartsWith(movieFullPath + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Refusing to purge '{movie.Title}': resolved path '{resolved}' (from '{combined}') escapes the scene folder '{movie.Path}' — link/junction escape.");
                }
            }

            // delete ONLY the files that were previewed.
            foreach (var file in files.Where(f => previewedFileIds.Contains(f.Id)))
            {
                _deleteMediaFiles.DeleteMovieFile(movie, file);
            }

            // Identity-bound record delete: the DB row is removed ONLY if it
            // still carries the identity the caller verified (id +
            // MovieMetadataId). The database re-checks the identity at delete
            // time, so a swap under the id between the re-read and this
            // delete deletes nothing — the replacement survives. DB-only
            // record delete (files were handled above); import-list exclusion
            // ON so a purged scene is not re-imported.
            return _movieService.DeleteMovieIfIdentity(movie.Id, movie.MovieMetadataId);
        }

        // resolve symlink/junction chains SEGMENT BY SEGMENT
        // from the scene root. A directory-component link (RelativePath="link/victim.mkv"
        // with link -> elsewhere) is NOT caught by resolving only the final file —
        // the repro exploited exactly that. Every existing segment is resolved
        // (bounded chain per segment); the fully-resolved path is what the physical
        // delete would follow, and the caller re-checks containment against it.
        // Non-existent tails have nothing to follow (delete path early-returns).
        // Any resolution failure throws — fail closed.
        private static string ResolveLinkChain(string rootFullPath, string relativePath, string title)
        {
            var current = rootFullPath;
            var segments = relativePath.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);

            for (var i = 0; i < segments.Length; i++)
            {
                current = Path.Combine(current, segments[i]);

                FileSystemInfo info = null;
                if (Directory.Exists(current))
                {
                    info = new DirectoryInfo(current);
                }
                else if (File.Exists(current))
                {
                    info = new FileInfo(current);
                }

                if (info == null)
                {
                    continue; // nothing exists at this segment — lexical path stands
                }

                FileSystemInfo target;
                try
                {
                    target = info.ResolveLinkTarget(false); // single hop; loop walks chains
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        $"Refusing to purge '{title}': cannot resolve link at '{current}': {ex.Message}");
                }

                var hops = 0;
                while (target != null)
                {
                    if (++hops > 32)
                    {
                        throw new InvalidOperationException(
                            $"Refusing to purge '{title}': link chain at '{current}' exceeds 32 hops.");
                    }

                    var targetPath = target.FullName;
                    if (!Path.IsPathRooted(targetPath))
                    {
                        // Relative link targets are stored relative to the link's own directory.
                        targetPath = Path.GetFullPath(targetPath, Path.GetDirectoryName(current));
                    }

                    current = Path.GetFullPath(targetPath);

                    // The resolved target may itself be a link — keep walking.
                    var next = Directory.Exists(current)
                        ? new DirectoryInfo(current)
                        : (FileSystemInfo)new FileInfo(current);
                    target = next.ResolveLinkTarget(false);
                }
            }

            return current;
        }

        // True if any credit resolves to a performer matching ANY entry in the
        // normalized list. Prefers foreign-id identity; falls back to clean-name.
        // Used for BOTH favorites (keep) and override (kill) so matching semantics
        // cannot drift between them.
        private bool SceneContainsPerformer(List<Credit> credits, HashSet<string> normalizedList)
        {
            if (credits.Count == 0 || normalizedList.Count == 0)
            {
                return false;
            }

            var foreignIds = credits.Select(c => c.PerformerForeignId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct()
                .ToList();

            var performersByForeignId = _performerRepository.FindByForeignIds(foreignIds)
                .ToLookup(p => p.ForeignId, StringComparer.Ordinal);

            foreach (var credit in credits)
            {
                // Foreign-id match (identity-grade). Compare under BOTH the raw
                // lowercase and the canonical normalization: stored entries are
                // normalized on save (GUIDs verbatim, others CleanMovieTitle'd),
                // so a non-GUID id would silently miss a raw-lowercase compare
                // (C-3 symmetry arm).
                if (!string.IsNullOrWhiteSpace(credit.PerformerForeignId) &&
                    (normalizedList.Contains(credit.PerformerForeignId.ToLowerInvariant()) ||
                     normalizedList.Contains(SceneFilterEvaluator.NormalizeName(credit.PerformerForeignId))))
                {
                    return true;
                }

                Performer performer = null;
                if (!string.IsNullOrWhiteSpace(credit.PerformerForeignId) &&
                    performersByForeignId[credit.PerformerForeignId].FirstOrDefault() is { } byId)
                {
                    performer = byId;
                }
                else if (!string.IsNullOrWhiteSpace(credit.Performer?.Name))
                {
                    var key = SceneFilterEvaluator.NormalizeName(credit.Performer?.Name);
                    if (key.Length > 0)
                    {
                        performer = _performerRepository.FindByCleanNameExact(key);
                    }
                }

                if (performer == null)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(performer.CleanName) &&
                    normalizedList.Contains(performer.CleanName))
                {
                    return true;
                }

                if (!string.IsNullOrWhiteSpace(performer.ForeignId) &&
                    normalizedList.Contains(performer.ForeignId.ToLowerInvariant()))
                {
                    return true;
                }
            }

            return false;
        }

        // Non-blank, trimmed entries of a stored list.
        private static List<string> EffectiveList(List<string> list)
        {
            return (list ?? new List<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .ToList();
        }

        private static void AddCapped(List<string> list, string title, int cap)
        {
            if (list.Count < cap)
            {
                list.Add(title);
            }
        }

        private void PrunePreviews()
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-PreviewTtlMinutes);
            foreach (var kv in _previews.ToList())
            {
                if (kv.Value.CreatedUtc < cutoff)
                {
                    _previews.TryRemove(kv.Key, out _);
                }
            }
        }

        // Stable hash over the purge-relevant settings; a change invalidates previews.
        // F1a hash convergence: covers the canonical KillList (subsumes the old
        // OverridePerformers projection) so any kill-list change — deny-only or
        // purge-flagged — is detected by the drift check, matching the scrubber.
        private string ComputeSettingsHash(SceneFilterSettings s) =>
            SceneFilterSettingsHash.Compute(s, _ruleService?.GetAll());

        // Command handler — only reached via the DAILY SCHEDULE (the manual API
        // endpoint calls Purge() directly). Respects PurgeAutoRun for manual-only mode.
        public void Execute(SceneFilterPurgeCommand message)
        {
            var settings = _settingsService.GetSettings();
            if (!settings.PurgeAutoRun)
            {
                _logger.Info("Scene filter purge: scheduled run skipped (PurgeAutoRun is off — use the manual trigger).");
                return;
            }

            // An explicit dry-run command stays a preview (never deletes).
            if (message.DryRun)
            {
                Purge(dryRun: true);
                return;
            }

            // The scheduled run has no human to confirm a preview, so it self-issues
            // a preview (dry scan) then executes against it. Every fail-closed /
            // file-level / single-flight guard still applies.
            var dry = Purge(dryRun: true);
            if (dry.AlreadyRunning || !string.IsNullOrEmpty(dry.RefusalReason) || dry.WouldPurge == 0)
            {
                _logger.Info("Scene filter purge (scheduled): nothing to do ({0}).",
                    dry.AlreadyRunning ? "already running" : (dry.RefusalReason ?? "no matches"));
                return;
            }

            // a scan with evaluation errors is an
            // INCOMPLETE picture — the unattended path must never act on it.
            if (dry.Errors > 0)
            {
                _logger.Error("Scene filter purge (scheduled): ABORTED — {0} scenes failed evaluation during scan. Investigate before the next run.", dry.Errors);
                return;
            }

            var report = Purge(dryRun: false, previewId: dry.PreviewId);
            _logger.Info(
                "Scene filter purge (scheduled): purged {0}, blocked {1}, errors {2}, identity-changed {3}.",
                report.Purged,
                report.BlockedPath,
                report.Errors,
                report.SkippedIdentityChanged);
        }
    }
}
