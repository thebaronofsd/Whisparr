using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.Datastore.Migration;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.Datastore.Migration
{
    // Migration 253 (F5) gate: quota columns exist with safe defaults and a
    // pre-existing Id=1 settings row survives the ALTER intact.
    [TestFixture]
    [Category("DbMigrationTest")]
    [Category("DbTest")]
    public class add_scene_filter_quotasFixture : MigrationTest<add_scene_filter_quotas>
    {
        private class QuotaRow
        {
            public bool QuotaEnabled { get; set; }
            public int? QuotaMaxTitles { get; set; }
            public double? QuotaMaxSizeGb { get; set; }
            public string QuotaExemptGenres { get; set; }
            public string QuotaExemptPerformers { get; set; }
            public string QuotaExemptTitles { get; set; }
            public string Enabled { get; set; }
        }

        [Test]
        public void should_add_quota_columns_with_safe_defaults_and_preserve_existing_row()
        {
            var db = WithMigrationTestDb(c =>
            {
                // Pre-253 state: Id=1 row with a distinctive legacy value.
                c.Execute.Sql(@"UPDATE ""SceneFilterSettings"" SET ""AllowedSceneTypes"" = '[ ""solo"" ]' WHERE ""Id"" = 1");
            });

            var row = db.Query<QuotaRow>(@"SELECT ""QuotaEnabled"", ""QuotaMaxTitles"", ""QuotaMaxSizeGb"",
                ""QuotaExemptGenres"", ""QuotaExemptPerformers"", ""QuotaExemptTitles"",
                ""AllowedSceneTypes"" AS ""Enabled"" FROM ""SceneFilterSettings"" WHERE ""Id"" = 1").Single();
            row.QuotaEnabled.Should().BeFalse();
            row.QuotaMaxTitles.Should().BeNull();
            row.QuotaMaxSizeGb.Should().BeNull();
            NzbDrone.Common.Serializer.Json.Deserialize<List<string>>(row.QuotaExemptGenres).Should().BeEmpty();
            NzbDrone.Common.Serializer.Json.Deserialize<List<string>>(row.QuotaExemptPerformers).Should().BeEmpty();
            NzbDrone.Common.Serializer.Json.Deserialize<List<string>>(row.QuotaExemptTitles).Should().BeEmpty();
            row.Enabled.Should().Be("[ \"solo\" ]"); // existing row survived the ALTER
        }
    }
}
