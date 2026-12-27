using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using NLog;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.SceneFilters.Commands;

namespace NzbDrone.Core.SceneFilters
{
    // Scrubber: sweeps the scene library and deletes scenes the active filter
    // DEFINITIVELY rejects. DB-hygiene counterpart to the add-time gate and the
    // age-based purge.
    //
    // Rewritten around the shared evaluator:
    // scrubber): the old implementation carried its own EvaluateRejection that
    // had diverged from the evaluator (missed performer/attribute criteria,
    // inverted the unknown-data policy, deleted on unresolved credits, and
    // touched non-scene records). It is gone. Decisions now come from the ONE
    // shared evaluator (SceneFilterEvaluator.Evaluate) — the same code path the
    // add gate and download specs use — so scrub, add, and download decisions
    // can never drift apart again.
    //
    // Safety discipline (mirrors the purge service, earned over three review
    // rounds):
    // - DEFINITIVE rejections only. Unknown-data outcomes (partial metadata,
    // unlinked credits) are counted and reported but NEVER deleted —
    // deletion is irreversible and TPDB coverage is partial by default.
    // - ItemType.Scene scope only. Ordinary movies/studios/performers are
    // never candidates .
    // - Dry-run opt-OUT: a bodyless/preview call deletes nothing; a real run
    // requires a previewId minted by a prior scan.
    // - Settings-hash re-check between scan and confirm: a settings PUT
    // mid-flight aborts the confirm.
    // - Mass-delete circuit breaker: a scan that would delete more than
    // max(MassDeletePercent of the library, MassDeleteAbsolute) scenes is
    // REFUSED, not executed — a misconfiguration must not mass-delete.
    // - Single-flight: manual and scheduled runs serialize via Interlocked.
    // - Any evaluation error aborts the run (a real run refuses; a preview
    // refuses to mint a confirmable token).
    // - DB-only deletes carry an import-list exclusion so
    // scrubbed scenes are not re-imported. There is deliberately NO file-
    // deletion parameter: the MoviesDeletedEvent -> MediaFileDeletionService
    // .DeleteFolder path recycles whole folders and its sibling guard is dead
    // on this path, so file deletion does not exist here by design.
    public interface ISceneFilterScrubber
    {
        // dryRun defaults true: a bodyless call is a non-destructive preview.
        // A real run requires dryRun:false PLUS the PreviewId from a scan.
        ScrubReport Scrub(bool dryRun = true, string previewId = null);
    }

    public class ScrubReport
    {
        public bool DryRun { get; set; }
        public int Scanned { get; set; }
        public int Kept { get; set; }
        public int WouldDelete { get; set; } // dry run only
        public int Deleted { get; set; } // real run only
        public int UnknownKept { get; set; } // unknown-policy verdicts: reported, never deleted
        public int SkippedVerdictChanged { get; set; } // real run only: reviewed candidate no longer definitively rejected at delete time
        public int Errors { get; set; }
        public bool AlreadyRunning { get; set; }
        public string PreviewId { get; set; } // minted on a clean scan; required to confirm
        public string SettingsHash { get; set; }
        public string RefusalReason { get; set; } // why a run was refused / aborted
        public List<string> CandidateTitles { get; set; } = new (); // capped
        public List<string> CandidateReasons { get; set; } = new (); // capped
    }

    public class SceneFilterScrubber : ISceneFilterScrubber, IExecute<SceneFilterScrubCommand>
    {
        // Circuit breaker: refuse when the candidate set exceeds either bound.
        // A filter misconfiguration (or a metadata outage) must never turn into
        // a mass delete without a human seeing the list first.
        private const int MassDeletePercent = 25;
        private const int MassDeleteAbsolute = 50;
        private const int MaxListedTitles = 30;
        private const int PreviewTtlMinutes = 15;

