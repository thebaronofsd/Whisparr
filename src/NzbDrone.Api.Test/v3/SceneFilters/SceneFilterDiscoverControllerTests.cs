using System;
using System.Collections.Generic;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NLog;
using NUnit.Framework;
using NzbDrone.Core.MetadataSource.SkyHook;
using NzbDrone.Core.SceneFilters;
using Whisparr.Api.V3.SceneFilters;

namespace NzbDrone.Api.Test.v3.SceneFilters
{
    // F6 controller status mapping: disabled -> 403, rate-limited -> 429,
    // unconfirmed purge flag / unknown rule -> 400, upstream SkyHook failure
    // -> 502, unexpected failure -> 503.
    [TestFixture]
    public class SceneFilterDiscoverControllerTests
    {
        private sealed class FakeDiscoverService : ISceneFilterDiscoverService
        {
            public Exception SearchException { get; set; }
            public Exception ActionException { get; set; }
            public bool IsEnabled => true;
            public List<DiscoveredPerformer> Search(string term, int limit = 25)
            {
                if (SearchException != null)
                {
                    throw SearchException;
                }

                return new List<DiscoveredPerformer>();
            }

            public void Block(string key) => ThrowIfActionException();
            public void Unblock(string key) => ThrowIfActionException();
            public void SetPurgeFlag(string key, bool purge, bool confirmed) => ThrowIfActionException();
            public void Star(string key, int? ruleId = null) => ThrowIfActionException();
            public void Unstar(string key) => ThrowIfActionException();
            public List<SceneFilterRule> GetRules() => new List<SceneFilterRule>();

            private void ThrowIfActionException()
            {
                if (ActionException != null)
                {
                    throw ActionException;
                }
            }
        }

        private SceneFilterDiscoverController _controller;
        private FakeDiscoverService _service;

        [SetUp]
        public void SetUp()
        {
            _service = new FakeDiscoverService();
            _controller = new SceneFilterDiscoverController(
                _service,
                LogManager.GetLogger("SceneFilterDiscoverControllerTests"))
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext()
                }
            };
        }

        private static int StatusOf(IActionResult result) =>
            result switch
            {
                OkObjectResult ok => ok.StatusCode ?? 0,
                OkResult => 200,
                BadRequestObjectResult bad => bad.StatusCode ?? 0,
                ObjectResult obj => obj.StatusCode ?? 0,
                StatusCodeResult status => status.StatusCode,
                _ => throw new InvalidOperationException($"Unexpected result type {result.GetType().Name}")
            };

        private static int StatusOfSearch(ActionResult<List<DiscoveredPerformer>> result) => StatusOf(result.Result);

        [Test]
        public void Search_disabled_returns_403()
        {
            _service.SearchException = new DiscoverDisabledException();
            StatusOfSearch(_controller.Search("x")).Should().Be(403);
        }

        [Test]
        public void Search_rate_limited_returns_429()
        {
            _service.SearchException = new DiscoverRateLimitedException();
            StatusOfSearch(_controller.Search("x")).Should().Be(429);
        }

        [Test]
        public void Search_skyhook_failure_returns_502()
        {
            _service.SearchException = new SkyHookException("upstream down");
            StatusOfSearch(_controller.Search("x")).Should().Be(502);
        }

        [Test]
        public void Purge_flag_unconfirmed_returns_400()
        {
            _service.ActionException = new InvalidOperationException("requires explicit confirmation (confirmed:true).");
            var result = _controller.PurgeFlag(new DiscoverActionRequest { Key = "x", Purge = true, Confirmed = false });
            StatusOf(result).Should().Be(400);
        }

        [Test]
        public void Star_unknown_rule_returns_400()
        {
            _service.ActionException = new InvalidOperationException("Scene-filter rule 999 not found.");
            StatusOf(_controller.Star(new DiscoverActionRequest { Key = "x", RuleId = 999 })).Should().Be(400);
        }

        [Test]
        public void Block_unexpected_failure_returns_503()
        {
            _service.ActionException = new Exception("boom");
            StatusOf(_controller.Block(new DiscoverActionRequest { Key = "x" })).Should().Be(503);
        }
    }
}
