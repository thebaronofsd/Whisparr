// F3 v2 — FULL-LIBRARY RESCAN button (Ron ruling 2026-12-27: "b. rescan button,
// not per-movie. rebuild and re-review."). F3 v1 (per-movie _movieRepository.All()
// refresh) was adjudicated NO-GO: purge deletes the DB row, so All() only returns
// survivors; refreshing survivors re-scans survivor paths and sends Emby
// Update(..., "Deleted") for titles that still exist. Purge ALREADY notifies
// Plex/Emby via the automatic event chain (DeleteMovieFile -> MovieFileDeletedEvent
// -> OnMovieFileDelete), so a per-movie manual refresh is redundant AND harmful.
//
// v2 is a deliberate administrative FULL-LIBRARY rescan, NOT tied to movies at all:
// no _movieRepository, no movie iteration, no Movie references, no per-title counts.
//
// Plex: IPlexServerProxy.GetMovieSections(settings) -> movie sections with
// Locations; for each section, for each location, Update(section.Id, location.Path,
// settings) issues GET library/sections/{id}/refresh?path={location root} — Plex's
// native section rescan. The PROXY layer is injected (the service layer is
// per-movie only).
//
// Emby/Jellyfin: BLOCKED, honestly reported. MediaBrowserProxy has no library-root
// primitive: GetPaths(settings, Movie) needs a Movie and Update(settings, path,
// updateType) needs a per-item path. There is no ServerPath on MediaBrowserSettings.
// Reusing Update() with a root path has no clean path source without movie
// iteration (prohibited), and adding a new proxy method (e.g. RefreshLibrary ->
// POST /Library/Media/Updated with a discovered root, or /Items/{id}/Refresh)
// expands write-scope into shared MediaBrowser code. Per the brief's preferred
// default, Emby servers are enumerated and reported as SKIPPED with the blocker
// note — never sent "Deleted" for surviving titles, never claimed refreshed.
// Awaiting operator ruling on the minimal new MediaBrowserProxy method.
//
// SAFETY (load-bearing, do not regress):
// - Dry-run is the safety default, opt-OUT never opt-in: Refresh(bool dryRun = true);
//   a bodyless POST defaults to preview and sends nothing. A real rescan requires
//   an explicit dryRun:false (controller: request?.DryRun ?? true).
// - Per-server try/catch: a throwing server is recorded as a failure, never
//   propagated, never skips the remaining servers.
// - Fail-open when no server is configured: report "no Plex/Emby configured —
//   library NOT rescanned"; never silently claim success.
// - Gate on Settings.UpdateLibrary + Settings.IsValid per server.
// - Enumeration via INotificationFactory.All() (raw stored definitions), NOT
//   GetAvailableProviders() -> Active() -> Enable. Enable is computed from EVENT
//   flags only (NotificationDefinition.Enable), so a server with UpdateLibrary=true
//   but no event flags would be silently skipped by GetAvailableProviders(). All()
//   bypasses that filter; the UpdateLibrary/IsValid gate is applied here instead.
// - Enumeration itself is wrapped in try/catch: a throwing repository yields a
//   reported failure, not a bare 500.
// - Single-flight: an Interlocked guard (same pattern as purge/scrub) refuses a
//   concurrent rescan rather than duplicating the fan-out.
// - NEVER publish deleteFiles:true or touch IDeleteMediaFiles /
//   MediaFileDeletionService (folder-recycle detonation path).

using System;
using System.Collections.Generic;
using System.Threading;
using NLog;
using NzbDrone.Core.Notifications;
using NzbDrone.Core.Notifications.Emby;
using NzbDrone.Core.Notifications.Plex.Server;

namespace NzbDrone.Core.SceneFilters
{
    public class LibraryRefreshReport
    {
        public bool DryRun { get; set; }
        public bool AlreadyRunning { get; set; }
        public bool EnumerationFailed { get; set; }
        public bool NoServerConfigured { get; set; }
        public int PlexServersAttempted { get; set; }

