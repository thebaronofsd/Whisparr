using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using NLog;
using NzbDrone.Common.Disk;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.MovieImport;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Notifications;
using NzbDrone.Core.Notifications.Plex.Server;
using NzbDrone.Core.RootFolders;

namespace NzbDrone.Core.SceneFilters
{
    public enum ReverseImportClassification
    {
        Importable,
        Unmapped,
        ParseFailed,
        NoMetadataMatch,
        Duplicate,
        RuntimeMismatch,
        DangerousFile,
        ExecutableFile,
        UnsupportedExtension,
        FileLocked,
        NotInRootFolder
    }

    public class SceneFilterReverseImportReport : ModelBase
    {
        public string RatingKey { get; set; }
        public string Title { get; set; }
        public int? Year { get; set; }
        public string ResolvedPath { get; set; }
        public string Classification { get; set; } = nameof(ReverseImportClassification.Unmapped);
        public string Reason { get; set; }
        public long? FileSize { get; set; }
        public DateTime? LastWriteTimeUtc { get; set; }
        public bool Ignored { get; set; }
        public bool HardDeleteConsent { get; set; }
        public DateTime LastScanUtc { get; set; }
        public DateTime UpdatedUtc { get; set; }
    }

    public interface ISceneFilterReverseImportRepository : IBasicRepository<SceneFilterReverseImportReport>
    {
    }

    public class SceneFilterReverseImportRepository : BasicRepository<SceneFilterReverseImportReport>, ISceneFilterReverseImportRepository
    {
        public SceneFilterReverseImportRepository(IMainDatabase database, IEventAggregator eventAggregator)
            : base(database, eventAggregator)
        {
        }
    }

    public class ReverseImportScanReport
    {
        public bool Enabled { get; set; }
        public bool AlreadyRunning { get; set; }
        public bool EnumerationFailed { get; set; }
        public DateTime? LastScanUtc { get; set; }
        public int ServersAttempted { get; set; }
        public int ServersSucceeded { get; set; }
        public int ItemsScanned { get; set; }
        public int ItemsPersisted { get; set; }
        public int UnresolvedPaths { get; set; }
        public int SectionsScanned { get; set; }
        public List<string> SkippedSections { get; set; } = new List<string>();
        public List<string> FailedServers { get; set; } = new List<string>();
        public string StatusNote { get; set; }
    }

    public class ReverseImportActionResult
    {
        public bool Success { get; set; }
        public string Error { get; set; }
        public string Classification { get; set; }
        public string Reason { get; set; }
        public bool Refused { get; set; }
    }

    public interface ISceneFilterReverseImportService
    {
        bool IsEnabled();
        ReverseImportScanReport Scan();
        List<SceneFilterReverseImportReport> GetReport();
        ReverseImportActionResult Import(string ratingKey);
        ReverseImportActionResult Ignore(string ratingKey);
        ReverseImportActionResult UpdateRetryDecision(string ratingKey);
        ReverseImportActionResult DeleteReviewed(string ratingKey, string expectedPath, long? expectedSize, DateTime? expectedMtimeUtc, bool hardDeleteConsent, bool confirmed);
    }

    // F4: Plex library -> Whisparr DB reverse import. Scan is READ-ONLY and
    // dry-run first; every mutation is an explicit per-item action. Off by
    // default (env WHISPARR_SCENE_FILTER_REVERSE_IMPORT_ENABLED=1/true OR
    // SceneFilterSettings.ReverseImportEnabled). Delete-reviewed enforces all
    // eight R3 rails; see the DeleteReviewed method.
    public class SceneFilterReverseImportService : ISceneFilterReverseImportService
    {
        public const string EnableEnvVar = "WHISPARR_SCENE_FILTER_REVERSE_IMPORT_ENABLED";

        private static readonly HashSet<string> ExecutableExtensions =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".exe", ".dll", ".so", ".dylib", ".sh", ".bat", ".cmd", ".ps1", ".vbs", ".msi", ".scr" };

