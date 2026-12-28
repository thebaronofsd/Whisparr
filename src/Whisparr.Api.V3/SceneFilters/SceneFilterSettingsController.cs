using System.Collections.Generic;
using Microsoft.AspNetCore.Mvc;
using NzbDrone.Core.SceneFilters;
using Whisparr.Http;

namespace Whisparr.Api.V3.SceneFilters
{
    // Singleton settings surface: GET/PUT /api/v3/sceneFilterSettings/1.
    //
    // Fork conventions (verified against the clone):
    // - [V3ApiController("route")] (Whisparr.Http) routes to api/v{version}/{route}.
    // - Controllers inherit plain Microsoft.AspNetCore.Mvc.Controller.
    // - Singleton exposed via the by-id convention (id must be 1); a non-1
    // id is a 400, matching how the fork treats fixed-id singletons.
    // - Validation runs BEFORE ToModel; any error -> 400 with the error list
    // (the UI surfaces these inline).
    //
    // NOTE: the fork's RestController<TResource> base provides a validation
    // pipeline (RestGetById/RestPutById). This controller uses explicit MVC
    // attributes for clarity; adapting to RestController is a mechanical
    // follow-up if upstream prefers (flagged in REVIEW-NOTES).
    [V3ApiController("sceneFilterSettings")]
    public class SceneFilterSettingsController : Controller
    {
        private const int SingletonId = 1;

        private readonly ISceneFilterSettingsService _service;
        private readonly ISceneFilterScrubber _scrubber;
        private readonly ISceneFilterPurgeService _purgeService;
        private readonly ISceneFilterPerformerSuggestionService _suggestionService;
        private readonly ISceneFilterLibraryRefreshService _libraryRefreshService;

        public SceneFilterSettingsController(ISceneFilterSettingsService service,
                                             ISceneFilterScrubber scrubber,
                                             ISceneFilterPurgeService purgeService,
                                             ISceneFilterPerformerSuggestionService suggestionService,
                                             ISceneFilterLibraryRefreshService libraryRefreshService)
        {
            _service = service;
            _scrubber = scrubber;
            _purgeService = purgeService;
            _suggestionService = suggestionService;
            _libraryRefreshService = libraryRefreshService;
        }

        [HttpGet("{id:int}")]
        public SceneFilterSettingsResource Get(int id)
        {
            if (id != SingletonId)
            {
                Response.StatusCode = 400;
                return null; // singleton only; id != 1 is a client error
            }

            var settings = _service.GetSettings();
            return SceneFilterSettingsResource.ToResource(settings);
        }

        [HttpPut("{id:int}")]
        public SceneFilterSettingsResource Put(int id, [FromBody] SceneFilterSettingsResource resource)
        {
            if (id != SingletonId)
            {
                Response.StatusCode = 400;
                return null;
            }

            var errors = SceneFilterSettingsResource.Validate(resource);
            if (errors.Count > 0)
            {
                Response.StatusCode = 400;
                return null; // TODO: return ValidationFailuresResource with `errors`
            }

            _service.Save(resource.ToModel());

            // Return the persisted state (post-normalization) so the UI can
            // show exactly what was stored.
            return SceneFilterSettingsResource.ToResource(_service.GetSettings());
        }

        // Distinct genre names already in the library, sorted A–Z. Backs the
        // scene-type picker dropdown. Literal "genres" segment (with the :int
        // constraint on {id}) so this never collides with the singleton route.
        [HttpGet("genres")]
        public SceneFilterGenresResource GetGenres()
        {
            return new SceneFilterGenresResource
            {
                Genres = _service.GetAvailableGenres()
            };
        }

