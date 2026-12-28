using System.Collections.Generic;
using System.Linq;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Movies.Performers;

namespace NzbDrone.Core.Movies.Credits
{
    public interface ICreditRepository : IBasicRepository<Credit>
    {
        List<Credit> FindByMovieMetadataId(int movieId);
        List<Credit> FindAllByMovieMetadataIdRaw(int movieId);
        List<Credit> GetPerformerMovies(string performerForeignId);
        void DeleteForMovies(List<int> movieIds);
    }

    public class CreditRepository : BasicRepository<Credit>, ICreditRepository
    {
        public CreditRepository(IMainDatabase database, IEventAggregator eventAggregator)
            : base(database, eventAggregator)
        {
        }

        public List<Credit> FindByMovieMetadataId(int movieMetadataId)
        {
            var builder = new SqlBuilder(_database.DatabaseType)
               .Join<Credit, Performer>((m, p) => m.PerformerForeignId == p.ForeignId)
               .Where<Credit>(x => x.MovieMetadataId == movieMetadataId);

            return _database.QueryJoined<Credit, Performer>(
                builder,
                (credit, performer) =>
                {
                    var creditPerformer = new CreditPerformer();
                    creditPerformer.Name = performer.Name;
                    credit.Performer = creditPerformer;

                    return credit;
                }).ToList();
        }

        // LEFT JOIN variant: returns EVERY credit row for the metadata id,
        // including credits whose PerformerForeignId has no Performer row
        // (Performer stays null for those). Quota path only — the age path
        // keeps FindByMovieMetadataId's inner-join shape.
        public List<Credit> FindAllByMovieMetadataIdRaw(int movieMetadataId)
        {
            var builder = new SqlBuilder(_database.DatabaseType)
                .LeftJoin<Credit, Performer>((c, p) => c.PerformerForeignId == p.ForeignId)
                .Where<Credit>(x => x.MovieMetadataId == movieMetadataId);

            return _database.QueryJoined<Credit, Performer>(
                builder,
                (credit, performer) =>
                {
                    if (performer != null)
                    {
                        var creditPerformer = new CreditPerformer();
                        creditPerformer.Name = performer.Name;
                        creditPerformer.ForeignId = performer.ForeignId;
                        credit.Performer = creditPerformer;
                    }

                    return credit;
                }).ToList();
        }

        public List<Credit> GetPerformerMovies(string performerForeignId)
        {
            var builder = new SqlBuilder(_database.DatabaseType)
               .Join<Credit, Performer>((m, p) => m.PerformerForeignId == p.ForeignId)
               .Where<Credit>(x => x.PerformerForeignId == performerForeignId);

            return _database.QueryJoined<Credit, Performer>(
                builder,
                (credit, performer) =>
                {
                    var creditPerformer = new CreditPerformer();
                    creditPerformer.Name = performer.Name;
                    credit.Performer = creditPerformer;

                    return credit;
                }).ToList();
        }

        public void DeleteForMovies(List<int> movieIds)
        {
            Delete(x => movieIds.Contains(x.MovieMetadataId));
        }
    }
}
