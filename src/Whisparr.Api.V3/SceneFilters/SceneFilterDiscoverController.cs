using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Mvc;
using NLog;
using NzbDrone.Core.MetadataSource.SkyHook;
using NzbDrone.Core.SceneFilters;
using Whisparr.Http;

namespace Whisparr.Api.V3.SceneFilters
{
    // F6 "Discover Performers": TPDB-only (SkyHook) search + Block / Star.
    //
    // GATED: off by default (WHISPARR_SCENE_FILTER_DISCOVER_ENABLED=true).
    // Disabled -> 403; rate-limited -> 429; unconfirmed purge-flag change
    // -> 400. Block is deny-only by construction (service); purge-flagging
    // requires the explicit confirmed flag in the request body.
    [V3ApiController("sceneFilterDiscover")]
    public class SceneFilterDiscoverController : Controller
    {
        private readonly ISceneFilterDiscoverService _service;
        private readonly Logger _logger;

        public SceneFilterDiscoverController(ISceneFilterDiscoverService service, Logger logger)
        {
            _service = service;
            _logger = logger;
        }

        [HttpGet("search")]
        public ActionResult<List<DiscoveredPerformer>> Search(string q, int limit = 25)
        {
            try
            {
                return Ok(_service.Search(q, limit));
            }
            catch (DiscoverDisabledException)
            {
                return StatusCode(403, "Scene-filter discovery is disabled.");
            }
            catch (DiscoverRateLimitedException)
            {
                return StatusCode(429, "Scene-filter discovery rate limit exceeded.");
            }
            catch (SkyHookException ex)
            {
                // Upstream TPDB/SkyHook failure: honest bad-gateway, not a 500.
                // Log server-side; never echo internal details to the client.
                _logger.Warn(ex, "Scene-filter discovery search failed (upstream).");
                return StatusCode(502, "Performer discovery is unavailable right now.");
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Scene-filter discovery search failed unexpectedly.");
                return StatusCode(502, "Performer discovery is unavailable right now.");
            }
        }

        [HttpPost("block")]
        public IActionResult Block([FromBody] DiscoverActionRequest request)
        {
            return Act(() => _service.Block(request?.Key));
        }

        [HttpPost("unblock")]
        public IActionResult Unblock([FromBody] DiscoverActionRequest request)
        {
            return Act(() => _service.Unblock(request?.Key));
        }

        // Purge flagging ONLY via explicit confirm: body must carry
        // confirmed:true. A missing/false flag is a 400, never a silent flag.
        [HttpPost("purgeFlag")]
        public IActionResult PurgeFlag([FromBody] DiscoverActionRequest request)
        {
            return Act(() => _service.SetPurgeFlag(request?.Key, request?.Purge ?? false, request?.Confirmed ?? false));
        }

        [HttpPost("star")]
        public IActionResult Star([FromBody] DiscoverActionRequest request)
        {
            return Act(() => _service.Star(request?.Key, request?.RuleId));
        }

        [HttpPost("unstar")]
        public IActionResult Unstar([FromBody] DiscoverActionRequest request)
        {
            return Act(() => _service.Unstar(request?.Key));
        }

        [HttpGet("rules")]
        public ActionResult<List<SceneFilterRule>> Rules()
        {
            try
            {
                return Ok(_service.GetRules());
            }
            catch (DiscoverDisabledException)
            {
                return StatusCode(403, "Scene-filter discovery is disabled.");
            }
        }

        private IActionResult Act(Action action)
        {
            try
            {
                action();
                return Ok();
            }
            catch (DiscoverDisabledException)
            {
                return StatusCode(403, "Scene-filter discovery is disabled.");
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (SkyHookException ex)
            {
                _logger.Warn(ex, "Scene-filter discovery action failed (upstream).");
                return StatusCode(502, "Performer discovery is unavailable right now.");
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Scene-filter discovery action failed unexpectedly.");
                return StatusCode(503, "Scene-filter discovery action failed.");
            }
        }
    }

    public class DiscoverActionRequest
    {
        // Foreign (TPDB) id when known, else the display name.
        public string Key { get; set; }

        // Star only: also add to this rule's AllowedPerformers (add-gate).
        public int? RuleId { get; set; }

        // purgeFlag only: target flag value.
        public bool? Purge { get; set; }

        // purgeFlag only: must be true to change the flag.
        public bool? Confirmed { get; set; }
    }
}
