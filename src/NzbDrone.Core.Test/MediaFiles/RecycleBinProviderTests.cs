using System;
using System.IO;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Disk;
using NzbDrone.Common.Instrumentation;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.MovieImport;

namespace NzbDrone.Core.Test.MediaFiles
{
    // Option A: DeleteFileToVerifiedBin never reads config, never permanent-deletes.
    [TestFixture]
    public class RecycleBinProviderTests
    {
        private string _root;
        private string _file;
        private Mock<IDiskTransferService> _transfer;
        private Mock<IDiskProvider> _disk;
        private Mock<IConfigService> _config;
        private RecycleBinProvider _provider;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "rbp-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            _file = Path.Combine(_root, "scene.mp4");
            File.WriteAllText(_file, "data");

            _transfer = new Mock<IDiskTransferService>();
            _transfer
                .Setup(x => x.TransferFile(It.IsAny<string>(), It.IsAny<string>(), TransferMode.Move, false))
                .Callback((string src, string dst, TransferMode mode, bool overwrite) => File.Move(src, dst))
                .Returns(TransferMode.Move);
            _disk = new Mock<IDiskProvider>();
            _disk.Setup(d => d.FileExists(It.IsAny<string>())).Returns(false);
            _config = new Mock<IConfigService>();
            _config.Setup(c => c.RecycleBin).Returns(string.Empty);

            _provider = new RecycleBinProvider(_transfer.Object, _disk.Object, _config.Object, NzbDroneLogger.GetLogger(typeof(RecycleBinProviderTests)));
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

        [Test]
        public void delete_file_to_verified_bin_recycles_even_when_config_bin_unset()
        {
            var bin = Path.Combine(_root, "bin");
            Directory.CreateDirectory(bin);

            var destination = _provider.DeleteFileToVerifiedBin(_file, "", bin);

            destination.Should().Be(Path.Combine(bin, "scene.mp4"));
            File.Exists(Path.Combine(bin, "scene.mp4")).Should().BeTrue();
            _disk.Verify(d => d.DeleteFile(It.IsAny<string>()), Times.Never);
        }

        [Test]
        public void delete_file_to_verified_bin_throws_on_empty_bin_without_permanent_delete()
        {
            Action act = () => _provider.DeleteFileToVerifiedBin(_file, "", string.Empty);

            act.Should().Throw<RecycleBinException>();
            File.Exists(_file).Should().BeTrue();
            _disk.Verify(d => d.DeleteFile(It.IsAny<string>()), Times.Never);
        }

        [Test]
        public void delete_file_to_verified_bin_throws_on_null_bin_without_permanent_delete()
        {
            Action act = () => _provider.DeleteFileToVerifiedBin(_file, "", null);

            act.Should().Throw<RecycleBinException>();
            File.Exists(_file).Should().BeTrue();
            _disk.Verify(d => d.DeleteFile(It.IsAny<string>()), Times.Never);
        }
    }
}
