using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.SceneFilters;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.SceneFilters
{
    // F1 rule-CRUD entity round-trip against the migration-252 scratch DB.
    // Closes strix's carried pre-commit condition: proves the SceneFilterRule
    // entity maps through BasicRepository/Dapper — every stored field survives a
    // write -> read -> update -> delete cycle — on a database built by the REAL
    // migration chain (DbTest applies all migrations, including 252, so the
    // SceneFilterRules table is created by migration, not by the mapper alone).
    [TestFixture]
    [Category("DbTest")]
    public class SceneFilterRuleRepositoryFixture : DbTest<SceneFilterRuleRepository, SceneFilterRule>
    {
        // A rule with every stored field populated to a distinct, recognizable
        // value, so a dropped/garbled column is caught rather than passing by
        // coincidence (e.g. two empty lists comparing equal).
        private static SceneFilterRule BuildRule() => new SceneFilterRule
        {
            Name = "round-trip-rule",
            Enabled = false,
            AllowedSceneTypes = new List<string> { "solo", "anal" },
            AllowedPerformers = new List<string> { "performer-a", "performer-b" },
            AllowedGenders = new List<string> { "Female" },
            ExcludedGenders = new List<string> { "Male" },
            ExcludedEthnicities = new List<string> { "Asian" },
            EthnicityOverrides = new List<string> { "override-a" },
            RequiredBreastType = "Natural",
            MinimumCupRank = 5,
            CompositionMinFemale = 1,
            CompositionMaxFemale = 2,
            CompositionMinMale = 0,
            CompositionMaxMale = 3,
            DeniedSceneTypes = new List<string> { "denied-scene" },
            DeniedPerformers = new List<string> { "denied-performer" },
            UnlinkedCreditsPolicy = "Accept",
            UnsetAttributePolicy = "RejectTemporary",
            SceneTypeUnknownPolicy = "Accept"
        };

        private static void AssertAllFieldsSurvive(SceneFilterRule actual, SceneFilterRule expected)
        {
            actual.Name.Should().Be(expected.Name);
            actual.Enabled.Should().Be(expected.Enabled);
            actual.AllowedSceneTypes.Should().BeEquivalentTo(expected.AllowedSceneTypes);
            actual.AllowedPerformers.Should().BeEquivalentTo(expected.AllowedPerformers);
            actual.AllowedGenders.Should().BeEquivalentTo(expected.AllowedGenders);
            actual.ExcludedGenders.Should().BeEquivalentTo(expected.ExcludedGenders);
            actual.ExcludedEthnicities.Should().BeEquivalentTo(expected.ExcludedEthnicities);
            actual.EthnicityOverrides.Should().BeEquivalentTo(expected.EthnicityOverrides);
            actual.RequiredBreastType.Should().Be(expected.RequiredBreastType);
            actual.MinimumCupRank.Should().Be(expected.MinimumCupRank);
            actual.CompositionMinFemale.Should().Be(expected.CompositionMinFemale);
            actual.CompositionMaxFemale.Should().Be(expected.CompositionMaxFemale);
            actual.CompositionMinMale.Should().Be(expected.CompositionMinMale);
            actual.CompositionMaxMale.Should().Be(expected.CompositionMaxMale);
            actual.DeniedSceneTypes.Should().BeEquivalentTo(expected.DeniedSceneTypes);
            actual.DeniedPerformers.Should().BeEquivalentTo(expected.DeniedPerformers);
            actual.UnlinkedCreditsPolicy.Should().Be(expected.UnlinkedCreditsPolicy);
            actual.UnsetAttributePolicy.Should().Be(expected.UnsetAttributePolicy);
            actual.SceneTypeUnknownPolicy.Should().Be(expected.SceneTypeUnknownPolicy);
        }

        [Test]
        public void should_insert_and_read_back_every_field()
        {
            var rule = BuildRule();

            Subject.Insert(rule);

            rule.Id.Should().NotBe(0, "insert must assign an id");
            var all = Subject.All().ToList();
            all.Should().ContainSingle();
            AssertAllFieldsSurvive(all.Single(), rule);
        }

        [Test]
        public void should_find_by_id_with_full_field_round_trip()
        {
            var rule = BuildRule();
            Subject.Insert(rule);

            var found = Subject.Find(rule.Id);

            found.Should().NotBeNull();
            AssertAllFieldsSurvive(found, rule);
        }

        [Test]
        public void should_update_and_persist_changed_fields()
        {
            var rule = BuildRule();
            Subject.Insert(rule);

            rule.Name = "updated-rule";
            rule.Enabled = true;
            rule.MinimumCupRank = 9;
            rule.AllowedSceneTypes = new List<string> { "gonzo" };
            rule.EthnicityOverrides = new List<string> { "override-x", "override-y" };
            Subject.Update(rule);

            var found = Subject.Find(rule.Id);
            found.Name.Should().Be("updated-rule");
            found.Enabled.Should().BeTrue();
            found.MinimumCupRank.Should().Be(9);
            found.AllowedSceneTypes.Should().BeEquivalentTo(new[] { "gonzo" });
            found.EthnicityOverrides.Should().BeEquivalentTo(new[] { "override-x", "override-y" });
        }

        [Test]
        public void should_delete_by_id()
        {
            var rule = BuildRule();
            Subject.Insert(rule);
            Subject.All().Should().HaveCount(1);

            Subject.Delete(rule.Id);

            Subject.All().Should().BeEmpty();
            Subject.Find(rule.Id).Should().BeNull();
        }

        [Test]
        public void service_save_insert_then_update_round_trips()
        {
            // Exercise the service layer the UI actually calls: Save() inserts on
            // Id==0 and updates on Id!=0, and GetAll()/Get()/Delete() read back.
            var service = new SceneFilterRuleService(Subject);

            var created = service.Save(BuildRule());
            created.Id.Should().NotBe(0);

            var fetched = service.Get(created.Id);
            AssertAllFieldsSurvive(fetched, created);

            created.Name = "service-updated";
            service.Save(created);
            service.Get(created.Id).Name.Should().Be("service-updated");

            service.GetAll().Should().ContainSingle();
            service.Delete(created.Id);
            service.GetAll().Should().BeEmpty();
        }

        [Test]
        public void effective_rules_returns_enabled_stored_rule_not_synthesized_default()
        {
            // With an ENABLED stored rule present, GetEffective must return that
            // stored rule — not synthesize the legacy Default (stored-rules path).
            var service = new SceneFilterRuleService(Subject);
            var rule = BuildRule();
            rule.Enabled = true;
            service.Save(rule);

            var settings = new SceneFilterSettings { Enabled = true };
            var effective = service.GetEffective(settings);

            effective.Should().ContainSingle();
            effective.Single().Name.Should().Be("round-trip-rule");
        }

        [Test]
        public void effective_rules_filters_disabled_stored_rule_without_resurrecting_default()
        {
            // B5 / disable-all: a stored rule that is DISABLED must be filtered
            // out of GetEffective, and the legacy Default must NOT be resurrected
            // to fill the gap (stored-but-all-disabled => empty, not [Default]).
            var service = new SceneFilterRuleService(Subject);
            service.Save(BuildRule()); // BuildRule() is Enabled = false

            var settings = new SceneFilterSettings { Enabled = true };
            var effective = service.GetEffective(settings);

            effective.Should().BeEmpty();
        }
    }
}
