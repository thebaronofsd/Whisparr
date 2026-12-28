using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.SceneFilters;
using Whisparr.Api.V3.SceneFilters;

namespace NzbDrone.Api.Test.v3.SceneFilters
{
    [TestFixture]
    public class SceneFilterReverseImportControllerTests
    {
        private Mock<ISceneFilterReverseImportService> _service;
        private SceneFilterReverseImportController _controller;

        [SetUp]
        public void SetUp()
        {
            _service = new Mock<ISceneFilterReverseImportService>();
            _controller = new SceneFilterReverseImportController(_service.Object);
        }

        [Test]
        public void disabled_scan_returns_403()
        {
            _service.Setup(s => s.IsEnabled()).Returns(false);
            ((ObjectResult)_controller.Scan()).StatusCode.Should().Be(403);
        }

        [Test]
        public void refusal_maps_to_409_and_success_to_200()
        {
            _service.Setup(s => s.Import("rk1")).Returns(new ReverseImportActionResult { Success = false, Refused = true, Error = "nope" });
            ((ObjectResult)_controller.Import("rk1")).StatusCode.Should().Be(409);

            _service.Setup(s => s.Ignore("rk1")).Returns(new ReverseImportActionResult { Success = true });
            _controller.Ignore("rk1").Should().BeOfType<OkObjectResult>();
        }

        [Test]
        public void delete_without_body_is_409()
        {
            ((ObjectResult)_controller.DeleteReviewed("rk1", null)).StatusCode.Should().Be(409);
        }
    }
}
