using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Http;
using NzbDrone.Common.Instrumentation;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.MovieImport;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Notifications;
using NzbDrone.Core.Notifications.Plex.Server;
using NzbDrone.Core.RootFolders;

namespace NzbDrone.Core.SceneFilters.Tests
{
    [TestFixture]
    public class SceneFilterReverseImportServiceTests
    {
        private string _root;
        private string _file;
        private Mock<IPlexServerProxy> _plex;
        private Mock<INotificationFactory> _factory;
        private Mock<IConfigService> _config;
        private Mock<IRootFolderService> _roots;
        private Mock<ISceneFilterSettingsService> _settings;
        private Mock<IRecycleBinProvider> _recycle;
        private Mock<IMakeImportDecision> _decisions;
        private Mock<IMovieService> _movies;
        private Mock<IDiskProvider> _disk;
        private List<SceneFilterReverseImportReport> _store;
        private SceneFilterReverseImportService _service;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "ri-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _file = Path.Combine(_root, "Test Scene 2020.mp4");
            File.WriteAllText(_file, "fake");
            var mtime = DateTime.UtcNow.AddMinutes(-5);
            File.SetLastWriteTimeUtc(_file, mtime);

            _plex = new Mock<IPlexServerProxy>();
            _factory = new Mock<INotificationFactory>();
            _config = new Mock<IConfigService>();
            _roots = new Mock<IRootFolderService>();
            _settings = new Mock<ISceneFilterSettingsService>();
            _recycle = new Mock<IRecycleBinProvider>();
            _decisions = new Mock<IMakeImportDecision>();
            _movies = new Mock<IMovieService>();
            _disk = new Mock<IDiskProvider>();
            _store = new List<SceneFilterReverseImportReport>();
            var repo = new Mock<ISceneFilterReverseImportRepository>();
            repo.Setup(r => r.All()).Returns(_store);
            repo.Setup(r => r.Insert(It.IsAny<SceneFilterReverseImportReport>()))
                .Callback<SceneFilterReverseImportReport>(r =>
                {
                    r.Id = _store.Count + 1;
                    _store.Add(r);
                });
            repo.Setup(r => r.Update(It.IsAny<SceneFilterReverseImportReport>()));

            _settings.Setup(s => s.GetSettings()).Returns(new SceneFilterSettings { ReverseImportEnabled = true, PurgeExemptGenres = new List<string>(), FavoritePerformers = new List<string>(), KillList = new List<string>() });
            _config.Setup(c => c.RecycleBin).Returns("");
            _roots.Setup(r => r.All()).Returns(new List<RootFolder> { new RootFolder { Path = _root } });
            _factory.Setup(f => f.All()).Returns(new List<NotificationDefinition>
            {
                new NotificationDefinition { Name = "Plex", Settings = new PlexServerSettings { Host = "plex.local", UpdateLibrary = true } }
            });
            _plex.Setup(p => p.GetMovieSections(It.IsAny<PlexServerSettings>())).Returns(new List<PlexSection> { new PlexSection { Id = 1, Type = "movie", Locations = new List<PlexSectionLocation> { new PlexSectionLocation { Path = _root } } } });
            _plex.Setup(p => p.GetMetadata("rk1", It.IsAny<PlexServerSettings>())).Returns(Meta(_file));
            _movies.Setup(m => m.FindByPath(It.IsAny<string>())).Returns((Movie)null);
            _movies.Setup(m => m.AllMoviePaths()).Returns(new Dictionary<int, string>());
            _movies.Setup(m => m.FindByTitle(It.IsAny<string>(), It.IsAny<int>())).Returns((Movie)null);
            _decisions.Setup(d => d.GetSceneImportDecisions(It.IsAny<List<string>>()))
                .Returns((List<string> files) => (new List<Movie> { new Movie { Title = "Test Scene" } }, new List<MovieFile>(), new List<ImportDecision>()));

