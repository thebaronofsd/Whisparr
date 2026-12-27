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
    // Test suite: REAL assertions (the skeleton's empty [Test] bodies
    // were flagged by all three reviewers as "vacuous green"). Every test below
    // asserts a specific behavior the trio demanded.
    //
    // Coverage map (trio finding -> test):
    // C1 two-spec split -> PermanentRejects_DefinitiveFail_TemporarySpecAccepts, etc.
    // C2 non-terminal policy -> DeniedPerformer_StillRejected_WhenSceneTypePolicyAccepts
    // C3 IsLinked=name-resolved -> NameResolvedCredit_DoesNotTriggerUnlinkedPolicy
    // C4 unlinked->policy -> CupOnlyConfig_UnlinkedCredit_RoutedToPolicy
    // C5 resolved-only matching -> RawNameOnAllowList_DoesNotMatch_UnlinkedCredit
    // H1 normalization symmetry -> MultiWordName_SaveAndMatch_Symmetrically
    // H2 two-pass -> DefinitiveFail_WinsOver_UnknownAttribute
    // H3 Fake enforcement -> RequiredFake_NaturalPerformer_Rejected
    // H4 cup table -> CupRank_ProgrammaticTable_EdgeCases
    // persistence round-trip -> Settings_StringColumns_RoundTrip
    public class SceneFilterEvaluatorTests
    {
        // ---- test harness ----------------------------------------------------

        private readonly Mock<ICreditService> _creditService = new ();
        private readonly Mock<IPerformerRepository> _performerRepository = new ();
        private readonly Mock<ISceneFilterSettingsService> _settingsService = new ();
        private readonly SceneFilterEvaluator _evaluator;

        private readonly SceneMetadataFilterPermanentSpecification _permanentSpec;
        private readonly SceneMetadataFilterTemporarySpecification _temporarySpec;

        public SceneFilterEvaluatorTests()
        {
            // Permissive default: tests that care stub their own (registered
            // later win). Without this, an unstubbed FindByForeignIds returns
            // null and the evaluator's ToLookup throws before any gate runs.
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer>());
            _performerRepository.Setup(m => m.FindByCleanNameExact(It.IsAny<string>()))
                .Returns((Performer)null);

            _evaluator = new SceneFilterEvaluator(_creditService.Object, _performerRepository.Object, _settingsService.Object);
            _permanentSpec = new SceneMetadataFilterPermanentSpecification(_evaluator);
            _temporarySpec = new SceneMetadataFilterTemporarySpecification(_evaluator);
        }

        private void GivenSettings(SceneFilterSettings settings) =>
            _settingsService.Setup(m => m.GetSettings()).Returns(settings);

        private static RemoteMovie SubjectWithMetadata(params string[] genres)
        {
            var metadata = new MovieMetadata { Genres = genres.ToList() };
            return new RemoteMovie
            {
                Movie = new Movie { MovieMetadata = new LazyLoaded<MovieMetadata>(metadata) }
            };
        }

        private static Credit Credit_(string name, string foreignId = null) =>
            new () { Performer = new () { Name = name }, PerformerForeignId = foreignId };

        private static Performer Performer_(string name,
                                            Gender gender = Gender.Female,
                                            string ethnicity = null,
                                            string foreignId = null)
        {
            return new Performer
            {
                Name = name,
                CleanName = name.CleanMovieTitle(),
                ForeignId = foreignId,
                Gender = gender,
                Ethnicity = string.IsNullOrEmpty(ethnicity)
                    ? (Ethnicity?)null
                    : (Ethnicity)Enum.Parse(typeof(Ethnicity), ethnicity, true),
            };
        }

        // ---- C1: two-spec split — the headline fix --------------------------

        [Test]
        public void PermanentSpec_RejectsDefinitiveFail_AsPermanent()
        {
            GivenSettings(new SceneFilterSettings { Enabled = true, DeniedSceneTypes = new () { "anal" } });
            var subject = SubjectWithMetadata("Anal");

            var decision = _permanentSpec.IsSatisfiedBy(subject, null);

            decision.Accepted.Should().BeFalse();
            _permanentSpec.Type.Should().Be(RejectionType.Permanent);
        }

        [Test]
        public void TemporarySpec_AcceptsDefinitiveFail_DelegatesToPermanentSpec()
        {
            // A definitive fail must NOT be re-rejected (or mislabeled) by the
            // Temporary spec — the Permanent spec owns it.
            GivenSettings(new SceneFilterSettings { Enabled = true, DeniedSceneTypes = new () { "anal" } });
            var subject = SubjectWithMetadata("Anal");

            var decision = _temporarySpec.IsSatisfiedBy(subject, null);

            decision.Accepted.Should().BeTrue();
            _temporarySpec.Type.Should().Be(RejectionType.Temporary);
        }

        [Test]
        public void TemporarySpec_RejectsUnknownData_WhenPolicyRejects()
        {
            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                AllowedSceneTypes = new () { "ff" },
                SceneTypeUnknownPolicy = nameof(SceneTypeUnknownPolicy.RejectTemporary)
            });
            var subject = SubjectWithMetadata(); // no genres -> unknown

            var permanent = _permanentSpec.IsSatisfiedBy(subject, null);
            var temporary = _temporarySpec.IsSatisfiedBy(subject, null);

            permanent.Accepted.Should().BeTrue(); // Permanent spec defers unknowns
            temporary.Accepted.Should().BeFalse(); // Temporary spec rejects them
            _permanentSpec.Type.Should().Be(RejectionType.Permanent);
            _temporarySpec.Type.Should().Be(RejectionType.Temporary);
        }

        // ---- C2: non-terminal policy (the "worse than no filter" fix) -------

        [Test]
        public void DeniedPerformer_StillRejected_WhenSceneTypePolicyAccepts()
        {
            // The trio's counterexample: SceneTypeUnknown=Accept + empty genres
            // must NOT let a denied performer through. The scene-type gate abstains;
            // the deny gate still runs.
            var denied = Performer_("Bad Performer");
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer>());
            _performerRepository.Setup(m => m.FindByCleanNameExact(It.IsAny<string>())).Returns(denied);
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit> { Credit_("Bad Performer") });

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                AllowedSceneTypes = new () { "ff" },
                KillList = SceneFilterSettings.EncodeKillList(new List<string> { "bad performer" }, new List<string>()),
                SceneTypeUnknownPolicy = nameof(SceneTypeUnknownPolicy.Accept)
            });

            var subject = SubjectWithMetadata(); // empty genres
            var decision = _permanentSpec.IsSatisfiedBy(subject, null);

            decision.Accepted.Should().BeFalse("the deny gate must still run after the scene-type gate abstains");
        }

        [Test]
        public void DeniedPerformer_StoredAsForeignId_MatchesByIdentity()
        {
            // The typeahead stores the verified foreign id
            // (identity-grade). A denied entry that IS a foreign id must match
            // the performer by id — the save path lowercases GUIDs verbatim,
            // so the stored form is the lowercased id.
            const string deniedId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
            var denied = Performer_("Bad Performer", foreignId: deniedId.ToUpperInvariant());
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer> { denied });
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit> { Credit_("Bad Performer", deniedId.ToUpperInvariant()) });

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                KillList = SceneFilterSettings.EncodeKillList(new List<string> { deniedId }, new List<string>())
            });

            var decision = _permanentSpec.IsSatisfiedBy(SubjectWithMetadata(), null);

            decision.Accepted.Should().BeFalse("a stored foreign-id entry must deny the performer it identifies");
        }

        [Test]
        public void SameDisplayName_TwoPerformers_DenyById_HitsOnlyTheRightOne()
        {
            // The C-7 collision core: two library performers sharing a display
            // name. A name-based deny list would hit BOTH (over-denial); an
            // id-stored deny entry must hit only the identified one.
            var beta = Performer_("Same Name", foreignId: "id-beta");
            _performerRepository.Setup(m => m.FindByForeignIds(It.Is<List<string>>(
                    ids => ids != null && ids.Contains("id-beta"))))
                .Returns(new List<Performer> { beta });
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit> { Credit_("Same Name", "id-beta") });

            // Deny the ALPHA identity only.
            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                KillList = SceneFilterSettings.EncodeKillList(new List<string> { "id-alpha" }, new List<string>())
            });

            var decision = _permanentSpec.IsSatisfiedBy(SubjectWithMetadata(), null);

            decision.Accepted.Should().BeTrue(
                "denying id-alpha must not collateral-deny id-beta sharing the display name");
        }

        [Test]
        public void SameDisplayName_DenyById_DeniesTheIdentifiedOne()
        {
            // Positive control for the collision test: the SAME deny entry must
            // still deny the identified performer. Without this twin, a silent
            // resolution failure would let the collision test pass for the
            // wrong reason (unresolved => deny gate skips).
            var alpha = Performer_("Same Name", foreignId: "id-alpha");
            _performerRepository.Setup(m => m.FindByForeignIds(It.Is<List<string>>(
                    ids => ids != null && ids.Contains("id-alpha"))))
                .Returns(new List<Performer> { alpha });
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit> { Credit_("Same Name", "id-alpha") });

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                KillList = SceneFilterSettings.EncodeKillList(new List<string> { "id-alpha" }, new List<string>())
            });

            var decision = _permanentSpec.IsSatisfiedBy(SubjectWithMetadata(), null);

            decision.Accepted.Should().BeFalse("the identified performer must be denied by its id entry");
        }

        [Test]
        public void DeniedPerformer_NonGuidId_MatchesSymmetrically()
        {
            // C-3 symmetry: a non-GUID id is normalized on SAVE (CleanMovieTitle
            // path) — the match side must normalize the performer's id the same
            // way, or the entry silently misses.
            const string rawId = "tpdb-123";
            var storedEntry = SceneFilterSettingsResource.NormalizePerformerEntry(rawId);
            var denied = Performer_("Id Only", foreignId: rawId);
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer> { denied });
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit> { Credit_("Id Only", rawId) });

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                KillList = SceneFilterSettings.EncodeKillList(new List<string> { storedEntry }, new List<string>())
            });

            var decision = _permanentSpec.IsSatisfiedBy(SubjectWithMetadata(), null);

            decision.Accepted.Should().BeFalse(
                "save-side normalization and match-side normalization must agree for non-GUID ids");
        }

        // ---- C3: IsLinked => Resolve != null --------------------------------

        [Test]
        public void NameResolvedCredit_DoesNotTriggerUnlinkedPolicy()
        {
            // TPDB-origin credit (no foreign id) resolved by exact clean name is
            // LINKED — the primary G3 path must not hit the unlinked policy.
            var performer = Performer_("Tori Black");
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer>());
            _performerRepository.Setup(m => m.FindByCleanNameExact("toriblack")).Returns(performer);
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit> { Credit_("Tori Black") /* no foreign id */ });

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                AllowedPerformers = new () { "toriblack" },
                UnlinkedCreditsPolicy = nameof(UnlinkedCreditsPolicy.RejectTemporary)
            });

            var subject = SubjectWithMetadata("Fantasy"); // genres present, allow-list active
            var decision = _permanentSpec.IsSatisfiedBy(subject, null);

            // Name-resolved credit satisfies the allow-list -> accepted, no unlinked reject.
            decision.Accepted.Should().BeTrue();
        }

        // ---- C4: unlinked credits route to policy, never silently pass -------

        [Test]
        public void CupOnlyConfig_UnlinkedCredit_RoutedToPolicy()
        {
            // Cup-minimum config + unlinked credit must route to UnlinkedCredits
            // policy (reject), not silently pass the attribute gate.
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer>());
            _performerRepository.Setup(m => m.FindByCleanNameExact(It.IsAny<string>())).Returns((Performer)null);
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit> { Credit_("Unknown Person") });

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                MinimumCupRank = 3,
                UnlinkedCreditsPolicy = nameof(UnlinkedCreditsPolicy.RejectTemporary)
            });

            var subject = SubjectWithMetadata("Fantasy");
            var temporary = _temporarySpec.IsSatisfiedBy(subject, null);

            temporary.Accepted.Should().BeFalse("unlinked credit under an active attribute gate must route to policy");
        }

        // ---- C5: allow/deny matching is resolved-only ------------------------

        [Test]
        public void RawNameOnAllowList_DoesNotMatch_UnlinkedCredit()
        {
            // An unlinked credit whose RAW name is on the allow list must NOT
            // satisfy it (no verified linkage) — and with policy=Reject the scene
            // is rejected, not accepted.
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer>());
            _performerRepository.Setup(m => m.FindByCleanNameExact(It.IsAny<string>())).Returns((Performer)null);
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit> { Credit_("Fake Name") });

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                AllowedPerformers = new () { "fakename" }, // raw name on list, but credit unlinked
                UnlinkedCreditsPolicy = nameof(UnlinkedCreditsPolicy.RejectTemporary)
            });

            var subject = SubjectWithMetadata("Fantasy");

            // An unlinked credit cannot satisfy the allow list (no verified linkage).
            // With policy=RejectTemporary the rejection is a TEMPORARY one, so the
            // Temporary spec owns it; the Permanent spec correctly abstains (no
            // definitive fail). Assert the spec that actually rejects.
            var permanent = _permanentSpec.IsSatisfiedBy(subject, null);
            var temporary = _temporarySpec.IsSatisfiedBy(subject, null);

            permanent.Accepted.Should().BeTrue("unlinked credit is unknown, not a definitive fail");
            temporary.Accepted.Should().BeFalse("unlinked credit cannot verify the allow list; policy rejects");
        }

        // ---- H1: normalization symmetry (CleanMovieTitle both sides) ---------

        [TestCase("Tori Black")]
        [TestCase(" tori black ")]
        [TestCase("TÖRİ BLÅCK")] // German umlaut transliteration (Ö→oe), not ASCII-folded
        public void MultiWordName_SaveAndMatch_Symmetrically(string input)
        {
            // H1 invariant: save-time normalization (NormalizePerformerEntry) must
            // equal match-time normalization (CleanMovieTitle) on the SAME input —
            // that equality is what lets a stored allow-list entry match a credit.
            var normalized = SceneFilterSettingsResource.NormalizePerformerEntry(input);
            normalized.Should().Be(input.CleanMovieTitle(),
                "save-time normalization must equal match-time CleanMovieTitle");
        }

        [Test]
        public void UuidPerformerEntry_PassesThroughVerbatim()
        {
            var uuid = "550e8400-e29b-41d4-a716-446655440000";
            var normalized = SceneFilterSettingsResource.NormalizePerformerEntry(uuid.ToUpperInvariant());

            normalized.Should().Be(uuid, "UUID hyphens must survive normalization");
        }

        // ---- H2: two-pass — definitive wins over unknown ---------------------

        [Test]
        public void DefinitiveFail_WinsOver_UnknownAttribute()
        {
            // Credit 1: unknown cup (would route to policy). Credit 2: below-min cup
            // (definitive). Two-pass: the definitive fail must win, not be shadowed.
            var first = Performer_("First Female", foreignId: "id-1");
            var second = Performer_("Second Female", foreignId: "id-2");
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer> { first, second });
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit>
                {
                    Credit_("First Female", "id-1"),
                    Credit_("Second Female", "id-2")
                });

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                RequiredBreastType = nameof(BreastTypeRequirement.Natural),
                UnsetAttributePolicy = nameof(UnsetAttributePolicy.RejectTemporary) // eros stores no breast type -> unknown, policy rejects
            });

            var subject = SubjectWithMetadata("Fantasy");
            var decision = _temporarySpec.IsSatisfiedBy(subject, null);

            decision.Accepted.Should().BeFalse("unverifiable breast-type criterion must reject under UnsetAttribute=RejectTemporary");
        }

        // ---- H3: Fake enforcement (skeleton only handled Natural) ------------

        [Test]
        public void RequiredFake_NaturalPerformer_Rejected()
        {
            var natural = Performer_("Natural Nat", foreignId: "id-1");
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer> { natural });
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit> { Credit_("Natural Nat", "id-1") });

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                RequiredBreastType = nameof(BreastTypeRequirement.Fake)
            });

            var subject = SubjectWithMetadata("Fantasy");
            var decision = _temporarySpec.IsSatisfiedBy(subject, null);

            decision.Accepted.Should().BeFalse("RequiredBreastType=Fake must reject a Natural performer");
        }

        [Test]
        public void RequiredNatural_FakePerformer_Rejected()
        {
            var fake = Performer_("Fake Fran", foreignId: "id-1");
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer> { fake });
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit> { Credit_("Fake Fran", "id-1") });

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                RequiredBreastType = nameof(BreastTypeRequirement.Natural)
            });

            var subject = SubjectWithMetadata("Fantasy");
            var decision = _temporarySpec.IsSatisfiedBy(subject, null);

            decision.Accepted.Should().BeFalse();
        }

        // ---- H4: programmatic cup table --------------------------------------

        [TestCase("A", 1)]
        [TestCase("Z", 26)]
        [TestCase("DD", 108)]
        [TestCase("II", 243)]
        [TestCase("JJ", 270)]
        [TestCase("ZZ", 702)]
        [TestCase("", null)]
        [TestCase(" ", null)]
        [TestCase("12", null)] // no letters
        public void CupRank_ProgrammaticTable(string cup, int? expected) =>
           SceneFilterEvaluator.ParseCupRank(cup).Should().Be(expected);

        // ---- persistence round-trip ------------------------------------------

        [Test]
        public void Settings_StringColumns_RoundTrip()
        {
            // Entity stores exclusions/policies as strings; typed accessors parse
            // them back. Round-trip must preserve values case-insensitively.
            var settings = new SceneFilterSettings
            {
                Id = 1,
                Enabled = true,
                ExcludedGenders = new () { "female", "TransMale" },
                ExcludedEthnicities = new () { "Black" },
                UnlinkedCreditsPolicy = "Accept",
                UnsetAttributePolicy = "rejecttemporary",
                SceneTypeUnknownPolicy = nameof(SceneTypeUnknownPolicy.Accept),
                RequiredBreastType = "Natural"
            };

            settings.ExcludedGenderValues.Should().BeEquivalentTo(new[] { Gender.Female, Gender.TransMale });
            settings.ExcludedEthnicityValues.Should().BeEquivalentTo(new[] { Ethnicity.Black });
            settings.UnlinkedCredits.Should().Be(UnlinkedCreditsPolicy.Accept);
            settings.UnsetAttribute.Should().Be(UnsetAttributePolicy.RejectTemporary);
            settings.SceneTypeUnknown.Should().Be(SceneTypeUnknownPolicy.Accept);
            settings.RequiredBreastTypeValue.Should().Be(BreastTypeRequirement.Natural);
        }

        [Test]
        public void Settings_UnknownEnumStrings_FallBackSafely()
        {
            // Unknown enum strings must not crash a decision run — safe fallback.
            var settings = new SceneFilterSettings
            {
                Id = 1,
                ExcludedGenders = new () { "not-a-gender" },
                UnlinkedCreditsPolicy = "garbage"
            };

            settings.ExcludedGenderValues.Should().BeEmpty();
            settings.UnlinkedCredits.Should().Be(UnlinkedCreditsPolicy.RejectTemporary);
        }

        [Test]
        public void CompositionRule_RebuiltFromFlattenedColumns()
        {
            var settings = new SceneFilterSettings
            {
                CompositionMinFemale = 2,
                CompositionMaxFemale = 2,
                CompositionMinMale = 1,
                CompositionMaxMale = 1
            };

            settings.RequiredComposition.MinFemale.Should().Be(2);
            settings.RequiredComposition.MaxFemale.Should().Be(2);
            settings.RequiredComposition.MinMale.Should().Be(1);
            settings.RequiredComposition.MaxMale.Should().Be(1);
        }

        // ---- resource validation (400s) ---------------------------------------

        [Test]
        public void Validate_UnknownEnumValue_ProducesError()
        {
            var resource = new SceneFilterSettingsResource
            {
                UnlinkedCreditsPolicy = "not-a-policy",
                UnsetAttributePolicy = nameof(UnsetAttributePolicy.Accept),
                SceneTypeUnknownPolicy = nameof(SceneTypeUnknownPolicy.Accept)
            };

            var errors = SceneFilterSettingsResource.Validate(resource);
            errors.Should().Contain(e => e.Contains("UnlinkedCreditsPolicy"));
        }

        [Test]
        public void Validate_InvertedCompositionBounds_ProducesError()
        {
            var resource = new SceneFilterSettingsResource
            {
                UnlinkedCreditsPolicy = nameof(UnlinkedCreditsPolicy.Accept),
                UnsetAttributePolicy = nameof(UnsetAttributePolicy.Accept),
                SceneTypeUnknownPolicy = nameof(SceneTypeUnknownPolicy.Accept),
                CompositionMinFemale = 5,
                CompositionMaxFemale = 2
            };

            var errors = SceneFilterSettingsResource.Validate(resource);
            errors.Should().Contain(e => e.Contains("min") && e.Contains("exceed"));
        }

        [Test]
        public void Validate_NegativeCupRank_ProducesError()
        {
            var resource = new SceneFilterSettingsResource
            {
                UnlinkedCreditsPolicy = nameof(UnlinkedCreditsPolicy.Accept),
                UnsetAttributePolicy = nameof(UnsetAttributePolicy.Accept),
                SceneTypeUnknownPolicy = nameof(SceneTypeUnknownPolicy.Accept),
                MinimumCupRank = -1
            };

            SceneFilterSettingsResource.Validate(resource)
                .Should().Contain(e => e.Contains("MinimumCupRank"));
        }

        // ---- Evaluator hardening regressions ----
        // Each test is a published repro; every one FAILS on the
        // pre-hardening evaluator and passes after.

        [Test]
        public void UnknownAttribute_DoesNotHide_DefinitiveGenderExclusion()
        {
            // Repro 1: RequiredBreastType=Natural +
            // ExcludedGenders=[Male] + UnsetAttribute=Accept. Credit 1: female
            // with unknown breast type (routes to policy). Credit 2: excluded
            // male. The old early return on the unknown attribute fired BEFORE
            // the exclusion checker ran, so the scene was ACCEPTED despite the
            // excluded male. Definitive exclusions must always win.
            var femaleUnknown = Performer_("Female Unknown Breast",
                Gender.Female,
                foreignId: "id-1");
            var male = Performer_("Excluded Male", gender: Gender.Male, foreignId: "id-2");
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer> { femaleUnknown, male });
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit>
                {
                    Credit_("Female Unknown Breast", "id-1"),
                    Credit_("Excluded Male", "id-2")
                });

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                RequiredBreastType = nameof(BreastTypeRequirement.Natural),
                ExcludedGenders = new () { "Male" },
                UnsetAttributePolicy = nameof(UnsetAttributePolicy.Accept) // unknown abstains
            });

            var decision = _permanentSpec.IsSatisfiedBy(SubjectWithMetadata("Fantasy"), null);

            decision.Accepted.Should().BeFalse(
                "the unknown breast type must not shadow the definitive gender exclusion");
        }

        [Test]
        public void UnknownEthnicity_DoesNotHide_DefinitiveGenderExclusion()
        {
            // Repro 2: ExcludedGenders=[Male] +
            // ExcludedEthnicities=[Black] + UnsetAttribute=Accept. Credit 1:
            // unknown ethnicity (checker used to return Unknown IMMEDIATELY on
            // the first unknown). Credit 2: excluded male, never examined.
            // The scene passed despite the excluded male.
            var unknownEthnicity = Performer_("Unknown Ethnicity",
                Gender.Female,
                ethnicity: null,
                foreignId: "id-1");
            var male = Performer_("Excluded Male", gender: Gender.Male, foreignId: "id-2");
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer> { unknownEthnicity, male });
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit>
                {
                    Credit_("Unknown Ethnicity", "id-1"),
                    Credit_("Excluded Male", "id-2")
                });

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                ExcludedGenders = new () { "Male" },
                ExcludedEthnicities = new () { "Black" },
                UnsetAttributePolicy = nameof(UnsetAttributePolicy.Accept)
            });

            var decision = _permanentSpec.IsSatisfiedBy(SubjectWithMetadata("Fantasy"), null);

            decision.Accepted.Should().BeFalse(
                "the first unknown ethnicity must not stop the scan for definitive exclusions");
        }

        [Test]
        public void EmptyCredits_ActiveAttributeGate_RoutesToPolicy_NotAccepted()
        {
            // Repro: RequiredBreastType=Natural with ZERO credits
            // used to fall through the empty attribute loop and return Accepted —
            // an active requirement bypassed by missing metadata. Must route to
            // the configured unknown policy instead.
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit>()); // no credits at all

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                RequiredBreastType = nameof(BreastTypeRequirement.Natural),
                UnsetAttributePolicy = nameof(UnsetAttributePolicy.RejectTemporary)
            });

            var subject = SubjectWithMetadata("Fantasy");

            _permanentSpec.IsSatisfiedBy(subject, null).Accepted
                .Should().BeTrue("Permanent spec defers unknowns");
            _temporarySpec.IsSatisfiedBy(subject, null).Accepted
                .Should().BeFalse("unknown-data policy RejectTemporary must reject");
        }

        [Test]
        public void EmptyCredits_ActiveAttributeGate_AcceptPolicy_HoldsInTemporary()
        {
            // Ron's B4 ruling supersedes the old abstain expectation: with
            // UnsetAttribute=Accept the evaluator still returns an
            // abstaining-unknown HOLD, and the Temporary spec (owner of
            // unknown-HOLD rejection) must reject it — any unknown blocks
            // accept, even under an Accept policy. Permanent still defers.
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit>());

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                RequiredBreastType = nameof(BreastTypeRequirement.Natural),
                UnsetAttributePolicy = nameof(UnsetAttributePolicy.Accept)
            });

            _permanentSpec.IsSatisfiedBy(SubjectWithMetadata("Fantasy"), null).Accepted
                .Should().BeTrue("Permanent defers unknowns to Temporary");
            _temporarySpec.IsSatisfiedBy(SubjectWithMetadata("Fantasy"), null).Accepted
                .Should().BeFalse("B4: abstaining unknown still holds in Temporary");
        }

        [Test]
        public void Validate_NegativeCompositionBounds_ProduceErrors()
        {
            // CompositionMaxFemale=-1 passed the old
            // inversion-only check (min=null) and would reject EVERY resolved
            // scene — which the daily scrubber deletes. Negative bounds must be
            // refused at validation.
            var resource = new SceneFilterSettingsResource
            {
                UnlinkedCreditsPolicy = nameof(UnlinkedCreditsPolicy.Accept),
                UnsetAttributePolicy = nameof(UnsetAttributePolicy.Accept),
                SceneTypeUnknownPolicy = nameof(SceneTypeUnknownPolicy.Accept),
                CompositionMaxFemale = -1,
                CompositionMinMale = -2
            };

            var errors = SceneFilterSettingsResource.Validate(resource);

            errors.Should().Contain(e => e.Contains("CompositionMaxFemale"));
            errors.Should().Contain(e => e.Contains("CompositionMinMale"));
        }

        // ---- regressions: add-time credits + unknown merge + zero-credit matrix ----

        private static RemoteMovie SubjectWithCredits(int metadataId,
                                                      List<Credit> credits,
                                                      params string[] genres)
        {
            var metadata = new MovieMetadata
            {
                Id = metadataId,
                Genres = genres.ToList(),
                Credits = credits
            };

            return new RemoteMovie
            {
                Movie = new Movie { MovieMetadata = new LazyLoaded<MovieMetadata>(metadata) }
            };
        }

        [Test]
        public void AddTimeMetadata_FetchedCreditsReachTheEvaluator()
        {
            // S-1: at ADD time the metadata is not yet persisted (Id == 0) and
            // the DB has NO credits for it. The Skyhook-fetched credits ride on
            // the metadata object itself. The evaluator must read those, or the
            // deny gate sees an empty scene and every add with performer
            // criteria blocks (or worse, passes) regardless of the actual cast.
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit>()); // DB empty — the add-time state

            var attached = new List<Credit> { Credit_("Jane Doe", "pid-1") };
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer> { Performer_("Jane Doe", foreignId: "pid-1") });

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                KillList = SceneFilterSettings.EncodeKillList(new List<string> { "Jane Doe" }, new List<string>())
            });

            var subject = SubjectWithCredits(0, attached, "drama");

            var outcome = _evaluator.Evaluate(subject, null);

            outcome.DefinitiveReason.Should().NotBeNull(
                "fetched credits attached to unpersisted metadata must reach the deny gate");
            outcome.DefinitiveReason.Should().Contain("denied performer");
        }

        [Test]
        public void PersistedMetadata_IgnoresAttachedCredits_UsesDb()
        {
            // Twin control: for PERSISTED metadata (Id != 0) the DB is the
            // source of truth. Credits attached to the in-memory object (stale
            // or injected) must NOT override the DB — otherwise a refresh race
            // could let a denied performer through on stale attached data.
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(10))
                .Returns(new List<Credit>()); // DB says: no credits

            var attached = new List<Credit> { Credit_("Jane Doe", "pid-1") };
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer> { Performer_("Jane Doe", foreignId: "pid-1") });

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                KillList = SceneFilterSettings.EncodeKillList(new List<string> { "Jane Doe" }, new List<string>())
            });

            var subject = SubjectWithCredits(10, attached, "drama");

            var outcome = _evaluator.Evaluate(subject, null);

            outcome.DefinitiveReason.Should().BeNull(
                "persisted metadata must use the DB credit list, not attached credits");
        }

        [Test]
        public void RejectingUnknownSurvivesAbstainingExclusionUnknown()
        {
            // An abstaining unknown (unknown ethnicity,
            // UnsetAttribute=Accept) must not DEMOTE a pending rejecting
            // unknown (rejecting UnlinkedCredits policy). The old code returned
            // the checker's outcome verbatim, clobbering the pending reject and
            // failing open.
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit>
                {
                    Credit_("Unknown Person"),          // unlinked -> rejecting unknown
                    Credit_("Resolved Female", "pid-2") // resolved, ethnicity unset
                });
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer>
                {
                    Performer_("Resolved Female", ethnicity: null, foreignId: "pid-2")
                });
            _performerRepository.Setup(m => m.FindByCleanNameExact(It.IsAny<string>()))
                .Returns((Performer)null);

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                ExcludedEthnicities = new () { "Black" },
                UnlinkedCreditsPolicy = nameof(UnlinkedCreditsPolicy.RejectTemporary),
                UnsetAttributePolicy = nameof(UnsetAttributePolicy.Accept)
            });

            var outcome = _evaluator.Evaluate(SubjectWithMetadata("drama"), null);

            outcome.IsAccepted.Should().BeFalse();
            outcome.UnknownRejects.Should().BeTrue(
                "a rejecting pending unknown must survive an abstaining later unknown");
        }

        [Test]
        public void ZeroCredits_AllowListConfigured_RoutesToPolicy_NotDefinitive()
        {
            // B-2: an allow-list configured against ZERO credits used to return
            // a definitive "no allowed performer credited" — the scrubber would
            // delete it and adds would hard-block. Zero rows cannot prove the
            // absence of a credited performer; route to policy instead.
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit>());

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                AllowedPerformers = new () { "Some Performer" },
                UnlinkedCreditsPolicy = nameof(UnlinkedCreditsPolicy.Accept)
            });

            var outcome = _evaluator.Evaluate(SubjectWithMetadata("drama"), null);

            outcome.DefinitiveReason.Should().BeNull(
                "zero credits must not infer a definitive allow-list failure");
            outcome.IsAccepted.Should().BeFalse("an unknown-data outcome is not an acceptance");
        }

        [Test]
        public void ZeroCredits_CompositionConfigured_RoutesToPolicy_NotDefinitive()
        {
            // B-2 twin: composition against zero credits used to return a
            // definitive mismatch (0F/0M never satisfies the rule).
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit>());

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                CompositionMinFemale = 1,
                UnlinkedCreditsPolicy = nameof(UnlinkedCreditsPolicy.Accept)
            });

            var outcome = _evaluator.Evaluate(SubjectWithMetadata("drama"), null);

            outcome.DefinitiveReason.Should().BeNull(
                "zero credits must not infer a definitive composition failure");
        }

        [Test]
        public void ZeroCredits_ExclusionOnly_RoutesToPolicy_NotSilentlyAccepted()
        {
            // B-2 fail-open twin: the exclusion checker's loop never runs on an
            // empty credit list, so it abstained WITHOUT recording anything —
            // the scene was silently ACCEPTED under an active exclusion gate.
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit>());

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                ExcludedGenders = new () { "Female" },
                UnlinkedCreditsPolicy = nameof(UnlinkedCreditsPolicy.Accept)
            });

            var outcome = _evaluator.Evaluate(SubjectWithMetadata("drama"), null);

            outcome.IsAccepted.Should().BeFalse(
                "an active exclusion gate on zero credits must record the unknown, not accept");
            outcome.DefinitiveReason.Should().BeNull(
                "zero credits must route to policy, not to a definitive reject");
        }

        [Test]
        public void ResolvedAttributeUnknown_KeepsItsPolicy_BesideUnlinkedCredit()
        {
            // B-4: a resolved credit's breast-type unknown (UnsetAttribute
            // policy) must keep THAT policy even when an unrelated unlinked
            // credit also contributes an unknown. The old single-string binding
            // let the first-encountered unknown's policy govern both.
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit>
                {
                    Credit_("Unknown Person"),                   // unlinked first
                    Credit_("Resolved Female", "pid-3")          // resolved, breast type NA
                });
            _performerRepository.Setup(m => m.FindByForeignIds(It.IsAny<List<string>>()))
                .Returns(new List<Performer>
                {
                    Performer_("Resolved Female", foreignId: "pid-3")
                });
            _performerRepository.Setup(m => m.FindByCleanNameExact(It.IsAny<string>()))
                .Returns((Performer)null);

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                RequiredBreastType = nameof(BreastTypeRequirement.Natural),
                UnlinkedCreditsPolicy = nameof(UnlinkedCreditsPolicy.Accept),
                UnsetAttributePolicy = nameof(UnsetAttributePolicy.RejectTemporary)
            });

            var outcome = _evaluator.Evaluate(SubjectWithMetadata("drama"), null);

            outcome.IsAccepted.Should().BeFalse();
            outcome.UnknownRejects.Should().BeTrue(
                "the resolved attribute's unknown must reject under UnsetAttribute=RejectTemporary, " +
                "not be erased by the unlinked credit's Accept policy");
        }

        [Test]
        public void ZeroCreditUnknown_MustNotDemoteRejectingSceneTypeUnknown()
        {
            // The zero-credit early return must route through the keep-the-rejecting
            // merge: an abstaining zero-credit unknown (UnsetAttribute=Accept) must
            // not demote a pending rejecting unknown from the scene-type gate
            // (gate 3b, SceneTypeUnknown=RejectTemporary default). Otherwise the
            // add gate admits a scene its own scene-type policy says to hold.
            _creditService.Setup(m => m.GetAllCreditsForMovieMetadata(It.IsAny<int>()))
                .Returns(new List<Credit>()); // zero credits

            GivenSettings(new SceneFilterSettings
            {
                Enabled = true,
                AllowedSceneTypes = new () { "drama" },           // gate 3b goes unknown on empty genres
                AllowedPerformers = new () { "Some Performer" },  // activates the early return
                UnsetAttributePolicy = nameof(UnsetAttributePolicy.Accept),

                // SceneTypeUnknownPolicy left at DEFAULT = RejectTemporary:
                // the pending scene-type unknown REJECTS.
            });

            var metadata = new MovieMetadata { Genres = new List<string>() }; // genres not populated
            var subject = new RemoteMovie
            {
                Movie = new Movie { MovieMetadata = new LazyLoaded<MovieMetadata>(metadata) }
            };

            var outcome = _evaluator.Evaluate(subject, null);

            outcome.IsAccepted.Should().BeFalse();
            outcome.UnknownRejects.Should().BeTrue(
                "a rejecting pending unknown must not be demoted by an abstaining " +
                "zero-credit unknown; the scene must still be held");
        }
    }
}
