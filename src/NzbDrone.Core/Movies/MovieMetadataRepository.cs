using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Dapper;
using NLog;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Messaging.Events;

namespace NzbDrone.Core.Movies
{
    public interface IMovieMetadataRepository : IBasicRepository<MovieMetadata>
    {
        MovieMetadata FindByTmdbId(int tmdbId);
        MovieMetadata FindByTpdbId(string tpdbId);
        MovieMetadata FindByForeignId(string foreignId);
        MovieMetadata FindByImdbId(string imdbId);
        List<MovieMetadata> FindById(List<string> tmdbIds);
        bool UpsertMany(List<MovieMetadata> data);

        // Distinct genre names across all movie metadata, sorted alphabetically.
        // The metadata source exposes no popularity metric, so ordering is A–Z.
        List<string> GetAllGenres();
    }

    public class MovieMetadataRepository : BasicRepository<MovieMetadata>, IMovieMetadataRepository
    {
        private readonly Logger _logger;

        public MovieMetadataRepository(IMainDatabase database, IEventAggregator eventAggregator, Logger logger)
            : base(database, eventAggregator)
        {
            _logger = logger;
        }

        public MovieMetadata FindByTmdbId(int tmdbId)
        {
            return Query(x => x.TmdbId == tmdbId).FirstOrDefault();
        }

        public MovieMetadata FindByTpdbId(string tpdbId)
        {
            return Query(x => x.TpdbId == tpdbId).FirstOrDefault();
        }

        public MovieMetadata FindByForeignId(string foreignId)
        {
            return Query(x => x.ForeignId == foreignId).FirstOrDefault();
        }

        public MovieMetadata FindByImdbId(string imdbId)
        {
            return Query(x => x.ImdbId == imdbId).FirstOrDefault();
        }

        public List<MovieMetadata> FindById(List<string> tmdbIds)
        {
            return Query(x => Enumerable.Contains(tmdbIds, x.ForeignId));
        }

        public bool UpsertMany(List<MovieMetadata> data)
        {
            var existingMetadata = FindById(data.Select(x => x.ForeignId).ToList());
            var updateMetadataList = new List<MovieMetadata>();
            var addMetadataList = new List<MovieMetadata>();
            var upToDateMetadataCount = 0;

            foreach (var meta in data)
            {
                var existing = existingMetadata.SingleOrDefault(x => x.ForeignId == meta.ForeignId);
                if (existing != null)
                {
                    meta.UseDbFieldsFrom(existing);
                    if (!meta.Equals(existing))
                    {
                        updateMetadataList.Add(meta);
                    }
                    else
                    {
                        upToDateMetadataCount++;
                    }
                }
                else
                {
                    addMetadataList.Add(meta);
                }
            }

            UpdateMany(updateMetadataList);
            InsertMany(addMetadataList);

            _logger.Debug($"{upToDateMetadataCount} movie metadata up to date; Updating {updateMetadataList.Count}, Adding {addMetadataList.Count} movie metadata entries.");

            return updateMetadataList.Count > 0 || addMetadataList.Count > 0;
        }

        public List<string> GetAllGenres()
        {
            // Genres is persisted as a JSON-encoded List<string> column (e.g. ["Foo","Bar"]).
            // Pull just that column, parse each row, then flatten -> distinct -> sort.
            // A malformed legacy row is skipped rather than failing the whole list.
            var results = new List<string>();

            using (var conn = _database.OpenConnection())
            {
                var jsonColumns = conn
                    .Query<string>($"SELECT \"Genres\" FROM \"{_table}\" WHERE \"Genres\" IS NOT NULL")
                    .ToList();

                foreach (var json in jsonColumns)
                {
                    if (string.IsNullOrWhiteSpace(json))
                    {
                        continue;
                    }

                    try
                    {
                        var genres = JsonSerializer.Deserialize<List<string>>(json);
                        if (genres != null)
                        {
                            results.AddRange(genres);
                        }
                    }
                    catch (JsonException)
                    {
                        // Skip unparseable rows.
                    }
                }
            }

            return results
                .Where(g => !string.IsNullOrWhiteSpace(g))
                .Select(g => g.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }
}
