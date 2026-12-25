using NzbDrone.Core.Messaging.Commands;

namespace NzbDrone.Core.SceneFilters.Commands
{
    // Daily scheduled trigger for the favorites-based library purge. Deletes
    // scenes whose file is older than PurgeAfterMonths and contains none of the
    // FavoritePerformers (unless the scene's genres are purge-exempt, e.g.
    // seasonal/holiday content). Scheduled by TaskManager at a 24h interval;
    // also runnable manually via the API (with an optional dry-run preview).
    public class SceneFilterPurgeCommand : Command
    {
        // Preview mode: compute what would be purged without touching disk/DB.
        public bool DryRun { get; set; }

        public override bool IsLongRunning => true;
        public override string CompletionMessage => "Scene filter purge completed";
    }
}
