using FluentMigrator;
using NzbDrone.Core.Datastore.Migration.Framework;

namespace NzbDrone.Core.Datastore.Migration
{
    // Migration 249: SceneFilterSettings singleton table.
    //
    // Schema matches the entity (flattened composition, string-stored
    // enums/lists). List<string> columns are stored as JSON TEXT (the fork's
    // generic EmbeddedDocumentConverter<List<string>> handles serialization).
    // Composition is four nullable INTEGER columns (no converter needed).
    // Policies and RequiredBreastType are TEXT (enum names, parsed case-insensitively).
    //
    // Seeds a single disabled row (Id=1) so the filter is inert on first run.
    [Migration(249)]
    public class add_scene_filter_settings : NzbDroneMigrationBase
    {
        protected override void MainDbUpgrade()
        {
            Create.TableForModel("SceneFilterSettings")
                  .WithColumn("Enabled").AsBoolean().NotNullable().WithDefaultValue(false)

                  // Scene-type gate (genres; JSON string lists).
                  .WithColumn("AllowedSceneTypes").AsString().NotNullable().WithDefaultValue("[]")
                  .WithColumn("DeniedSceneTypes").AsString().NotNullable().WithDefaultValue("[]")

                  // Performer lists (foreign ids and/or names).
                  .WithColumn("AllowedPerformers").AsString().NotNullable().WithDefaultValue("[]")
                  .WithColumn("DeniedPerformers").AsString().NotNullable().WithDefaultValue("[]")

                  // Attribute criteria.
                  .WithColumn("RequiredBreastType").AsString().Nullable()
                  .WithColumn("MinimumCupRank").AsInt32().Nullable()

                  // Composition (flattened to scalars).
                  .WithColumn("CompositionMinFemale").AsInt32().Nullable()
                  .WithColumn("CompositionMaxFemale").AsInt32().Nullable()
                  .WithColumn("CompositionMinMale").AsInt32().Nullable()
                  .WithColumn("CompositionMaxMale").AsInt32().Nullable()

                  // Exclusions (enum-name string lists).
                  .WithColumn("ExcludedGenders").AsString().NotNullable().WithDefaultValue("[]")
                  .WithColumn("ExcludedEthnicities").AsString().NotNullable().WithDefaultValue("[]")

                  // Unknown-data policies (enum names).
                  .WithColumn("UnlinkedCreditsPolicy").AsString().NotNullable()
                      .WithDefaultValue("RejectTemporary")
                  .WithColumn("UnsetAttributePolicy").AsString().NotNullable()
                      .WithDefaultValue("RejectTemporary")
                  .WithColumn("SceneTypeUnknownPolicy").AsString().NotNullable()
                      .WithDefaultValue("RejectTemporary");

            // Seed the singleton row (disabled by default).
            Execute.Sql(@"
                INSERT INTO ""SceneFilterSettings"" (""Id"", ""Enabled"", ""AllowedSceneTypes"",
                    ""DeniedSceneTypes"", ""AllowedPerformers"", ""DeniedPerformers"",
                    ""ExcludedGenders"", ""ExcludedEthnicities"",
                    ""UnlinkedCreditsPolicy"", ""UnsetAttributePolicy"", ""SceneTypeUnknownPolicy"")
                VALUES (1, 0, '[]', '[]', '[]', '[]', '[]', '[]',
                    'RejectTemporary', 'RejectTemporary', 'RejectTemporary');
            ");

            // NOTE: no downgrade path — the fork's NzbDroneMigrationBase.Down()
            // throws NotImplementedException by design (verified 2026-12-24).
            // Migrations in this codebase are forward-only; do not add one here.
        }
    }
}