        // Manual scrub trigger. SAFETY DEFAULT: dryRun is opt-OUT, never
        // opt-in — a bodyless POST, an empty body, or an absent flag all run a
        // non-destructive preview (same doctrine as the purge endpoint,
        // safety class). A real run requires dryRun:false EXPLICITLY
        // plus a previewId minted by a prior scan; the service re-validates the
        // reviewed set, the settings hash, and the mass-delete breaker.
        [HttpPost("scrub")]
        public ScrubReport Scrub([FromBody] ScrubRequest request = null)
        {
            var dryRun = request?.DryRun ?? true;
            return _scrubber.Scrub(dryRun, request?.PreviewId);
        }

        // Manual purge trigger. SAFETY DEFAULT: dryRun is opt-OUT, never opt-in —
        // a bodyless POST, an empty body, or an absent flag all run a non-
        // destructive preview (bodyless POST used to fall
        // through to the real delete). A real run requires dryRun:false EXPLICITLY
        // plus a previewId minted by a prior dry run; the service re-validates the
        // reviewed set and refuses if settings changed.
        [HttpPost("purge")]
        public PurgeReport Purge([FromBody] PurgeRequest request = null)
        {
            var dryRun = request?.DryRun ?? true;

            // Attended manual trigger only: quota eviction (when enabled)
            // rides this path via the preview-token + hash gate. The
            // unattended TaskManager path calls Purge() and never evicts
            // for quota (F5 manual-only).
            return _purgeService.PurgeAttended(dryRun, request?.PreviewId);
        }

        // Full-library rescan trigger (F3 v2). Deliberate administrative action:
        // forces configured Plex servers to rescan their movie sections at the
        // section-root level, so removed scenes drop out of the media server
        // library. NOT per-movie: no movie iteration, no per-title Emby "Deleted"
        // (purge already notifies via the automatic event chain). Emby/Jellyfin
        // rescan is blocked pending a new MediaBrowserProxy method (see service);
        // Emby servers are reported as skipped, never claimed rescanned.
        // Ron ruling 2026-12-27: explicit BUTTON, NOT automatic-on-purge.
        //
        // SAFETY DEFAULT: dryRun is opt-OUT, never opt-in — a bodyless POST, an
        // empty body, or an absent flag all run a non-sending preview. A real
        // rescan requires dryRun:false EXPLICITLY. Best-effort: a throwing server
        // is recorded as a failure and reported, never propagated. No server
        // configured => fail-open report, never a silent success claim.
        [HttpPost("refreshLibrary")]
        public LibraryRefreshReport RefreshLibrary([FromBody] LibraryRefreshRequest request = null)
        {
            var dryRun = request?.DryRun ?? true;
            return _libraryRefreshService.Refresh(dryRun);
        }

        // Library-backed performer suggestions for the favorites/exclusions
        // autocomplete. Only performers present in scenes that have local files;
        // filtered by term (empty => most frequent first).
        [HttpGet("performerSuggestions")]
        public List<PerformerSuggestion> PerformerSuggestions(string term = null, int limit = 25)
        {
            return _suggestionService.GetSuggestions(term, limit);
        }
    }

    public class ScrubRequest
    {
        // Nullable-bool pattern mirrors PurgeRequest: absent => null => dry run.
        // NOTE: no DeleteFiles field — the scrubber is DB-only by design (file
        // deletion requires a file-level delete path that does not exist yet,
        // and the folder-recycle route is unsafe). Exposing a flag the service
        // silently ignores would make the API shape lie to clients.
        public bool? DryRun { get; set; }
        public string PreviewId { get; set; }
    }

    public class PurgeRequest
    {
        // Nullable so an absent/empty body deserializes to null => dry run.
        // A real run requires an explicit false.
        public bool? DryRun { get; set; }

        // Required for a real run: the previewId returned by a prior dry run.
        // Binds the delete to the exact reviewed movie set + settings hash.
        public string PreviewId { get; set; }
    }

    public class LibraryRefreshRequest
    {
        // Nullable so an absent/empty body deserializes to null => dry run (preview only,
        // nothing sent to Plex/Emby). A real refresh requires an explicit false.
        public bool? DryRun { get; set; }
    }

    public class SceneFilterGenresResource
    {
        public List<string> Genres { get; set; }
    }
}
