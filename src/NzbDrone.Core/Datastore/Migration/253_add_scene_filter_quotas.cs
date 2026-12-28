#pragma warning disable IDE0005
using FluentMigrator;
using NzbDrone.Core.Datastore.Migration.Framework;

namespace NzbDrone.Core.Datastore.Migration
{
    // Migration 253: F5 library quotas (SceneFilterSettings singleton).
    // Adds the quota columns with safe defaults: disabled by default, nullable
    // caps (null = no cap), exempt lists default to empty JSON. No backfill —
    // existing rows (Id=1) gain the defaults and keep every other value.
    // List columns are AsString with "[]" defaults, matching migration 252's
    // EmbeddedDocumentConverter<List<string>> convention.
    [Migration(253)]
    public class add_scene_filter_quotas : NzbDroneMigrationBase
    {
        protected override void MainDbUpgrade()
        {
            Alter.Table("SceneFilterSettings")
                  .AddColumn("QuotaEnabled").AsBoolean().NotNullable().WithDefaultValue(false)
                  .AddColumn("QuotaMaxTitles").AsInt32().Nullable()
                  .AddColumn("QuotaMaxSizeGb").AsDouble().Nullable()
                  .AddColumn("QuotaExemptGenres").AsString().NotNullable().WithDefaultValue("[]")
                  .AddColumn("QuotaExemptPerformers").AsString().NotNullable().WithDefaultValue("[]")
                  .AddColumn("QuotaExemptTitles").AsString().NotNullable().WithDefaultValue("[]");
        }
    }
}