        private readonly IMovieService _movieService;
        private readonly IMovieRepository _movieRepository;
        private readonly IMovieMetadataRepository _metadataRepository;
        private readonly SceneFilterEvaluator _evaluator;
        private readonly ISceneFilterSettingsService _settingsService;
        private readonly Logger _logger;

        // In-memory preview store: a confirm is bound to the exact reviewed set.
        // Lost on restart (the operator re-scans); per-process is fine for a
        // single-instance app. Same pattern as the purge service.
        private readonly ConcurrentDictionary<string, PreviewEntry> _previews = new ();

        // Single-flight guard: 0 = idle, 1 = running.
        private int _running;

        private class PreviewEntry
        {
            public List<int> MovieIds = new ();
            public string SettingsHash = "";
            public DateTime CreatedUtc;
        }

        public SceneFilterScrubber(IMovieService movieService,
                                   IMovieRepository movieRepository,
                                   IMovieMetadataRepository metadataRepository,
                                   SceneFilterEvaluator evaluator,
                                   ISceneFilterSettingsService settingsService,
                                   Logger logger)
        {
            _movieService = movieService;
            _movieRepository = movieRepository;
            _metadataRepository = metadataRepository;
            _evaluator = evaluator;
            _settingsService = settingsService;
            _logger = logger;
        }

