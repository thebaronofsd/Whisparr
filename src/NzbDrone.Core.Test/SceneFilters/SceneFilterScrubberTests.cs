using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Movies.Credits;
using NzbDrone.Core.Movies.Performers;

namespace NzbDrone.Core.SceneFilters.Tests
{
    // Scrubber suite: the scrubber had NO tests before this file.
    // The scrubber is a
    // daily auto-deleter, so every guard gets a discriminating test: removing
    // the guard must flip the test red.
    //
    // Coverage map (behavior -> test):
    // inert config mass-delete -> InertConfig_Refuses
    // error continuation -> EvaluationError_AbortsRun
    // non-scene records -> NonSceneRecords_AreNeverCandidates
    // DB-only by design -> Scrub_IsDbOnly_DeleteMoviesNeverDeletesFiles
    // decision divergence -> the REAL evaluator is wired in (no mocks
    // of the decision itself) + consistency tests
    // single-flight -> SingleFlight_ReentrantCallRefused
    // settings drift -> SettingsDrift_* tests
    // token discipline -> RealRun_WithoutPreviewId / TokenReplay
    // mass-delete breaker -> MassDeleteBreaker_Refuses
    // unknown-data doctrine -> Unknown* tests (never deleted)
    public class SceneFilterScrubberTests
    {
        private Mock<IMovieService> _movieService;
        private Mock<IMovieRepository> _movieRepository;
        private Mock<IMovieMetadataRepository> _metadataRepository;
        private Mock<ICreditService> _creditService;
        private Mock<IPerformerRepository> _performerRepository;
        private Mock<ISceneFilterSettingsService> _settingsService;
        private SceneFilterScrubber _service;
        private SceneFilterSettings _settings;

        [SetUp]
        public void SetUp()
        {
            _movieService = new Mock<IMovieService>();
            _movieService.Setup(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>())).Returns(true);
            _movieRepository = new Mock<IMovieRepository>();
            _metadataRepository = new Mock<IMovieMetadataRepository>();
            _creditService = new Mock<ICreditService>();
            _performerRepository = new Mock<IPerformerRepository>();
            _settingsService = new Mock<ISceneFilterSettingsService>();

            _settings = new SceneFilterSettings
            {
                Enabled = true,
                DeniedSceneTypes = new List<string> { "anal" }, // one active criterion
            };

            _settingsService.Setup(m => m.GetSettings()).Returns(_settings);

            // Permissive defaults: nothing in the library unless a test adds it.
            _movieRepository.Setup(m => m.All()).Returns(new List<Movie>());
            _metadataRepository.Setup(m => m.Get(It.IsAny<IEnumerable<int>>()))
                .Returns(new List<MovieMetadata>());

