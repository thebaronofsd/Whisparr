using System;
using System.Collections.Generic;
using System.Linq;
using NLog;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Movies.Performers;

namespace NzbDrone.Core.SceneFilters
{
    // Thin repository over the fork's BasicRepository. IBasicRepository already
    // provides Find(int) (SingleOrDefault by id), Insert, Update, and Upsert —
    // no custom GetById or manual upsert needed.
    public interface ISceneFilterSettingsRepository : IBasicRepository<SceneFilterSettings>
    {
    }

    public class SceneFilterSettingsRepository : BasicRepository<SceneFilterSettings>, ISceneFilterSettingsRepository
    {
        // Fork ctor contract (BasicRepository.cs:57): (IDatabase, IEventAggregator).
        // IMainDatabase implements IDatabase (matches PerformerRepository).
        public SceneFilterSettingsRepository(IMainDatabase database, IEventAggregator eventAggregator)
            : base(database, eventAggregator)
        {
        }
    }

    public interface ISceneFilterSettingsService
    {
        SceneFilterSettings GetSettings();
        void Save(SceneFilterSettings settings);

        // Curated seed genres merged with the distinct genres already present in
        // the library, sorted A–Z. Backs the scene-type picker dropdown so it has
        // plenty of choices up front (not just what you already own).
        List<string> GetAvailableGenres();
    }

    public class SceneFilterSettingsService : ISceneFilterSettingsService
    {
        private const int SingletonId = 1;

        private readonly ISceneFilterSettingsRepository _repository;
        private readonly IMovieMetadataRepository _movieMetadataRepository;
        private readonly Logger _logger;

        public SceneFilterSettingsService(
            ISceneFilterSettingsRepository repository,
            IMovieMetadataRepository movieMetadataRepository,
            Logger logger)
        {
            _repository = repository;
            _movieMetadataRepository = movieMetadataRepository;
            _logger = logger;
        }

        public List<string> GetAvailableGenres()
        {
            // Merge the curated seed taxonomy with the genres actually present in
            // the library, so the picker has plenty of choices up front *and* picks
            // up library-specific genres. Dedupe case-insensitively, sort A–Z.
            var library = _movieMetadataRepository.GetAllGenres();
            return SceneFilterSeedGenres.Genres
                .Concat(library)
                .Where(g => !string.IsNullOrWhiteSpace(g))
                .Select(g => g.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // Reads the singleton row fresh per decision run (no cache — G2). Find(int)
        // is SingleOrDefault by id (never throws on zero rows). If the row is
        // missing (migration 249 not yet applied, or DB wiped), seed a default
        // disabled row so the filter is inert rather than crashing.
        public SceneFilterSettings GetSettings()
        {
            var settings = _repository.Find(SingletonId);
            if (settings == null)
            {
                settings = new SceneFilterSettings { Id = SingletonId, Enabled = false };
                _repository.Insert(settings);
            }

            return settings;
        }

        // Upsert: IBasicRepository.Upsert handles insert-or-update atomically,
        // avoiding the skeleton's "Update on a missing row silently no-ops" bug.
        public void Save(SceneFilterSettings settings)
        {
            settings.Id = SingletonId;
            _repository.Upsert(settings);
        }

        // ---- string <-> enum mapping (persistence boundary) ------------------
        // The entity stores exclusion lists and policies as strings (see
        // SceneFilterSettings). These helpers parse them case-insensitively;
        // unknown values are dropped and logged rather than crashing a decision run.

        public static List<Gender> ParseGenders(List<string> values) =>
            ParseEnumList<Gender>(values, "Gender");

        public static List<Ethnicity> ParseEthnicities(List<string> values) =>
            ParseEnumList<Ethnicity>(values, "Ethnicity");

        public static BreastTypeRequirement ParseBreastTypeRequirement(string value) =>
            ParseEnum<BreastTypeRequirement>(value, BreastTypeRequirement.Any);

        public static UnlinkedCreditsPolicy ParseUnlinkedCredits(string value) =>
            ParseEnum(value, UnlinkedCreditsPolicy.RejectTemporary);

        public static UnsetAttributePolicy ParseUnsetAttribute(string value) =>
            ParseEnum(value, UnsetAttributePolicy.RejectTemporary);

        public static SceneTypeUnknownPolicy ParseSceneTypeUnknown(string value) =>
            ParseEnum(value, SceneTypeUnknownPolicy.RejectTemporary);

        private static List<T> ParseEnumList<T>(List<string> values, string label)
            where T : struct, Enum
        {
            var result = new List<T>();
            if (values == null)
            {
                return result;
            }

            foreach (var v in values)
            {
                if (string.IsNullOrWhiteSpace(v))
                {
                    continue;
                }

                if (Enum.TryParse<T>(v.Trim(), ignoreCase: true, out var parsed))
                {
                    result.Add(parsed);
                }
                else
                {
                    _loggerUnknown(label, v);
                }
            }

            return result.Distinct().ToList();
        }

        private static T ParseEnum<T>(string value, T fallback)
            where T : struct, Enum
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return fallback;
            }

            return Enum.TryParse<T>(value.Trim(), ignoreCase: true, out var parsed)
                ? parsed
                : fallback;
        }

        private static void _loggerUnknown(string label, string value) =>
            LogManager.GetLogger("SceneFilter")
                .Warn($"SceneFilterSettings: unknown {label} value '{value}' ignored");
    }
}
