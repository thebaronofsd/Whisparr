using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Instrumentation;
using NzbDrone.Core.Notifications;
using NzbDrone.Core.Notifications.Emby;
using NzbDrone.Core.Notifications.Plex.Server;
using NzbDrone.Core.ThingiProvider;

namespace NzbDrone.Core.SceneFilters.Tests
{
    // F3 v2 — full-library rescan (section-level Plex rescan, NOT per-movie).
    //
    // Pins the v1 adjudication defects so they cannot regress:
    //  - no movie iteration / no per-title Emby "Deleted" (service takes no
    //    IMovieRepository at all — verified by construction),
    //  - dry-run fails closed (default true) and sends nothing,
    //  - enumeration does not depend on event flags (All(), not
    //    GetAvailableProviders()/Enable),
    //  - per-server failures are recorded, never propagated, never skip others,
    //  - Emby is reported skipped (blocked: no library-root primitive), never
    //    claimed rescanned,
    //  - single-flight refuses concurrent rescans.
    [TestFixture]
    public class SceneFilterLibraryRefreshServiceTests
    {
        private Mock<IPlexServerProxy> _plexProxy;
        private Mock<INotificationFactory> _notificationFactory;
        private SceneFilterLibraryRefreshService _service;

        [SetUp]
        public void SetUp()
        {
            _plexProxy = new Mock<IPlexServerProxy>();
            _notificationFactory = new Mock<INotificationFactory>();
            _notificationFactory.Setup(f => f.All()).Returns(new List<NotificationDefinition>());

            _service = new SceneFilterLibraryRefreshService(
                _plexProxy.Object,
                _notificationFactory.Object,
                NzbDroneLogger.GetLogger(typeof(SceneFilterLibraryRefreshServiceTests)));
        }

        private static PlexServerSettings PlexSettings(string host = "plex.local")
        {
            return new PlexServerSettings { Host = host, UpdateLibrary = true };
        }

        private static MediaBrowserSettings EmbySettings(string host = "emby.local")
        {
            return new MediaBrowserSettings { Host = host, Port = 8096, UpdateLibrary = true };
        }

        private static NotificationDefinition Definition(string name, IProviderConfig settings, bool eventFlags = false)
        {
            return new NotificationDefinition
            {
                Name = name,
                Settings = settings,
                OnMovieDelete = eventFlags,
                OnMovieFileDelete = eventFlags
            };
        }

        private void GivenDefinitions(params NotificationDefinition[] definitions)
        {
            _notificationFactory.Setup(f => f.All()).Returns(definitions.ToList());
        }

        private sealed class SectionSpec
        {
            public int Id { get; set; }
            public List<string> Paths { get; set; } = new ();
        }

        private static List<PlexSection> Sections(params SectionSpec[] sections)
        {
            var result = new List<PlexSection>();
            foreach (var spec in sections)
            {
                result.Add(new PlexSection
                {
                    Id = spec.Id,
                    Type = "movie",
                    Locations = spec.Paths.Select(p => new PlexSectionLocation { Path = p }).ToList()
                });
            }

            return result;
        }

        private static SectionSpec Spec(int id, params string[] paths)
        {
            return new SectionSpec { Id = id, Paths = new List<string>(paths) };
        }

        [Test]
        public void Refresh_default_is_dry_run_and_sends_nothing()
        {
            GivenDefinitions(Definition("Plex", PlexSettings()));
            _plexProxy.Setup(p => p.GetMovieSections(It.IsAny<PlexServerSettings>()))
                .Returns(Sections(Spec(7, "/media/movies", "/media/movies2")));

            // No argument: the signature default must fail closed to dry-run.
            var report = _service.Refresh();

            report.DryRun.Should().BeTrue();
            report.PreviewSections.Should().HaveCount(2);
            _plexProxy.Verify(p => p.Update(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<PlexServerSettings>()), Times.Never());
            report.PlexServersSucceeded.Should().Be(0);
        }

        [Test]
        public void Refresh_dry_run_preview_lists_sections_without_updating()
        {
            GivenDefinitions(Definition("Plex", PlexSettings()));
            _plexProxy.Setup(p => p.GetMovieSections(It.IsAny<PlexServerSettings>()))
                .Returns(Sections(Spec(7, "/media/movies")));

            var report = _service.Refresh(true);

            report.DryRun.Should().BeTrue();
            report.PreviewSections.Should().ContainSingle().Which.Should().Contain("section 7");
            _plexProxy.Verify(p => p.Update(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<PlexServerSettings>()), Times.Never());
        }

        [Test]
        public void Refresh_no_server_configured_fails_open()
        {
            var report = _service.Refresh(false);

            report.NoServerConfigured.Should().BeTrue();
            report.StatusNote.Should().Contain("NOT rescanned");
            report.PlexServersSucceeded.Should().Be(0);
            _plexProxy.Verify(p => p.GetMovieSections(It.IsAny<PlexServerSettings>()), Times.Never());
        }

