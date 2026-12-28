using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Movies.Credits;
using NzbDrone.Core.Movies.Performers;

namespace NzbDrone.Core.SceneFilters.Tests
{
    // Coverage note: the purge service had ZERO test coverage while
    // being the most destructive code in the fork. These tests lock in every
    // safety property the three review rounds demanded, each traceable to the
    // finding that produced it:
    //
    // dryRun default / bodyless safety -> (controller: verified by inspection,
    // request?.DryRun ?? true; no Api.V3 test project)
    // migration 250 columns + defaults -> (covered by out-of-tree migration probes in
    // external review tooling; no in-tree harness test)
    // fail-closed: no credits -> Evaluate_NoCredits_Keeps
    // fail-closed: unresolved credits -> Evaluate_UnresolvedCredits_Keeps
    // fail-closed: empty genres + exemptions -> Evaluate_EmptyGenresWithExemptions_Keeps
    // fail-closed: unknown age -> Evaluate_UnknownAge_NotEligible
    // zero-anchor favorites gate -> Purge_FavoritesMatchNothing_Refuses
    // zero-anchor: override scene anchors -> Purge_OverrideSceneWithFavorite_Anchors
    // preview binding (token required) -> Purge_RealRun_NoToken_Refuses
    // preview binding (settings drift) -> Purge_RealRun_SettingsChanged_Refuses
    // preview binding (confirm = preview set) -> Purge_Confirm_DeletesExactlyPreviewedSet
    // (also asserts (Movie,MovieFile) overload used
    // and deleteFiles:true NEVER — folder-recycle guard)
    // mid-run settings drift aborts -> Purge_MidRunSettingsDrift_AbortsRemainder
    // eligible-set intersection (rowid reuse) -> Purge_Confirm_IntersectsEligibleSet
    // token one-shot on refusal -> Purge_TokenConsumedOnHashMismatchRefusal
    // real-run scan errors abort -> Purge_RealRun_ScanErrors_Refuse
    // RelativePath containment (rooted) -> Purge_RootedRelativePath_RefusesScene
    // RelativePath containment (escaping) -> Purge_EscapingRelativePath_RefusesScene
    // scheduled respects PurgeAutoRun -> Execute_AutoRunOff_Skips
    // scheduled dry command never deletes -> Execute_DryRunCommand_NeverDeletes
    // scheduled aborts on scan errors -> Execute_Scheduled_ScanErrors_Abort
    public class SceneFilterPurgeServiceTests
    {
        private Mock<IMovieService> _movieService;
        private Mock<IMovieRepository> _movieRepository;
        private Mock<IMovieMetadataRepository> _metadataRepository;
        private Mock<ICreditService> _creditService;
        private Mock<IPerformerRepository> _performerRepository;
        private Mock<IMediaFileService> _mediaFileService;
        private Mock<IDeleteMediaFiles> _deleteMediaFiles;
        private Mock<ISceneFilterSettingsService> _settingsService;
        private SceneFilterPurgeService _service;

        private SceneFilterSettings _settings;

