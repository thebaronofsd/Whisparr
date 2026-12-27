using System;
using System.Collections.Generic;
using System.Linq;
using FluentMigrator;
using Newtonsoft.Json;
using NzbDrone.Core.Datastore.Migration.Framework;

namespace NzbDrone.Core.Datastore.Migration
{
    // Migration 251: canonical kill list (F1a — scene-filter fork).
    //
    // Fuses the two performer lists previously stored independently —
    // DeniedPerformers (deny-but-keep, migration 249) and OverridePerformers
    // ("kill list", purge regardless of protections, migration 250) — into a
    // single canonical KillList column carrying a per-entry purge flag.
    //
    // STORAGE ENCODING (chosen to honor the SceneFilterSettings persistence
    // constraint — NO new converter registrations, NO TableMapping edits; the
    // generic EmbeddedDocumentConverter<List<string>> already registered in
    // TableMapping.cs:220 handles this column as JSON TEXT, same as 249/250):
    //   entry "name"            -> deny-only
    //   entry "name\u0000PURGE"  -> deny + purge (kill)
    // The entity exposes DeniedPerformers / OverridePerformers as COMPUTED
    // projections over KillList, so every existing consumer (evaluator, purge,
    // scrubber hash, API resource) is unchanged.
    //
    // BACKFILL: union the two legacy columns for the singleton row (Id=1).
    // flag = was-in-OverridePerformers. A name in both columns is encoded once
    // with the PURGE flag (override wins) — preserves today's exact semantics
    // (override beats favorites/exempts). JSON is parsed/serialized with
    // Newtonsoft to match the EmbeddedDocumentConverter that wrote the columns.
    //
    // The legacy DeniedPerformers / OverridePerformers COLUMNS remain in place
    // (forward-only; NzbDroneMigrationBase.Down() throws by design). They go
    // vestigial once the entity stops mapping them (get-only computed
    // projections are excluded from BasicRepository's property mapping).
    [Migration(251)]
    public class add_scene_filter_kill_list : NzbDroneMigrationBase
    {
        private const string PurgeFlagSep = "\u0000";
        private const string PurgeFlagSuffix = "PURGE";

        protected override void MainDbUpgrade()
        {
            Alter.Table("SceneFilterSettings")
                  .AddColumn("KillList").AsString().NotNullable().WithDefaultValue("[]");

            // Backfill the singleton row from the two legacy columns. Uses
            // FluentMigrator's connection (Execute.WithConnection) per the
            // repo's migration data-access convention (cf. 236 uses Execute.Sql).
            Execute.WithConnection(BackfillKillList);
        }

        private void BackfillKillList(System.Data.IDbConnection connection, System.Data.IDbTransaction transaction)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT \"DeniedPerformers\", \"OverridePerformers\" FROM \"SceneFilterSettings\" WHERE \"Id\" = 1";

            var deniedJson = "[]";
            var overrideJson = "[]";
            using (var reader = cmd.ExecuteReader())
            {
                if (!reader.Read())
                {
                    return; // no singleton row yet — nothing to backfill
                }

                deniedJson = reader.IsDBNull(0) ? "[]" : reader.GetString(0);
                overrideJson = reader.IsDBNull(1) ? "[]" : reader.GetString(1);
            }

            var denied = ParseStringArray(deniedJson);
            var overrides = ParseStringArray(overrideJson);

            // Union preserving order: denied first (stable), then override-only.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var entries = new List<string>();

            foreach (var name in denied)
            {
                if (string.IsNullOrWhiteSpace(name) || !seen.Add(name))
                {
                    continue;
                }

                var isOverride = overrides.Contains(name, StringComparer.Ordinal);
                entries.Add(isOverride ? name + PurgeFlagSep + PurgeFlagSuffix : name);
            }

            foreach (var name in overrides)
            {
                if (string.IsNullOrWhiteSpace(name) || !seen.Add(name))
                {
                    continue;
                }

                entries.Add(name + PurgeFlagSep + PurgeFlagSuffix);
            }

            var killListJson = SerializeStringArray(entries);

            using var update = connection.CreateCommand();
            update.CommandText = "UPDATE \"SceneFilterSettings\" SET \"KillList\" = @killList WHERE \"Id\" = 1";
            var param = update.CreateParameter();
            param.ParameterName = "@killList";
            param.Value = killListJson;
            update.Parameters.Add(param);
            update.ExecuteNonQuery();
        }

        // Parse a JSON string array. Newtonsoft matches the EmbeddedDocumentConverter
        // that wrote these columns. Malformed/empty -> empty list (safe backfill).
        private static List<string> ParseStringArray(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return new List<string>();
            }

            try
            {
                var token = JsonConvert.DeserializeObject<List<string>>(json);
                return token ?? new List<string>();
            }
            catch (JsonException)
            {
                return new List<string>();
            }
        }

        // Serialize a List<string> to JSON. Newtonsoft escapes the \u0000 separator
        // correctly (control char -> \u0000), matching the converter's output shape.
        private static string SerializeStringArray(List<string> values) =>
            JsonConvert.SerializeObject(values);
    }
}
