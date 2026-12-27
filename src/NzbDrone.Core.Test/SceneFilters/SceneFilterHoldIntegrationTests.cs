#pragma warning disable SA1107, SA1501, SA1502, SA1503, SA1513, SA1515, SA1520, SA1136, SA1127, SA1117, SA1119, IDE0005, IDE0007
using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Movies.Credits;
using NzbDrone.Core.Movies.Performers;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.SceneFilters.Tests
{
    // Integration layer for Ron's B4 ruling at the download-spec decision
    // paths. The evaluator-only tests pin that accept+abstaining-unknown
    // returns HOLD; these pin that the specs honor it: exactly one spec
    // rejects (Temporary, for unknown HOLDs; Permanent for definitive),
    // and never both-accept a HOLD.
    public class SceneFilterHoldIntegrationTests
    {
        private readonly Mock<ICreditService> _credits = new ();
        private readonly Mock<IPerformerRepository> _performers = new ();
        private readonly Mock<ISceneFilterSettingsService> _settings = new ();
        private readonly Mock<ISceneFilterRuleService> _rules = new ();
        private SceneFilterEvaluator _evaluator;
        private SceneMetadataFilterPermanentSpecification _permanent;
        private SceneMetadataFilterTemporarySpecification _temporary;

        [SetUp]
        public void Setup()
        {
            _performers.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>())).Returns(new List<Performer>());
            _performers.Setup(m => m.FindByCleanNameExact(It.IsAny<string>())).Returns((Performer)null);
            _credits.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>())).Returns(new List<Credit>());
            _evaluator = new SceneFilterEvaluator(_credits.Object, _performers.Object, _settings.Object, _rules.Object);
            _permanent = new SceneMetadataFilterPermanentSpecification(_evaluator);
            _temporary = new SceneMetadataFilterTemporarySpecification(_evaluator);
        }

        private void Given(SceneFilterSettings s, params SceneFilterRule[] rules)
        {
            _settings.Setup(m => m.GetSettings()).Returns(s);
            _rules.Setup(m => m.GetEffective(It.IsAny<SceneFilterSettings>())).Returns(rules.ToList());
        }

        private static RemoteMovie Subject(params string[] genres) => new ()
        {
            Movie = new Movie { MovieMetadata = new LazyLoaded<MovieMetadata>(new MovieMetadata { Id = 1, Genres = genres.ToList() }) }
        };

        private void GivenAcceptPlusAbstainingUnknown()
        {
            var good = new Performer
            {
                Name = "Good Performer",
                CleanName = "Good Performer".CleanMovieTitle(),
                ForeignId = "fid-good",
                Gender = Gender.Female
            };
            _performers.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>())).Returns(new List<Performer> { good });
            _credits.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>())).Returns(new List<Credit>
            {
                new () { Performer = new () { Name = good.Name }, PerformerForeignId = good.ForeignId }
            });
            Given(new SceneFilterSettings { Enabled = true },
                new SceneFilterRule { Name = "allow", AllowedSceneTypes = new List<string> { "solo" } },
                new SceneFilterRule { Name = "cup", MinimumCupRank = 5, UnsetAttributePolicy = "Accept" });
        }

        [Test]
        public void AcceptPlusAbstainingUnknown_TemporarySpecRejects()
        {
            GivenAcceptPlusAbstainingUnknown();
            // Precondition: the evaluator really is in the abstaining-HOLD shape.
            var outcome = _evaluator.Evaluate(Subject("Solo"), null);
            outcome.IsAccepted.Should().BeFalse();
            outcome.UnknownReason.Should().NotBeNull();
            outcome.UnknownRejects.Should().BeFalse("abstaining: policy was Accept");
            outcome.DefinitiveReason.Should().BeNull();

            var decision = _temporary.IsSatisfiedBy(Subject("Solo"), null);
            decision.Accepted.Should().BeFalse("Temporary owns unknown-HOLD rejection under B4");
            decision.Reason.Should().Be(DownloadRejectionReason.SceneMetadataFiltered);
            decision.Message.Should().Contain("breast type/cup");
        }

        [Test]
        public void AcceptPlusAbstainingUnknown_PermanentAccepts_ExactlyOneRejects()
        {
            GivenAcceptPlusAbstainingUnknown();
            var permanent = _permanent.IsSatisfiedBy(Subject("Solo"), null);
            var temporary = _temporary.IsSatisfiedBy(Subject("Solo"), null);
            permanent.Accepted.Should().BeTrue("unknown HOLD is Temporary, never Permanent");
            temporary.Accepted.Should().BeFalse();
            (permanent.Accepted != temporary.Accepted).Should().BeTrue("exactly one spec rejects a HOLD");
        }

        [Test]
        public void DefinitiveFail_PermanentRejects_TemporaryAccepts()
        {
            Given(new SceneFilterSettings { Enabled = true },
                new SceneFilterRule { Name = "deny", DeniedPerformers = new List<string> { "Bad Performer" } });
            var bad = new Performer
            {
                Name = "Bad Performer",
                CleanName = "Bad Performer".CleanMovieTitle(),
                ForeignId = "fid-bad",
                Gender = Gender.Female
            };
            _performers.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>())).Returns(new List<Performer> { bad });
            _credits.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>())).Returns(new List<Credit>
            {
                new () { Performer = new () { Name = bad.Name }, PerformerForeignId = bad.ForeignId }
            });
            _permanent.IsSatisfiedBy(Subject("solo"), null).Accepted.Should().BeFalse();
            _temporary.IsSatisfiedBy(Subject("solo"), null).Accepted.Should().BeTrue();
        }
    }
}
