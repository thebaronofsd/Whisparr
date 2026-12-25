using NzbDrone.Core.Messaging.Commands;

namespace NzbDrone.Core.SceneFilters.Commands
{
    // Daily scheduled trigger for the scene-filter scrubber. The scrubber sweeps
    // the library and deletes any scene the active filter would reject. Scheduled
    // by TaskManager at a 24h interval; also runnable manually via the API.
    public class SceneFilterScrubCommand : Command
    {
        // NOTE: no DeleteFiles property — the scrubber is DB-only by design
        // (file deletion requires a file-level delete path that does not exist
        // yet). A settable-but-ignored flag is a lying API surface.
        public override bool IsLongRunning => true;
        public override string CompletionMessage => "Scene filter scrub completed";
    }
}
