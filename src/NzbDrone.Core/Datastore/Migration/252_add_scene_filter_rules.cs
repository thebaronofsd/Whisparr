#pragma warning disable IDE0005
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using FluentMigrator;
using Newtonsoft.Json;
using NzbDrone.Core.Datastore.Migration.Framework;

namespace NzbDrone.Core.Datastore.Migration
{
    // Migration 252: F1 named custom rules (SceneFilterRules TABLE).
    // Backfills the legacy singleton predicates into ONE rule named "Default".
    // Global veto fields (DeniedSceneTypes, KillList) stay on
    // SceneFilterSettings and are evaluated before every rule.
    // Legacy allow/exclusion/composition columns remain read-only on the
    // settings row; the evaluator synthesizes a "Default" rule from them
    // when the rules table is empty. Outcome-equality holds for
    // metadata-present, allow-carrying configs; deny-only transitions are
    // declared deltas (see packet §B/F1).
    [Migration(252)]
    public class add_scene_filter_rules : NzbDroneMigrationBase
    {
        protected override void MainDbUpgrade()
        {
            Create.TableForModel("SceneFilterRules")
                  .WithColumn("Name").AsString().NotNullable().WithDefaultValue("")
                  .WithColumn("Enabled").AsBoolean().NotNullable().WithDefaultValue(true)
                  .WithColumn("AllowedSceneTypes").AsString().NotNullable().WithDefaultValue("[]")
                  .WithColumn("AllowedPerformers").AsString().NotNullable().WithDefaultValue("[]")
                  .WithColumn("AllowedGenders").AsString().NotNullable().WithDefaultValue("[]")
                  .WithColumn("ExcludedGenders").AsString().NotNullable().WithDefaultValue("[]")
                  .WithColumn("ExcludedEthnicities").AsString().NotNullable().WithDefaultValue("[]")
                  .WithColumn("EthnicityOverrides").AsString().NotNullable().WithDefaultValue("[]")
                  .WithColumn("RequiredBreastType").AsString().Nullable()
                  .WithColumn("MinimumCupRank").AsInt32().Nullable()
                  .WithColumn("CompositionMinFemale").AsInt32().Nullable()
                  .WithColumn("CompositionMaxFemale").AsInt32().Nullable()
                  .WithColumn("CompositionMinMale").AsInt32().Nullable()
                  .WithColumn("CompositionMaxMale").AsInt32().Nullable()
                  .WithColumn("DeniedSceneTypes").AsString().NotNullable().WithDefaultValue("[]")
                  .WithColumn("DeniedPerformers").AsString().NotNullable().WithDefaultValue("[]")
                  .WithColumn("UnlinkedCreditsPolicy").AsString().Nullable()
                  .WithColumn("UnsetAttributePolicy").AsString().Nullable()
                  .WithColumn("SceneTypeUnknownPolicy").AsString().Nullable();

            Execute.WithConnection(BackfillDefaultRule);
        }

        private void BackfillDefaultRule(IDbConnection connection, IDbTransaction transaction)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT \"AllowedSceneTypes\", \"AllowedPerformers\", \"ExcludedGenders\", \"ExcludedEthnicities\", \"RequiredBreastType\", \"MinimumCupRank\", \"CompositionMinFemale\", \"CompositionMaxFemale\", \"CompositionMinMale\", \"CompositionMaxMale\" FROM \"SceneFilterSettings\" WHERE \"Id\" = 1";
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                return;
            }

            string GetString(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            int? GetInt(int i) => reader.IsDBNull(i) ? null : reader.GetInt32(i);

            // Only backfill when the singleton carries allow-carrying predicates;
            // an empty config synthesizes identically at read time.
            if (GetString(0) == "[]" && GetString(1) == "[]" && GetString(2) == "[]" && GetString(3) == "[]" &&
                GetString(4) == null && !GetInt(5).HasValue && !GetInt(6).HasValue && !GetInt(7).HasValue &&
                !GetInt(8).HasValue && !GetInt(9).HasValue)
            {
                return;
            }

            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO \"SceneFilterRules\" (\"Name\", \"Enabled\", \"AllowedSceneTypes\", \"AllowedPerformers\", \"ExcludedGenders\", \"ExcludedEthnicities\", \"RequiredBreastType\", \"MinimumCupRank\", \"CompositionMinFemale\", \"CompositionMaxFemale\", \"CompositionMinMale\", \"CompositionMaxMale\") VALUES (@n, 1, @a, @p, @g, @e, @b, @c, @f1, @f2, @m1, @m2)";
            void Add(string name, object value)
            {
                var par = insert.CreateParameter();
                par.ParameterName = name;
                par.Value = value ?? (object)DBNull.Value;
                insert.Parameters.Add(par);
            }

            Add("@n", "Default");
            Add("@a", GetString(0) ?? "[]");
            Add("@p", GetString(1) ?? "[]");
            Add("@g", GetString(2) ?? "[]");
            Add("@e", GetString(3) ?? "[]");
            Add("@b", GetString(4));
            Add("@c", GetInt(5));
            Add("@f1", GetInt(6));
            Add("@f2", GetInt(7));
            Add("@m1", GetInt(8));
            Add("@m2", GetInt(9));
            insert.ExecuteNonQuery();
        }
    }
}