        [Test]
        public void Refresh_real_run_rescans_each_section_location_at_root()
        {
            var settings = PlexSettings();
            GivenDefinitions(Definition("Plex", settings));
            _plexProxy.Setup(p => p.GetMovieSections(settings))
                .Returns(Sections(Spec(7, "/media/movies", "/media/movies2"), Spec(9, "/media/more")));

            var report = _service.Refresh(false);

            report.DryRun.Should().BeFalse();
            report.PlexServersAttempted.Should().Be(1);
            report.PlexServersSucceeded.Should().Be(1);
            report.SectionsRescanned.Should().Be(2);
            report.LocationsRefreshed.Should().Be(3);
            _plexProxy.Verify(p => p.Update(7, "/media/movies", settings), Times.Once());
            _plexProxy.Verify(p => p.Update(7, "/media/movies2", settings), Times.Once());
            _plexProxy.Verify(p => p.Update(9, "/media/more", settings), Times.Once());
        }

        [Test]
        public void Refresh_throwing_plex_server_is_recorded_and_others_still_attempted()
        {
            var bad = PlexSettings("bad.local");
            var good = PlexSettings("good.local");
            GivenDefinitions(Definition("BadPlex", bad), Definition("GoodPlex", good));
            _plexProxy.Setup(p => p.GetMovieSections(bad)).Throws(new InvalidOperationException("boom"));
            _plexProxy.Setup(p => p.GetMovieSections(good)).Returns(Sections(Spec(3, "/media/movies")));

            var report = _service.Refresh(false);

            report.ServersFailed.Should().Be(1);
            report.FailedServers.Should().ContainSingle().Which.Should().Contain("BadPlex").And.Contain("boom");
            report.PlexServersSucceeded.Should().Be(1);
            _plexProxy.Verify(p => p.Update(3, "/media/movies", good), Times.Once());
        }

        [Test]
        public void Refresh_enumeration_with_update_library_only_finds_server()
        {
            // v1 gap: GetAvailableProviders()/Active() filters on Enable (event
            // flags). A server with UpdateLibrary=true and ALL event flags false
            // must still be found via All().
            GivenDefinitions(Definition("Plex", PlexSettings(), eventFlags: false));
            _plexProxy.Setup(p => p.GetMovieSections(It.IsAny<PlexServerSettings>()))
                .Returns(Sections(Spec(7, "/media/movies")));

            var report = _service.Refresh(false);

            report.PlexServersAttempted.Should().Be(1);
            report.PlexServersSucceeded.Should().Be(1);
        }

        [Test]
        public void Refresh_skips_servers_with_update_library_disabled_or_invalid()
        {
            GivenDefinitions(
                Definition("OffPlex", new PlexServerSettings { Host = "plex.local", UpdateLibrary = false }),
                Definition("NoHostPlex", new PlexServerSettings { Host = "", UpdateLibrary = true }));

            var report = _service.Refresh(false);

            report.NoServerConfigured.Should().BeTrue();
            _plexProxy.Verify(p => p.GetMovieSections(It.IsAny<PlexServerSettings>()), Times.Never());
        }

        [Test]
        public void Refresh_emby_server_is_reported_skipped_never_claimed()
        {
            GivenDefinitions(Definition("Emby", EmbySettings()));

            var report = _service.Refresh(false);

            report.EmbyServersSkipped.Should().Be(1);
            report.SkippedServers.Should().ContainSingle().Which.Should().Contain("Emby");
            report.StatusNote.Should().Contain("NOT rescanned");
            report.PlexServersSucceeded.Should().Be(0);
        }

        [Test]
        public void Refresh_concurrent_call_is_refused_by_single_flight()
        {
            GivenDefinitions(Definition("Plex", PlexSettings()));
            var entered = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            _plexProxy.Setup(p => p.GetMovieSections(It.IsAny<PlexServerSettings>()))
                .Returns(() =>
                {
                    entered.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                    return Sections(Spec(7, "/media/movies"));
                });

            var first = Task.Run(() => _service.Refresh(false));
            entered.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();

            var second = _service.Refresh(false);
            second.AlreadyRunning.Should().BeTrue();
            second.PlexServersAttempted.Should().Be(0);

            release.Set();
            first.Result.PlexServersSucceeded.Should().Be(1);
        }

        [Test]
        public void Refresh_zero_sections_is_honest_not_silent_success()
        {
            GivenDefinitions(Definition("Plex", PlexSettings()));
            _plexProxy.Setup(p => p.GetMovieSections(It.IsAny<PlexServerSettings>()))
                .Returns(new List<PlexSection>());

            var report = _service.Refresh(false);

            report.PlexServersAttempted.Should().Be(1);
            report.PlexServersSucceeded.Should().Be(0);
            report.SkippedServers.Should().ContainSingle().Which.Should().Contain("no movie sections");
            report.StatusNote.Should().Contain("0 of 1");
        }

