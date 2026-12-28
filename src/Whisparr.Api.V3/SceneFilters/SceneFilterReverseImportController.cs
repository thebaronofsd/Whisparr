using System;
using Microsoft.AspNetCore.Mvc;
using NzbDrone.Core.SceneFilters;
using Whisparr.Http;

namespace Whisparr.Api.V3.SceneFilters
{
    public class ReverseImportDeleteRequest
    {
        public string ExpectedPath { get; set; }
        public long? ExpectedSize { get; set; }
        public DateTime? ExpectedMtimeUtc { get; set; }
        public bool HardDeleteConsent { get; set; }
        public bool Confirmed { get; set; }
    }

    // F4 reverse import. Scan is read-only; per-item actions only. Disabled ->
    // 403, not-found -> 404, refusal -> 409, success -> 200.
    [V3ApiController("sceneFilterReverseImport")]
    public class SceneFilterReverseImportController : Controller
    {
        private readonly ISceneFilterReverseImportService _service;

        public SceneFilterReverseImportController(ISceneFilterReverseImportService service)
        {
            _service = service;
        }

        [HttpPost("scan")]
        public IActionResult Scan()
        {
            if (!_service.IsEnabled())
            {
                return StatusCode(403, "Reverse import is disabled.");
            }

            return Ok(_service.Scan());
        }

        [HttpGet("report")]
        public IActionResult Report()
        {
            if (!_service.IsEnabled())
            {
                return StatusCode(403, "Reverse import is disabled.");
            }

            return Ok(_service.GetReport());
        }

        [HttpPost("{ratingKey}/import")]
        public IActionResult Import(string ratingKey) => Action(_service.Import(ratingKey));

        [HttpPost("{ratingKey}/ignore")]
        public IActionResult Ignore(string ratingKey) => Action(_service.Ignore(ratingKey));

        [HttpPost("{ratingKey}/updateRetryDecision")]
        public IActionResult UpdateRetryDecision(string ratingKey) => Action(_service.UpdateRetryDecision(ratingKey));

        [HttpPost("{ratingKey}/deleteReviewed")]
        public IActionResult DeleteReviewed(string ratingKey, [FromBody] ReverseImportDeleteRequest request = null)
        {
            if (request == null)
            {
                return StatusCode(409, "Delete request body is required.");
            }

            return Action(_service.DeleteReviewed(ratingKey, request.ExpectedPath, request.ExpectedSize, request.ExpectedMtimeUtc, request.HardDeleteConsent, request.Confirmed));
        }

        private IActionResult Action(ReverseImportActionResult result)
        {
            if (result == null)
            {
                return StatusCode(503, "Reverse import action failed.");
            }

            if (result.Success)
            {
                return Ok(result);
            }

            return StatusCode(409, result.Error ?? "Refused.");
        }
    }
}
