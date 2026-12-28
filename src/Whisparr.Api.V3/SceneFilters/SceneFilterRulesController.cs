#pragma warning disable IDE0005
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using NzbDrone.Core.SceneFilters;
using Whisparr.Http;

namespace Whisparr.Api.V3.SceneFilters
{
    // F1 rule CRUD: GET/POST/PUT/DELETE /api/v3/sceneFilterRules.
    // Globals stay on /sceneFilterSettings/1.
    [V3ApiController("sceneFilterRules")]
    public class SceneFilterRulesController : Controller
    {
        private readonly ISceneFilterRuleService _service;

        public SceneFilterRulesController(ISceneFilterRuleService service) => _service = service;

        [HttpGet]
        public List<SceneFilterRule> GetAll() => _service.GetAll();

        [HttpGet("{id:int}")]
        public ActionResult<SceneFilterRule> Get(int id)
        {
            var rule = _service.Get(id);
            if (rule == null)
            {
                return NotFound();
            }

            return rule;
        }

        [HttpPost]
        public SceneFilterRule Post([FromBody] SceneFilterRule rule)
        {
            if (rule == null)
            {
                return null;
            }

            return _service.Save(rule);
        }

        [HttpPut("{id:int}")]
        public ActionResult<SceneFilterRule> Put(int id, [FromBody] SceneFilterRule rule)
        {
            if (rule == null || (rule.Id != 0 && rule.Id != id))
            {
                return BadRequest();
            }

            rule.Id = id;
            return _service.Save(rule);
        }

        [HttpDelete("{id:int}")]
        public IActionResult Delete(int id)
        {
            _service.Delete(id);
            return NoContent();
        }
    }
}
