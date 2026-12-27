#pragma warning disable SA1107, SA1501, SA1502, SA1503, SA1513, SA1515, SA1520, SA1136, SA1127, SA1117, SA1119, IDE0005, IDE0007
using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Movies.Credits;
using NzbDrone.Core.Movies.Performers;
using NzbDrone.Core.Parser;
using NzbDrone.Core.Parser.Model;

namespace NzbDrone.Core.SceneFilters.Tests
{
    public class SceneFilterMergeMatrixTests
    {
        private readonly Mock<ICreditService> _credits = new ();
        private readonly Mock<IPerformerRepository> _performers = new ();
        private readonly Mock<ISceneFilterSettingsService> _settings = new ();
        private readonly Mock<ISceneFilterRuleService> _rules = new ();
        private SceneFilterEvaluator _evaluator;

        [SetUp]
        public void Setup()
        {
            _performers.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>())).Returns(new List<Performer>());
            _performers.Setup(m => m.FindByCleanNameExact(It.IsAny<string>())).Returns((Performer)null);
            _credits.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>())).Returns(new List<Credit>());
            _evaluator = new SceneFilterEvaluator(_credits.Object, _performers.Object, _settings.Object, _rules.Object);
        }

        private void Given(SceneFilterSettings s, params SceneFilterRule[] rules)
        {
            _settings.Setup(m => m.GetSettings()).Returns(s);
            _rules.Setup(m => m.GetEffective(It.IsAny<SceneFilterSettings>())).Returns(rules.ToList());
        }

        private static SceneFilterSettings Base() => new () { Enabled = true };

        private static RemoteMovie Subject(params string[] genres) => new ()
        {
            Movie = new Movie { MovieMetadata = new LazyLoaded<MovieMetadata>(new MovieMetadata { Id = 1, Genres = genres.ToList() }) }
        };

        private void Link(Performer p) =>
            _performers.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer> { p });

        private static Credit CreditFor(Performer p) => new ()
        {
            Performer = new () { Name = p.Name },
            PerformerForeignId = p.ForeignId
        };

        private static Performer Perf(string name, string fid, Gender gender = Gender.Female, string ethnicity = null) =>
            new ()
            {
                Name = name,
                CleanName = name.CleanMovieTitle(),
                ForeignId = fid,
                Gender = gender,
                Ethnicity = string.IsNullOrEmpty(ethnicity) ? (Ethnicity?)null : (Ethnicity)Enum.Parse(typeof(Ethnicity), ethnicity, true)
            };

        [Test]
        public void AcceptPlusVeto_VetoWinsTerminal()
        {
            Given(Base(), new SceneFilterRule { Name = "allow", AllowedSceneTypes = new List<string> { "anal" } });
            var settings = _settings.Object.GetSettings();
            settings.DeniedSceneTypes = new List<string> { "anal" };
            var outcome = _evaluator.Evaluate(Subject("Anal"), null);
            outcome.DefinitiveReason.Should().NotBeNull();
        }

        [Test]
        public void UnknownPlusVeto_VetoWins()
        {
            // Rebuilt (B7): the rule loop must actually run. A global KillList
            // veto is configured, but the single credit is LINKED and does not
            // match it, so the veto-evaluable arms (positive match / unevaluable
            // at Evaluator.cs:137-153) do NOT short-circuit. The rule loop then
            // sees: "allow" accepts (genre solo) AND "cup" produces a genuine
            // ABSTAINING unknown (MinimumCupRank on a linked female performer;
            // eros never stores breast/cup, UnsetAttributePolicy=Accept).
            // Per Ron's B4 ruling the unknown holds BEFORE the accept, so the
            // outcome is HOLD, not accept. The cup reason proves the loop ran:
            // a veto-unevaluable short-circuit would say "credits not linked".
            var s = Base();
            s.KillList = new List<string> { "Blocked Performer" };
            var good = Perf("Good Performer", "fid-good");
            Link(good);
            _credits.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>())).Returns(new List<Credit> { CreditFor(good) });
            Given(s,
                new SceneFilterRule { Name = "allow", AllowedSceneTypes = new List<string> { "solo" } },
                new SceneFilterRule { Name = "cup", MinimumCupRank = 5, UnsetAttributePolicy = "Accept" });
            var outcome = _evaluator.Evaluate(Subject("Solo"), null);
            outcome.UnknownReason.Should().Contain("breast type/cup", "rule loop must produce the cup unknown");
            outcome.IsAccepted.Should().BeFalse();
            outcome.DefinitiveReason.Should().BeNull();
        }

        [Test]
        public void AcceptPlusAbstainingUnknown_Holds()
        {
            // Ron B4 / amend-4: one rule accepts while another produces an
            // abstaining-unknown (policy=Accept). Any unknown holds before
            // accept — never silently accept on incomplete data. Fails against
            // the old accept-first ordering (returns Accepted).
            var good = Perf("Good Performer", "fid-good");
            Link(good);
            _credits.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>())).Returns(new List<Credit> { CreditFor(good) });
            Given(Base(),
                new SceneFilterRule { Name = "allow", AllowedSceneTypes = new List<string> { "solo" } },
                new SceneFilterRule { Name = "cup", MinimumCupRank = 5, UnsetAttributePolicy = "Accept" });
            var outcome = _evaluator.Evaluate(Subject("Solo"), null);
            outcome.UnknownReason.Should().Contain("breast type/cup");
            outcome.UnknownRejects.Should().BeFalse("abstaining unknown: policy was Accept");
            outcome.IsAccepted.Should().BeFalse();
            outcome.DefinitiveReason.Should().BeNull();
        }

        [Test]
        public void VetoUnknownWouldVeto_HoldsNeverSilentPass()
        {
            // Real global veto configured (KillList) + metadata absent: veto
            // unevaluable -> HOLD (Unknown, rejects) even with Accept policies.
            var s = Base();
            s.KillList = new List<string> { "Blocked" };
            s.SceneTypeUnknownPolicy = "Accept";
            s.UnsetAttributePolicy = "Accept";
            Given(s, new SceneFilterRule { Name = "allow", AllowedSceneTypes = new List<string> { "solo" } });
            var outcome = _evaluator.Evaluate(new RemoteMovie(), null);
            outcome.UnknownReason.Should().NotBeNull();
            outcome.UnknownRejects.Should().BeTrue();
            outcome.IsAccepted.Should().BeFalse();
        }

        [Test]
        public void UnknownPlusDefinitiveReject_UnknownHolds()
        {
            var denyOnly = new SceneFilterRule { Name = "deny", DeniedPerformers = new List<string> { "badperformer" } };
            var unknownRule = new SceneFilterRule
            {
                Name = "cup",
                MinimumCupRank = 5,
                UnsetAttributePolicy = "RejectTemporary"
            };
            var bad = Perf("Bad Performer", "fid-bad");
            Link(bad);
            _credits.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>())).Returns(new List<Credit> { CreditFor(bad) });
            Given(Base(), denyOnly, unknownRule);
            var outcome = _evaluator.Evaluate(Subject("solo"), null);
            // unknown (cup) precedes definitive (deny-match)
            outcome.UnknownReason.Should().NotBeNull();
        }

        [Test]
        public void DenyOnlyMatch_Rejects()
        {
            var bad = Perf("Bad Performer", "fid-bad");
            Link(bad);
            _credits.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>())).Returns(new List<Credit> { CreditFor(bad) });
            Given(Base(), new SceneFilterRule { Name = "deny", DeniedPerformers = new List<string> { "Bad Performer" } });
            var outcome = _evaluator.Evaluate(Subject("solo"), null);
            outcome.DefinitiveReason.Should().NotBeNull();
        }

        [Test]
        public void NonDenyOnlyDenyMatch_Rejects()
        {
            var bad = Perf("Bad Performer", "fid-bad");
            Link(bad);
            _credits.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>())).Returns(new List<Credit> { CreditFor(bad) });
            Given(Base(), new SceneFilterRule
            {
                Name = "allow",
                AllowedSceneTypes = new List<string> { "solo" },
                DeniedPerformers = new List<string> { "Bad Performer" }
            });
            var outcome = _evaluator.Evaluate(Subject("Solo"), null);
            outcome.DefinitiveReason.Should().NotBeNull();
        }

        [Test]
        public void AllowCarryingNoAccept_Rejects()
        {
            Given(Base(), new SceneFilterRule { Name = "allow", AllowedSceneTypes = new List<string> { "solo" } });
            var outcome = _evaluator.Evaluate(Subject("Anal"), null);
            outcome.DefinitiveReason.Should().Be("no rule accepted");
        }

        [Test]
        public void DenyOnlyAllAbstain_Holds()
        {
            var good = Perf("Good Performer", "fid-good");
            Link(good);
            _credits.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>())).Returns(new List<Credit> { CreditFor(good) });
            Given(Base(), new SceneFilterRule { Name = "deny", DeniedPerformers = new List<string> { "Bad Performer" } });
            var outcome = _evaluator.Evaluate(Subject("solo"), null);
            outcome.UnknownReason.Should().NotBeNull();
            outcome.UnknownRejects.Should().BeTrue();
            outcome.IsAccepted.Should().BeFalse();
        }

        [Test]
        public void VetoUnknownPlusAccept_Holds()
        {
            // Amend-4: unevaluable kill-list veto must not be bypassed by accept.
            var s = Base();
            s.KillList = new List<string> { "Blocked Performer" };
            Given(s, new SceneFilterRule { Name = "allow", AllowedSceneTypes = new List<string> { "solo" } });
            var outcome = _evaluator.Evaluate(Subject("Solo"), null); // no credits -> veto unevaluable
            outcome.UnknownReason.Should().NotBeNull();
            outcome.IsAccepted.Should().BeFalse();
        }

        [Test]
        public void AcceptPlusRuleUnknown_Holds()
        {
            // Amend-4: accept + rule-unknown -> hold.
            var good = Perf("Good Performer", "fid-good");
            Link(good);
            _credits.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>())).Returns(new List<Credit> { CreditFor(good) });
            Given(Base(),
                new SceneFilterRule { Name = "allow", AllowedSceneTypes = new List<string> { "solo" } },
                new SceneFilterRule { Name = "cup", MinimumCupRank = 5, UnsetAttributePolicy = "RejectTemporary" });
            var outcome = _evaluator.Evaluate(Subject("Solo"), null);
            outcome.UnknownReason.Should().NotBeNull();
        }

        [Test]
        public void DenyOnlyDoesNotSwallowOtherRules_DenyOnlyTimesOrRegression()
        {
            var bad = Perf("Bad Performer", "fid-bad");
            Link(bad);
            _credits.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>())).Returns(new List<Credit> { CreditFor(bad) });
            Given(Base(),
                new SceneFilterRule { Name = "deny", DeniedPerformers = new List<string> { "Other Performer" } },
                new SceneFilterRule { Name = "allow", AllowedSceneTypes = new List<string> { "solo" }, DeniedPerformers = new List<string> { "Bad Performer" } });
            var outcome = _evaluator.Evaluate(Subject("Solo"), null);
            outcome.DefinitiveReason.Should().NotBeNull();
        }

        [Test]
        public void F2_EthnicityOverride_ThreePassOthersFail()
        {
            var rule = new SceneFilterRule
            {
                Name = "eth",
                ExcludedEthnicities = new List<string> { "Asian" },
                EthnicityOverrides = new List<string> { "Override One", "Override Two", "Override Three" }
            };
            foreach (var name in new[] { "Override One", "Override Two", "Override Three" })
            {
                var p = Perf(name, "fid-" + name.Replace(" ", ""), ethnicity: "Asian");
                Link(p);
                _credits.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>())).Returns(new List<Credit> { CreditFor(p) });
                Given(Base(), rule);
                _evaluator.Evaluate(Subject("solo"), null).IsAccepted.Should().BeTrue(name);
            }
            var other = Perf("Other Asian", "fid-other", ethnicity: "Asian");
            Link(other);
            _credits.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>())).Returns(new List<Credit> { CreditFor(other) });
            Given(Base(), rule);
            _evaluator.Evaluate(Subject("solo"), null).DefinitiveReason.Should().NotBeNull();
        }

        [Test]
        public void F1b_AllowedGenders_UnknownGenderRoutesToPolicy()
        {
            var p = Perf("Unknown Gender", "fid-ug", gender: Gender.Unknown);
            Link(p);
            _credits.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>())).Returns(new List<Credit> { CreditFor(p) });
            Given(Base(), new SceneFilterRule
            {
                Name = "g",
                AllowedGenders = new List<string> { "Female" },
                UnsetAttributePolicy = "RejectTemporary"
            });
            var outcome = _evaluator.Evaluate(Subject("solo"), null);
            outcome.UnknownReason.Should().NotBeNull();
        }

        // MigrationBackfillOutcomeEquality now lives in the DB fixture
        // 252_add_scene_filter_rulesFixture (runs actual migration 252 SQL).

        [Test]
        public void ScrubOnlyWhenAllDefinitivelyFail_EbHoldIsNotDefinitive()
        {
            // Invoke the REAL scrubber (dry run) with a deny-only E(b) config:
            // the scene must be UnknownKept, NOT a delete candidate.
            var good = Perf("Good Performer", "fid-good");
            Link(good);
            _credits.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>())).Returns(new List<Credit> { CreditFor(good) });
            Given(Base(), new SceneFilterRule { Name = "deny", DeniedPerformers = new List<string> { "Bad Performer" } });
            var report = ScrubDryRun(Subject("solo"));
            report.WouldDelete.Should().Be(0, "E(b) hold is not definitive");
            report.UnknownKept.Should().Be(1);
            report.RefusalReason.Should().BeNull();
        }

        [Test]
        public void Scrub_DeletesOnlyDefinitive_DenyMatchIsCandidate()
        {
            var bad = Perf("Bad Performer", "fid-bad");
            Link(bad);
            _credits.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>())).Returns(new List<Credit> { CreditFor(bad) });
            Given(Base(), new SceneFilterRule { Name = "deny", DeniedPerformers = new List<string> { "Bad Performer" } });
            var report = ScrubDryRun(Subject("solo"));
            report.WouldDelete.Should().Be(1);
            report.UnknownKept.Should().Be(0);
        }

        private ScrubReport ScrubDryRun(RemoteMovie subject)
        {
            var meta = subject.Movie.MovieMetadata.Value;
            meta.ItemType = ItemType.Scene;
            var movieRepo = new Mock<IMovieRepository>();
            movieRepo.Setup(m => m.All()).Returns(new List<Movie> { new Movie { Id = 1, Title = "Test", MovieMetadataId = meta.Id } });
            var metaRepo = new Mock<IMovieMetadataRepository>();
            metaRepo.Setup(m => m.Get(It.IsAny<System.Collections.Generic.IEnumerable<int>>())).Returns(new List<MovieMetadata> { meta });
            var scrubber = new SceneFilterScrubber(
                new Mock<IMovieService>().Object, movieRepo.Object, metaRepo.Object,
                _evaluator, _settings.Object,
                NzbDrone.Common.Instrumentation.NzbDroneLogger.GetLogger(typeof(SceneFilterMergeMatrixTests)),
                _rules.Object);
            return scrubber.Scrub(dryRun: true);
        }

        [Test]
        public void B3_EmptyGenres_VetoUnevaluable_HoldsNotAccept()
        {
            var s = Base();
            s.DeniedSceneTypes = new List<string> { "creampie" };
            Given(s, new SceneFilterRule { Name = "allow", AllowedSceneTypes = new List<string> { "solo" } });
            var outcome = _evaluator.Evaluate(Subject(), null); // empty Genres
            outcome.UnknownReason.Should().NotBeNull();
            outcome.UnknownRejects.Should().BeTrue();
            outcome.IsAccepted.Should().BeFalse();
        }

        [Test]
        public void B4_AbstainingUnknownPlusDefinitive_HeldNotDefinitive()
        {
            // Abstaining unknown (Accept policy) + definitive deny-match -> HELD.
            var bad = Perf("Bad Performer", "fid-bad");
            Link(bad);
            _credits.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>())).Returns(new List<Credit> { CreditFor(bad) });
            Given(Base(),
                new SceneFilterRule { Name = "cup", MinimumCupRank = 5, UnsetAttributePolicy = "Accept" },
                new SceneFilterRule { Name = "deny", DeniedPerformers = new List<string> { "Bad Performer" } });
            var outcome = _evaluator.Evaluate(Subject("solo"), null);
            outcome.UnknownReason.Should().NotBeNull();
            outcome.DefinitiveReason.Should().BeNull();
            outcome.IsAccepted.Should().BeFalse();
        }

        [Test]
        public void B5_AllRulesDisabled_NoResurrection()
        {
            var stored = new List<SceneFilterRule> { new SceneFilterRule { Name = "x", Enabled = false, AllowedSceneTypes = new List<string> { "solo" } } };
            SceneFilterRule.EffectiveRules(Base(), stored).Should().BeEmpty();
            // No stored rules still synthesizes legacy Default.
            SceneFilterRule.EffectiveRules(Base(), new List<SceneFilterRule>()).Count.Should().Be(1);
        }

        [Test]
        public void B6_HashCollision_ListDelimiterDistinct()
        {
            var a = new SceneFilterSettings { Enabled = true, AllowedSceneTypes = new List<string> { "a,b" } };
            var b = new SceneFilterSettings { Enabled = true, AllowedSceneTypes = new List<string> { "a", "b" } };
            SceneFilterSettingsHash.Compute(a).Should().NotBe(SceneFilterSettingsHash.Compute(b));
        }

        [Test]
        public void C1_KillListNoCredits_AcceptPolicy_AddGateHolds()
        {
            var s = Base();
            s.KillList = new List<string> { "Blocked" };
            s.UnsetAttributePolicy = "Accept";
            Given(s, new SceneFilterRule { Name = "allow", AllowedSceneTypes = new List<string> { "solo" } });
            var outcome = _evaluator.Evaluate(Subject("Solo"), null); // no credits
            outcome.UnknownReason.Should().NotBeNull();
            outcome.UnknownRejects.Should().BeTrue();
            outcome.IsAccepted.Should().BeFalse();
        }

        [Test]
        public void C2_VetoOnly_NoVetoMatch_HoldsStrictEb()
        {
            var s = Base();
            s.DeniedSceneTypes = new List<string> { "anal" };
            Given(s); // no rules
            var outcome = _evaluator.Evaluate(Subject("Solo"), null);
            outcome.UnknownReason.Should().NotBeNull();
            outcome.IsAccepted.Should().BeFalse();
        }

        [Test]
        public void B2_HasAnyCriterion_RulesOnlyConfig_IsActive()
        {
            var s = Base(); // no legacy criteria
            SceneFilterEvaluator.HasAnyCriterion(s).Should().BeFalse();
            var rulesOnly = new List<SceneFilterRule>
            {
                new SceneFilterRule { Name = "r", AllowedSceneTypes = new List<string> { "solo" } }
            };
            SceneFilterEvaluator.HasAnyCriterion(s, rulesOnly).Should().BeTrue();
        }

        [Test]
        public void C4_NullDenyLists_EvaluateWithoutThrowing()
        {
            var rule = new SceneFilterRule { Name = "nulls", AllowedSceneTypes = new List<string> { "solo" }, DeniedSceneTypes = null, DeniedPerformers = null, AllowedPerformers = null };
            Given(Base(), rule);
            _evaluator.Evaluate(Subject("Solo"), null).IsAccepted.Should().BeTrue();
        }

        [Test]
        public void B1_TableNameMapping_ForSceneFilterRule_IsNonNull()
        {
            // Map() is not idempotent; only initialize if not already mapped.
            if (NzbDrone.Core.Datastore.TableMapping.Mapper.TableNameMapping(typeof(SceneFilterSettings)) == null)
            {
                NzbDrone.Core.Datastore.TableMapping.Map();
            }

            NzbDrone.Core.Datastore.TableMapping.Mapper.TableNameMapping(typeof(SceneFilterRule)).Should().NotBeNull();
        }
    }

    public class SceneFilterMapperFixTests
    {
        private static Gender MapGender(string value)
        {
            var method = typeof(NzbDrone.Core.MetadataSource.SkyHook.SkyHookProxy)
                .GetMethod("MapGender", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            return (Gender)method.Invoke(null, new object[] { value });
        }

        [Test]
        public void MapGender_Blank_MapsToUnknown_NotFemale()
        {
            MapGender("").Should().Be(Gender.Unknown);
            MapGender(null).Should().Be(Gender.Unknown);
            MapGender("   ").Should().Be(Gender.Unknown);
        }

        [Test]
        public void MapGender_Unrecognized_MapsToUnknown()
        {
            MapGender("GARBAGE").Should().Be(Gender.Unknown);
        }

        [Test]
        public void MapGender_Known_MapsPreserved()
        {
            MapGender("MALE").Should().Be(Gender.Male);
            MapGender("FEMALE").Should().Be(Gender.Female);
        }
    }

    public class SceneFilterSettingsHashTests
    {
        [Test]
        public void FieldToHashCoverageTable_EveryFieldChangesHash()
        {
            SceneFilterSettings Full() => new SceneFilterSettings
            {
                Enabled = true, PurgeEnabled = true, PurgeAutoRun = true, PurgeAfterMonths = 3,
                AllowedSceneTypes = new List<string> { "solo" }, DeniedSceneTypes = new List<string> { "anal" },
                AllowedPerformers = new List<string> { "a" }, KillList = new List<string> { "k" },
                RequiredBreastType = "Natural", MinimumCupRank = 5,
                ExcludedGenders = new List<string> { "Male" }, ExcludedEthnicities = new List<string> { "Asian" },
                CompositionMinFemale = 1, CompositionMaxFemale = 2, CompositionMinMale = 0, CompositionMaxMale = 1,
                UnlinkedCreditsPolicy = "RejectTemporary", UnsetAttributePolicy = "RejectTemporary",
                SceneTypeUnknownPolicy = "RejectTemporary",
                FavoritePerformers = new List<string> { "f" }, PurgeExemptGenres = new List<string> { "christmas" }
            };
            SceneFilterRule Rule() => new SceneFilterRule
            {
                Id = 1, Name = "r", Enabled = true,
                AllowedSceneTypes = new List<string> { "solo" }, AllowedPerformers = new List<string> { "p" },
                AllowedGenders = new List<string> { "Female" }, ExcludedGenders = new List<string> { "Male" },
                ExcludedEthnicities = new List<string> { "Asian" }, EthnicityOverrides = new List<string> { "x" },
                RequiredBreastType = "Natural", MinimumCupRank = 5,
                CompositionMinFemale = 1, CompositionMaxFemale = 2, CompositionMinMale = 0, CompositionMaxMale = 1,
                DeniedSceneTypes = new List<string> { "anal" }, DeniedPerformers = new List<string> { "d" },
                UnlinkedCreditsPolicy = "RejectTemporary", UnsetAttributePolicy = "RejectTemporary",
                SceneTypeUnknownPolicy = "RejectTemporary"
            };
            var baseHash = SceneFilterSettingsHash.Compute(Full(), new List<SceneFilterRule> { Rule() });

            // Settings mutants: flip one field each.
            var settingMutants = new System.Collections.Generic.List<System.Action<SceneFilterSettings>>
            {
                s => s.Enabled = false,
                s => s.AllowedSceneTypes = new List<string> { "other" },
                s => s.DeniedSceneTypes = new List<string> { "other" },
                s => s.AllowedPerformers = new List<string> { "other" },
                s => s.KillList = new List<string> { "other" },
                s => s.RequiredBreastType = "Fake",
                s => s.MinimumCupRank = 6,
                s => s.ExcludedGenders = new List<string> { "Female" },
                s => s.ExcludedEthnicities = new List<string> { "Black" },
                s => s.CompositionMinFemale = 2,
                s => s.CompositionMaxFemale = 3,
                s => s.CompositionMinMale = 1,
                s => s.CompositionMaxMale = 2,
                s => s.UnlinkedCreditsPolicy = "Accept",
                s => s.UnsetAttributePolicy = "Accept",
                s => s.SceneTypeUnknownPolicy = "Accept",
                s => s.PurgeEnabled = false,
                s => s.PurgeAutoRun = false,
                s => s.PurgeAfterMonths = 6,
                s => s.FavoritePerformers = new List<string> { "other" },
                s => s.PurgeExemptGenres = new List<string> { "other" },
            };
            foreach (var mutate in settingMutants)
            {
                var mutant = Full(); mutate(mutant);
                SceneFilterSettingsHash.Compute(mutant, new List<SceneFilterRule> { Rule() }).Should().NotBe(baseHash);
            }

            // Rule mutants: flip one field each.
            var ruleMutants = new System.Collections.Generic.List<System.Action<SceneFilterRule>>
            {
                r => r.Enabled = false,
                r => r.Name = "other",
                r => r.AllowedSceneTypes = new List<string> { "other" },
                r => r.AllowedPerformers = new List<string> { "other" },
                r => r.AllowedGenders = new List<string> { "Male" },
                r => r.ExcludedGenders = new List<string> { "Female" },
                r => r.ExcludedEthnicities = new List<string> { "Black" },
                r => r.EthnicityOverrides = new List<string> { "y" },
                r => r.RequiredBreastType = "Fake",
                r => r.MinimumCupRank = 6,
                r => r.CompositionMinFemale = 2,
                r => r.CompositionMaxFemale = 3,
                r => r.CompositionMinMale = 1,
                r => r.CompositionMaxMale = 2,
                r => r.DeniedSceneTypes = new List<string> { "other" },
                r => r.DeniedPerformers = new List<string> { "other" },
                r => r.UnlinkedCreditsPolicy = "Accept",
                r => r.UnsetAttributePolicy = "Accept",
                r => r.SceneTypeUnknownPolicy = "Accept",
            };
            foreach (var mutate in ruleMutants)
            {
                var rule = Rule(); mutate(rule);
                SceneFilterSettingsHash.Compute(Full(), new List<SceneFilterRule> { rule }).Should().NotBe(baseHash);
            }
        }
    }
}