        private static readonly HashSet<string> DangerousExtensions =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".torrent", ".zip", ".rar", ".7z", ".iso", ".img", ".jar", ".apk" };

        private static readonly HashSet<string> MediaExtensions =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m4v", ".ts", ".mpg", ".mpeg", ".3gp" };

        private readonly IPlexServerProxy _plexProxy;
        private readonly INotificationFactory _notificationFactory;
        private readonly IConfigService _configService;
        private readonly IRootFolderService _rootFolderService;
        private readonly ISceneFilterSettingsService _settingsService;
        private readonly IRecycleBinProvider _recycleBinProvider;
        private readonly IMakeImportDecision _importDecisionMaker;
        private readonly IMovieService _movieService;
        private readonly IDiskProvider _diskProvider;
        private readonly ISceneFilterReverseImportRepository _repository;
        private readonly Logger _logger;
        private int _running;

        public SceneFilterReverseImportService(IPlexServerProxy plexProxy,
                                               INotificationFactory notificationFactory,
                                               IConfigService configService,
                                               IRootFolderService rootFolderService,
                                               ISceneFilterSettingsService settingsService,
                                               IRecycleBinProvider recycleBinProvider,
                                               IMakeImportDecision importDecisionMaker,
                                               IMovieService movieService,
                                               IDiskProvider diskProvider,
                                               ISceneFilterReverseImportRepository repository,
                                               Logger logger)
        {
            _plexProxy = plexProxy;
            _notificationFactory = notificationFactory;
            _configService = configService;
            _rootFolderService = rootFolderService;
            _settingsService = settingsService;
            _recycleBinProvider = recycleBinProvider;
            _importDecisionMaker = importDecisionMaker;
            _movieService = movieService;
            _diskProvider = diskProvider;
            _repository = repository;
            _logger = logger;
        }

        public bool IsEnabled()
        {
            var env = Environment.GetEnvironmentVariable(EnableEnvVar);
            if (!string.IsNullOrWhiteSpace(env) &&
                (env.Equals("1", StringComparison.OrdinalIgnoreCase) || env.Equals("true", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            try
            {
                return _settingsService.GetSettings().ReverseImportEnabled;
            }
            catch
            {
                return false;
            }
        }

        public ReverseImportScanReport Scan()
        {
            var report = new ReverseImportScanReport();
            if (!IsEnabled())
            {
                report.Enabled = false;
                report.StatusNote = "Reverse import is disabled (off by default).";
                return report;
            }

            report.Enabled = true;
            if (Interlocked.Exchange(ref _running, 1) == 1)
            {
                report.AlreadyRunning = true;
                report.StatusNote = "A reverse-import scan is already running.";
                return report;
            }

            try
            {
                List<NotificationDefinition> definitions;
                try
                {
                    definitions = _notificationFactory.All()?.ToList() ?? new List<NotificationDefinition>();
                }
                catch (Exception ex)
                {
                    report.EnumerationFailed = true;
                    report.StatusNote = "Enumeration failed: " + ex.Message;
                    return report;
                }

                var roots = SafeRoots();
                foreach (var definition in definitions)
                {
                    if (definition?.Settings is not PlexServerSettings settings || !settings.UpdateLibrary || !settings.IsValid)
                    {
                        continue;
                    }

                    report.ServersAttempted++;
                    try
                    {
                        foreach (var section in _plexProxy.GetMovieSections(settings))
                        {
                            var sectionPaths = section.Locations?.Select(l => l.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToList()
                                                 ?? new List<string>();

                            // F4 scoping: only walk sections that live under a configured Whisparr
                            // root folder (the scene library). Unrelated Plex libraries (e.g. a
                            // legitimate movie folder that is not a Whisparr root) are skipped
                            // entirely — no item enumeration, no metadata fetch, no classification.
                            if (!SectionInScope(sectionPaths, roots))
                            {
                                report.SkippedSections.Add(sectionPaths.FirstOrDefault() ?? $"section {section.Id}");
                                continue;
                            }

                            report.SectionsScanned++;
                            foreach (var item in _plexProxy.GetSectionItems(section.Id, settings))
                            {
                                // Throttle the per-item metadata fetch (rate-limit cost surfaced in report via UnresolvedPaths).
                                System.Threading.Thread.Sleep(100);
                                var meta = SafeMetadata(item.Id, settings);
                                var row = Classify(item, meta, roots, sectionPaths);
                                report.ItemsScanned++;
                                if (string.IsNullOrWhiteSpace(row.ResolvedPath))
                                {
                                    report.UnresolvedPaths++;
                                }

                                if (Persist(row))
                                {
                                    report.ItemsPersisted++;
                                }
                            }
                        }

                        report.ServersSucceeded++;
                    }
                    catch (Exception ex)
                    {
                        report.FailedServers.Add($"{definition.Name ?? "Plex"}: {ex.Message}");
                    }
                }

                var now = DateTime.UtcNow;
                report.LastScanUtc = now;
                try
                {
                    var s = _settingsService.GetSettings();
                    s.ReverseImportLastScanUtc = now;
                    _settingsService.Save(s);
                }
                catch (Exception ex)
                {
                    _logger.Warn(ex, "Reverse import: failed to persist last-scan timestamp.");
                }
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }

            return report;
        }

        public List<SceneFilterReverseImportReport> GetReport()
        {
            return _repository.All().Where(r => !r.Ignored).OrderBy(r => r.Title).ToList();
        }

        public ReverseImportActionResult Import(string ratingKey)
        {
            var gate = Gate(ratingKey);
            if (gate != null)
            {
                return gate;
            }

            var row = FindRow(ratingKey);
            if (!File.Exists(row.ResolvedPath))
            {
                return Refuse("File no longer exists at the resolved path.");
            }

            var (moviesToAdd, unmapped, _) = _importDecisionMaker.GetSceneImportDecisions(new List<string> { row.ResolvedPath });
            if (unmapped.Count > 0 || moviesToAdd.Count == 0)
            {
                return Refuse("Import decision found no match for this file (Unmapped / NoMetadataMatch).");
            }

            _movieService.AddMovies(moviesToAdd);
            return Ok("Imported.");
        }

        public ReverseImportActionResult Ignore(string ratingKey)
        {
            if (!IsEnabled())
            {
                return Refuse("Reverse import is disabled.");
            }

            var row = FindRow(ratingKey, out var error);
            if (row == null)
            {
                return error;
            }

            row.Ignored = true;
            row.UpdatedUtc = DateTime.UtcNow;
            _repository.Update(row);
            return Ok("Ignored.");
        }

        // Ron's "update" verb: re-run the import-decision engine for one item.
        // Distinct from Import — no library mutation, returns fresh classification.
        public ReverseImportActionResult UpdateRetryDecision(string ratingKey)
        {
            var gate = Gate(ratingKey);
            if (gate != null)
            {
                return gate;
            }

            var row = FindRow(ratingKey);
            if (!File.Exists(row.ResolvedPath))
            {
                return Refuse("File no longer exists at the resolved path.");
            }

            var (moviesToAdd, unmapped, decisions) = _importDecisionMaker.GetSceneImportDecisions(new List<string> { row.ResolvedPath });
            var classification = unmapped.Count > 0 ? nameof(ReverseImportClassification.NoMetadataMatch)
                              : moviesToAdd.Count > 0 ? nameof(ReverseImportClassification.Importable)
                              : decisions.Count > 0 ? nameof(ReverseImportClassification.Duplicate)
                              : nameof(ReverseImportClassification.Unmapped);
            return new ReverseImportActionResult { Success = true, Classification = classification, Reason = $"Retry decision: {classification}." };
        }

        // Delete-reviewed — eight R3 rails, in order. Never auto, never raw.
        public ReverseImportActionResult DeleteReviewed(string ratingKey, string expectedPath, long? expectedSize, DateTime? expectedMtimeUtc, bool hardDeleteConsent, bool confirmed)
        {
            // Rail 8: explicit, confirmed, per-item.
            if (!confirmed)
            {
                return Refuse("Delete not confirmed.");
            }

            if (!IsEnabled())
            {
                return Refuse("Reverse import is disabled.");
            }

            var row = FindRow(ratingKey, out var error);
            if (row == null)
            {
                return error;
            }

            if (row.Ignored)
            {
                return Refuse("Item is ignored.");
            }

            // Rail 6 (CONCERN 7 fix): DB-mapped items route to Whisparr's own
            // delete. FindByPath is exact folder equality, but Plex gives a FILE
            // path — walk ancestor directories against known movie paths so a
            // file inside a mapped folder is caught. Fail closed on check error.
            if (!string.IsNullOrWhiteSpace(row.ResolvedPath))
            {
                try
                {
                    if (IsInsideMappedMovieFolder(row.ResolvedPath) ||
                        _movieService.FindByPath(row.ResolvedPath) != null ||
                        (row.Title != null && row.Year != null && _movieService.FindByTitle(row.Title, row.Year.Value) != null))
                    {
                        return Refuse("Item is mapped to an existing Movie; use Whisparr's own delete path.");
                    }
                }
                catch (Exception ex)
                {
                    return Refuse("DB-mapped check failed: " + ex.Message);
                }
            }

            // Rail 1+2: path ONLY from a fresh metadata fetch; fail closed if unresolved.
            var settings = FirstPlexSettings();
            if (settings == null)
            {
                return Refuse("No Plex server configured.");
            }

            PlexMetadataItem meta;
            try
            {
                meta = _plexProxy.GetMetadata(ratingKey, settings);
            }
            catch (Exception ex)
            {
                return Refuse("Metadata refetch failed: " + ex.Message);
            }

            var freshPath = meta?.FirstLocation();
            if (string.IsNullOrWhiteSpace(freshPath))
            {
                return Refuse("Path could not be resolved from Plex metadata (report-only).");
            }

            if (!string.Equals(freshPath, expectedPath, StringComparison.Ordinal) ||
                !string.Equals(freshPath, row.ResolvedPath, StringComparison.Ordinal))
            {
                return Refuse("Resolved path changed since preview; re-scan before deleting.");
            }

            // Rail 3: execute-time filesystem identity revalidation (size + mtime).
            FileInfo info;
            try
            {
                info = new FileInfo(freshPath);
                if (!info.Exists)
                {
                    return Refuse("File no longer exists.");
                }
            }
            catch (Exception ex)
            {
                return Refuse("Identity check failed: " + ex.Message);
            }

            // Rail 3 (BLOCKER 1 fix): ALWAYS compare live identity against the
            // PERSISTED row identity captured at scan. Caller-supplied
            // expectedSize/expectedMtimeUtc may tighten, never relax. Missing
            // persisted identity fails closed.
            if (!row.FileSize.HasValue || !row.LastWriteTimeUtc.HasValue)
            {
                return Refuse("Persisted file identity is missing; re-scan before deleting.");
            }

            if (info.Length != row.FileSize.Value)
            {
                return Refuse("File size changed since preview (persisted identity).");
            }

            if (Math.Abs((info.LastWriteTimeUtc - row.LastWriteTimeUtc.Value).TotalSeconds) > 1)
            {
                return Refuse("File mtime changed since preview (persisted identity).");
            }

            if (expectedSize.HasValue && info.Length != expectedSize.Value)
            {
                return Refuse("File size changed since preview.");
            }

            if (expectedMtimeUtc.HasValue && Math.Abs((info.LastWriteTimeUtc - expectedMtimeUtc.Value).TotalSeconds) > 1)
            {
                return Refuse("File mtime changed since preview.");
            }

            // Rail 4: containment under configured roots / Plex-section paths.
            var allowed = SafeRoots();
            var sectionPaths = new List<string>();
            try
            {
                foreach (var section in _plexProxy.GetMovieSections(settings))
                {
                    sectionPaths.AddRange(section.Locations?.Select(l => l.Path).Where(p => !string.IsNullOrWhiteSpace(p)) ?? Enumerable.Empty<string>());
                }
            }
            catch (Exception ex)
            {
                return Refuse("Section enumeration failed: " + ex.Message);
            }

            allowed.AddRange(sectionPaths);
            if (!IsContained(freshPath, allowed))
            {
                return Refuse("Resolved path escapes configured root folders / Plex-section paths.");
            }

            // Rail 7: protections — favorites, PurgeExemptGenres, kill list.
            var protection = ProtectedReason(meta);
            if (protection != null)
            {
                return Refuse(protection);
            }

            // Rail 5: recycle-honest. Without explicit hard-delete consent the
            // recycle bin must be configured AND verified to exist; a null
            // DeleteFile result (unset bin -> permanent delete) is a refusal.
            if (hardDeleteConsent)
            {
                row.HardDeleteConsent = true;
                row.UpdatedUtc = DateTime.UtcNow;
                _repository.Update(row);
                _diskProvider.DeleteFile(freshPath);
                return Ok("Hard-deleted with explicit per-item consent.");
            }

            // Rail 5 (option A): gate the provider call on a verified-configured,
            // writable, unchanged bin, then call DeleteFileToVerifiedBin, which
            // NEVER re-reads _configService.RecycleBin and NEVER permanently
            // deletes — the TOCTOU residual from the BLOCKER 3 fix is CLOSED
            // for this path. RecycleBinException becomes a refusal.
            var bin = _configService.RecycleBin;
            if (string.IsNullOrWhiteSpace(bin) || !Directory.Exists(bin) || !IsWritable(bin))
            {
                return Refuse("Recycle bin is not configured/verified/writable. Refusing delete (no hard-delete fallback).");
            }

            if (!string.Equals(_configService.RecycleBin, bin, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(_configService.RecycleBin))
            {
                return Refuse("Recycle bin configuration changed; refusing delete.");
            }

            string destination;
            try
            {
                destination = _recycleBinProvider.DeleteFileToVerifiedBin(freshPath, "", bin);
            }
            catch (RecycleBinException ex)
            {
                return Refuse("Recycle bin operation refused: " + ex.Message);
            }

            if (destination == null)
            {
                return Refuse("Recycle bin provider returned no destination. Treated as refusal.");
            }

            return Ok($"Moved to recycle bin: {destination}");
        }

        // ---- helpers -------------------------------------------------------

        public static string ExtensionClassification(string path)
        {
            var ext = Path.GetExtension(path ?? string.Empty);
            if (ExecutableExtensions.Contains(ext))
            {
                return nameof(ReverseImportClassification.ExecutableFile);
            }

            if (DangerousExtensions.Contains(ext))
            {
                return nameof(ReverseImportClassification.DangerousFile);
            }

            if (!MediaExtensions.Contains(ext))
            {
                return nameof(ReverseImportClassification.UnsupportedExtension);
            }

            return null;
        }

        private static bool IsWritable(string directory)
        {
            try
            {
                var probe = Path.Combine(directory, ".ri-write-probe-" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, string.Empty);
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private bool IsInsideMappedMovieFolder(string filePath)
        {
            var moviePaths = _movieService.AllMoviePaths();
            if (moviePaths == null)
            {
                return false;
            }

            var full = Path.GetFullPath(filePath);
            var ancestor = Path.GetDirectoryName(full);
            while (!string.IsNullOrWhiteSpace(ancestor))
            {
                var ancestorFull = Path.GetFullPath(ancestor);
                if (moviePaths.Values.Any(mp => !string.IsNullOrWhiteSpace(mp) &&
                    string.Equals(Path.GetFullPath(mp), ancestorFull, StringComparison.Ordinal)))
                {
                    return true;
                }

                ancestor = Path.GetDirectoryName(ancestorFull);
            }

            return false;
        }

        // Mirrors SceneFilterPurgeService.cs:1058-1137 containment discipline:
        // reject empty/rooted, dot segments, lexical escape, link/junction escape.
        public static bool IsContained(string path, IEnumerable<string> allowedRoots)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            foreach (var root in allowedRoots ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(root))
                {
                    continue;
                }

                try
                {
                    var rootFull = Path.GetFullPath(root);
                    var full = Path.GetFullPath(path);
                    if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var relative = Path.GetRelativePath(rootFull, full);
                    var segments = relative.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
                    if (segments.Any(s => s == "." || s == ".."))
                    {
                        continue;
                    }

                    // Resolve link/junction chain segment-by-segment from the
                    // root. BLOCKER 2 fix: normalize EVERY link target (rooted
                    // included — GetFullPath collapses ../.) before assigning,
                    // bound hops, and re-check containment after each hop.
                    // Fail closed on any resolution error.
                    const int maxHops = 16;
                    var current = rootFull;
                    var hops = 0;
                    foreach (var segment in segments)
                    {
                        current = Path.GetFullPath(Path.Combine(current, segment));
                        var info = Directory.Exists(current) ? (FileSystemInfo)new DirectoryInfo(current)
                                        : File.Exists(current) ? new FileInfo(current) : null;
                        while (info?.LinkTarget != null)
                        {
                            if (++hops > maxHops)
                            {
                                return false;
                            }

                            var target = info.LinkTarget;
                            target = Path.IsPathRooted(target)
                                ? Path.GetFullPath(target)
                                : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(current), target));
                            current = target;
                            if (!current.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                            {
                                return false;
                            }

                            info = Directory.Exists(current) ? (FileSystemInfo)new DirectoryInfo(current)
                                    : File.Exists(current) ? new FileInfo(current) : null;
                        }
                    }

                    if (current.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
                catch
                {
                    // Fail closed on any resolution error for this root.
                }
            }

            return false;
        }

        private string ProtectedReason(PlexMetadataItem meta)
        {
            if (meta == null)
            {
                return null;
            }

            SceneFilterSettings s;
            try
            {
                s = _settingsService.GetSettings();
            }
            catch (Exception ex)
            {
                // CONCERN 6 fix: fail CLOSED — protections must never fail open.
                return "Protection state unavailable (" + ex.Message + "); refusing delete.";
            }

            if (s == null)
            {
                return "Protection state unavailable (no settings); refusing delete.";
            }

            var genreNames = (meta.Genres ?? new List<PlexNamedTag>()).Select(g => g.Tag ?? g.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
            foreach (var genre in genreNames)
            {
                foreach (var exempt in s.PurgeExemptGenres ?? new List<string>())
                {
                    if (genre.StartsWith(exempt, StringComparison.OrdinalIgnoreCase) || string.Equals(genre, exempt, StringComparison.OrdinalIgnoreCase))
                    {
                        return $"Protected: genre '{genre}' matches PurgeExemptGenres.";
                    }
                }
            }

            var performerNames = (meta.Roles ?? new List<PlexNamedTag>()).Select(r => r.Tag ?? r.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
            foreach (var performer in performerNames)
            {
                if ((s.FavoritePerformers ?? new List<string>()).Any(f => string.Equals(f, performer, StringComparison.OrdinalIgnoreCase)))
                {
                    return $"Protected: favorite performer '{performer}'.";
                }

                if ((s.KillList ?? new List<string>()).Any(k => (k ?? string.Empty).Split('\0')[0].Equals(performer, StringComparison.OrdinalIgnoreCase)))
                {
                    return $"Protected: kill-list performer '{performer}' (delete via purge path only).";
                }
            }

            return null;
        }

        private ReverseImportActionResult Gate(string ratingKey)
        {
            if (!IsEnabled())
            {
                return Refuse("Reverse import is disabled.");
            }

            if (FindRow(ratingKey, out var error) == null)
            {
                return error;
            }

            if (string.IsNullOrWhiteSpace(FindRow(ratingKey).ResolvedPath))
            {
                return Refuse("Path unresolved — report-only, no action available.");
            }

            return null;
        }

        private static ReverseImportActionResult Refuse(string message) =>
            new ReverseImportActionResult { Success = false, Refused = true, Error = message, Reason = message };

        private static ReverseImportActionResult Ok(string message) =>
            new ReverseImportActionResult { Success = true, Reason = message };

        private SceneFilterReverseImportReport FindRow(string ratingKey, out ReverseImportActionResult error)
        {
            error = null;
            var row = _repository.All().FirstOrDefault(r => string.Equals(r.RatingKey, ratingKey, StringComparison.Ordinal));
            if (row == null)
            {
                error = new ReverseImportActionResult { Success = false, Refused = true, Error = "Item not found in reverse-import report." };
            }

            return row;
        }

        private SceneFilterReverseImportReport FindRow(string ratingKey) => FindRow(ratingKey, out _);

        private bool Persist(SceneFilterReverseImportReport row)
        {
            var existing = _repository.All().FirstOrDefault(r => string.Equals(r.RatingKey, row.RatingKey, StringComparison.Ordinal));
            if (existing != null)
            {
                existing.Title = row.Title;
                existing.Year = row.Year;
                existing.ResolvedPath = row.ResolvedPath;
                existing.Classification = row.Classification;
                existing.Reason = row.Reason;
                existing.FileSize = row.FileSize;
                existing.LastWriteTimeUtc = row.LastWriteTimeUtc;
                existing.LastScanUtc = row.LastScanUtc;
                existing.UpdatedUtc = row.UpdatedUtc;
                _repository.Update(existing);
            }
            else
            {
                row.UpdatedUtc = row.LastScanUtc;
                _repository.Insert(row);
            }

            return true;
        }

        private SceneFilterReverseImportReport Classify(PlexSectionItem item, PlexMetadataItem meta, List<string> roots, List<string> sectionPaths)
        {
            var now = DateTime.UtcNow;
            var row = new SceneFilterReverseImportReport
            {
                RatingKey = item?.Id,
                Title = item?.Title ?? meta?.Title,
                Year = item?.Year != 0 ? item.Year : (meta?.Year ?? (int?)null),
                LastScanUtc = now
            };

            var path = meta?.FirstLocation();
            if (string.IsNullOrWhiteSpace(path))
            {
                row.Classification = nameof(ReverseImportClassification.Unmapped);
                row.Reason = "Path could not be resolved from Plex metadata (fileless / metadata 404 / no Part.location). Report-only; no delete offered.";
                return row;
            }

            row.ResolvedPath = path;
            try
            {
                var info = new FileInfo(path);
                if (info.Exists)
                {
                    row.FileSize = info.Length;
                    row.LastWriteTimeUtc = info.LastWriteTimeUtc;
                }
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Reverse import: could not stat {0}", path);
            }

            var extClass = ExtensionClassification(path);
            if (extClass != null)
            {
                row.Classification = extClass;
                row.Reason = $"Extension '{Path.GetExtension(path)}' is not importable.";
                return row;
            }

            if (Parser.Parser.ParseMoviePath(path) == null)
            {
                row.Classification = nameof(ReverseImportClassification.ParseFailed);
                row.Reason = "Filename could not be parsed.";
                return row;
            }

            var allowed = roots.Concat(sectionPaths).ToList();
            if (!IsContained(path, allowed))
            {
                row.Classification = nameof(ReverseImportClassification.NotInRootFolder);
                row.Reason = "Resolved path is outside configured root folders and Plex-section paths.";
                return row;
            }

            try
            {
                if (_movieService.FindByPath(path) != null ||
                    (row.Title != null && row.Year != null && _movieService.FindByTitle(row.Title, row.Year.Value) != null))
                {
                    row.Classification = nameof(ReverseImportClassification.Duplicate);
                    row.Reason = "Already mapped in the Whisparr library.";
                    return row;
                }
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Reverse import: DB cross-check failed for {0}", path);
            }

            try
            {
                var (moviesToAdd, unmapped, _) = _importDecisionMaker.GetSceneImportDecisions(new List<string> { path });
                if (unmapped.Count > 0)
                {
                    row.Classification = nameof(ReverseImportClassification.NoMetadataMatch);
                    row.Reason = "ImportDecisionMaker found no metadata match (Unmapped).";
                    return row;
                }

                if (moviesToAdd.Count == 0)
                {
                    row.Classification = nameof(ReverseImportClassification.Duplicate);
                    row.Reason = "ImportDecisionMaker reports no new movie to add.";
                    return row;
                }
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Reverse import: decision engine failed for {0}", path);
            }

            row.Classification = nameof(ReverseImportClassification.Importable);
            row.Reason = "Resolved, contained, and import-decision-ready.";
            return row;
        }

        private PlexMetadataItem SafeMetadata(string ratingKey, PlexServerSettings settings)
        {
            try
            {
                return _plexProxy.GetMetadata(ratingKey, settings);
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Reverse import: metadata fetch failed for {0}", ratingKey);
                return null;
            }
        }

        private List<string> SafeRoots()
        {
            try
            {
                return _rootFolderService.All()?.Select(r => r.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToList() ?? new List<string>();
            }
            catch (Exception ex)
            {
                _logger.Warn(ex, "Reverse import: root folder enumeration failed.");
                return new List<string>();
            }
        }

        // F4 scoping gate: a Plex section is only in scope for reverse import when its
        // path overlaps a configured Whisparr root folder (the scene library). This keeps
        // the scan from ever enumerating, fetching metadata for, or classifying items in
        // unrelated libraries (e.g. a legitimate movie folder that is not a Whisparr root).
        // Fail-closed: with no roots configured, nothing is in scope.
        //
        // RESIDUAL (cross-platform path namespace): PathsOverlap compares raw path strings
        // via Path.GetFullPath, which applies the HOST OS's path semantics. This assumes the
        // Whisparr root folders and the Plex-reported section paths share the same path
        // namespace/OS — true for the standard same-Windows-box deployment (root D:\stuff\,
        // sections D:\stuff / D:\movies). A heterogeneous deploy (e.g. Whisparr on Linux
        // comparing Windows-shaped Plex paths, or a UNC/mount-notation mismatch) could
        // mis-skip an in-scope section. Skipped sections are surfaced in the scan report
        // (SkippedSections) as a breadcrumb. Proper cross-namespace handling would require
        // an explicit path-mapping/realpath policy applied before this gate; tracked as a
        // residual in ~/moa-reviews/scene-filter-scopefix-20261228/DISPOSITION.md.
        private static bool SectionInScope(List<string> sectionPaths, List<string> roots)
        {
            if (roots == null || roots.Count == 0)
            {
                return false;
            }

            foreach (var sectionPath in sectionPaths ?? new List<string>())
            {
                foreach (var root in roots)
                {
                    if (PathsOverlap(sectionPath, root))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        // True when two paths are equal or one is an ancestor of the other, compared at a
        // path-separator boundary (so "D:\stuff" does not spuriously match "D:\stuffie").
        private static bool PathsOverlap(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            {
                return false;
            }

            try
            {
                var sep = Path.DirectorySeparatorChar;
                var alt = Path.AltDirectorySeparatorChar;
                var ap = Path.GetFullPath(a).TrimEnd(sep, alt);
                var bp = Path.GetFullPath(b).TrimEnd(sep, alt);
                return string.Equals(ap, bp, StringComparison.OrdinalIgnoreCase)
                    || ap.StartsWith(bp + sep, StringComparison.OrdinalIgnoreCase)
                    || bp.StartsWith(ap + sep, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private PlexServerSettings FirstPlexSettings()
        {
            try
            {
                foreach (var definition in _notificationFactory.All())
                {
                    if (definition?.Settings is PlexServerSettings settings && settings.UpdateLibrary && settings.IsValid)
                    {
                        return settings;
                    }
                }
            }
            catch
            {
                // fall through
            }

            return null;
        }
    }
}