            _service = new SceneFilterReverseImportService(_plex.Object, _factory.Object, _config.Object, _roots.Object, _settings.Object, _recycle.Object, _decisions.Object, _movies.Object, _disk.Object, repo.Object, NzbDroneLogger.GetLogger(typeof(SceneFilterReverseImportServiceTests)));
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                Directory.Delete(_root, true);
            }
            catch
            {
            }
        }

        private static PlexMetadataItem Meta(string location, List<PlexNamedTag> genres = null, List<PlexNamedTag> roles = null)
        {
            return new PlexMetadataItem
            {
                RatingKey = "rk1", Title = "Test Scene", Year = 2020,
                Media = new List<PlexMetadataMedia> { new PlexMetadataMedia { Parts = new List<PlexMetadataPart> { new PlexMetadataPart { Location = location } } } },
                Genres = genres ?? new List<PlexNamedTag>(), Roles = roles ?? new List<PlexNamedTag>()
            };
        }

        private SceneFilterReverseImportReport SeedRow()
        {
            var info = new FileInfo(_file);
            var row = new SceneFilterReverseImportReport { RatingKey = "rk1", Title = "Test Scene", Year = 2020, ResolvedPath = _file, Classification = "Importable", FileSize = info.Length, LastWriteTimeUtc = info.LastWriteTimeUtc, LastScanUtc = DateTime.UtcNow };
            _store.Add(row);
            return row;
        }

        [Test]
        public void scan_unresolved_path_is_report_only()
        {
            _plex.Setup(p => p.GetSectionItems(1, It.IsAny<PlexServerSettings>())).Returns(new List<PlexSectionItem> { new PlexSectionItem { Id = "rk1", Title = "Test Scene", Year = 2020 } });
            _plex.Setup(p => p.GetMetadata("rk1", It.IsAny<PlexServerSettings>())).Returns((PlexMetadataItem)null);

            var report = _service.Scan();

            report.UnresolvedPaths.Should().Be(1);
            _store.Single().ResolvedPath.Should().BeNull();
        }

        [Test]
        public void scan_skips_plex_sections_outside_root_folders()
        {
            // Regression: the reverse-import scan must only walk Plex sections that live
            // under a configured Whisparr root folder. A section pointing at an unrelated
            // library (e.g. a legitimate movie folder that is not a Whisparr root) must be
            // skipped entirely — its items never enumerated, never metadata-fetched, never
            // classified — and the skip surfaced in the report.
            var unrelated = Path.Combine(Path.GetTempPath(), "ri-unrelated-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(unrelated);
            try
            {
                _plex.Setup(p => p.GetMovieSections(It.IsAny<PlexServerSettings>())).Returns(new List<PlexSection>
                {
                    new PlexSection { Id = 1, Type = "movie", Locations = new List<PlexSectionLocation> { new PlexSectionLocation { Path = _root } } },
                    new PlexSection { Id = 2, Type = "movie", Locations = new List<PlexSectionLocation> { new PlexSectionLocation { Path = unrelated } } }
                });
                _plex.Setup(p => p.GetSectionItems(1, It.IsAny<PlexServerSettings>())).Returns(new List<PlexSectionItem> { new PlexSectionItem { Id = "rk1", Title = "Test Scene", Year = 2020 } });
                _plex.Setup(p => p.GetSectionItems(2, It.IsAny<PlexServerSettings>())).Returns(new List<PlexSectionItem> { new PlexSectionItem { Id = "rk2", Title = "Some Movie", Year = 2001 } });

                var report = _service.Scan();

                report.SectionsScanned.Should().Be(1);
                report.ItemsScanned.Should().Be(1);
                report.SkippedSections.Should().ContainSingle().Which.Should().Be(unrelated);
                _store.Should().ContainSingle().Which.RatingKey.Should().Be("rk1");
            }
            finally
            {
                try
                {
                    Directory.Delete(unrelated, true);
                }
                catch
                {
                }
            }
        }

        [Test]
        public void scan_classifies_importable_via_metadata_path()
        {
            _plex.Setup(p => p.GetSectionItems(1, It.IsAny<PlexServerSettings>())).Returns(new List<PlexSectionItem> { new PlexSectionItem { Id = "rk1", Title = "Test Scene", Year = 2020 } });
            var report = _service.Scan();
            report.ItemsScanned.Should().Be(1);
            _store.Single().ResolvedPath.Should().Be(_file);
            _store.Single().Classification.Should().Be("Importable");
        }

        [Test]
        public void delete_refuses_when_recycle_bin_unconfigured()
        {
            var row = SeedRow();
            var result = _service.DeleteReviewed("rk1", _file, row.FileSize, row.LastWriteTimeUtc, false, true);
            result.Success.Should().BeFalse();
            result.Refused.Should().BeTrue();
            _recycle.Verify(r => r.DeleteFileToVerifiedBin(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            File.Exists(_file).Should().BeTrue();
        }

        [Test]
        public void delete_refuses_on_size_drift_at_execute_time()
        {
            var row = SeedRow();
            var result = _service.DeleteReviewed("rk1", _file, row.FileSize.Value + 99, row.LastWriteTimeUtc, false, true);
            result.Refused.Should().BeTrue();
            File.Exists(_file).Should().BeTrue();
        }

        [Test]
        public void delete_refuses_null_recycle_destination_as_refusal()
        {
            var bin = Path.Combine(_root, "bin");
            Directory.CreateDirectory(bin);
            _config.Setup(c => c.RecycleBin).Returns(bin);
            _recycle.Setup(r => r.DeleteFileToVerifiedBin(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).Returns((string)null);
            var row = SeedRow();
            var result = _service.DeleteReviewed("rk1", _file, row.FileSize, row.LastWriteTimeUtc, false, true);
            result.Success.Should().BeFalse();
            result.Refused.Should().BeTrue();
        }

        [Test]
        public void delete_refuses_db_mapped_item()
        {
            _movies.Setup(m => m.FindByPath(_file)).Returns(new Movie { Id = 7, Title = "Test Scene" });
            var row = SeedRow();
            var result = _service.DeleteReviewed("rk1", _file, row.FileSize, row.LastWriteTimeUtc, false, true);
            result.Refused.Should().BeTrue();
            _recycle.Verify(r => r.DeleteFileToVerifiedBin(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Test]
        public void delete_refuses_favorite_and_exempt_genre_protections()
        {
            _plex.Setup(p => p.GetMetadata("rk1", It.IsAny<PlexServerSettings>())).Returns(Meta(_file,
                new List<PlexNamedTag> { new PlexNamedTag { Tag = "Christmas" } },
                new List<PlexNamedTag> { new PlexNamedTag { Tag = "Fav Performer" } }));
            _settings.Setup(s => s.GetSettings()).Returns(new SceneFilterSettings { ReverseImportEnabled = true, PurgeExemptGenres = new List<string> { "Christmas" }, FavoritePerformers = new List<string> { "Fav Performer" } });
            var row = SeedRow();
            _service.DeleteReviewed("rk1", _file, row.FileSize, row.LastWriteTimeUtc, false, true).Refused.Should().BeTrue();
        }

        [Test]
        public void delete_succeeds_via_recycle_bin_when_configured()
        {
            var bin = Path.Combine(_root, "bin");
            Directory.CreateDirectory(bin);
            _config.Setup(c => c.RecycleBin).Returns(bin);
            _recycle.Setup(r => r.DeleteFileToVerifiedBin(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).Returns(Path.Combine(bin, Path.GetFileName(_file)));
            var row = SeedRow();
            var result = _service.DeleteReviewed("rk1", _file, row.FileSize, row.LastWriteTimeUtc, false, true);
            result.Success.Should().BeTrue();
        }

        [Test]
        public void containment_rejects_escape_and_dot_segments()
        {
            SceneFilterReverseImportService.IsContained(Path.Combine(_root, "..", "outside.mp4"), new[] { _root }).Should().BeFalse();
            SceneFilterReverseImportService.IsContained(Path.Combine(_root, "ok.mp4"), new[] { _root }).Should().BeTrue();
            SceneFilterReverseImportService.IsContained("/etc/passwd", new[] { _root }).Should().BeFalse();
            SceneFilterReverseImportService.ExtensionClassification("x.exe").Should().Be("ExecutableFile");
            SceneFilterReverseImportService.ExtensionClassification("x.mkv").Should().BeNull();
        }

        [Test]
        public void delete_refuses_when_live_file_drifted_from_persisted_identity_even_with_null_client_identity()
        {
            var bin = Path.Combine(_root, "bin");
            Directory.CreateDirectory(bin);
            _config.Setup(c => c.RecycleBin).Returns(bin);
            _recycle.Setup(r => r.DeleteFileToVerifiedBin(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).Returns(Path.Combine(bin, "x.mp4"));
            var row = SeedRow();
            File.WriteAllText(_file, "drifted-content-longer-than-fake");
            var result = _service.DeleteReviewed("rk1", _file, null, null, false, true);
            result.Refused.Should().BeTrue();
            _recycle.Verify(r => r.DeleteFileToVerifiedBin(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Test]
        public void delete_refuses_when_persisted_identity_missing_even_with_correct_client_identity()
        {
            var bin = Path.Combine(_root, "bin");
            Directory.CreateDirectory(bin);
            _config.Setup(c => c.RecycleBin).Returns(bin);
            var row = SeedRow();
            row.FileSize = null;
            row.LastWriteTimeUtc = null;
            var info = new FileInfo(_file);
            var result = _service.DeleteReviewed("rk1", _file, info.Length, info.LastWriteTimeUtc, false, true);
            result.Refused.Should().BeTrue();
        }

        [Test]
        public void containment_rejects_rooted_link_target_with_dotdot_escape()
        {
            // BLOCKER 2 discriminating: LAST-segment file symlink whose raw
            // target is rooted and contains ".." — lexically prefixed by root
            // but resolves outside it. No following segment normalizes it, so
            // only normalizing the link target itself catches the escape.
            var outside = Path.Combine(Path.GetTempPath(), "ri-outside-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "victim.mp4"), "x");
            var link = Path.Combine(_root, "escape.mp4");
            var target = Path.Combine(_root, "..", Path.GetFileName(outside), "victim.mp4");
            File.CreateSymbolicLink(link, target);
            try
            {
                SceneFilterReverseImportService.IsContained(link, new[] { _root }).Should().BeFalse();
            }
            finally
            {
                File.Delete(link);
                Directory.Delete(outside, true);
            }
        }

        [Test]
        public void delete_refuses_when_recycle_bin_not_writable()
        {
            var bin = Path.Combine(_root, "bin");
            Directory.CreateDirectory(bin);
            _config.Setup(c => c.RecycleBin).Returns(bin);
            System.Diagnostics.Process.Start("chmod", "555 " + bin).WaitForExit();
            try
            {
                var row = SeedRow();
                var result = _service.DeleteReviewed("rk1", _file, row.FileSize, row.LastWriteTimeUtc, false, true);
                result.Refused.Should().BeTrue();
                _recycle.Verify(r => r.DeleteFileToVerifiedBin(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            }
            finally
            {
                System.Diagnostics.Process.Start("chmod", "755 " + bin).WaitForExit();
            }
        }

        [Test]
        public void delete_refuses_when_settings_load_fails_protections_fail_closed()
        {
            Environment.SetEnvironmentVariable("WHISPARR_SCENE_FILTER_REVERSE_IMPORT_ENABLED", "1");
            try
            {
                var bin = Path.Combine(_root, "bin");
                Directory.CreateDirectory(bin);
                _config.Setup(c => c.RecycleBin).Returns(bin);
                _recycle.Setup(r => r.DeleteFileToVerifiedBin(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).Returns(Path.Combine(bin, "x.mp4"));
                _settings.Setup(s => s.GetSettings()).Throws(new InvalidOperationException("settings store down"));
                var row = SeedRow();
                var result = _service.DeleteReviewed("rk1", _file, row.FileSize, row.LastWriteTimeUtc, false, true);
                result.Refused.Should().BeTrue();
                _recycle.Verify(r => r.DeleteFileToVerifiedBin(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            }
            finally
            {
                Environment.SetEnvironmentVariable("WHISPARR_SCENE_FILTER_REVERSE_IMPORT_ENABLED", null);
            }
        }

        [Test]
        public void delete_refuses_file_inside_mapped_movie_folder()
        {
            var bin = Path.Combine(_root, "bin");
            Directory.CreateDirectory(bin);
            _config.Setup(c => c.RecycleBin).Returns(bin);
            _recycle.Setup(r => r.DeleteFileToVerifiedBin(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>())).Returns(Path.Combine(bin, "x.mp4"));
            _movies.Setup(m => m.AllMoviePaths()).Returns(new Dictionary<int, string> { { 42, _root } });
            var row = SeedRow();
            var result = _service.DeleteReviewed("rk1", _file, row.FileSize, row.LastWriteTimeUtc, false, true);
            result.Refused.Should().BeTrue();
            _recycle.Verify(r => r.DeleteFileToVerifiedBin(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Test]
        public void proxy_get_metadata_fails_closed_on_rating_key_mismatch()
        {
            var json = "{\"MediaContainer\":{\"Metadata\":[{\"ratingKey\":\"other\",\"Title\":\"Wrong\",\"Media\":[{\"Part\":[{\"location\":\"/nowhere/x.mp4\"}]}]}]}}";
            var http = new Mock<IHttpClient>();
            http.Setup(h => h.Execute(It.IsAny<HttpRequest>()))
                .Returns((HttpRequest req) => new HttpResponse(req, new HttpHeader(), json));
            var config = new Mock<IConfigService>();
            config.Setup(c => c.PlexClientIdentifier).Returns("test");
            var proxy = new PlexServerProxy(http.Object, config.Object, NzbDroneLogger.GetLogger("proxy-test"));
            proxy.GetMetadata("rk1", new PlexServerSettings { Host = "plex.local" }).Should().BeNull();
        }

        [Test]
        public void proxy_get_metadata_resolves_file_only_part_like_plex_1_43()
        {
            // Regression for the live all-Unmapped scan (htpc, Plex 1.43.3.10896, 2026-12-28):
            // that server populates Part.file with the ABSOLUTE path and omits Part.location
            // entirely. The old FirstLocation() read only Location, so every real item was
            // classified Unmapped. This JSON mirrors the captured live response shape.
            var file = "d:\\movies\\2 Fast 2 Furious (2003)\\2 Fast 2 Furious (2003).mkv";
            var json = "{\"MediaContainer\":{\"Metadata\":[{\"ratingKey\":\"rk1\",\"title\":\"2 Fast 2 Furious\",\"year\":2003,\"Media\":[{\"Part\":[{\"file\":\"" + file.Replace("\\", "\\\\") + "\"}]}]}]}}";
            var http = new Mock<IHttpClient>();
            http.Setup(h => h.Execute(It.IsAny<HttpRequest>()))
                .Returns((HttpRequest req) => new HttpResponse(req, new HttpHeader(), json));
            var config = new Mock<IConfigService>();
            config.Setup(c => c.PlexClientIdentifier).Returns("test");
            var proxy = new PlexServerProxy(http.Object, config.Object, NzbDroneLogger.GetLogger("proxy-test"));

            var meta = proxy.GetMetadata("rk1", new PlexServerSettings { Host = "plex.local" });

            meta.Should().NotBeNull();
            meta.FirstLocation().Should().Be(file);
        }

        [Test]
        public void scan_classifies_importable_via_part_file_when_location_absent()
        {
            // Service-level regression: a file-only Part (Plex 1.43.x shape) must resolve
            // to a path and classify Importable, not fall through to Unmapped.
            _plex.Setup(p => p.GetSectionItems(1, It.IsAny<PlexServerSettings>())).Returns(new List<PlexSectionItem> { new PlexSectionItem { Id = "rk1", Title = "Test Scene", Year = 2020 } });
            var fileOnlyMeta = new PlexMetadataItem
            {
                RatingKey = "rk1", Title = "Test Scene", Year = 2020,
                Media = new List<PlexMetadataMedia> { new PlexMetadataMedia { Parts = new List<PlexMetadataPart> { new PlexMetadataPart { File = _file, Location = null } } } },
                Genres = new List<PlexNamedTag>(), Roles = new List<PlexNamedTag>()
            };
            _plex.Setup(p => p.GetMetadata("rk1", It.IsAny<PlexServerSettings>())).Returns(fileOnlyMeta);

            var report = _service.Scan();

            report.ItemsScanned.Should().Be(1);
            _store.Single().ResolvedPath.Should().Be(_file);
            _store.Single().Classification.Should().Be("Importable");
        }

        [Test]
        public void delete_uses_verified_bin_never_permanently_deletes()
        {
            // Option A discriminating: service gate sees a valid bin, but the
            // PROVIDER's internal config returns empty (simulated config race).
            // Real provider must recycle to the verified bin, not permanent-delete.
            var bin = Path.Combine(_root, "bin");
            Directory.CreateDirectory(bin);
            _config.Setup(c => c.RecycleBin).Returns(bin);

            var providerDisk = new Mock<IDiskProvider>();
            providerDisk.Setup(d => d.FileExists(It.IsAny<string>())).Returns(false);
            var providerTransfer = new Mock<IDiskTransferService>();
            providerTransfer
                .Setup(x => x.TransferFile(It.IsAny<string>(), It.IsAny<string>(), TransferMode.Move, false))
                .Callback((string src, string dst, TransferMode mode, bool overwrite) => File.Move(src, dst))
                .Returns(TransferMode.Move);
            var providerConfig = new Mock<IConfigService>();
            providerConfig.Setup(c => c.RecycleBin).Returns(string.Empty);
            var realProvider = new RecycleBinProvider(providerTransfer.Object, providerDisk.Object, providerConfig.Object, NzbDroneLogger.GetLogger("rail5-test"));

            var repo = new Mock<ISceneFilterReverseImportRepository>();
            repo.Setup(r => r.All()).Returns(_store);
            repo.Setup(r => r.Insert(It.IsAny<SceneFilterReverseImportReport>()))
                .Callback<SceneFilterReverseImportReport>(r =>
                {
                    r.Id = _store.Count + 1;
                    _store.Add(r);
                });
            repo.Setup(r => r.Update(It.IsAny<SceneFilterReverseImportReport>()));
            _service = new SceneFilterReverseImportService(_plex.Object, _factory.Object, _config.Object, _roots.Object, _settings.Object, realProvider, _decisions.Object, _movies.Object, _disk.Object, repo.Object, NzbDroneLogger.GetLogger("rail5-test"));

            var row = SeedRow();
            var result = _service.DeleteReviewed("rk1", _file, row.FileSize, row.LastWriteTimeUtc, false, true);

            result.Success.Should().BeTrue();
            File.Exists(_file).Should().BeFalse();
            File.Exists(Path.Combine(bin, Path.GetFileName(_file))).Should().BeTrue();
            providerDisk.Verify(d => d.DeleteFile(It.IsAny<string>()), Times.Never);
        }

        [Test]
        public void delete_refuses_when_verified_bin_provider_throws()
        {
            var bin = Path.Combine(_root, "bin");
            Directory.CreateDirectory(bin);
            _config.Setup(c => c.RecycleBin).Returns(bin);
            _recycle.Setup(r => r.DeleteFileToVerifiedBin(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Throws(new RecycleBinException("verified bin invalid"));
            var row = SeedRow();
            var result = _service.DeleteReviewed("rk1", _file, row.FileSize, row.LastWriteTimeUtc, false, true);
            result.Success.Should().BeFalse();
            result.Refused.Should().BeTrue();
            File.Exists(_file).Should().BeTrue();
        }

        [Test]
        public void update_retry_decision_does_not_mutate_library()
        {
            SeedRow();
            var result = _service.UpdateRetryDecision("rk1");
            result.Success.Should().BeTrue();
            _movies.Verify(m => m.AddMovies(It.IsAny<List<Movie>>()), Times.Never);
        }
    }
}
