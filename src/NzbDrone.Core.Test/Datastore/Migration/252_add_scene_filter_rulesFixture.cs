using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.Datastore.Migration;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.Datastore.Migration
{
    // Migration 252 DB-integration gate (B8): runs the ACTUAL migration 252
    // SQL + backfill against a test DB. Asserts outcome-equality: the
    // backfilled "Default" rule carries exactly the legacy singleton's
    // allow/exclusion/composition predicates, so evaluator verdicts on
    // migration data are preserved (scoped to metadata-present /
    // allow-carrying configs; deny-only transitions are declared deltas).
    [TestFixture]
    [Category("DbMigrationTest")]
    [Category("DbTest")]
    public class add_scene_filter_rulesFixture : MigrationTest<add_scene_filter_rules>
    {
        private class RuleRow
        {
            public string Name { get; set; }
            public bool Enabled { get; set; }
            public string AllowedSceneTypes { get; set; }
            public string AllowedPerformers { get; set; }
            public string ExcludedGenders { get; set; }
            public string ExcludedEthnicities { get; set; }
            public string RequiredBreastType { get; set; }
            public int? MinimumCupRank { get; set; }
            public int? CompositionMinFemale { get; set; }
            public int? CompositionMaxFemale { get; set; }
            public int? CompositionMinMale { get; set; }
            public int? CompositionMaxMale { get; set; }
        }

        [Test]
        public void should_backfill_default_rule_with_legacy_predicates()
        {
            var db = WithMigrationTestDb(c =>
            {
                c.Execute.Sql(@"UPDATE ""SceneFilterSettings"" SET
                    ""AllowedSceneTypes"" = '[ ""solo"" , ""anal"" ]',
                    ""AllowedPerformers"" = '[ ""alice"" ]',
                    ""ExcludedGenders"" = '[ ""Male"" ]',
                    ""ExcludedEthnicities"" = '[ ""Asian"" ]',
                    ""RequiredBreastType"" = 'Natural',
                    ""MinimumCupRank"" = 5,
                    ""CompositionMinFemale"" = 1,
                    ""CompositionMaxFemale"" = 2,
                    ""CompositionMinMale"" = 0,
                    ""CompositionMaxMale"" = 1
                    WHERE ""Id"" = 1");
            });

            var rows = db.Query<RuleRow>(@"SELECT ""Name"", ""Enabled"", ""AllowedSceneTypes"", ""AllowedPerformers"", ""ExcludedGenders"", ""ExcludedEthnicities"", ""RequiredBreastType"", ""MinimumCupRank"", ""CompositionMinFemale"", ""CompositionMaxFemale"", ""CompositionMinMale"", ""CompositionMaxMale"" FROM ""SceneFilterRules""").ToList();
            rows.Should().ContainSingle();
            var row = rows.Single();
            row.Name.Should().Be("Default");
            row.Enabled.Should().BeTrue();
            NzbDrone.Common.Serializer.Json.Deserialize<List<string>>(row.AllowedSceneTypes)
                .Should().BeEquivalentTo(new[] { "solo", "anal" });
            NzbDrone.Common.Serializer.Json.Deserialize<List<string>>(row.AllowedPerformers)
                .Should().BeEquivalentTo(new[] { "alice" });
            NzbDrone.Common.Serializer.Json.Deserialize<List<string>>(row.ExcludedGenders)
                .Should().BeEquivalentTo(new[] { "Male" });
            NzbDrone.Common.Serializer.Json.Deserialize<List<string>>(row.ExcludedEthnicities)
                .Should().BeEquivalentTo(new[] { "Asian" });
            row.RequiredBreastType.Should().Be("Natural");
            row.MinimumCupRank.Should().Be(5);
            row.CompositionMinFemale.Should().Be(1);
            row.CompositionMaxFemale.Should().Be(2);
            row.CompositionMinMale.Should().Be(0);
            row.CompositionMaxMale.Should().Be(1);

            // Outcome-equality: backfilled rule equals SynthesizeFrom of the
            // seeded legacy settings on every decision-relevant field.
            var legacy = new NzbDrone.Core.SceneFilters.SceneFilterSettings
            {
                AllowedSceneTypes = new List<string> { "solo", "anal" },
                AllowedPerformers = new List<string> { "alice" },
                ExcludedGenders = new List<string> { "Male" },
                ExcludedEthnicities = new List<string> { "Asian" },
                RequiredBreastType = "Natural",
                MinimumCupRank = 5,
                CompositionMinFemale = 1,
                CompositionMaxFemale = 2,
                CompositionMinMale = 0,
                CompositionMaxMale = 1
            };
            var synthesized = NzbDrone.Core.SceneFilters.SceneFilterRule.SynthesizeFrom(legacy);
            synthesized.AllowedSceneTypes.Should().BeEquivalentTo(
                NzbDrone.Common.Serializer.Json.Deserialize<List<string>>(row.AllowedSceneTypes));
            synthesized.AllowedPerformers.Should().BeEquivalentTo(
                NzbDrone.Common.Serializer.Json.Deserialize<List<string>>(row.AllowedPerformers));
            synthesized.ExcludedGenders.Should().BeEquivalentTo(
                NzbDrone.Common.Serializer.Json.Deserialize<List<string>>(row.ExcludedGenders));
            synthesized.ExcludedEthnicities.Should().BeEquivalentTo(
                NzbDrone.Common.Serializer.Json.Deserialize<List<string>>(row.ExcludedEthnicities));
            synthesized.RequiredBreastType.Should().Be(row.RequiredBreastType);
            synthesized.MinimumCupRank.Should().Be(row.MinimumCupRank);
            synthesized.CompositionMinFemale.Should().Be(row.CompositionMinFemale);
            synthesized.CompositionMaxFemale.Should().Be(row.CompositionMaxFemale);
            synthesized.CompositionMinMale.Should().Be(row.CompositionMinMale);
            synthesized.CompositionMaxMale.Should().Be(row.CompositionMaxMale);
        }

        [Test]
        public void should_not_backfill_when_legacy_config_is_empty()
        {
            var db = WithMigrationTestDb(null);
            db.Query<RuleRow>(@"SELECT ""Name"" FROM ""SceneFilterRules""").Should().BeEmpty();
        }
    }
}
