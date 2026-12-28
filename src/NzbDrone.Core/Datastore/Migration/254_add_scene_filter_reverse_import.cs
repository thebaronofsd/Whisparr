#pragma warning disable IDE0005
using System;
using FluentMigrator;
using NzbDrone.Core.Datastore.Migration.Framework;

namespace NzbDrone.Core.Datastore.Migration
{
    // Migration 254: F4 Plex -> Whisparr reverse import. Additive only, no backfill:
    // - SceneFilterSettings: ReverseImportEnabled (default false, off-by-default)
    //   and ReverseImportLastScanUtc (nullable).
    // - SceneFilterReverseImportReport: persistent cannot-import report + per-item
    //   state (ignored flag, delete-consent record, classification, resolved path
    //   + filesystem identity captured at scan time).
    [Migration(254)]
    public class add_scene_filter_reverse_import : NzbDroneMigrationBase
    {
        protected override void MainDbUpgrade()
        {
            Alter.Table("SceneFilterSettings")
                  .AddColumn("ReverseImportEnabled").AsBoolean().NotNullable().WithDefaultValue(false)
                  .AddColumn("ReverseImportLastScanUtc").AsDateTime().Nullable();

            Create.Table("SceneFilterReverseImportReport")
                  .WithColumn("Id").AsInt32().Identity().PrimaryKey()
                  .WithColumn("RatingKey").AsString(255).NotNullable()
                  .WithColumn("Title").AsString(1000).Nullable()
                  .WithColumn("Year").AsInt32().Nullable()
                  .WithColumn("ResolvedPath").AsString(2000).Nullable()
                  .WithColumn("Classification").AsString(100).NotNullable().WithDefaultValue("Unmapped")
                  .WithColumn("Reason").AsString(2000).Nullable()
                  .WithColumn("FileSize").AsInt64().Nullable()
                  .WithColumn("LastWriteTimeUtc").AsDateTime().Nullable()
                  .WithColumn("Ignored").AsBoolean().NotNullable().WithDefaultValue(false)
                  .WithColumn("HardDeleteConsent").AsBoolean().NotNullable().WithDefaultValue(false)
                  .WithColumn("LastScanUtc").AsDateTime().NotNullable()
                  .WithColumn("UpdatedUtc").AsDateTime().NotNullable();
        }
    }
}
