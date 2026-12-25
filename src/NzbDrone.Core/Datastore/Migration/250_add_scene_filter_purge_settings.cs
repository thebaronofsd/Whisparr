using FluentMigrator;
using NzbDrone.Core.Datastore.Migration.Framework;

namespace NzbDrone.Core.Datastore.Migration
{
    // Migration 250: Library-purge columns on SceneFilterSettings.
    //
    // Migration 249 created the table but predates the favorites-based purge
    // feature; the entity grew six properties that had no columns, so any
    // INSERT/UPDATE (BasicRepository maps every property) would reference
    // nonexistent columns and fail. This adds them forward-only.
    //
    // List<string> columns are JSON TEXT (generic EmbeddedDocumentConverter<
    // List<string>> handles serialization), matching the 249 convention.
    // SQLite's ALTER TABLE ... ADD COLUMN ... DEFAULT fills the existing
    // singleton row (Id=1) with these defaults, so no separate backfill is
    // needed: purge starts disabled, auto-run on, 3-month age, empty lists.
    [Migration(250)]
    public class add_scene_filter_purge_settings : NzbDroneMigrationBase
    {
        protected override void MainDbUpgrade()
        {
            Alter.Table("SceneFilterSettings")
                  .AddColumn("PurgeEnabled").AsBoolean().NotNullable().WithDefaultValue(false)
                  .AddColumn("PurgeAutoRun").AsBoolean().NotNullable().WithDefaultValue(true)
                  .AddColumn("PurgeAfterMonths").AsInt32().NotNullable().WithDefaultValue(3)
                  .AddColumn("FavoritePerformers").AsString().NotNullable().WithDefaultValue("[]")
                  .AddColumn("OverridePerformers").AsString().NotNullable().WithDefaultValue("[]")
                  .AddColumn("PurgeExemptGenres").AsString().NotNullable().WithDefaultValue("[]");

            // NOTE: no downgrade path — the fork's NzbDroneMigrationBase.Down()
            // throws NotImplementedException by design; migrations are forward-only.
        }
    }
}
