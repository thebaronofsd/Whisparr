using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.ImportLists.ImportExclusions;
using NzbDrone.Core.MetadataSource;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Movies.Credits;
using NzbDrone.Core.Movies.Performers;
using NzbDrone.Core.Movies.Studios;
using NzbDrone.Core.Organizer;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.SceneFilters.Tests
{
    // The add-gate surface: the scene filter runs inside AddMovieService
    // BEFORE metadata is persisted, so the gate sees the Skyhook-fetched
    // credit carrier rather than the (still empty) DB. These tests pin:
    // - fetched credits reach the evaluator at add time (both directions:
    //   denied performer blocks; allowed performer proceeds),
    // - a gate rejection never erases the existing import-list exclusion
    //   (cleanup is deferred until the gate passes),
    // - the tag-exclusion path and a settings fault cannot half-complete.
    // Removing the fetched-credit preference or moving the exclusion cleanup
    // back above the gate must flip the relevant tests red.
    [TestFixture]
    public class SceneFilterAddGateTests : CoreTest<AddMovieService>
    {
        private MovieMetadata _metadata;
        private List<Credit> _credits;
        private List<Performer> _performers;
        private SceneFilterSettings _settings;
        private Mock<ISceneFilterSettingsService> _settingsService;
        private Mock<ICreditService> _creditService;
        private Mock<IPerformerRepository> _performerRepository;
        private Mock<IImportListExclusionService> _exclusions;
        private Mock<IMovieService> _movieService;
        private Mock<IMovieMetadataService> _metadataService;
        private Mock<ISceneFilterRuleService> _ruleService;

        [SetUp]
        public void Setup()
        {
            _metadata = new MovieMetadata
            {
                Id = 0, // unpersisted: the add-time state
                ForeignId = "1",
                TmdbId = 1,
                ItemType = ItemType.Scene,
                Title = "Fetched Scene",
                Genres = new List<string> { "drama" },
                Studio = null,
                ReleaseDateUtc = new DateTime(2020, 1, 1)
            };
            _credits = new List<Credit>();
            _performers = new List<Performer>();
            _settings = new SceneFilterSettings
            {
                Enabled = true,
                DeniedSceneTypes = new List<string>(),
                AllowedPerformers = new List<string>(),
                KillList = new List<string>(),
                ExcludedGenders = new List<string>(),
                ExcludedEthnicities = new List<string>(),
                UnlinkedCreditsPolicy = nameof(UnlinkedCreditsPolicy.Accept),
                UnsetAttributePolicy = nameof(UnsetAttributePolicy.Accept)
            };

            _settingsService = Mocker.GetMock<ISceneFilterSettingsService>();
            _settingsService.Setup(s => s.GetSettings()).Returns(_settings);
            _creditService = Mocker.GetMock<ICreditService>();
            _creditService.Setup(s => s.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit>()); // DB empty: credits ride on the metadata
            _performerRepository = Mocker.GetMock<IPerformerRepository>();
            _performerRepository.Setup(s => s.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(() => _performers.ToList());
            _performerRepository.Setup(s => s.FindByCleanNameExact(It.IsAny<string>()))
                .Returns((Performer)null);
            Mocker.GetMock<IPerformerService>()
                .Setup(s => s.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(() => _performers.ToList());

            // The REAL evaluator — the gate's decisions cannot diverge from the
            // scrub/download decisions. A rule-service mock returning no stored
            // rules preserves the legacy synthesized-Default behavior for the
            // settings-driven tests, while letting integration tests install
            // explicit rules.
            _ruleService = Mocker.GetMock<ISceneFilterRuleService>();
            _ruleService.Setup(s => s.GetEffective(It.IsAny<SceneFilterSettings>()))
                .Returns(() => new List<SceneFilterRule> { SceneFilterRule.SynthesizeFrom(_settings) });
            var evaluator = new SceneFilterEvaluator(
                _creditService.Object, _performerRepository.Object, _settingsService.Object, _ruleService.Object);
            Mocker.SetConstant<SceneFilterEvaluator>(evaluator);

            Mocker.GetMock<IProvideMovieInfo>()
                .Setup(s => s.GetMovieInfo(It.IsAny<int>()))
                .Returns(() =>
                {
                    _metadata.Credits = _credits;
                    return Tuple.Create(_metadata, (Studio)null, _performers);
                });
            Mocker.GetMock<IBuildFileNames>()
                .Setup(s => s.GetMovieFolder(It.IsAny<Movie>(), null))
                .Returns((Movie movie, NamingConfig naming) => movie.Title);
            Mocker.GetMock<IAddMovieValidator>()
                .Setup(s => s.Validate(It.IsAny<Movie>()))
                .Returns(new ValidationResult());
            _exclusions = Mocker.GetMock<IImportListExclusionService>();
            _exclusions.Setup(s => s.GetAllByType(It.IsAny<ImportExclusionType>()))
                .Returns(new List<ImportListExclusion>());
            _movieService = Mocker.GetMock<IMovieService>();
            _metadataService = Mocker.GetMock<IMovieMetadataService>();
        }

        private static Movie GivenNewMovie() => new ()
        {
            ForeignId = "1",
            TmdbId = 1,
            RootFolderPath = "/tmp",
            Path = "/tmp/fetched-scene",
            Title = "Fetched Scene"
        };

        private void GivenFetchedCredit(string name, string foreignId)
        {
            _credits = new List<Credit>
            {
                new () { Performer = new () { Name = name }, PerformerForeignId = foreignId }
            };
            _performers = new List<Performer>
            {
                new () { Name = name, CleanName = name.ToLowerInvariant().Replace(" ", "-"), ForeignId = foreignId, Gender = Gender.Female }
            };
        }

        private void GivenExistingSceneExclusion()
        {
            var exclusion = new ImportListExclusion
            {
                ForeignId = "1",
                Type = ImportExclusionType.Scene,
                MovieTitle = "Fetched Scene"
            };
            _exclusions.Setup(s => s.IsExcluded("1", ImportExclusionType.Scene)).Returns(true);
            _exclusions.Setup(s => s.GetByForeignId("1")).Returns(exclusion);
        }

        // ---- fetched credits reach the gate at add time -------------------------

        [Test]
        public void Add_DeniedFetchedCredit_IsBlockedBeforePersistence()
        {
            _settings.KillList = SceneFilterSettings.EncodeKillList(new List<string> { "Denied Person" }, new List<string>());
            GivenFetchedCredit("Denied Person", "denied-id");

            Assert.Throws<ValidationException>(() => Subject.AddMovie(GivenNewMovie()));

            _movieService.Verify(s => s.AddMovie(It.IsAny<Movie>()), Times.Never);
            _metadataService.Verify(s => s.Upsert(It.IsAny<MovieMetadata>()), Times.Never);
        }

        [Test]
        public void Add_AllowedFetchedCredit_Proceeds()
        {
            _settings.AllowedPerformers = new List<string> { "Allowed Person" };
            _settings.UnsetAttributePolicy = nameof(UnsetAttributePolicy.RejectTemporary);
            GivenFetchedCredit("Allowed Person", "allowed-id");

            var movie = Subject.AddMovie(GivenNewMovie());

            movie.Should().NotBeNull();
            _movieService.Verify(s => s.AddMovie(It.IsAny<Movie>()), Times.Once);
            _metadataService.Verify(s => s.Upsert(It.IsAny<MovieMetadata>()), Times.Once);
        }

        // ---- deferred exclusion cleanup survives a gate rejection ----------------

        [Test]
        public void Add_RejectedPreviouslyExcludedScene_KeepsExclusion()
        {
            GivenExistingSceneExclusion();
            _settings.DeniedSceneTypes = new List<string> { "anal" };
            _metadata.Genres = new List<string> { "anal" };

            Assert.Throws<ValidationException>(() => Subject.AddMovie(GivenNewMovie()));

            _exclusions.Verify(
                s => s.RemoveExclusion(It.IsAny<ImportListExclusion>()),
                Times.Never,
                "a rejected add must not erase the existing exclusion");
            _metadataService.Verify(s => s.Upsert(It.IsAny<MovieMetadata>()), Times.Never);
            _movieService.Verify(s => s.AddMovie(It.IsAny<Movie>()), Times.Never);
        }

        [Test]
        public void Add_PassingPreviouslyExcludedScene_ClearsExclusion()
        {
            GivenExistingSceneExclusion();
            _settings.DeniedSceneTypes = new List<string> { "anal" };

            // Strict E(b) (C2): veto-only configs hold; an allow-carrying
            // config is what makes this scene pass and clear the exclusion.
            _settings.AllowedSceneTypes = new List<string> { "drama" };
            _metadata.Genres = new List<string> { "drama" };

            Subject.AddMovie(GivenNewMovie()).Should().NotBeNull();

            _exclusions.Verify(s => s.RemoveExclusion(It.IsAny<ImportListExclusion>()), Times.Once);
            _metadataService.Verify(s => s.Upsert(It.IsAny<MovieMetadata>()), Times.Once);
            _movieService.Verify(s => s.AddMovie(It.IsAny<Movie>()), Times.Once);
        }

        [Test]
        public void Add_TagExclusionBeforeGate_DoesNotRemoveOrAdd()
        {
            _metadata.Genres = new List<string> { "tag-1" };
            _exclusions.Setup(s => s.GetAllByType(ImportExclusionType.Tag)).Returns(new List<ImportListExclusion>
            {
                new () { ForeignId = "tag-1", Type = ImportExclusionType.Tag, MovieTitle = "tag-1" }
            });
            _settings.DeniedSceneTypes = new List<string> { "anal" };

            Assert.Throws<ValidationException>(() => Subject.AddMovie(GivenNewMovie()));

            _exclusions.Verify(s => s.AddExclusion(
                It.Is<ImportListExclusion>(e => e.ForeignId == "1")),
                Times.Once);
            _exclusions.Verify(s => s.RemoveExclusion(It.IsAny<ImportListExclusion>()), Times.Never);
            _metadataService.Verify(s => s.Upsert(It.IsAny<MovieMetadata>()), Times.Never);
            _movieService.Verify(s => s.AddMovie(It.IsAny<Movie>()), Times.Never);
        }

        [Test]
        public void Add_PendingExclusionThenSettingsFault_DoesNotRemoveOrAdd()
        {
            GivenExistingSceneExclusion();
            _settingsService.Setup(s => s.GetSettings()).Throws(new InvalidOperationException("settings offline"));

            Assert.Throws<InvalidOperationException>(() => Subject.AddMovie(GivenNewMovie()));

            _exclusions.Verify(s => s.RemoveExclusion(It.IsAny<ImportListExclusion>()), Times.Never);
            _metadataService.Verify(s => s.Upsert(It.IsAny<MovieMetadata>()), Times.Never);
            _movieService.Verify(s => s.AddMovie(It.IsAny<Movie>()), Times.Never);
        }

        // ---- Ron's B4 ruling, end-to-end at the add gate ---------------------

        [Test]
        public void AcceptPlusAbstainingUnknown_AddGateHolds()
        {
            // Integration (not evaluator-only): one rule accepts (genre
            // "solo") while another produces an abstaining unknown
            // (MinimumCupRank, UnsetAttributePolicy=Accept) on a linked
            // performer. The evaluator returns HOLD (IsAccepted=false,
            // UnknownReason set, UnknownRejects=false, DefinitiveReason=null);
            // the add gate must throw ValidationException, not add. Failed
            // before the fix: the gate checked DefinitiveReason||UnknownRejects.
            _metadata.Genres = new List<string> { "Solo" };

            // Drive the HOLD through settings-level criteria: the harness
            // builds AddMovieService (and its evaluator) before Setup's
            // SetConstant, so the live evaluator has no rule service and
            // synthesizes the legacy Default rule from settings. Allowed
            // "solo" accepts; MinimumCupRank with UnsetAttributePolicy=Accept
            // produces the abstaining unknown on the linked performer.
            _settings.AllowedSceneTypes = new List<string> { "solo" };
            _settings.MinimumCupRank = 5;
            _settings.UnsetAttributePolicy = nameof(UnsetAttributePolicy.Accept);
            GivenFetchedCredit("Good Performer", "fid-good");

            Assert.Throws<ValidationException>(() => Subject.AddMovie(GivenNewMovie()));

            _movieService.Verify(s => s.AddMovie(It.IsAny<Movie>()), Times.Never);
            _metadataService.Verify(s => s.Upsert(It.IsAny<MovieMetadata>()), Times.Never);
        }
    }
}