        // Dry-run only: servers that actually contributed >=1 preview location.
        // Distinct from PlexServersAttempted (incremented before discovery) so a
        // failed/zero-section server is never claimed as "would be rescanned".
        public int PlexServersWithPreviewLocations { get; set; }
        public int PlexServersSucceeded { get; set; }
        public int EmbyServersSkipped { get; set; }
        public int SectionsRescanned { get; set; }
        public int LocationsRefreshed { get; set; }
        public int ServersFailed { get; set; }
        public string StatusNote { get; set; }
        public List<string> FailedServers { get; set; } = new ();
        public List<string> SkippedServers { get; set; } = new ();
        public List<string> PreviewSections { get; set; } = new ();
    }

    public interface ISceneFilterLibraryRefreshService
    {
        // Default true: fail closed to dry-run. A real rescan requires dryRun:false.
        LibraryRefreshReport Refresh(bool dryRun = true);
    }

    public class SceneFilterLibraryRefreshService : ISceneFilterLibraryRefreshService
    {
        private const string EmbyDeferredNote =
            "Emby/Jellyfin rescan not yet implemented — no library-root primitive in MediaBrowserProxy without a new shared method (awaiting operator ruling). Nothing sent.";

        private readonly IPlexServerProxy _plexServerProxy;
        private readonly INotificationFactory _notificationFactory;
        private readonly Logger _logger;
        private int _running;

        public SceneFilterLibraryRefreshService(IPlexServerProxy plexServerProxy,
                                                INotificationFactory notificationFactory,
                                                Logger logger)
        {
            _plexServerProxy = plexServerProxy;
            _notificationFactory = notificationFactory;
            _logger = logger;
        }