        [Test]
        public void Refresh_enumeration_throwing_is_reported_failure_not_exception()
        {
            _notificationFactory.Setup(f => f.All()).Throws(new InvalidOperationException("repo down"));

            var report = _service.Refresh(false);

            report.EnumerationFailed.Should().BeTrue();
            report.ServersFailed.Should().Be(1);
            report.FailedServers.Should().ContainSingle().Which.Should().Contain("repo down");
            report.StatusNote.Should().Contain("NOT rescanned");
        }

        [Test]
        public void Refresh_single_flight_guard_releases_after_failure()
        {
            // First run fails during enumeration; the finally must reset the
            // guard so a second run is NOT refused as AlreadyRunning.
            _notificationFactory.Setup(f => f.All()).Throws(new InvalidOperationException("repo down"));
            var first = _service.Refresh(false);
            first.EnumerationFailed.Should().BeTrue();
            first.AlreadyRunning.Should().BeFalse();

            GivenDefinitions(Definition("Plex", PlexSettings()));
            _plexProxy.Setup(p => p.GetMovieSections(It.IsAny<PlexServerSettings>()))
                .Returns(Sections(Spec(7, "/media/movies")));

            var second = _service.Refresh(false);
            second.AlreadyRunning.Should().BeFalse();
            second.PlexServersSucceeded.Should().Be(1);
        }

        [Test]
        public void Refresh_mid_loop_update_throw_counts_sent_locations_and_marks_server_failed()
        {
            var settings = PlexSettings();
            GivenDefinitions(Definition("Plex", settings));
            _plexProxy.Setup(p => p.GetMovieSections(settings))
                .Returns(Sections(Spec(7, "/media/movies", "/media/movies2"), Spec(9, "/media/more")));
            _plexProxy.Setup(p => p.Update(7, "/media/movies", settings));
            _plexProxy.Setup(p => p.Update(7, "/media/movies2", settings)).Throws(new InvalidOperationException("update boom"));

            var report = _service.Refresh(false);

            // Chosen accounting: LocationsRefreshed counts only locations
            // actually sent before the throw; the server counts as failed and
            // is not credited as succeeded / sections-rescanned.
            report.LocationsRefreshed.Should().Be(1);
            report.PlexServersSucceeded.Should().Be(0);
            report.SectionsRescanned.Should().Be(0);
            report.ServersFailed.Should().Be(1);
            report.FailedServers.Should().ContainSingle().Which.Should().Contain("Plex").And.Contain("update boom");
            _plexProxy.Verify(p => p.Update(9, "/media/more", settings), Times.Never());
        }

        [Test]
        public void Refresh_dry_run_throwing_server_is_not_claimed_as_would_be_rescanned()
        {
            var bad = PlexSettings("bad.local");
            var good = PlexSettings("good.local");
            GivenDefinitions(Definition("BadPlex", bad), Definition("GoodPlex", good));
            _plexProxy.Setup(p => p.GetMovieSections(bad)).Throws(new InvalidOperationException("boom"));
            _plexProxy.Setup(p => p.GetMovieSections(good)).Returns(Sections(Spec(3, "/media/movies")));

            var report = _service.Refresh(true);

            report.PlexServersAttempted.Should().Be(2);
            report.PlexServersWithPreviewLocations.Should().Be(1);
            report.ServersFailed.Should().Be(1);
            report.StatusNote.Should().Contain("1 Plex server(s) with discovered locations would be rescanned");
            report.StatusNote.Should().Contain("of 2 attempted");
            _plexProxy.Verify(p => p.Update(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<PlexServerSettings>()), Times.Never());
        }

        [Test]
        public void Refresh_dry_run_zero_section_server_is_not_claimed_as_would_be_rescanned()
        {
            GivenDefinitions(Definition("Plex", PlexSettings()));
            _plexProxy.Setup(p => p.GetMovieSections(It.IsAny<PlexServerSettings>()))
                .Returns(new List<PlexSection>());

            var report = _service.Refresh(true);

            report.PlexServersAttempted.Should().Be(1);
            report.PlexServersWithPreviewLocations.Should().Be(0);
            report.StatusNote.Should().Contain("0 Plex server(s) with discovered locations would be rescanned");
        }

        [Test]
        public void Refresh_real_run_counts_only_sections_with_locations()
        {
            var settings = PlexSettings();
            GivenDefinitions(Definition("Plex", settings));
            _plexProxy.Setup(p => p.GetMovieSections(settings))
                .Returns(Sections(Spec(7, "/media/movies"), Spec(8), Spec(9, "")));

            var report = _service.Refresh(false);

            report.SectionsRescanned.Should().Be(1);
            report.LocationsRefreshed.Should().Be(1);
            report.PlexServersSucceeded.Should().Be(1);
        }
    }
}