        [SetUp]
        public void SetUp()
        {
            _movieService = new Mock<IMovieService>();
            _movieRepository = new Mock<IMovieRepository>();
            _metadataRepository = new Mock<IMovieMetadataRepository>();
            _creditService = new Mock<ICreditService>();
            _performerRepository = new Mock<IPerformerRepository>();
            _mediaFileService = new Mock<IMediaFileService>();
            _deleteMediaFiles = new Mock<IDeleteMediaFiles>();
            _settingsService = new Mock<ISceneFilterSettingsService>();

            _settings = new SceneFilterSettings
            {
                Enabled = true,
                PurgeEnabled = true,
                PurgeAutoRun = true,
                PurgeAfterMonths = 3,
                FavoritePerformers = new List<string> { "favoriteone" },
                KillList = new List<string>(),
                PurgeExemptGenres = new List<string>(),
            };

            _settingsService.Setup(m => m.GetSettings()).Returns(_settings);

            // Permissive defaults: no files, no movies, no credits unless a test adds them.
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile>());
            _mediaFileService.Setup(m => m.GetFilesByMovie(It.IsAny<int>())).Returns(new List<MovieFile>());
            _movieRepository.Setup(m => m.All()).Returns(new List<Movie>());
            _movieRepository.Setup(m => m.FindByIds(It.IsAny<List<int>>())).Returns(new List<Movie>());
            _movieService.Setup(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>())).Returns(true);
            _movieRepository.Setup(m => m.Find(It.IsAny<int>()))
                .Returns((int id) => _libraryMovies.FirstOrDefault(m => m.Id == id));
            _metadataRepository.Setup(m => m.Get(It.IsAny<IEnumerable<int>>())).Returns(new List<MovieMetadata>());
            _metadataRepository.Setup(m => m.Get(It.IsAny<int>()))
                .Returns((int id) => _libraryMetadata.FirstOrDefault(m => m.Id == id));
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>())).Returns(new List<Credit>());
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadataRaw(It.IsAny<int>())).Returns(new List<Credit>());
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>())).Returns(new List<Performer>());
            _performerRepository.Setup(m => m.FindByCleanNameExact(It.IsAny<string>())).Returns((Performer)null);

            _service = new SceneFilterPurgeService(
                _movieService.Object,
                _movieRepository.Object,
                _metadataRepository.Object,
                _creditService.Object,
                _performerRepository.Object,
                _mediaFileService.Object,
                _deleteMediaFiles.Object,
                _settingsService.Object,
                NzbDrone.Common.Instrumentation.NzbDroneLogger.GetLogger(typeof(SceneFilterPurgeServiceTests)));
        }

        // ---- fixtures -------------------------------------------------------

        private static Movie Movie_(int id, string title, string path, DateTime added, int metadataId) =>
            new () { Id = id, Title = title, Path = path, Added = added, MovieMetadataId = metadataId };

        // Unique ids per file: the file-set binding compares
        // file IDS, so fixtures must not all default to 0 (vacuous pass).
        private static int _nextFileId = 1;

        private static MovieFile File_(int movieId, string relativePath, DateTime dateAdded) =>
            new () { Id = _nextFileId++, MovieId = movieId, RelativePath = relativePath, DateAdded = dateAdded };

        private static MovieMetadata Metadata_(int id, params string[] genres) =>
            new () { Id = id, Genres = genres.ToList() };

        private static Credit Credit_(string name, string foreignId = null) =>
            new () { Performer = new () { Name = name }, PerformerForeignId = foreignId };

        private static Performer Performer_(string cleanName, string foreignId = null) =>
            new () { Name = cleanName, CleanName = cleanName, ForeignId = foreignId };

        private void GivenLibrary(params Movie[] movies)
        {
            _libraryMovies.Clear();
            _libraryMovies.AddRange(movies);
            _movieRepository.Setup(m => m.All()).Returns(movies.ToList());
            _movieRepository.Setup(m => m.FindByIds(It.IsAny<List<int>>()))
                .Returns((List<int> ids) => movies.Where(m => ids.Contains(m.Id)).ToList());
        }

        // Bulk metadata stub + per-candidate Get(int) delegation registry.
        private void GivenMetadata(params MovieMetadata[] metadata)
        {
            _libraryMetadata.Clear();
            _libraryMetadata.AddRange(metadata);
            _metadataRepository.Setup(m => m.Get(It.IsAny<IEnumerable<int>>())).Returns(metadata.ToList());
        }

        private readonly List<MovieFile> _allFiles = new ();

        // Per-candidate confirm reads (CAS fix) go through Find(int) and
        // metadata Get(int) — NOT the scan snapshots. These class-level lists
        // are the delegation targets; GivenLibrary/GivenMetadata populate them.
        private readonly List<Movie> _libraryMovies = new ();
        private readonly List<MovieMetadata> _libraryMetadata = new ();

        private void GivenFile(int movieId, string relativePath = "scene.mkv", DateTime? dateAdded = null)
        {
            _allFiles.Add(File_(movieId, relativePath, dateAdded ?? DateTime.UtcNow.AddDays(-100)));
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(_allFiles);
            _mediaFileService.Setup(m => m.GetFilesByMovie(movieId))
                .Returns(_allFiles.Where(f => f.MovieId == movieId).ToList());
        }

        private void GivenCredits(int metadataId, params Credit[] credits)
        {
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(metadataId)).Returns(credits.ToList());
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadataRaw(metadataId)).Returns(credits.ToList());
        }

        // Discriminating wiring for the mixed-resolution case: the inner-join
        // mock returns ONLY credits that resolve to a Performer (the ghost is
        // dropped, as the real inner join does); the raw/LEFT-join mock returns
        // EVERY credit, ghost included (Performer null). A quota path reading
        // the inner-join method therefore never sees the ghost and evicts.
        private void GivenCreditsMixedResolution(int metadataId, Credit[] resolvedCredits, Credit[] ghostCredits)
        {
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(metadataId)).Returns(resolvedCredits.ToList());
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadataRaw(metadataId))
                .Returns(resolvedCredits.Concat(ghostCredits).ToList());
        }

        private void GivenPerformer(string cleanName, string foreignId = null) =>
            _performerRepository.Setup(m => m.FindByCleanNameExact(cleanName)).Returns(Performer_(cleanName, foreignId));

        private static readonly DateTime Old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime Recent = DateTime.UtcNow.AddDays(-1);

        // ---- gate: disabled / empty favorites --------------------------------

        [Test]
        public void Purge_PurgeDisabled_DoesNothing()
        {
            _settings.PurgeEnabled = false;
            var report = _service.Purge(dryRun: false);

            report.WouldPurge.Should().Be(0);
            report.Purged.Should().Be(0);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(It.IsAny<List<int>>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        }

        [Test]
        public void Purge_EmptyFavorites_Refuses()
        {
            _settings.FavoritePerformers = new List<string>();
            GivenLibrary(Movie_(1, "Old Scene", "/media/1", Old, 10));
            GivenFile(1);

            var report = _service.Purge(dryRun: true);

            report.RefusalReason.Should().NotBeNullOrEmpty();
            report.WouldPurge.Should().Be(0);
        }

        [Test]
        public void Purge_WhitespaceOnlyFavorites_Refuses()
        {
            _settings.FavoritePerformers = new List<string> { " ", "" };
            GivenLibrary(Movie_(1, "Old Scene", "/media/1", Old, 10));
            GivenFile(1);

            var report = _service.Purge(dryRun: true);

            report.RefusalReason.Should().NotBeNullOrEmpty();
            report.WouldPurge.Should().Be(0);
        }

        // ---- fail-closed evaluation ------------------------------------------

        [Test]
        public void Evaluate_NoCredits_Keeps()
        {
            GivenLibrary(Movie_(1, "Scene", "/media/1", Old, 10));
            GivenFile(1);
            GivenMetadata(Metadata_(10, "drama"));
            GivenCredits(10); // empty credits
            GivenPerformer("favoriteone");

            var report = _service.Purge(dryRun: true);

            report.SkippedNoCredits.Should().Be(1);
            report.WouldPurge.Should().Be(0);
        }

        [Test]
        public void Evaluate_UnresolvedCredits_Keeps()
        {
            GivenLibrary(Movie_(1, "Scene", "/media/1", Old, 10));
            GivenFile(1);
            GivenMetadata(Metadata_(10, "drama"));
            GivenCredits(10, Credit_("Unknown Person")); // no performer record
            GivenPerformer("favoriteone");

            var report = _service.Purge(dryRun: true);

            report.SkippedUnresolvedCredits.Should().Be(1);
            report.WouldPurge.Should().Be(0);
        }

        [Test]
        public void Evaluate_EmptyGenresWithExemptions_Keeps()
        {
            // empty genre list is UNKNOWN, not "no exemption match".
            _settings.PurgeExemptGenres = new List<string> { "christmas" };
            GivenLibrary(Movie_(1, "Scene", "/media/1", Old, 10));
            GivenFile(1);
            GivenMetadata(Metadata_(10)); // Genres = empty list
            GivenCredits(10, Credit_("Someone"));
            GivenPerformer("someone");
            GivenPerformer("favoriteone");

            var report = _service.Purge(dryRun: true);

            report.SkippedNoMetadata.Should().Be(1);
            report.WouldPurge.Should().Be(0);
        }

        [Test]
        public void Evaluate_FavoriteScene_IsKept()
        {
            GivenLibrary(Movie_(1, "Scene", "/media/1", Old, 10));
            GivenFile(1);
            GivenMetadata(Metadata_(10, "drama"));
            GivenCredits(10, Credit_("FavoriteOne", "fav-1"));
            GivenPerformer("favoriteone", "fav-1");

            var report = _service.Purge(dryRun: true);

            report.KeptFavorite.Should().Be(1);
            report.WouldPurge.Should().Be(0);
        }

        [Test]
        public void Evaluate_ExemptGenreScene_IsKept()
        {
            _settings.PurgeExemptGenres = new List<string> { "christmas" };
            GivenLibrary(Movie_(1, "Holiday Scene", "/media/1", Old, 10));
            GivenFile(1);
            GivenMetadata(Metadata_(10, "Christmas Special"));
            GivenCredits(10, Credit_("Someone"));
            GivenPerformer("someone");

            var report = _service.Purge(dryRun: true);

            report.KeptExemptGenre.Should().Be(1);
            report.WouldPurge.Should().Be(0);
        }

        [Test]
        public void Evaluate_OverrideBeatsFavoriteAndExemption()
        {
            _settings.PurgeExemptGenres = new List<string> { "christmas" };
            _settings.KillList = SceneFilterSettings.EncodeKillList(new List<string>(), new List<string> { "badactor" });
            GivenLibrary(Movie_(1, "Scene", "/media/1", Old, 10));
            GivenFile(1);
            GivenMetadata(Metadata_(10, "Christmas Special"));
            GivenCredits(10, Credit_("FavoriteOne", "fav-1"), Credit_("BadActor", "bad-1"));
            GivenPerformer("favoriteone", "fav-1");
            GivenPerformer("badactor", "bad-1");

            var report = _service.Purge(dryRun: true);

            report.PurgedOverride.Should().Be(1);
            report.WouldPurge.Should().Be(1);
        }

        [Test]
        public void Evaluate_YoungScene_NotEligible()
        {
            GivenLibrary(Movie_(1, "Fresh Scene", "/media/1", Recent, 10));
            GivenFile(1, dateAdded: Recent);

            var report = _service.Purge(dryRun: true);

            report.ScenesEligible.Should().Be(0);
            report.WouldPurge.Should().Be(0);
        }

        [Test]
        public void Evaluate_UnknownAge_NotEligible()
        {
            // default(DateTime) Added + no valid file DateAdded => unknown => keep.
            GivenLibrary(Movie_(1, "Scene", "/media/1", default, 10));
            _mediaFileService.Setup(m => m.GetAllMovieFiles())
                .Returns(new List<MovieFile> { File_(1, "scene.mkv", default) });

            var report = _service.Purge(dryRun: true);

            report.ScenesEligible.Should().Be(0);
            report.WouldPurge.Should().Be(0);
        }

        // ---- zero-anchor favorites gate --------------------------------------

        [Test]
        public void Purge_FavoritesMatchNothing_Refuses()
        {
            // typo'd/dummy favorites must not authorize mass-delete.
            _settings.FavoritePerformers = new List<string> { "nonexistent-performer" };
            GivenLibrary(Movie_(1, "Old Scene", "/media/1", Old, 10));
            GivenFile(1);
            GivenMetadata(Metadata_(10, "drama"));
            GivenCredits(10, Credit_("Someone"));
            GivenPerformer("someone");

            var report = _service.Purge(dryRun: true);

            report.RefusalReason.Should().NotBeNullOrEmpty();
            report.WouldPurge.Should().Be(0);
            report.PreviewId.Should().BeNull();
        }

        [Test]
        public void Purge_OverrideSceneWithFavorite_Anchors()
        {
            // an override-purged scene that also contains a
            // favorite must still register the anchor (no false refusal).
            _settings.KillList = SceneFilterSettings.EncodeKillList(new List<string>(), new List<string> { "badactor" });
            GivenLibrary(Movie_(1, "Scene", "/media/1", Old, 10));
            GivenFile(1);
            GivenMetadata(Metadata_(10, "drama"));
            GivenCredits(10, Credit_("FavoriteOne", "fav-1"), Credit_("BadActor", "bad-1"));
            GivenPerformer("favoriteone", "fav-1");
            GivenPerformer("badactor", "bad-1");

            var report = _service.Purge(dryRun: true);

            report.RefusalReason.Should().BeNullOrEmpty();
            report.PurgedOverride.Should().Be(1);
            report.WouldPurge.Should().Be(1);
        }

        // ---- preview binding ---------------------------------------------------

        [Test]
        public void Purge_RealRun_NoToken_Refuses()
        {
            GivenLibrary(Movie_(1, "Old Scene", "/media/1", Old, 10));
            GivenFile(1);
            GivenMetadata(Metadata_(10, "drama"));
            GivenCredits(10, Credit_("Someone"));
            GivenPerformer("someone");
            GivenPerformer("favoriteone"); // anchor present via another scene? no — see below

            // Add a favorite-matching scene so the zero-anchor gate doesn't fire first.
            GivenLibrary(
                Movie_(1, "Old Scene", "/media/1", Old, 10),
                Movie_(2, "Favorite Scene", "/media/2", Old, 11));
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile>
            {
                File_(1, "a.mkv", Old), File_(2, "b.mkv", Old),
            });
            GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"));
            GivenCredits(10, Credit_("Someone"));
            GivenCredits(11, Credit_("FavoriteOne", "fav-1"));
            GivenPerformer("someone");
            GivenPerformer("favoriteone", "fav-1");

            var report = _service.Purge(dryRun: false, previewId: null);

            report.RefusalReason.Should().NotBeNullOrEmpty();
            report.Purged.Should().Be(0);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(It.IsAny<List<int>>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        }

        [Test]
        public void Purge_RealRun_SettingsChanged_Refuses()
        {
            GivenLibrary(
                Movie_(1, "Old Scene", "/media/1", Old, 10),
                Movie_(2, "Favorite Scene", "/media/2", Old, 11));
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile>
            {
                File_(1, "a.mkv", Old), File_(2, "b.mkv", Old),
            });
            GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"));
            GivenCredits(10, Credit_("Someone"));
            GivenCredits(11, Credit_("FavoriteOne", "fav-1"));
            GivenPerformer("someone");
            GivenPerformer("favoriteone", "fav-1");

            var dry = _service.Purge(dryRun: true);
            dry.PreviewId.Should().NotBeNullOrEmpty();

            // Change a purge-relevant setting after the scan.
            _settings.PurgeAfterMonths = 6;

            var report = _service.Purge(dryRun: false, previewId: dry.PreviewId);

            report.RefusalReason.Should().NotBeNullOrEmpty();
            report.Purged.Should().Be(0);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(It.IsAny<List<int>>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        }

        [Test]
        public void Purge_Confirm_DeletesExactlyPreviewedSet()
        {
            GivenLibrary(
                Movie_(1, "Old Scene", "/media/1", Old, 10),
                Movie_(2, "Favorite Scene", "/media/2", Old, 11),
                Movie_(3, "Another Old", "/media/3", Old, 12));
            var fileA = File_(1, "a.mkv", Old);
            var fileB = File_(2, "b.mkv", Old);
            var fileC = File_(3, "c.mkv", Old);
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile>
            {
                fileA, fileB, fileC,
            });
            GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"), Metadata_(12, "drama"));
            GivenCredits(10, Credit_("Someone"));
            GivenCredits(11, Credit_("FavoriteOne", "fav-1"));
            GivenCredits(12, Credit_("SomeoneElse"));
            GivenPerformer("someone");
            GivenPerformer("someoneelse");
            GivenPerformer("favoriteone", "fav-1");

            var dry = _service.Purge(dryRun: true);
            dry.WouldPurge.Should().Be(2); // scenes 1 and 3
            dry.PreviewId.Should().NotBeNullOrEmpty();

            // The confirm-time file set MUST be the same objects (same ids) the
            // scan previewed — binds file ids, not just movie ids.
            _mediaFileService.Setup(m => m.GetFilesByMovie(1)).Returns(new List<MovieFile> { fileA });
            _mediaFileService.Setup(m => m.GetFilesByMovie(3)).Returns(new List<MovieFile> { fileC });

            var report = _service.Purge(dryRun: false, previewId: dry.PreviewId);

            report.Purged.Should().Be(2);
            report.PurgedTitles.Should().BeEquivalentTo(new[] { "Old Scene", "Another Old" });

            // File-level delete via the (Movie, MovieFile) overload; folder recycle never.
            _deleteMediaFiles.Verify(m => m.DeleteMovieFile(It.IsAny<Movie>(), It.IsAny<MovieFile>()), Times.Exactly(2));
            _deleteMediaFiles.Verify(m => m.DeleteMovieFile(It.IsAny<MovieFile>()), Times.Never);

            // Records deleted IDENTITY-BOUND (CAS): one call per scene, bound
            // to the verified (id, MovieMetadataId) pair.
            _movieService.Verify(m => m.DeleteMovieIfIdentity(1, 10), Times.Once);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(3, 12), Times.Once);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(2, It.IsAny<int>()), Times.Never); // favorite never purged
            _movieService.Verify(m => m.DeleteMovies(It.IsAny<List<int>>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never); // no unbound batch deletes, never folder-recycle
        }

        [Test]
        public void Purge_Confirm_IntersectsEligibleSet()
        {
            // a rowid-reused/changed scene outside the current
            // eligible set must not be deleted even if its id was previewed.
            GivenLibrary(
                Movie_(1, "Old Scene", "/media/1", Old, 10),
                Movie_(2, "Favorite Scene", "/media/2", Old, 11));
            var fileA = File_(1, "a.mkv", Old);
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile>
            {
                fileA, File_(2, "b.mkv", Old),
            });
            GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"));
            GivenCredits(10, Credit_("Someone"));
            GivenCredits(11, Credit_("FavoriteOne", "fav-1"));
            GivenPerformer("someone");
            GivenPerformer("favoriteone", "fav-1");

            var dry = _service.Purge(dryRun: true);
            dry.PreviewId.Should().NotBeNullOrEmpty();

            // Between scan and confirm, scene 1 becomes ineligible (re-added recently).
            GivenLibrary(
                Movie_(1, "Old Scene", "/media/1", Recent, 10),
                Movie_(2, "Favorite Scene", "/media/2", Old, 11));

            _mediaFileService.Setup(m => m.GetFilesByMovie(1)).Returns(new List<MovieFile> { fileA });

            var report = _service.Purge(dryRun: false, previewId: dry.PreviewId);

            report.Purged.Should().Be(0); // scene 1 no longer eligible; scene 2 was never previewed
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(It.IsAny<List<int>>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        }

        [Test]
        public void Purge_SwapAfterScanBeforeConfirm_StaleSnapshotCannotDeleteReplacement()
        {
            // The loop-wide stale-snapshot repro: the scan previews scene 1
            // (no favorite); between scan and confirm, id 1 is replaced by a
            // FAVORITE scene. The confirm loop must re-read the CURRENT row —
            // a stale snapshot taken at the scan would authorize deletion of
            // the replacement.
            // Scene 2 anchors the favorite gate (a favorite must match some
            // eligible scene or the scan refuses the favorites as invalid).
            GivenLibrary(
                Movie_(1, "Old Scene", "/media/1", Old, 10),
                Movie_(2, "Favorite Scene", "/media/2", Old, 11));
            _mediaFileService.Setup(m => m.GetAllMovieFiles())
                .Returns(new List<MovieFile> { File_(1, "a.mkv", Old), File_(2, "b.mkv", Old) });
            _mediaFileService.Setup(m => m.GetFilesByMovie(1))
                .Returns(new List<MovieFile> { File_(1, "a.mkv", Old) });
            _mediaFileService.Setup(m => m.GetFilesByMovie(2))
                .Returns(new List<MovieFile> { File_(2, "b.mkv", Old) });
            GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"));
            GivenCredits(10, Credit_("Someone"));
            GivenCredits(11, Credit_("FavoriteOne", "fav-1"));
            GivenPerformer("someone");
            GivenPerformer("favoriteone", "fav-1");

            var dry = _service.Purge(dryRun: true);
            dry.WouldPurge.Should().Be(1); // scene 1 only; scene 2 is the favorite anchor

            // Swap under the id: id 1 now holds a favorite scene (meta 12).
            GivenLibrary(
                Movie_(1, "Replacement Favorite", "/media/1", Old, 12),
                Movie_(2, "Favorite Scene", "/media/2", Old, 11));
            GivenMetadata(Metadata_(12, "drama"), Metadata_(11, "drama"));
            GivenCredits(12, Credit_("FavoriteOne", "fav-1"));
            GivenCredits(11, Credit_("FavoriteOne", "fav-1"));
            GivenPerformer("favoriteone", "fav-1");

            var report = _service.Purge(dryRun: false, previewId: dry.PreviewId);

            report.Purged.Should().Be(0, "the replacement is a favorite — a stale snapshot must not authorize its deletion");
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(It.IsAny<List<int>>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        }

        [Test]
        public void Purge_TokenConsumedOnHashMismatchRefusal()
        {
            // a refused confirm must still consume the token —
            // restoring settings within the TTL must NOT make it replayable.
            GivenLibrary(
                Movie_(1, "Old Scene", "/media/1", Old, 10),
                Movie_(2, "Favorite Scene", "/media/2", Old, 11));
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile>
            {
                File_(1, "a.mkv", Old), File_(2, "b.mkv", Old),
            });
            GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"));
            GivenCredits(10, Credit_("Someone"));
            GivenCredits(11, Credit_("FavoriteOne", "fav-1"));
            GivenPerformer("someone");
            GivenPerformer("favoriteone", "fav-1");

            var dry = _service.Purge(dryRun: true);

            // Refusal #1: settings changed.
            _settings.PurgeAfterMonths = 6;
            var refused = _service.Purge(dryRun: false, previewId: dry.PreviewId);
            refused.RefusalReason.Should().NotBeNullOrEmpty();

            // Restore settings and replay the SAME token — must still be refused.
            _settings.PurgeAfterMonths = 3;
            var replay = _service.Purge(dryRun: false, previewId: dry.PreviewId);
            replay.RefusalReason.Should().Contain("expired or not found");
            replay.Purged.Should().Be(0);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(It.IsAny<List<int>>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        }

        [Test]
        public void Purge_RealRun_ScanErrors_Refuse()
        {
            // errors in the REAL run's own scan must abort
            // deletion — the run must never act on an incomplete current scan.
            GivenLibrary(
                Movie_(1, "Old Scene", "/media/1", Old, 10),
                Movie_(2, "Favorite Scene", "/media/2", Old, 11));
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile>
            {
                File_(1, "a.mkv", Old), File_(2, "b.mkv", Old),
            });
            GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"));
            GivenCredits(11, Credit_("FavoriteOne", "fav-1"));
            GivenPerformer("favoriteone", "fav-1");

            // Dry run: scene 10 credits resolve normally.
            GivenCredits(10, Credit_("Someone"));
            GivenPerformer("someone");
            var dry = _service.Purge(dryRun: true);
            dry.PreviewId.Should().NotBeNullOrEmpty();
            dry.Errors.Should().Be(0);

            // Real run: scene 10's credit call now THROWS (transient failure).
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(10))
                .Throws(new Exception("transient credit service failure"));

            var report = _service.Purge(dryRun: false, previewId: dry.PreviewId);

            report.RefusalReason.Should().NotBeNullOrEmpty();
            report.Purged.Should().Be(0);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(It.IsAny<List<int>>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        }

        // ---- RelativePath containment ------------------------------------------

        [Test]
        public void Purge_RootedRelativePath_RefusesScene()
        {
            // Path.Combine discards arg1 when arg2 is rooted —
            // a rooted RelativePath must abort the scene, never touch the file.
            GivenLibrary(Movie_(1, "Old Scene", "/media/1", Old, 10));
            _mediaFileService.Setup(m => m.GetAllMovieFiles())
                .Returns(new List<MovieFile> { File_(1, "/media/2/victim.mkv", Old) });
            GivenMetadata(Metadata_(10, "drama"));
            GivenCredits(10, Credit_("Someone"));
            GivenPerformer("someone");
            GivenPerformer("favoriteone");

            // Anchor the zero-anchor gate with a second favorite scene.
            GivenLibrary(
                Movie_(1, "Old Scene", "/media/1", Old, 10),
                Movie_(2, "Favorite Scene", "/media/2", Old, 11));
            var rootedFile = File_(1, "/media/2/victim.mkv", Old);
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile>
            {
                rootedFile, File_(2, "b.mkv", Old),
            });
            GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"));
            GivenCredits(11, Credit_("FavoriteOne", "fav-1"));

            _mediaFileService.Setup(m => m.GetFilesByMovie(1))
                .Returns(new List<MovieFile> { rootedFile });

            var dry = _service.Purge(dryRun: true);
            dry.WouldPurge.Should().Be(1); // scene 1 is a purge target

            var report = _service.Purge(dryRun: false, previewId: dry.PreviewId);

            report.Purged.Should().Be(0);
            report.Errors.Should().Be(1);
            _deleteMediaFiles.Verify(m => m.DeleteMovieFile(It.IsAny<Movie>(), It.IsAny<MovieFile>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(It.IsAny<List<int>>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        }

        [Test]
        public void Purge_EscapingRelativePath_RefusesScene()
        {
            // "../B/victim.mp4" escapes the scene folder — same fail-closed treatment.
            GivenLibrary(
                Movie_(1, "Old Scene", "/media/1", Old, 10),
                Movie_(2, "Favorite Scene", "/media/2", Old, 11));
            var escapingFile = File_(1, "../B/victim.mkv", Old);
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile>
            {
                escapingFile, File_(2, "b.mkv", Old),
            });
            GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"));
            GivenCredits(10, Credit_("Someone"));
            GivenCredits(11, Credit_("FavoriteOne", "fav-1"));
            GivenPerformer("someone");
            GivenPerformer("favoriteone", "fav-1");

            _mediaFileService.Setup(m => m.GetFilesByMovie(1))
                .Returns(new List<MovieFile> { escapingFile });

            var dry = _service.Purge(dryRun: true);
            var report = _service.Purge(dryRun: false, previewId: dry.PreviewId);

            report.Purged.Should().Be(0);
            report.Errors.Should().Be(1);
            _deleteMediaFiles.Verify(m => m.DeleteMovieFile(It.IsAny<Movie>(), It.IsAny<MovieFile>()), Times.Never);
        }

        // ---- scheduled command path --------------------------------------------
        // these fixtures must be DISCRIMINATING — each
        // sets up a state where the guarded behavior is the ONLY thing preventing
        // a deletion, so removing the guard flips the test red.

        [Test]
        public void Execute_AutoRunOff_Skips()
        {
            // A fully valid purge target + favorite anchor: if the PurgeAutoRun
            // gate were removed, the scheduled run would delete. It must not.
            _settings.PurgeAutoRun = false;
            GivenLibrary(
                Movie_(1, "Old Scene", "/media/1", Old, 10),
                Movie_(2, "Favorite Scene", "/media/2", Old, 11));
            var fileA = File_(1, "a.mkv", Old);
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile>
            {
                fileA, File_(2, "b.mkv", Old),
            });
            _mediaFileService.Setup(m => m.GetFilesByMovie(1)).Returns(new List<MovieFile> { fileA });
            GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"));
            GivenCredits(10, Credit_("Someone"));
            GivenCredits(11, Credit_("FavoriteOne", "fav-1"));
            GivenPerformer("someone");
            GivenPerformer("favoriteone", "fav-1");

            // Prove the state IS purgeable (manual dry run finds the target).
            var dry = _service.Purge(dryRun: true);
            dry.WouldPurge.Should().Be(1);

            _movieService.Reset(); // the dry-run probe must not count
            _service.Execute(new NzbDrone.Core.SceneFilters.Commands.SceneFilterPurgeCommand { DryRun = false });

            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(It.IsAny<List<int>>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        }

        [Test]
        public void Execute_DryRunCommand_NeverDeletes()
        {
            // A valid purge target exists; the explicit dry-run command must only
            // preview. If the DryRun flag were ignored, the self-issuing scheduled
            // path would delete — the test would go red.
            GivenLibrary(
                Movie_(1, "Old Scene", "/media/1", Old, 10),
                Movie_(2, "Favorite Scene", "/media/2", Old, 11));
            var fileA = File_(1, "a.mkv", Old);
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile>
            {
                fileA, File_(2, "b.mkv", Old),
            });
            _mediaFileService.Setup(m => m.GetFilesByMovie(1)).Returns(new List<MovieFile> { fileA });
            GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"));
            GivenCredits(10, Credit_("Someone"));
            GivenCredits(11, Credit_("FavoriteOne", "fav-1"));
            GivenPerformer("someone");
            GivenPerformer("favoriteone", "fav-1");

            // Prove the state IS purgeable.
            var dry = _service.Purge(dryRun: true);
            dry.WouldPurge.Should().Be(1);

            _movieService.Reset();
            _service.Execute(new NzbDrone.Core.SceneFilters.Commands.SceneFilterPurgeCommand { DryRun = true });

            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(It.IsAny<List<int>>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
            _deleteMediaFiles.Verify(m => m.DeleteMovieFile(It.IsAny<Movie>(), It.IsAny<MovieFile>()), Times.Never);
        }

        [Test]
        public void Execute_Scheduled_ScanErrors_Abort()
        {
            // the scheduled run must abort on
            // scan errors EVEN WHEN a purgeable target exists — otherwise the test
            // would pass vacuously via the WouldPurge=0 early exit. Scene A's
            // credits throw (Errors=1); scene C is a valid target (WouldPurge=1);
            // scene B anchors the favorites gate.
            GivenLibrary(
                Movie_(1, "Scene A", "/media/1", Old, 10),
                Movie_(2, "Scene B", "/media/2", Old, 11),
                Movie_(3, "Scene C", "/media/3", Old, 12));
            var fileA = File_(1, "a.mkv", Old);
            var fileC = File_(3, "c.mkv", Old);
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile>
            {
                fileA, File_(2, "b.mkv", Old), fileC,
            });
            _mediaFileService.Setup(m => m.GetFilesByMovie(3)).Returns(new List<MovieFile> { fileC });
            GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"), Metadata_(12, "drama"));
            GivenCredits(11, Credit_("FavoriteOne", "fav-1"));
            GivenCredits(12, Credit_("SomeoneElse"));
            GivenPerformer("favoriteone", "fav-1");
            GivenPerformer("someoneelse");
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(10))
                .Throws(new Exception("transient"));

            _service.Execute(new NzbDrone.Core.SceneFilters.Commands.SceneFilterPurgeCommand { DryRun = false });

            // Scene C WAS purgeable — the error abort is the only thing that saved it.
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(It.IsAny<List<int>>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        }

        [Test]
        public void Execute_Scheduled_HappyPath_Purges()
        {
            GivenLibrary(
                Movie_(1, "Old Scene", "/media/1", Old, 10),
                Movie_(2, "Favorite Scene", "/media/2", Old, 11));
            var fileA = File_(1, "a.mkv", Old);
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile>
            {
                fileA, File_(2, "b.mkv", Old),
            });
            GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"));
            GivenCredits(10, Credit_("Someone"));
            GivenCredits(11, Credit_("FavoriteOne", "fav-1"));
            GivenPerformer("someone");
            GivenPerformer("favoriteone", "fav-1");
            _mediaFileService.Setup(m => m.GetFilesByMovie(1)).Returns(new List<MovieFile> { fileA });

            _service.Execute(new NzbDrone.Core.SceneFilters.Commands.SceneFilterPurgeCommand { DryRun = false });

            _movieService.Verify(m => m.DeleteMovieIfIdentity(1, 10), Times.Once);
        }

        // ==================================================================
        // Regression tests (safety-critical paths)
        // ==================================================================

        [Test]
        public void Purge_SymlinkEscape_RefusesScene()
        {
            // Executed repro: a symlink INSIDE the scene folder
            // pointing at another directory passes every lexical check, but the
            // physical delete follows the link and destroys the target. The
            // resolved-path containment check must refuse the scene and leave the
            // victim untouched.
            var root = Path.Combine(Path.GetTempPath(), "purge-sym-" + Guid.NewGuid().ToString("N"));
            var sceneDir = Path.Combine(root, "scene");
            var outsideDir = Path.Combine(root, "outside");
            Directory.CreateDirectory(sceneDir);
            Directory.CreateDirectory(outsideDir);
            var victim = Path.Combine(outsideDir, "victim.mkv");
            File.WriteAllText(victim, "victim");

            try
            {
                Directory.CreateSymbolicLink(Path.Combine(sceneDir, "link"), outsideDir);

                GivenLibrary(Movie_(1, "Sym Scene", sceneDir, Old, 10));
                var symFile = File_(1, "link/victim.mkv", Old);
                _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile> { symFile });
                _mediaFileService.Setup(m => m.GetFilesByMovie(1)).Returns(new List<MovieFile> { symFile });
                GivenMetadata(Metadata_(10, "drama"));
                GivenCredits(10, Credit_("Someone"));
                GivenPerformer("someone");
                GivenPerformer("favoriteone");

                // Zero-anchor gate needs a favorite match somewhere: scene 1 itself
                // carries the favorite via... no — add a second scene as the anchor.
                GivenLibrary(
                    Movie_(1, "Sym Scene", sceneDir, Old, 10),
                    Movie_(2, "Anchor", "/media/2", Old, 11));
                var anchorFile = File_(2, "anchor.mkv", Old);
                _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile> { symFile, anchorFile });
                GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"));
                GivenCredits(11, Credit_("FavoriteOne", "fav-1"));

                var dry = _service.Purge(dryRun: true);
                dry.WouldPurge.Should().Be(1); // scene 1 is the target

                var report = _service.Purge(dryRun: false, previewId: dry.PreviewId);

                report.Purged.Should().Be(0);
                report.Errors.Should().Be(1);
                report.RefusalReason.Should().BeNull(); // per-scene error, not a run refusal
                File.Exists(victim).Should().BeTrue("the symlink target must survive");
                _deleteMediaFiles.Verify(m => m.DeleteMovieFile(It.IsAny<Movie>(), It.IsAny<MovieFile>()), Times.Never);
                _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
                _movieService.Verify(m => m.DeleteMovies(It.IsAny<List<int>>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
            }
            finally
            {
                TryDeleteTree(root);
            }
        }

        [Test]
        public void Purge_SymlinkInsideSceneFolder_DeletesNormally()
        {
            // Positive control: a link that resolves INSIDE the scene folder is
            // legitimate — the guard must not false-refuse every symlink.
            var root = Path.Combine(Path.GetTempPath(), "purge-sym-ok-" + Guid.NewGuid().ToString("N"));
            var sceneDir = Path.Combine(root, "scene");
            var realDir = Path.Combine(sceneDir, "real");
            Directory.CreateDirectory(realDir);
            var victim = Path.Combine(realDir, "victim.mkv");
            File.WriteAllText(victim, "victim");

            try
            {
                Directory.CreateSymbolicLink(Path.Combine(sceneDir, "link"), realDir);

                GivenLibrary(
                    Movie_(1, "Sym Scene", sceneDir, Old, 10),
                    Movie_(2, "Anchor", Path.Combine(root, "anchor"), Old, 11));
                Directory.CreateDirectory(Path.Combine(root, "anchor"));
                var symFile = File_(1, "link/victim.mkv", Old);
                var anchorFile = File_(2, "anchor.mkv", Old);
                _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile> { symFile, anchorFile });
                _mediaFileService.Setup(m => m.GetFilesByMovie(1)).Returns(new List<MovieFile> { symFile });
                GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"));
                GivenCredits(10, Credit_("Someone"));
                GivenCredits(11, Credit_("FavoriteOne", "fav-1"));
                GivenPerformer("someone");
                GivenPerformer("favoriteone", "fav-1");

                var dry = _service.Purge(dryRun: true);
                var report = _service.Purge(dryRun: false, previewId: dry.PreviewId);

                report.Purged.Should().Be(1);
                report.Errors.Should().Be(0);
                _deleteMediaFiles.Verify(m => m.DeleteMovieFile(It.IsAny<Movie>(), symFile), Times.Once);
            }
            finally
            {
                TryDeleteTree(root);
            }
        }

        [Test]
        public void Purge_DotSegmentRelativePath_RefusesScene()
        {
            // "." and "sub/.." are lexical no-ops that the
            // prefix check used to wave through (combined == movieFullPath).
            foreach (var rel in new[] { ".", "sub/..", "./scene.mkv" })
            {
                GivenLibrary(
                    Movie_(1, "Dot Scene", "/media/1", Old, 10),
                    Movie_(2, "Anchor", "/media/2", Old, 11));
                var dotFile = File_(1, rel, Old);
                _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile>
                {
                    dotFile, File_(2, "b.mkv", Old),
                });
                _mediaFileService.Setup(m => m.GetFilesByMovie(1)).Returns(new List<MovieFile> { dotFile });
                GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"));
                GivenCredits(10, Credit_("Someone"));
                GivenCredits(11, Credit_("FavoriteOne", "fav-1"));
                GivenPerformer("someone");
                GivenPerformer("favoriteone", "fav-1");

                var dry = _service.Purge(dryRun: true);
                var report = _service.Purge(dryRun: false, previewId: dry.PreviewId);

                report.Purged.Should().Be(0, $"RelativePath='{rel}' must be refused");
                report.Errors.Should().Be(1, $"RelativePath='{rel}' must abort the scene");
                _deleteMediaFiles.Verify(m => m.DeleteMovieFile(It.IsAny<Movie>(), It.IsAny<MovieFile>()), Times.Never);
            }
        }

        [Test]
        public void Purge_FileSetGrowsBetweenScanAndConfirm_RefusesScene()
        {
            // Executed repro: a file imported between the dry
            // scan and the confirm must NOT be deleted — the preview binds the
            // exact file set, and a grown set refuses the scene entirely.
            GivenLibrary(
                Movie_(1, "Old Scene", "/media/1", Old, 10),
                Movie_(2, "Favorite Scene", "/media/2", Old, 11));
            var original = File_(1, "original.mkv", Old);
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile>
            {
                original, File_(2, "favorite.mkv", Old),
            });
            GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"));
            GivenCredits(10, Credit_("Someone"));
            GivenCredits(11, Credit_("FavoriteOne", "fav-1"));
            GivenPerformer("someone");
            GivenPerformer("favoriteone", "fav-1");

            var dry = _service.Purge(dryRun: true);
            dry.WouldPurge.Should().Be(1);

            // A new import lands between scan and confirm.
            var imported = File_(1, "new-import.mkv", DateTime.UtcNow);
            _mediaFileService.Setup(m => m.GetFilesByMovie(1)).Returns(new List<MovieFile> { original, imported });

            var report = _service.Purge(dryRun: false, previewId: dry.PreviewId);

            report.Purged.Should().Be(0);
            report.Errors.Should().Be(1);
            _deleteMediaFiles.Verify(m => m.DeleteMovieFile(It.IsAny<Movie>(), It.IsAny<MovieFile>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(It.IsAny<List<int>>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        }

        [Test]
        public void Purge_TokenReplayAfterScanErrorRefusal_Refused()
        {
            // Executed repro: a real run refused on scan errors
            // used to leave the token alive; restoring the credits let the SAME
            // token purge. The token must be consumed by EVERY real-run attempt.
            GivenLibrary(
                Movie_(1, "Old Scene", "/media/1", Old, 10),
                Movie_(2, "Favorite Scene", "/media/2", Old, 11));
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile>
            {
                File_(1, "a.mkv", Old), File_(2, "b.mkv", Old),
            });
            GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"));
            GivenCredits(11, Credit_("FavoriteOne", "fav-1"));
            GivenPerformer("favoriteone", "fav-1");

            GivenCredits(10, Credit_("Someone"));
            GivenPerformer("someone");
            var dry = _service.Purge(dryRun: true);
            dry.Errors.Should().Be(0);

            // Real run: scene 10's credit call throws (transient failure).
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(10))
                .Throws(new Exception("transient"));
            var refused = _service.Purge(dryRun: false, previewId: dry.PreviewId);
            refused.RefusalReason.Should().NotBeNullOrEmpty();
            refused.Purged.Should().Be(0);

            // Restore credits and replay the SAME token — must still be refused.
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(10))
                .Returns(new List<Credit> { Credit_("Someone") });
            var replay = _service.Purge(dryRun: false, previewId: dry.PreviewId);
            replay.RefusalReason.Should().Contain("expired or not found");
            replay.Purged.Should().Be(0);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(It.IsAny<List<int>>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        }

        [Test]
        public void Purge_FilelessEligibleScene_NeverPurged_RunContinues()
        {
            // revised after the data-shape probe (1089 of
            // 1404 scenes are fileless pending imports): a scene with no file
            // rows must NEVER be purged (DB record + import exclusion would
            // vanish while pending state survives), but the run must not be held
            // hostage — file-bearing scenes still process.
            GivenLibrary(
                Movie_(1, "Fileless Scene", "/media/1", Old, 10),
                Movie_(2, "File Scene", "/media/2", Old, 11),
                Movie_(3, "Favorite Scene", "/media/3", Old, 12));
            var fileB = File_(2, "b.mkv", Old);
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile>
            {
                fileB, File_(3, "c.mkv", Old), // scene 1 has NO file rows
            });
            _mediaFileService.Setup(m => m.GetFilesByMovie(2)).Returns(new List<MovieFile> { fileB });
            GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"), Metadata_(12, "drama"));
            GivenCredits(10, Credit_("Someone")); // fileless scene would qualify if seen
            GivenCredits(11, Credit_("SomeoneElse"));
            GivenCredits(12, Credit_("FavoriteOne", "fav-1"));
            GivenPerformer("someone");
            GivenPerformer("someoneelse");
            GivenPerformer("favoriteone", "fav-1");

            var dry = _service.Purge(dryRun: true);

            dry.SkippedNoFiles.Should().Be(1);
            dry.WouldPurge.Should().Be(1); // only the file-bearing scene
            dry.RefusalReason.Should().BeNull();

            var report = _service.Purge(dryRun: false, previewId: dry.PreviewId);

            report.Purged.Should().Be(1);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(2, 11), Times.Once);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(1, It.IsAny<int>()), Times.Never); // fileless scene never purged
            _movieService.Verify(m => m.DeleteMovies(It.IsAny<List<int>>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        }

        [Test]
        public void Purge_MidRunSettingsDrift_AbortsRemainder()
        {
            // settings can change MID-RUN (a PUT while
            // earlier scenes delete). The first scene deletes; drift on the second
            // iteration must abort the remainder — never a partial silent run.
            GivenLibrary(
                Movie_(1, "Old Scene A", "/media/1", Old, 10),
                Movie_(2, "Favorite Scene", "/media/2", Old, 11),
                Movie_(3, "Old Scene B", "/media/3", Old, 12));
            var fileA = File_(1, "a.mkv", Old);
            var fileB = File_(2, "b.mkv", Old);
            var fileC = File_(3, "c.mkv", Old);
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile>
            {
                fileA, fileB, fileC,
            });
            _mediaFileService.Setup(m => m.GetFilesByMovie(1)).Returns(new List<MovieFile> { fileA });
            _mediaFileService.Setup(m => m.GetFilesByMovie(3)).Returns(new List<MovieFile> { fileC });
            GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"), Metadata_(12, "drama"));
            GivenCredits(10, Credit_("Someone"));
            GivenCredits(11, Credit_("FavoriteOne", "fav-1"));
            GivenCredits(12, Credit_("SomeoneElse"));
            GivenPerformer("someone");
            GivenPerformer("someoneelse");
            GivenPerformer("favoriteone", "fav-1");

            // Drift the settings the moment the FIRST scene deletes.
            _movieService.Setup(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()))
                .Callback(() => _settings.PurgeAfterMonths = 6)
                .Returns(true);

            var dry = _service.Purge(dryRun: true);
            dry.WouldPurge.Should().Be(2); // scenes 1 and 3

            var report = _service.Purge(dryRun: false, previewId: dry.PreviewId);

            report.RefusalReason.Should().Contain("during the run");
            report.Purged.Should().Be(1); // only the first scene deleted
            _movieService.Verify(m => m.DeleteMovieIfIdentity(1, 10), Times.Once);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(3, 12), Times.Never);
        }

        [Test]
        public void Purge_KillListOnlyChange_RefusesConfirm()
        {
            // F1a hash-convergence gate: a kill-list-only change (no other
            // settings touched) must trip the drift refusal. Before convergence
            // the two hashes covered different field subsets, so a kill-list
            // edit invisible to one hash slipped through. Both now hash the
            // canonical KillList, so ANY kill-list mutation is detected.
            GivenLibrary(
                Movie_(1, "Old Scene", "/media/1", Old, 10),
                Movie_(2, "Favorite Scene", "/media/2", Old, 11));
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile>
            {
                File_(1, "a.mkv", Old), File_(2, "b.mkv", Old),
            });
            GivenMetadata(Metadata_(10, "drama"), Metadata_(11, "drama"));
            GivenCredits(10, Credit_("Someone"));
            GivenCredits(11, Credit_("FavoriteOne", "fav-1"));
            GivenPerformer("someone");
            GivenPerformer("favoriteone", "fav-1");

            var dry = _service.Purge(dryRun: true);
            dry.PreviewId.Should().NotBeNullOrEmpty();

            // Kill-list-only change: add a purge-flagged entry, touch nothing else.
            _settings.KillList = SceneFilterSettings.EncodeKillList(
                new List<string>(), new List<string> { "someone" });

            var refused = _service.Purge(dryRun: false, previewId: dry.PreviewId);
            refused.RefusalReason.Should().NotBeNullOrEmpty();
            refused.Purged.Should().Be(0);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(It.IsAny<List<int>>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        }

        private void GivenQuotaLibrary(params Movie[] movies)
        {
            _settings.QuotaEnabled = true;
            _settings.QuotaMaxTitles = 1;
            _settings.QuotaMaxSizeGb = null;
            GivenLibrary(movies);
            GivenMetadata(Metadata_(10), Metadata_(11), Metadata_(12));
        }

        [Test]
        public void QuotaToken_RejectedByAgePath()
        {
            GivenQuotaLibrary(Movie_(1, "Old One", "/media/1", Old, 10), Movie_(2, "Newer", "/media/2", Recent, 11));
            var f1 = File_(1, "a.mkv", Old);
            f1.Size = 1000;
            var f2 = File_(2, "b.mkv", Recent);
            f2.Size = 1000;
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile> { f1, f2 });
            GivenCredits(10, Credit_("Someone"));
            GivenCredits(11, Credit_("Someone"));
            GivenPerformer("someone");
            var dry = _service.PurgeAttended(dryRun: true);
            dry.PreviewId.Should().NotBeNullOrEmpty();
            var report = _service.Purge(dryRun: false, previewId: dry.PreviewId);
            report.RefusalReason.Should().NotBeNullOrEmpty();
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
        }

        [Test]
        public void Quota_UnresolvableCredits_KeptAndReported()
        {
            GivenQuotaLibrary(Movie_(1, "No Credits", "/media/1", Old, 10), Movie_(2, "Good", "/media/2", Recent, 11));
            var f1 = File_(1, "a.mkv", Old);
            f1.Size = 1000;
            var f2 = File_(2, "b.mkv", Recent);
            f2.Size = 1000;
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile> { f1, f2 });
            GivenCredits(11, Credit_("Someone"));
            GivenPerformer("someone");
            var dry = _service.PurgeAttended(dryRun: true);
            dry.QuotaUnresolvableCreditsTitles.Should().Contain("No Credits");
            dry.MovieIds.Should().NotContain(1);
        }

        [Test]
        public void Quota_PurgeDisabled_ConfirmRefused_DryRunStillReports()
        {
            GivenQuotaLibrary(Movie_(1, "Old One", "/media/1", Old, 10), Movie_(2, "Newer", "/media/2", Recent, 11));
            var f1 = File_(1, "a.mkv", Old);
            f1.Size = 1000;
            var f2 = File_(2, "b.mkv", Recent);
            f2.Size = 1000;
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile> { f1, f2 });
            GivenCredits(10, Credit_("Someone"));
            GivenCredits(11, Credit_("Someone"));
            GivenPerformer("someone");
            var dry = _service.PurgeAttended(dryRun: true);
            dry.QuotaWouldEvict.Should().Be(1);
            _settings.PurgeEnabled = false;
            var confirm = _service.PurgeAttended(dryRun: false, previewId: dry.PreviewId);
            confirm.RefusalReason.Should().Contain("PurgeEnabled");
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            var dry2 = _service.PurgeAttended(dryRun: true);
            dry2.QuotaWouldEvict.Should().Be(1);
        }

        [Test]
        public void Quota_PerTitleException_DoesNotAbortRemainder()
        {
            GivenQuotaLibrary(Movie_(1, "Bad Path", "/media/1", Old, 10), Movie_(2, "Good", "/media/2", Old, 11), Movie_(3, "Keeper", "/media/3", Recent, 12));
            var f1 = File_(1, "/evil.mkv", Old);
            f1.Size = 1000;
            var f2 = File_(2, "b.mkv", Old);
            f2.Size = 1000;
            var f3 = File_(3, "c.mkv", Recent);
            f3.Size = 1000;
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile> { f1, f2, f3 });
            _mediaFileService.Setup(m => m.GetFilesByMovie(1)).Returns(new List<MovieFile> { f1 });
            _mediaFileService.Setup(m => m.GetFilesByMovie(2)).Returns(new List<MovieFile> { f2 });
            GivenCredits(10, Credit_("Someone"));
            GivenCredits(11, Credit_("Someone"));
            GivenCredits(12, Credit_("Someone"));
            GivenPerformer("someone");
            var dry = _service.PurgeAttended(dryRun: true);
            dry.MovieIds.Should().BeEquivalentTo(new[] { 1, 2 });
            var report = _service.PurgeAttended(dryRun: false, previewId: dry.PreviewId);
            report.Errors.Should().Be(1);
            report.QuotaEvicted.Should().Be(1);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(2, 11), Times.Once);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(1, It.IsAny<int>()), Times.Never);
        }

        private static Credit GhostCredit(string foreignId) =>
            new () { Performer = null, PerformerForeignId = foreignId };

        [Test]
        public void Quota_MixedResolvedUnresolvedCredits_KeptAndReported()
        {
            GivenQuotaLibrary(Movie_(1, "Mixed", "/media/1", Old, 10), Movie_(2, "Good", "/media/2", Recent, 11));
            var f1 = File_(1, "a.mkv", Old);
            f1.Size = 1000;
            var f2 = File_(2, "b.mkv", Recent);
            f2.Size = 1000;
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile> { f1, f2 });
            GivenCreditsMixedResolution(10, new[] { Credit_("Someone") }, new[] { GhostCredit("ghost-id") });
            GivenCredits(11, Credit_("Someone"));
            GivenPerformer("someone");
            var dry = _service.PurgeAttended(dryRun: true);
            dry.QuotaUnresolvableCreditsTitles.Should().Contain("Mixed");
            dry.MovieIds.Should().NotContain(1);
        }

        [Test]
        public void Quota_UnresolvablePerformerIsFavorite_StillKept()
        {
            _settings.FavoritePerformers = new List<string> { "ghost-id" };
            GivenQuotaLibrary(Movie_(1, "Mixed", "/media/1", Old, 10), Movie_(2, "Good", "/media/2", Recent, 11));
            var f1 = File_(1, "a.mkv", Old);
            f1.Size = 1000;
            var f2 = File_(2, "b.mkv", Recent);
            f2.Size = 1000;
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile> { f1, f2 });
            GivenCreditsMixedResolution(10, new[] { Credit_("Someone") }, new[] { GhostCredit("ghost-id") });
            GivenCredits(11, Credit_("Someone"));
            GivenPerformer("someone");
            var dry = _service.PurgeAttended(dryRun: true);
            dry.QuotaUnresolvableCreditsTitles.Should().Contain("Mixed");
            dry.MovieIds.Should().NotContain(1);
        }

        [Test]
        public void Quota_SameIdFileSizeChangedAtConfirm_Refused()
        {
            GivenQuotaLibrary(Movie_(1, "Old One", "/media/1", Old, 10), Movie_(2, "Newer", "/media/2", Recent, 11));
            var f1 = File_(1, "a.mkv", Old);
            f1.Size = 1000;
            var f2 = File_(2, "b.mkv", Recent);
            f2.Size = 1000;
            _mediaFileService.Setup(m => m.GetAllMovieFiles()).Returns(new List<MovieFile> { f1, f2 });
            _mediaFileService.Setup(m => m.GetFilesByMovie(1)).Returns(new List<MovieFile> { f1 });
            GivenCredits(10, Credit_("Someone"));
            GivenCredits(11, Credit_("Someone"));
            GivenPerformer("someone");
            var dry = _service.PurgeAttended(dryRun: true);
            dry.MovieIds.Should().Equal(new[] { 1 });
            f1.Size = 9999; // same file id, replaced in place after review
            var report = _service.PurgeAttended(dryRun: false, previewId: dry.PreviewId);
            report.Errors.Should().Be(1);
            report.QuotaEvicted.Should().Be(0);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
        }

        private static void TryDeleteTree(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, true);
                }
            }
            catch
            {
                // best-effort cleanup; temp dir is disposable
            }
        }
    }
}
