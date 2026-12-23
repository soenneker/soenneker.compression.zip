using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using Soenneker.Compression.Zip.Abstract;
using ZipExtractionOptions = Soenneker.Compression.Zip.Options.ZipExtractionOptions;
using Soenneker.Tests.HostedUnit;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Compression.Zip.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public sealed class ZipUtilTests : HostedUnitTest
{
    private readonly IFileUtil _fileUtil;

    private readonly IZipUtil _util;

    public ZipUtilTests(Host host) : base(host)
    {
        _fileUtil = Resolve<IFileUtil>(true);
        _util = Resolve<IZipUtil>(true);
    }

    [Test]
    public async ValueTask CompressAndExtract_RoundTripsNestedFilesAndEmptyDirectories(CancellationToken cancellationToken)
    {
        string root = CreateTempDirectory();
        string source = (await _fileUtil.CreateDirectory(Path.Combine(root, "source"), cancellationToken: cancellationToken)).FullName;
        string archive = Path.Combine(root, "archive.zip");
        string destination = Path.Combine(root, "destination");

        try
        {
            await Resolve<IDirectoryUtil>(true).Create(Path.Combine(source, "nested", "empty"), cancellationToken: cancellationToken);
            await _fileUtil.Write(Path.Combine(source, "root.txt"), "root payload", cancellationToken: cancellationToken);
            await _fileUtil.Write(Path.Combine(source, "nested", "data.bin"), [0, 1, 2, 3, 255], cancellationToken: cancellationToken);

            await _util.Compress(source, archive, cancellationToken: cancellationToken);
            await _util.Extract(archive, destination, cancellationToken: cancellationToken);

            await Assert.That(await _fileUtil.Read(Path.Combine(destination, "root.txt"), cancellationToken: cancellationToken)).IsEqualTo("root payload");
            await Assert.That(await _fileUtil.ReadToBytes(Path.Combine(destination, "nested", "data.bin"), cancellationToken: cancellationToken))
                .IsEquivalentTo(new byte[] { 0, 1, 2, 3, 255 });
            await Assert.That(await Resolve<IDirectoryUtil>(true).Exists(Path.Combine(destination, "nested", "empty"), cancellationToken)).IsTrue();
        }
        finally
        {
            await Resolve<IDirectoryUtil>(true).Delete(root);
        }
    }

    [Test]
    public async ValueTask Compress_WhenArchiveIsInsideSource_DoesNotArchiveItself(CancellationToken cancellationToken)
    {
        string source = CreateTempDirectory();
        string archivePath = Path.Combine(source, "archive.zip");

        try
        {
            await _fileUtil.Write(Path.Combine(source, "content.txt"), "content", cancellationToken: cancellationToken);
            await _util.Compress(source, archivePath, cancellationToken: cancellationToken);

            using ZipArchive archive = ZipFile.OpenRead(archivePath);
            await Assert.That(archive.Entries.Select(static entry => entry.FullName)).IsEquivalentTo(new[] { "content.txt" });
        }
        finally
        {
            await Resolve<IDirectoryUtil>(true).Delete(source);
        }
    }

    [Test]
    public async ValueTask StreamOverloads_LeaveCallerOwnedStreamsOpen(CancellationToken cancellationToken)
    {
        string source = CreateTempDirectory();
        string destination = CreateTempDirectory();

        try
        {
            await _fileUtil.Write(Path.Combine(source, "content.txt"), "content", cancellationToken: cancellationToken);
            await using var archive = new MemoryStream();

            await _util.Compress(source, archive, cancellationToken: cancellationToken);
            await Assert.That(archive.CanWrite).IsTrue();

            archive.Position = 0;
            await _util.Extract(archive, destination, cancellationToken: cancellationToken);

            await Assert.That(archive.CanRead).IsTrue();
            await Assert.That(await _fileUtil.Read(Path.Combine(destination, "content.txt"), cancellationToken: cancellationToken)).IsEqualTo("content");
        }
        finally
        {
            await Resolve<IDirectoryUtil>(true).Delete(source);
            await Resolve<IDirectoryUtil>(true).Delete(destination);
        }
    }

    [Test]
    public async ValueTask Extract_RejectsFileAsParentBeforeWritingFiles(CancellationToken cancellationToken)
    {
        string destination = CreateTempDirectory();
        try
        {
            await using var stream = new MemoryStream();
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                await WriteEntry(archive, "valid.txt", "valid", cancellationToken);
                await WriteEntry(archive, "folder/nested/file.txt", "child", cancellationToken);
                await WriteEntry(archive, "folder", "parent", cancellationToken);
            }

            stream.Position = 0;
            async Task Extract() => await _util.Extract(stream, destination, cancellationToken: cancellationToken);

            await Assert.That(Extract).Throws<InvalidDataException>();
            await Assert.That(Directory.GetFileSystemEntries(destination).Length).IsEqualTo(0);
        }
        finally
        {
            await Resolve<IDirectoryUtil>(true).Delete(destination);
        }
    }

    [Test]
    public async ValueTask Extract_RejectsPathTraversalBeforeWritingFiles(CancellationToken cancellationToken)
    {
        string root = CreateTempDirectory();
        string destination = Path.Combine(root, "destination");
        string escapedPath = Path.Combine(root, "escaped.txt");

        try
        {
            await using var stream = new MemoryStream();
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                await WriteEntry(archive, "valid.txt", "valid", cancellationToken);
                await WriteEntry(archive, "../escaped.txt", "escaped", cancellationToken);
            }

            stream.Position = 0;
            async Task Extract() => await _util.Extract(stream, destination, cancellationToken: cancellationToken);

            await Assert.That(Extract).Throws<InvalidDataException>();
            await Assert.That((await _fileUtil.Exists(Path.Combine(destination, "valid.txt"), cancellationToken: cancellationToken))).IsFalse();
            await Assert.That((await _fileUtil.Exists(escapedPath, cancellationToken: cancellationToken))).IsFalse();
        }
        finally
        {
            await Resolve<IDirectoryUtil>(true).Delete(root);
        }
    }

    [Test]
    public async ValueTask Extract_EnforcesConfiguredUncompressedSizeLimit(CancellationToken cancellationToken)
    {
        string destination = CreateTempDirectory();

        try
        {
            await using var stream = new MemoryStream();
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                await WriteEntry(archive, "large.txt", new string('a', 1024), cancellationToken);

            stream.Position = 0;
            var options = new ZipExtractionOptions { MaximumTotalUncompressedSize = 100 };
            async Task Extract() => await _util.Extract(stream, destination, options, cancellationToken);

            await Assert.That(Extract).Throws<InvalidDataException>();
            await Assert.That(Directory.EnumerateFileSystemEntries(destination).Any()).IsFalse();
        }
        finally
        {
            await Resolve<IDirectoryUtil>(true).Delete(destination);
        }
    }

    [Test]
    public async ValueTask Extract_DoesNotOverwriteByDefault(CancellationToken cancellationToken)
    {
        string destination = CreateTempDirectory();
        string destinationFile = Path.Combine(destination, "content.txt");

        try
        {
            await _fileUtil.Write(destinationFile, "existing", cancellationToken: cancellationToken);
            await using var stream = new MemoryStream();
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                await WriteEntry(archive, "content.txt", "replacement", cancellationToken);

            stream.Position = 0;
            async Task Extract() => await _util.Extract(stream, destination, cancellationToken: cancellationToken);

            await Assert.That(Extract).Throws<IOException>();
            await Assert.That(await _fileUtil.Read(destinationFile, cancellationToken: cancellationToken)).IsEqualTo("existing");
        }
        finally
        {
            await Resolve<IDirectoryUtil>(true).Delete(destination);
        }
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"soenneker-zip-{Guid.NewGuid():N}");
        return Directory.CreateDirectory(path).FullName;
    }

    private static async Task WriteEntry(ZipArchive archive, string name, string content, CancellationToken cancellationToken)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name);
        await using Stream stream = entry.Open();
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        await stream.WriteAsync(bytes, cancellationToken);
    }
}
