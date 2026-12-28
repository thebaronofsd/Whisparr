using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.Datastore.Migration;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.Datastore.Migration
{
    // Migration 254 (F4) gate: reverse-import settings columns with safe
    // defaults, new report table exists, pre-existing Id=1 row survives.
    [TestFixture]
    [Category("DbMigrationTest")]
    [Category("DbTest")]
    public class add_scene_filter_reverse_importFixture : MigrationTest<add_scene_filter_reverse_import>
    {
        private class Row
        {
            public bool ReverseImportEnabled { get; set; }
            public string LastScan { get; set; }
            public int TableCount { get; set; }
        }

        [Test]
        public void should_add_reverse_import_columns_and_table_with_safe_defaults()
        {
            var db = WithMigrationTestDb(c =>
            {
                c.Execute.Sql(@"UPDATE ""SceneFilterSettings"" SET ""AllowedSceneTypes"" = '[ ""solo"" ]' WHERE ""Id"" = 1");
            });

            var row = db.Query<Row>(@"SELECT ""ReverseImportEnabled"", ""ReverseImportLastScanUtc"" AS ""LastScan"" FROM ""SceneFilterSettings"" WHERE ""Id"" = 1").Single();
            row.ReverseImportEnabled.Should().BeFalse();
            row.LastScan.Should().BeNull();

            var tables = db.Query<Row>(@"SELECT COUNT(*) AS ""TableCount"" FROM sqlite_master WHERE type='table' AND name='SceneFilterReverseImportReport'");
            tables.Single().TableCount.Should().Be(1);
        }
    }
}
