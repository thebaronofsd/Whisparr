using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.Datastore.Migration;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.Datastore.Migration
{
    // Migration 251 outcome-equality gate (F1a): the backfill must fold the two
    // legacy performer lists into the canonical KillList with override-wins
    // semantics. A name in both columns is encoded ONCE with the PURGE flag;
    // deny-only names carry no flag. Decoding the result must reproduce the
    // expected deny/purge subsets exactly.
    [TestFixture]
    [Category("DbMigrationTest")]
    [Category("DbTest")]
    public class add_scene_filter_kill_listFixture : MigrationTest<add_scene_filter_kill_list>
    {
        private class KillListRow
        {
            public string KillList { get; set; }
        }

        [Test]
        public void should_backfill_kill_list_with_override_wins()
        {
            // Seed the singleton row (created by migration 249) with legacy lists
            // BEFORE migration 251 runs. "shared-name" is in both columns -> must
            // end up purge-flagged (override wins), encoded exactly once.
            var db = WithMigrationTestDb(c =>
            {
                c.Execute.Sql(@"UPDATE ""SceneFilterSettings"" SET
                    ""DeniedPerformers"" = '[""deny-only"",""shared-name""]',
                    ""OverridePerformers"" = '[""shared-name"",""purge-only""]'
                    WHERE ""Id"" = 1");
            });

            var row = db.Query<KillListRow>(@"SELECT ""KillList"" FROM ""SceneFilterSettings"" WHERE ""Id"" = 1").Single();
            var killList = NzbDrone.Common.Serializer.Json.Deserialize<List<string>>(row.KillList);

            // Outcome equality: decode via the entity's projection logic.
            var settings = new NzbDrone.Core.SceneFilters.SceneFilterSettings { KillList = killList };

            // Deny subset = every blocked name (deny-only + purge-flagged).
            settings.DeniedPerformers.Should().BeEquivalentTo(
                new[] { "deny-only", "shared-name", "purge-only" },
                options => options.WithStrictOrdering());

            // Purge subset = only the purge-flagged names; override wins for the
            // name that appeared in both legacy columns.
            settings.OverridePerformers.Should().BeEquivalentTo(
                new[] { "shared-name", "purge-only" },
                options => options.WithStrictOrdering());

            // The shared name is encoded exactly once, with the PURGE flag.
            killList.Should().Contain("shared-name\u0000PURGE");
            killList.Should().NotContain("shared-name"); // no un-flagged duplicate
            killList.Should().Contain("deny-only"); // deny-only, no flag
            killList.Should().Contain("purge-only\u0000PURGE");
        }

        [Test]
        public void should_backfill_empty_when_no_legacy_entries()
        {
            // The Id=1 row seeded by migration 249 has empty legacy lists; the
            // backfill must yield an empty KillList (no spurious entries).
            var db = WithMigrationTestDb(null);

            var row = db.Query<KillListRow>(@"SELECT ""KillList"" FROM ""SceneFilterSettings"" WHERE ""Id"" = 1").Single();
            var killList = NzbDrone.Common.Serializer.Json.Deserialize<List<string>>(row.KillList);

            killList.Should().BeEmpty();
        }
    }
}