        public ScrubReport Scrub(bool dryRun = true, string previewId = null)
        {
            var report = new ScrubReport { DryRun = dryRun };

            // --- Single-flight: never run two scrubs concurrently. ---
            if (Interlocked.Exchange(ref _running, 1) == 1)
            {
                report.AlreadyRunning = true;
                report.RefusalReason = "A scrub is already running; try again when it finishes.";
                _logger.Warn("Scene filter scrubber: refused — another scrub is already running.");
                return report;
            }

            try
            {
                return ScrubCore(report, dryRun, previewId);
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        }

        private ScrubReport ScrubCore(ScrubReport report, bool dryRun, string previewId)
        {
            var settings = _settingsService.GetSettings();

            if (!settings.Enabled)
            {
                report.RefusalReason = "Scene filter is disabled.";
                _logger.Info("Scene filter scrubber: disabled, skipping.");
                return report;
            }

            // Inert-config guard : enabling the filter with no
            // criteria must not turn the daily run into a deletion job. The
            // evaluator calls such a config inert; so does the scrubber.
            if (!SceneFilterEvaluator.HasAnyCriterion(settings))
            {
                report.RefusalReason = "Scene filter has no criteria configured — scrub refused (inert config).";
                _logger.Warn("Scene filter scrubber: inert config, refusing to scrub.");
                return report;
            }

            var settingsHash = ComputeSettingsHash(settings);

            // --- Real run: consume the preview token ATOMICALLY, up front. ---
            // (Token-discipline pattern: a refused real run must still burn
            // the token, so a refusal cannot be replayed.)
            PreviewEntry preview = null;
            if (!dryRun)
            {
                if (string.IsNullOrWhiteSpace(previewId))
                {
                    report.RefusalReason = "A real scrub requires a preview id from a dry-run scan. Run a scan first.";
                    return report;
                }

                if (!_previews.TryRemove(previewId, out preview) ||
                    preview == null ||
                    DateTime.UtcNow - preview.CreatedUtc > TimeSpan.FromMinutes(PreviewTtlMinutes))
                {
                    report.RefusalReason = "Preview expired or not found — run a fresh scan before confirming.";
                    return report;
                }

                if (preview.SettingsHash != settingsHash)
                {
                    report.RefusalReason = "Settings changed since the scan — review the new candidate list before deleting.";
                    _logger.Warn("Scene filter scrubber: settings drift between scan and confirm; refusing.");
                    return report;
                }
            }

            // --- Scan phase: evaluate every SCENE record through the shared evaluator. ---
            var allMovies = _movieRepository.All().ToList();

            var metadataIds = allMovies
                .Where(m => m.MovieMetadataId > 0)
                .Select(m => m.MovieMetadataId)
                .Distinct()
                .ToList();

            var metadataLookup = _metadataRepository.Get(metadataIds)
                .ToDictionary(m => m.Id);

            var candidates = new List<int>();
            var scanned = 0;

            foreach (var movie in allMovies)
            {
                // scope to scenes ONLY. MovieMetadata carries
                // ItemType (Movie/Scene/Studio/Performer); a denied genre on an
                // ordinary MOVIE must never route it to the scene delete path.
                if (movie.MovieMetadataId <= 0 ||
                    !metadataLookup.TryGetValue(movie.MovieMetadataId, out var metadata) ||
                    metadata.ItemType != ItemType.Scene)
                {
                    continue; // not a scene: never a scrub candidate
                }

                scanned++;

                try
                {
                    // The evaluator is the SINGLE decision source. Wrap the DB
                    // record exactly the way the download path wraps a
                    // RemoteMovie; the evaluator loads credits itself by
                    // metadata id, so resolution semantics cannot drift.
                    var subject = new RemoteMovie
                    {
                        Movie = new Movie
                        {
                            Id = movie.Id,
                            Title = movie.Title,
                            MovieMetadata = new LazyLoaded<MovieMetadata>(metadata)
                        }
                    };

                    var outcome = _evaluator.Evaluate(subject, null);

                    if (outcome.IsAccepted)
                    {
                        report.Kept++;
                    }
                    else if (outcome.DefinitiveReason != null)
                    {
                        candidates.Add(movie.Id);

                        if (report.CandidateTitles.Count < MaxListedTitles)
                        {
                            report.CandidateTitles.Add(movie.Title);
                            report.CandidateReasons.Add(
                                $"{movie.Title}: {outcome.DefinitiveReason}");
                        }
                    }
                    else
                    {
                        // Unknown-data outcome (partial metadata, unlinked
                        // credits): reported, NEVER deleted. Policy governs
                        // adds/downloads; deletion requires certainty.
                        report.UnknownKept++;
                    }
                }
                catch (Exception ex)
                {
                    report.Errors++;
                    _logger.Warn("Scene filter scrubber: error evaluating '{0}': {1}",
                        movie.Title,
                        ex.Message);
                }
            }

            report.Scanned = scanned;
            report.SettingsHash = settingsHash;

            // Any evaluation error aborts: a real run refuses outright; a
            // preview refuses to mint a confirmable token (the operator must
            // re-scan after the underlying problem is fixed).
            if (report.Errors > 0)
            {
                report.RefusalReason =
                    $"Scan hit {report.Errors} evaluation error(s) — fix the underlying problem and re-scan.";
                _logger.Warn("Scene filter scrubber: {0} evaluation errors; run aborted.", report.Errors);
                return report;
            }

            // --- Mass-delete circuit breaker (inert-config/breaker class). ---
            var threshold = Math.Max(MassDeleteAbsolute,
                scanned * MassDeletePercent / 100);

            if (candidates.Count > threshold)
            {
                report.RefusalReason =
                    $"Candidate set ({candidates.Count}) exceeds the mass-delete breaker " +
                    $"({threshold} of {scanned} scanned) — refusing. Review the filter configuration.";
                _logger.Error("Scene filter scrubber: mass-delete breaker tripped " +
                              "({0} candidates / {1} scanned); refusing.",
                    candidates.Count,
                    scanned);
                return report;
            }

            if (dryRun)
            {
                report.WouldDelete = candidates.Count;

                if (candidates.Count == 0)
                {
                    _logger.Info("Scene filter scrubber: all {0} scenes pass the filter. " +
                                 "{1} scene(s) held on unknown data.",
                        scanned,
                        report.UnknownKept);
                }
                else
                {
                    // Mint the confirm token ONLY on a clean, under-threshold scan.
                    var newPreviewId = Guid.NewGuid().ToString("N");
                    _previews[newPreviewId] = new PreviewEntry
                    {
                        MovieIds = candidates.ToList(),
                        SettingsHash = settingsHash,
                        CreatedUtc = DateTime.UtcNow
                    };
                    report.PreviewId = newPreviewId;

                    _logger.Info("Scene filter scrubber: dry run — {0} of {1} scenes would be deleted " +
                                 "(preview {2}, valid {3} min).",
                        candidates.Count,
                        scanned,
                        newPreviewId,
                        PreviewTtlMinutes);
                }

                return report;
            }

            // --- Real run: delete ONLY the exact reviewed set, per scene. ---
            // Settings drift is checked PER SCENE, BEFORE each delete: a PUT
            // landing mid-run must stop the run before the NEXT delete, not
            // after everything is gone (a check below the loop is a dead
            // guard whose "remaining candidates were NOT deleted" report lies).

            foreach (var movieId in preview.MovieIds)
            {
                if (ComputeSettingsHash(_settingsService.GetSettings()) != settingsHash)
                {
                    report.RefusalReason =
                        "Settings changed during the run — remaining candidates were NOT deleted.";
                    _logger.Error("Scene filter scrubber: settings drift mid-run; aborting remainder.");
                    return report;
                }

                // Re-verify THIS scene against FRESH per-row state before its
                // delete — no loop-wide snapshot: a scene swapped under the
                // same id between an earlier bulk read and this delete must
                // never be deleted on a stale verdict.
                if (!ReverifyCandidate(movieId, out var verified, out var reverifyFailure))
                {
                    report.SkippedVerdictChanged++;
                    _logger.Info("Scene filter scrubber: scene {0} skipped at delete time — {1}",
                        movieId,
                        reverifyFailure);
                    continue;
                }

                try
                {
                    // Identity-bound delete: the row is removed ONLY if it
                    // still carries the identity just verified (id +
                    // MovieMetadataId). The database re-checks the identity
                    // at delete time, so a swap under the id between this
                    // verification and the delete deletes nothing — the
                    // replacement survives. DB-only by design (no
                    // file-deletion parameter exists); import-list exclusion
                    // ON so a scrubbed scene is not re-imported by the next
                    // disk/list scan (the "they were replaced by others"
                    // complaint). Per-scene single-id delete: batch semantics
                    // carry the folder-recycle hazard this rewrite removes.
                    if (_movieService.DeleteMovieIfIdentity(movieId, verified.MovieMetadataId))
                    {
                        report.Deleted++;
                    }
                    else
                    {
                        report.SkippedVerdictChanged++;
                        _logger.Info("Scene filter scrubber: scene {0} skipped at delete time — row identity changed under the id",
                            movieId);
                    }
                }
                catch (Exception ex)
                {
                    report.Errors++;
                    _logger.Error("Scene filter scrubber: delete failed for scene {0}: {1}",
                        movieId,
                        ex.Message);
                }
            }

            _logger.Info("Scene filter scrubber: deleted {0} rejected scenes out of {1} scanned.",
                report.Deleted,
                report.Scanned);

            return report;
        }

        // Command handler — the DAILY SCHEDULE path. Self-previews and
        // self-confirms in one call chain with every guard intact (inert
        // config, breaker, single-flight, drift abort, error abort). There is
        // no human in the loop here, so the guards ARE the confirmation.
        public void Execute(SceneFilterScrubCommand message)
        {
            var preview = Scrub(dryRun: true);

            if (preview.RefusalReason != null)
            {
                _logger.Warn("Scene filter scrubber: scheduled run refused — {0}",
                    preview.RefusalReason);
                return;
            }

            if (preview.WouldDelete == 0)
            {
                return; // clean library; nothing to do
            }

            var report = Scrub(dryRun: false, previewId: preview.PreviewId);

            if (report.RefusalReason != null)
            {
                _logger.Warn("Scene filter scrubber: scheduled confirm refused — {0}",
                    report.RefusalReason);
            }
        }

        // Re-verification of ONE candidate against FRESH per-row state before
        // its delete (the reviewed set is an upper bound, not a verdict): the
        // scene must still exist, still be a Scene, and the evaluator must
        // STILL return a definitive rejection. The rows are re-read HERE, per
        // candidate — a loop-wide snapshot would leave a swap-after-lookup
        // window open. Anything else — gone, swapped under the same id,
        // verdict flipped, re-evaluation fault — is never deleted.
        // The verified row is handed to the caller so the delete itself can be
        // IDENTITY-BOUND (DeleteMovieIfIdentity): the database re-checks the
        // identity at delete time, closing the read-vs-delete window too.
        // Returns false and null `verified` for every skip reason.
        private bool ReverifyCandidate(
            int movieId,
            out Movie verified,
            out string failure)
        {
            verified = null;
            failure = null;

            var current = _movieRepository.Get(movieId);
            if (current == null)
            {
                failure = "no longer present in the library";
                return false;
            }

            var metadata = current.MovieMetadataId > 0
                ? _metadataRepository.Get(current.MovieMetadataId)
                : null;

            if (metadata == null || metadata.ItemType != ItemType.Scene)
            {
                failure = "no longer a scene record";
                return false;
            }

            try
            {
                var subject = new RemoteMovie
                {
                    Movie = new Movie
                    {
                        Id = current.Id,
                        Title = current.Title,
                        MovieMetadata = new LazyLoaded<MovieMetadata>(metadata)
                    }
                };

                var outcome = _evaluator.Evaluate(subject, null);

                if (outcome.IsAccepted || outcome.DefinitiveReason == null)
                {
                    failure = $"no longer definitively rejected ({outcome.UnknownReason ?? "accepted"})";
                    return false;
                }
            }
            catch (Exception ex)
            {
                failure = $"re-evaluation failed: {ex.Message}";
                return false; // fail-safe: never delete on an unverifiable verdict
            }

            verified = current;
            return true;
        }

        // Settings hash over the DECISION-RELEVANT fields (everything the
        // evaluator reads). Same SHA-256-over-joined-parts pattern as the
        // purge service.
        private static string ComputeSettingsHash(SceneFilterSettings s)
        {
            var parts = new[]
            {
                s.Enabled.ToString(),
                string.Join(",", s.AllowedSceneTypes.OrderBy(x => x, StringComparer.Ordinal)),
                string.Join(",", s.DeniedSceneTypes.OrderBy(x => x, StringComparer.Ordinal)),
                string.Join(",", s.AllowedPerformers.OrderBy(x => x, StringComparer.Ordinal)),

                // F1a hash convergence: canonical KillList (subsumes the old
                // DeniedPerformers projection) so any kill-list change is detected.
                string.Join(",", (s.KillList ?? new List<string>()).OrderBy(x => x, StringComparer.Ordinal)),
                s.RequiredBreastType ?? "",
                s.MinimumCupRank?.ToString() ?? "",
                string.Join(",", s.ExcludedGenders.OrderBy(x => x, StringComparer.Ordinal)),
                string.Join(",", s.ExcludedEthnicities.OrderBy(x => x, StringComparer.Ordinal)),
                s.UnlinkedCreditsPolicy ?? "",
                s.UnsetAttributePolicy ?? "",
                s.SceneTypeUnknownPolicy ?? "",
                CompositionHashPart(s.RequiredComposition),
            };

            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", parts)));
            return Convert.ToHexString(bytes);
        }

        private static string CompositionHashPart(CompositionRule rule) =>
            rule == null
                ? ""
                : $"{rule.MinFemale ?? -1}:{rule.MaxFemale ?? -1}:{rule.MinMale ?? -1}:{rule.MaxMale ?? -1}";
    }
}