            // Delete-time re-verification reads rows PER CANDIDATE (no loop-wide
            // snapshot — a swap after a bulk read must never delete on a stale
            // verdict). Default the single-row reads to delegate to the bulk
            // stubs so tests only configure the library once; tests that mutate
            // state mid-run override these with call-triggered swaps.
            _movieRepository.Setup(m => m.Get(It.IsAny<int>()))
                .Returns((int id) => _movieRepository.Object.All().FirstOrDefault(mv => mv.Id == id));
            _metadataRepository.Setup(m => m.Get(It.IsAny<int>()))
                .Returns((int id) => _metadataRepository.Object
                    .Get(new List<int> { id })
                    .FirstOrDefault(md => md.Id == id));
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit>());
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer>());
            _performerRepository.Setup(m => m.FindByCleanNameExact(It.IsAny<string>()))
                .Returns((Performer)null);

            // The REAL evaluator is wired in — the whole point of the rewrite is
            // that scrub decisions CANNOT diverge from add/download decisions.
            var evaluator = new SceneFilterEvaluator(
                _creditService.Object,
                _performerRepository.Object,
                _settingsService.Object);

            _service = new SceneFilterScrubber(
                _movieService.Object,
                _movieRepository.Object,
                _metadataRepository.Object,
                evaluator,
                _settingsService.Object,
                NzbDrone.Common.Instrumentation.NzbDroneLogger.GetLogger(typeof(SceneFilterScrubberTests)));
        }

        // ---- fixtures -------------------------------------------------------

        private static Movie Movie_(int id, string title, int metadataId) =>
            new () { Id = id, Title = title, MovieMetadataId = metadataId };

        private static MovieMetadata Metadata_(int id, ItemType itemType, params string[] genres) =>
            new () { Id = id, ItemType = itemType, Genres = genres.ToList() };

        private void GivenLibrary(params (Movie Movie, MovieMetadata Metadata)[] scenes)
        {
            _movieRepository.Setup(m => m.All()).Returns(scenes.Select(s => s.Movie).ToList());
            _metadataRepository.Setup(m => m.Get(It.IsAny<IEnumerable<int>>()))
                .Returns(scenes.Select(s => s.Metadata).ToList());
        }

        private ScrubReport DryRun() => _service.Scrub(dryRun: true);

        // ---- B-1: inert / disabled configs refuse ----------------------------

        [Test]
        public void InertConfig_Refuses()
        {
            // Enabled with NO criteria: the evaluator calls this inert; the
            // scrubber must refuse instead of turning the daily run into a
            // deletion job (the old scrubber deleted on unresolved credits).
            _settings.DeniedSceneTypes.Clear();
            GivenLibrary((Movie_(1, "Scene", 10), Metadata_(10, ItemType.Scene, "drama")));

            var report = DryRun();

            report.RefusalReason.Should().Contain("inert");
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(
                It.IsAny<List<int>>(),
                It.IsAny<bool>(),
                It.IsAny<bool>()),
                Times.Never);
        }

        [Test]
        public void DisabledFilter_Refuses()
        {
            _settings.Enabled = false;
            GivenLibrary((Movie_(1, "Scene", 10), Metadata_(10, ItemType.Scene, "anal")));

            var report = DryRun();

            report.RefusalReason.Should().Contain("disabled");
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(
                It.IsAny<List<int>>(),
                It.IsAny<bool>(),
                It.IsAny<bool>()),
                Times.Never);
        }

        // ---- B-2: scene-only scoping ------------------------------------------

        [Test]
        public void NonSceneRecords_AreNeverCandidates()
        {
            // an ordinary MOVIE with a denied genre must never
            // reach the scene delete path. The scene control proves the scan
            // still works (removing the ItemType guard flips BOTH red).
            GivenLibrary(
                (Movie_(1, "Regular Movie", 10), Metadata_(10, ItemType.Movie, "anal")),
                (Movie_(2, "Real Scene", 11), Metadata_(11, ItemType.Scene, "anal")),
                (Movie_(3, "Studio Record", 12), Metadata_(12, ItemType.Studio, "anal")));

            var report = DryRun();

            report.Scanned.Should().Be(1, "only the Scene record is scanned");
            report.WouldDelete.Should().Be(1);
            report.CandidateTitles.Should().ContainSingle().Which.Should().Be("Real Scene");
        }

        // ---- core flow: definitive reject -> candidate -> confirmed delete ----

        [Test]
        public void DefinitiveReject_ConfirmDeletes_WithImportExclusion_AndNoFileDelete()
        {
            GivenLibrary((Movie_(1, "Denied Scene", 10), Metadata_(10, ItemType.Scene, "anal")));

            var preview = DryRun();

            preview.WouldDelete.Should().Be(1);
            preview.PreviewId.Should().NotBeNullOrEmpty();
            preview.CandidateReasons[0].Should().Contain("denied scene type");

            var report = _service.Scrub(dryRun: false, previewId: preview.PreviewId);

            report.Deleted.Should().Be(1);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(1, 10),
                Times.Once,
                "identity-bound DB-only delete (no file parameter exists; import-list exclusion ON)");
        }

        // ---- unknown-data doctrine: never deleted ------------------------------

        [Test]
        public void UnknownEthnicity_IsHeld_NotDeleted_EvenWhenPolicyRejects()
        {
            // UnsetAttribute=RejectTemporary means the POLICY rejects unknown
            // ethnicity for adds/downloads — but deletion requires certainty.
            // The old scrubber deleted on `DefinitiveReason ?? UnknownReason`
            // regardless of policy. Now: held, counted, never deleted.
            _settings.ExcludedEthnicities = new List<string> { "Black" };
            _settings.UnsetAttributePolicy = nameof(UnsetAttributePolicy.RejectTemporary);

            var performer = new Performer
            {
                Name = "Unknown Ethnicity",
                CleanName = "unknown-ethnicity",
                ForeignId = "id-1",
                Gender = Gender.Female,
                Ethnicity = null, // unknown
            };
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer> { performer });
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit> { new () { Performer = new () { Name = "Unknown Ethnicity" }, PerformerForeignId = "id-1" } });

            GivenLibrary((Movie_(1, "Scene", 10), Metadata_(10, ItemType.Scene, "drama")));

            var report = DryRun();

            report.UnknownKept.Should().Be(1);
            report.WouldDelete.Should().Be(0);
            report.PreviewId.Should().BeNull("a scan with nothing to delete mints no token");
        }

        [Test]
        public void EmptyGenres_AllowList_HeldAsUnknown_NotDeleted()
        {
            // the OLD scrubber deleted a scene with EMPTY
            // genres when AllowedSceneTypes was set ("genres [] not in allowed").
            // The evaluator treats empty genres as UNKNOWN (policy governs).
            // The scrubber must hold, never delete.
            _settings.DeniedSceneTypes.Clear();
            _settings.AllowedSceneTypes = new List<string> { "threesome" };
            GivenLibrary((Movie_(1, "Unenriched Scene", 10), Metadata_(10, ItemType.Scene)));

            var report = DryRun();

            report.UnknownKept.Should().Be(1);
            report.WouldDelete.Should().Be(0);
        }

        [Test]
        public void UnresolvedCredits_AreHeld_NotDeleted_UnderBothPolicies()
        {
            // the OLD scrubber deleted on ANY
            // unresolved credit. Unlinked credits route to the UnlinkedCredits
            // policy (unknown outcome) — the scrubber never deletes on them,
            // under either policy setting.
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit> { new () { Performer = new () { Name = "Ghost Performer" } } });
            GivenLibrary((Movie_(1, "Scene", 10), Metadata_(10, ItemType.Scene, "drama")));

            var policies = new[]
            {
                nameof(UnlinkedCreditsPolicy.Accept),
                nameof(UnlinkedCreditsPolicy.RejectTemporary)
            };

            foreach (var policy in policies)
            {
                _settings.UnlinkedCreditsPolicy = policy;

                var report = DryRun();

                report.UnknownKept.Should().Be(1, "policy {0} must not change the hold", policy);
                report.WouldDelete.Should().Be(0);
            }
        }

        // ---- token discipline (purge token-discipline patterns) -------------------------

        [Test]
        public void RealRun_WithoutPreviewId_Refused()
        {
            GivenLibrary((Movie_(1, "Denied Scene", 10), Metadata_(10, ItemType.Scene, "anal")));

            var report = _service.Scrub(dryRun: false);

            report.RefusalReason.Should().Contain("preview id");
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(
                It.IsAny<List<int>>(),
                It.IsAny<bool>(),
                It.IsAny<bool>()),
                Times.Never);
        }

        [Test]
        public void TokenReplay_SecondConfirmRefused()
        {
            // Token-discipline pattern: the token is consumed ATOMICALLY up
            // front — a replay (even after a refusal) must be refused.
            GivenLibrary((Movie_(1, "Denied Scene", 10), Metadata_(10, ItemType.Scene, "anal")));

            var preview = DryRun();

            _service.Scrub(dryRun: false, previewId: preview.PreviewId).Deleted.Should().Be(1);

            var replay = _service.Scrub(dryRun: false, previewId: preview.PreviewId);

            replay.RefusalReason.Should().Contain("Preview expired or not found");
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()),
                Times.Once,
                "the replay must not delete again");
        }

        // ---- scrub is DB-only by design ---------------------------------------

        [Test]
        public void Scrub_IsDbOnly_DeleteMoviesNeverDeletesFiles()
        {
            // There is deliberately NO file-deletion parameter anywhere on this
            // path: the delete is DeleteMovieIfIdentity, whose signature has no
            // file option at all (the event it fires carries deleteFiles:false),
            // and the unbound DeleteMovies batch route is never used here. The
            // import-list exclusion is ON so a scrubbed scene is not re-imported.
            GivenLibrary((Movie_(1, "Denied Scene", 10), Metadata_(10, ItemType.Scene, "anal")));

            var preview = DryRun();
            _service.Scrub(dryRun: false, previewId: preview.PreviewId);

            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()),
                Times.Once,
                "scrub deletes are identity-bound (DB-only by construction; exclusion ON)");
            _movieService.Verify(m => m.DeleteMovies(It.IsAny<List<int>>(), It.IsAny<bool>(), It.IsAny<bool>()),
                Times.Never,
                "the unbound batch delete route is never used on the scrub path");
        }

        // ---- delete-time re-verification (the reviewed set is an upper bound) ----

        [Test]
        public void Confirm_ReVerifies_SwappedSceneUnderSameId_NotDeleted()
        {
            // The preview was reviewed against SCAN-time state. Between scan and
            // confirm the scene is swapped under the same DB id (re-import,
            // manual edit) and the new scene PASSES the filter. The confirm must
            // skip it — deleting on a stale verdict would delete a scene nobody
            // reviewed.
            GivenLibrary((Movie_(1, "Denied Scene", 10), Metadata_(10, ItemType.Scene, "anal")));

            var preview = DryRun();
            preview.WouldDelete.Should().Be(1);

            // Swap: same ids, but the scene now passes the filter.
            _movieRepository.Setup(m => m.All()).Returns(new List<Movie>
            {
                new () { Id = 1, Title = "Swapped Scene", MovieMetadataId = 10 }
            });
            _metadataRepository.Setup(m => m.Get(It.IsAny<IEnumerable<int>>()))
                .Returns(new List<MovieMetadata>
                {
                    new () { Id = 10, ItemType = ItemType.Scene, Genres = new List<string> { "drama" } }
                });

            var report = _service.Scrub(dryRun: false, previewId: preview.PreviewId);

            report.Deleted.Should().Be(0,
                "a scene swapped under a reviewed id must never be deleted on a stale verdict");
            report.SkippedVerdictChanged.Should().Be(1);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(
                It.IsAny<List<int>>(),
                It.IsAny<bool>(),
                It.IsAny<bool>()),
                Times.Never);
        }

        [Test]
        public void Confirm_ReVerifies_SceneRemovedSinceScan_NotDeleted()
        {
            // Scene deleted from the library between scan and confirm: the
            // confirm must not error or report a delete for a row that is gone.
            GivenLibrary((Movie_(1, "Denied Scene", 10), Metadata_(10, ItemType.Scene, "anal")));

            var preview = DryRun();
            preview.WouldDelete.Should().Be(1);

            _movieRepository.Setup(m => m.All()).Returns(new List<Movie>());

            var report = _service.Scrub(dryRun: false, previewId: preview.PreviewId);

            report.Deleted.Should().Be(0);
            report.SkippedVerdictChanged.Should().Be(1);
            report.Errors.Should().Be(0);
        }

        [Test]
        public void Confirm_SwapAfterConfirmScan_BeforePerRowReRead_IsSkipped()
        {
            // The post-lookup race: the preview AND the confirm's own
            // scan both see rejected scene A; the swap to passing scene X lands
            // AFTER the confirm scan's bulk read but BEFORE the per-row
            // re-verification reads. Re-verification must see X and skip — a
            // loop-wide snapshot taken at the scan would delete X on a stale
            // verdict.
            var deniedMovie = Movie_(1, "Scene A", 10);
            var deniedMetadata = Metadata_(10, ItemType.Scene, "anal");
            var passingMovie = Movie_(1, "Scene X", 10);
            var passingMetadata = Metadata_(10, ItemType.Scene, "drama");
            var movies = new List<Movie> { deniedMovie };
            var metadata = new List<MovieMetadata> { deniedMetadata };
            var bulkGets = 0;

            _movieRepository.Setup(m => m.All()).Returns(() => movies.ToList());
            _movieRepository.Setup(m => m.Get(It.IsAny<int>()))
                .Returns((int id) => movies.FirstOrDefault(mv => mv.Id == id));
            _metadataRepository.Setup(m => m.Get(It.IsAny<IEnumerable<int>>()))
                .Returns(() =>
                {
                    bulkGets++;

                    // preview scan=1, confirm scan=2; swap after
                    if (bulkGets == 2)
                    {
                        movies = new List<Movie> { passingMovie };
                        metadata = new List<MovieMetadata> { passingMetadata };
                    }

                    return metadata.ToList();
                });
            _metadataRepository.Setup(m => m.Get(It.IsAny<int>()))
                .Returns((int id) => metadata.FirstOrDefault(md => md.Id == id));

            var preview = DryRun();
            preview.WouldDelete.Should().Be(1);

            var report = _service.Scrub(dryRun: false, previewId: preview.PreviewId);

            report.Deleted.Should().Be(0,
                "a swap after the confirm scan must not be deleted on a stale verdict");
            report.SkippedVerdictChanged.Should().Be(1);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(
                It.IsAny<List<int>>(),
                It.IsAny<bool>(),
                It.IsAny<bool>()),
                Times.Never);
        }

        [Test]
        public void SettingsDrift_MidRun_StopsBeforeNextDelete()
        {
            // The per-scene drift check must fire BEFORE the next delete, not
            // after everything is gone: a PUT landing after the first delete
            // aborts the remainder. (Deleting the in-loop check must flip this
            // red — the old below-loop placement was invisible to the suite.)
            GivenLibrary(
                (Movie_(1, "Denied One", 10), Metadata_(10, ItemType.Scene, "anal")),
                (Movie_(2, "Denied Two", 11), Metadata_(11, ItemType.Scene, "anal")));

            var preview = DryRun();
            preview.WouldDelete.Should().Be(2);

            // A PUT lands mid-run: after the first delete lands.
            _movieService.Setup(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()))
                .Callback(() => _settings.DeniedSceneTypes.Add("lesbian"))
                .Returns(true);

            var report = _service.Scrub(dryRun: false, previewId: preview.PreviewId);

            report.Deleted.Should().Be(1, "only the first scene deletes before drift is noticed");
            report.RefusalReason.Should().Contain("Settings changed");
            _movieService.Verify(m => m.DeleteMovieIfIdentity(1, It.IsAny<int>()),
                Times.Once);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(2, It.IsAny<int>()),
                Times.Never,
                "the second scene must not delete after mid-run drift");
        }

        [Test]
        public void Confirm_PartialReadSwap_ClaimIsBoundToVerifiedIdentity()
        {
            // The partial-read window: re-verification reads movie A (meta 10),
            // a swap to passing X lands, and the metadata read returns A's
            // STALE metadata row. The verdict may be computed on the mixed
            // pair — but the delete itself must be identity-bound to the
            // verified (id, metadataId); the service-side claim fails when the
            // row no longer carries that identity (pinned at the service
            // level). What this test owns: the scrubber's claim carries the
            // identity from ITS verified read, and never falls back to the
            // unbound batch delete.
            var deniedMovie = Movie_(1, "Scene A", 10);
            var deniedMetadata = Metadata_(10, ItemType.Scene, "anal");
            var movies = new List<Movie> { deniedMovie };
            var metadata = new List<MovieMetadata> { deniedMetadata };
            var rowGets = 0;

            _movieRepository.Setup(m => m.All()).Returns(() => movies.ToList());
            _movieRepository.Setup(m => m.Get(It.IsAny<int>()))
                .Returns((int id) => movies.FirstOrDefault(mv => mv.Id == id));
            _metadataRepository.Setup(m => m.Get(It.IsAny<IEnumerable<int>>()))
                .Returns(() => metadata.ToList());

            // Re-verification movie read returns A; the swap lands right after
            // that read; the metadata read still resolves A's stale row.
            _metadataRepository.Setup(m => m.Get(It.IsAny<int>()))
                .Returns((int id) =>
                {
                    rowGets++;

                    if (rowGets == 1)
                    {
                        movies = new List<Movie> { Movie_(1, "Scene X", 10) };
                    }

                    return metadata.FirstOrDefault(md => md.Id == id);
                });

            var preview = DryRun();
            preview.WouldDelete.Should().Be(1);

            var report = _service.Scrub(dryRun: false, previewId: preview.PreviewId);

            _movieService.Verify(m => m.DeleteMovieIfIdentity(1, 10), Times.Once, "the claim must carry the verified (id, metadataId) pair");
            _movieService.Verify(m => m.DeleteMovies(
                It.IsAny<List<int>>(),
                It.IsAny<bool>(),
                It.IsAny<bool>()),
                Times.Never);
            report.Deleted.Should().Be(1, "the mocked claim succeeds; the binding is the contract under test");
        }

        [Test]
        public void Confirm_IdentityClaimRefused_SkippedNotDeleted()
        {
            // The service-side CAS refuses the claim: the row was swapped
            // under the id between verification and delete. The scrubber must
            // count the skip and delete nothing.
            GivenLibrary((Movie_(1, "Denied Scene", 10), Metadata_(10, ItemType.Scene, "anal")));

            _movieService.Setup(m => m.DeleteMovieIfIdentity(1, 10)).Returns(false);

            var preview = DryRun();
            var report = _service.Scrub(dryRun: false, previewId: preview.PreviewId);

            report.Deleted.Should().Be(0, "a refused identity claim must never delete");
            report.SkippedVerdictChanged.Should().Be(1, "the skip is counted, not silently dropped");
        }

        [Test]
        public void Confirm_ReverifyFault_SkipsInsteadOfDeleting()
        {
            // The re-verification fail-safe: an evaluator fault during the
            // per-candidate re-read must SKIP, never delete. (Making the fault
            // path delete must flip this red.) The fault is armed only after
            // the confirm scan's own evaluation, so the scan itself completes.
            // A definitive reject that REQUIRES the credit path: the allow-list
            // finds no match among fully-resolved credits (no unlinked credits,
            // so gate 6 returns a definitive "no allowed performer credited"
            // instead of an unknown). The re-verification must call the credit
            // service again — that is where the fault is armed.
            GivenLibrary((Movie_(1, "Denied Scene", 10), Metadata_(10, ItemType.Scene, "drama")));
            _settings.AllowedPerformers.Add("Someone Else");
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer> { new () { Name = "Other Person", ForeignId = "pid-x" } });
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit> { new () { Performer = new () { Name = "Other Person" }, PerformerForeignId = "pid-x" } });

            var preview = DryRun();
            preview.WouldDelete.Should().Be(1);

            var creditCalls = 0;
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(() =>
                {
                    creditCalls++;

                    // The counter setup arms AFTER the preview, so within the
                    // confirm run: scan evaluation = call 1, per-candidate
                    // re-verification = call 2. Fault from call 2 on.
                    if (creditCalls > 1)
                    {
                        throw new InvalidOperationException("credits offline");
                    }

                    return new List<Credit> { new () { Performer = new () { Name = "Other Person" }, PerformerForeignId = "pid-x" } };
                });

            var report = _service.Scrub(dryRun: false, previewId: preview.PreviewId);

            report.Deleted.Should().Be(0, "a re-verification fault must never delete");
            report.SkippedVerdictChanged.Should().Be(1);
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(
                It.IsAny<List<int>>(),
                It.IsAny<bool>(),
                It.IsAny<bool>()),
                Times.Never);
        }

        // ---- settings drift (C-5) ------------------------------------------------

        [Test]
        public void SettingsDrift_BetweenScanAndConfirm_Refused()
        {
            GivenLibrary((Movie_(1, "Denied Scene", 10), Metadata_(10, ItemType.Scene, "anal")));

            var preview = DryRun();

            // A PUT lands between scan and confirm.
            _settings.DeniedSceneTypes.Add("lesbian");

            var report = _service.Scrub(dryRun: false, previewId: preview.PreviewId);

            report.RefusalReason.Should().Contain("Settings changed");
            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(
                It.IsAny<List<int>>(),
                It.IsAny<bool>(),
                It.IsAny<bool>()),
                Times.Never);
        }

        // ---- mass-delete breaker ---------------------------------------------------

        [Test]
        public void MassDeleteBreaker_Refuses()
        {
            // 60 scenes, all denied: over both the absolute (50) and percent
            // (25% of 60 = 15) bounds. A misconfiguration must refuse, not
            // mass-delete.
            var scenes = Enumerable.Range(1, 60)
                .Select(i => (Movie: Movie_(i, $"Scene {i}", 100 + i),
                              Metadata: Metadata_(100 + i, ItemType.Scene, "anal")))
                .ToArray();
            GivenLibrary(scenes);

            var report = DryRun();

            report.RefusalReason.Should().Contain("mass-delete breaker");
            report.PreviewId.Should().BeNull("a refused scan must not mint a confirmable token");
        }

        [Test]
        public void UnderThreshold_ScanSucceeds()
        {
            // Control: 3 of 3 scenes denied (under max(50, 0)=50) proceeds.
            var scenes = Enumerable.Range(1, 3)
                .Select(i => (Movie: Movie_(i, $"Scene {i}", 100 + i),
                              Metadata: Metadata_(100 + i, ItemType.Scene, "anal")))
                .ToArray();
            GivenLibrary(scenes);

            var report = DryRun();

            report.RefusalReason.Should().BeNull();
            report.WouldDelete.Should().Be(3);
        }

        // ---- error abort ---------------------------------------------------------------

        [Test]
        public void EvaluationError_AbortsRun()
        {
            // the old scrubber counted errors and CONTINUED
            // deleting the rest. Any evaluation error must abort the run.
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Throws(new InvalidOperationException("credit store offline"));

            // Genre must PASS the deny gate so evaluation reaches credit
            // resolution (where the fault lives) instead of short-circuiting.
            GivenLibrary((Movie_(1, "Scene", 10), Metadata_(10, ItemType.Scene, "drama")));

            var report = DryRun();

            report.Errors.Should().Be(1);
            report.RefusalReason.Should().Contain("evaluation error");
            report.PreviewId.Should().BeNull();
        }

        // ---- single flight (C-5) --------------------------------------------------------

        [Test]
        public void SingleFlight_ReentrantCallRefused()
        {
            // Re-enter Scrub from inside the scan (via the repository callback)
            // to prove the Interlocked guard serializes overlapping runs.
            ScrubReport nested = null;
            _movieRepository.Setup(m => m.All()).Returns(() =>
            {
                nested = _service.Scrub(dryRun: true);
                return new List<Movie>
                {
                    Movie_(1, "Denied Scene", 10)
                };
            });
            _metadataRepository.Setup(m => m.Get(It.IsAny<IEnumerable<int>>()))
                .Returns(new List<MovieMetadata> { Metadata_(10, ItemType.Scene, "anal") });

            _service.Scrub(dryRun: true);

            nested.Should().NotBeNull();
            nested.AlreadyRunning.Should().BeTrue("the nested call must be refused, not queued");
            nested.RefusalReason.Should().Contain("already running");
        }

        // ---- scheduled path ----------------------------------------------------------------

        [Test]
        public void ScheduledExecute_SelfPreviewsAndConfirms()
        {
            // The daily command has no human in the loop: it self-previews and
            // self-confirms with every guard intact.
            GivenLibrary((Movie_(1, "Denied Scene", 10), Metadata_(10, ItemType.Scene, "anal")));

            _service.Execute(new NzbDrone.Core.SceneFilters.Commands.SceneFilterScrubCommand());

            _movieService.Verify(m => m.DeleteMovieIfIdentity(1, 10), Times.Once);
        }

        [Test]
        public void ScheduledExecute_InertConfig_DeletesNothing()
        {
            _settings.DeniedSceneTypes.Clear();
            GivenLibrary((Movie_(1, "Scene", 10), Metadata_(10, ItemType.Scene, "drama")));

            _service.Execute(new NzbDrone.Core.SceneFilters.Commands.SceneFilterScrubCommand());

            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(
                It.IsAny<List<int>>(),
                It.IsAny<bool>(),
                It.IsAny<bool>()),
                Times.Never);
        }

        [Test]
        public void ScheduledExecute_CleanLibrary_DeletesNothing()
        {
            GivenLibrary((Movie_(1, "Clean Scene", 10), Metadata_(10, ItemType.Scene, "lesbian")));

            _service.Execute(new NzbDrone.Core.SceneFilters.Commands.SceneFilterScrubCommand());

            _movieService.Verify(m => m.DeleteMovieIfIdentity(It.IsAny<int>(), It.IsAny<int>()), Times.Never);
            _movieService.Verify(m => m.DeleteMovies(
                It.IsAny<List<int>>(),
                It.IsAny<bool>(),
                It.IsAny<bool>()),
                Times.Never);
        }

        // ---- round-7 review-lane proposed pins (residual ruling evidence) ----------
        // Ruling: both known residuals are pinnable with TEST-ONLY changes.

        [Test]
        public void BreakerBoundary_CandidatesExactlyAtThreshold_Proceeds()
        {
            // 60 scanned -> threshold = max(50, 25% of 60 = 15) = 50.
            // "refuse when the candidate set EXCEEDS" => 50 == 50 is not exceeding.
            var scenes = Enumerable.Range(1, 60)
                .Select(i => i <= 50
                    ? (Movie: Movie_(i, $"Denied {i}", 100 + i), Metadata: Metadata_(100 + i, ItemType.Scene, "anal"))
                    : (Movie: Movie_(i, $"Clean {i}", 100 + i), Metadata: Metadata_(100 + i, ItemType.Scene, "drama")))
                .ToArray();
            GivenLibrary(scenes);

            var report = DryRun();

            report.RefusalReason.Should().BeNull("candidates == threshold is not 'exceeds'");
            report.WouldDelete.Should().Be(50);
        }

        [Test]
        public void BreakerBoundary_OneOverThreshold_Refuses()
        {
            var scenes = Enumerable.Range(1, 60)
                .Select(i => i <= 51
                    ? (Movie: Movie_(i, $"Denied {i}", 100 + i), Metadata: Metadata_(100 + i, ItemType.Scene, "anal"))
                    : (Movie: Movie_(i, $"Clean {i}", 100 + i), Metadata: Metadata_(100 + i, ItemType.Scene, "drama")))
                .ToArray();
            GivenLibrary(scenes);

            var report = DryRun();

            report.RefusalReason.Should().Contain("mass-delete breaker");
            report.PreviewId.Should().BeNull();
        }

        [Test]
        public void BreakerBoundary_PercentBoundDominates_Above200Scenes()
        {
            // 400 scanned -> threshold = max(50, 100) = 100: percent bound now
            // dominates the absolute floor. 100 == threshold proceeds; 101 refuses.
            var ok = Enumerable.Range(1, 400)
                .Select(i => i <= 100
                    ? (Movie: Movie_(i, $"Denied {i}", 100 + i), Metadata: Metadata_(100 + i, ItemType.Scene, "anal"))
                    : (Movie: Movie_(i, $"Clean {i}", 100 + i), Metadata: Metadata_(100 + i, ItemType.Scene, "drama")))
                .ToArray();
            GivenLibrary(ok);
            DryRun().RefusalReason.Should().BeNull("100 == threshold(100) is not 'exceeds'");

            var bad = Enumerable.Range(1, 400)
                .Select(i => i <= 101
                    ? (Movie: Movie_(i, $"Denied {i}", 100 + i), Metadata: Metadata_(100 + i, ItemType.Scene, "anal"))
                    : (Movie: Movie_(i, $"Clean {i}", 100 + i), Metadata: Metadata_(100 + i, ItemType.Scene, "drama")))
                .ToArray();
            GivenLibrary(bad);
            DryRun().RefusalReason.Should().Contain("mass-delete breaker");
        }

        [Test]
        public void Confirm_PreviewAgedPastTtl_Refused()
        {
            // TTL pin WITHOUT a product clock seam: backdate the in-memory
            // preview's CreatedUtc past the 15-minute window via reflection.
            // Deliberate test-only seam for an in-process scratch store.
            GivenLibrary((Movie_(1, "Denied Scene", 10), Metadata_(10, ItemType.Scene, "anal")));
            var preview = DryRun();
            preview.PreviewId.Should().NotBeNullOrEmpty();

            var previewsField = typeof(SceneFilterScrubber)
                .GetField("_previews", BindingFlags.NonPublic | BindingFlags.Instance);
            var store = previewsField.GetValue(_service);
            var entry = store.GetType().GetProperty("Item")
                .GetValue(store, new object[] { preview.PreviewId });

            // PreviewEntry members are public FIELDS, not properties.
            entry.GetType().GetField("CreatedUtc")
                .SetValue(entry, DateTime.UtcNow.AddMinutes(-16)); // TTL is 15 min

            var report = _service.Scrub(dryRun: false, previewId: preview.PreviewId);

            report.RefusalReason.Should().Contain("expired");
            report.Deleted.Should().Be(0);
            _movieService.Verify(m => m.DeleteMovies(
                It.IsAny<List<int>>(),
                It.IsAny<bool>(),
                It.IsAny<bool>()),
                Times.Never);
        }

        [Test]
        public void Confirm_StrikeSwapDuringPerRowRead_IsSkipped()
        {
            // Sharper D-1 discriminator: the swap lands RIGHT BEFORE the delete-
            // time per-row read (the exact window a loop-wide snapshot misses).
            // Snapshot-restored code never issues the per-row read, keeps its
            // stale rejected verdict, and deletes -> RED. Per-row re-read -> skips.
            var deniedMovie = Movie_(1, "Scene A", 10);
            var deniedMetadata = Metadata_(10, ItemType.Scene, "anal");
            var passingMovie = Movie_(1, "Scene X", 10);
            var passingMetadata = Metadata_(10, ItemType.Scene, "drama");
            var movies = new List<Movie> { deniedMovie };
            var metadata = new List<MovieMetadata> { deniedMetadata };
            var perRowReads = 0;

            _movieRepository.Setup(m => m.All()).Returns(() => movies.ToList());
            _movieRepository.Setup(m => m.Get(It.IsAny<int>()))
                .Returns((int id) =>
                {
                    if (++perRowReads == 1)
                    {
                        movies = new List<Movie> { passingMovie };
                        metadata = new List<MovieMetadata> { passingMetadata };
                    }

                    return movies.FirstOrDefault(mv => mv.Id == id);
                });
            _metadataRepository.Setup(m => m.Get(It.IsAny<IEnumerable<int>>()))
                .Returns(() => metadata.ToList());
            _metadataRepository.Setup(m => m.Get(It.IsAny<int>()))
                .Returns((int id) => metadata.FirstOrDefault(md => md.Id == id));

            var preview = DryRun();
            preview.WouldDelete.Should().Be(1);

            var report = _service.Scrub(dryRun: false, previewId: preview.PreviewId);

            report.Deleted.Should().Be(0, "delete-time re-read must see the swapped-in passing scene");
            report.SkippedVerdictChanged.Should().Be(1);
        }
    }
}