        public LibraryRefreshReport Refresh(bool dryRun = true)
        {
            var report = new LibraryRefreshReport { DryRun = dryRun };

            // Single-flight: never fan out two rescans concurrently.
            if (Interlocked.Exchange(ref _running, 1) == 1)
            {
                report.AlreadyRunning = true;
                report.StatusNote = "A library rescan is already running; try again when it finishes.";
                _logger.Warn("Scene filter library rescan: refused — another rescan is already running.");
                return report;
            }

            try
            {
                return RefreshCore(report, dryRun);
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        }

        private LibraryRefreshReport RefreshCore(LibraryRefreshReport report, bool dryRun)
        {
            List<(string Name, PlexServerSettings Settings)> plexServers;
            List<(string Name, MediaBrowserSettings Settings)> mediaBrowserServers;

            try
            {
                (plexServers, mediaBrowserServers) = CollectServers();
            }
            catch (Exception ex)
            {
                report.EnumerationFailed = true;
                report.ServersFailed++;
                report.FailedServers.Add($"enumeration: {ex.Message}");
                report.StatusNote = $"Failed to enumerate Plex/Emby servers — library NOT rescanned: {ex.Message}";
                _logger.Warn(ex, "Scene filter library rescan: server enumeration failed.");
                return report;
            }

            if (plexServers.Count == 0 && mediaBrowserServers.Count == 0)
            {
                report.NoServerConfigured = true;
                report.StatusNote = "No Plex/Emby notification configured — library NOT rescanned.";
                _logger.Warn("Scene filter library rescan: no Plex/Emby notification configured — library NOT rescanned.");
                return report;
            }

            foreach (var (name, settings) in mediaBrowserServers)
            {
                report.EmbyServersSkipped++;
                report.SkippedServers.Add($"Emby/Jellyfin:{name}: {EmbyDeferredNote}");
            }

            if (plexServers.Count == 0)
            {
                report.StatusNote = dryRun
                    ? $"Library rescan preview (dry run — nothing sent): no Plex servers configured; {report.EmbyServersSkipped} Emby/Jellyfin server(s) skipped."
                    : $"Library NOT rescanned: no Plex servers configured; {report.EmbyServersSkipped} Emby/Jellyfin server(s) skipped.";
                return report;
            }

            foreach (var (name, settings) in plexServers)
            {
                RescanPlexServer(report, dryRun, name, settings);
            }

            report.StatusNote = dryRun
                ? $"Library rescan preview (dry run — nothing sent): {report.PlexServersWithPreviewLocations} Plex server(s) with discovered locations would be rescanned ({report.PreviewSections.Count} section location(s)) of {report.PlexServersAttempted} attempted; {report.EmbyServersSkipped} Emby/Jellyfin server(s) skipped; {report.ServersFailed} failed; {report.SkippedServers.Count} skipped."
                : $"{report.PlexServersSucceeded} of {report.PlexServersAttempted} Plex server(s) rescanned ({report.SectionsRescanned} sections, {report.LocationsRefreshed} locations); {report.EmbyServersSkipped} Emby/Jellyfin server(s) skipped; {report.ServersFailed} failed.";
            return report;
        }

        private void RescanPlexServer(LibraryRefreshReport report, bool dryRun, string name, PlexServerSettings settings)
        {
            report.PlexServersAttempted++;

            try
            {
                var sections = _plexServerProxy.GetMovieSections(settings);

                if (sections == null || sections.Count == 0)
                {
                    report.SkippedServers.Add($"Plex:{name}: no movie sections found — nothing rescanned.");
                    _logger.Info("Scene filter library rescan: Plex server {0} has no movie sections.", name);
                    return;
                }

                var locations = new List<(int SectionId, string Path)>();
                var sectionsWithLocations = new HashSet<int>();
                foreach (var section in sections)
                {
                    if (section?.Locations == null)
                    {
                        continue;
                    }

                    foreach (var location in section.Locations)
                    {
                        if (!string.IsNullOrWhiteSpace(location?.Path))
                        {
                            locations.Add((section.Id, location.Path));
                            sectionsWithLocations.Add(section.Id);
                        }
                    }
                }

                if (locations.Count == 0)
                {
                    report.SkippedServers.Add($"Plex:{name}: movie sections have no locations — nothing rescanned.");
                    _logger.Info("Scene filter library rescan: Plex server {0} movie sections have no locations.", name);
                    return;
                }

                if (dryRun)
                {
                    // Read-only preview: section discovery only, no Update() calls.
                    report.PlexServersWithPreviewLocations++;
                    foreach (var (sectionId, path) in locations)
                    {
                        report.PreviewSections.Add($"Plex:{name}: section {sectionId} -> {path}");
                    }

                    _logger.Info("Scene filter library rescan (DRY RUN): Plex server {0} would rescan {1} location(s). Nothing sent.", name, locations.Count);
                    return;
                }

                foreach (var (sectionId, path) in locations)
                {
                    _plexServerProxy.Update(sectionId, path, settings);
                    report.LocationsRefreshed++;
                }

                // Only sections that yielded >=1 refreshed location count; a
                // section with zero/blank locations rescanned nothing.
                report.SectionsRescanned += sectionsWithLocations.Count;
                report.PlexServersSucceeded++;
                _logger.Info("Scene filter library rescan: Plex server {0} rescanned {1} location(s) across {2} section(s).", name, locations.Count, sectionsWithLocations.Count);
            }
            catch (Exception ex)
            {
                report.ServersFailed++;
                report.FailedServers.Add($"Plex:{name}: {ex.Message}");
                _logger.Warn(ex, "Scene filter library rescan: Plex server {0} failed.", name);
            }
        }

        // Enumerate ALL stored notification definitions, filtering only on the
        // settings gate (UpdateLibrary + IsValid). Deliberately NOT
        // GetAvailableProviders(): its Active() filter requires Enable, which is
        // derived from event flags only, so an UpdateLibrary-only server would be
        // silently dropped.
        private (List<(string, PlexServerSettings)>, List<(string, MediaBrowserSettings)>) CollectServers()
        {
            var plexServers = new List<(string, PlexServerSettings)>();
            var mediaBrowserServers = new List<(string, MediaBrowserSettings)>();

            foreach (var definition in _notificationFactory.All())
            {
                if (definition?.Settings is PlexServerSettings plexSettings
                    && plexSettings.UpdateLibrary
                    && plexSettings.IsValid)
                {
                    plexServers.Add((definition.Name ?? "Plex", plexSettings));
                }
                else if (definition?.Settings is MediaBrowserSettings mediaBrowserSettings
                         && mediaBrowserSettings.UpdateLibrary
                         && mediaBrowserSettings.IsValid)
                {
                    mediaBrowserServers.Add((definition.Name ?? "Emby/Jellyfin", mediaBrowserSettings));
                }
            }

            return (plexServers, mediaBrowserServers);
        }
    }
}
