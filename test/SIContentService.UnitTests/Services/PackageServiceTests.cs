using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SIContentService.Configuration;
using SIContentService.Contract.Models;
using SIContentService.Contracts;
using SIContentService.Exceptions;
using SIContentService.Metrics;
using SIContentService.Services;
using System.IO.Compression;
using System.Net;
using ZipUtils;

namespace SIContentService.UnitTests.Services;

internal sealed class PackageServiceTests
{
    private string _root = null!;
    private string _archive = null!;
    private ServiceProvider _services = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(_root);
        _archive = Path.Combine(_root, "package.zip");
        using (var zip = ZipFile.Open(_archive, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("content.xml").Open()))
        {
            writer.Write("content");
        }

        _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
    }

    [TearDown]
    public void TearDown()
    {
        _services.Dispose();
        Directory.Delete(_root, true);
    }

    [Test]
    public async Task Import_ExtractsAndReusesCompletedPackage()
    {
        var service = CreateService();
        var (created, path) = await service.ImportUserPackageAsync(_archive, "name", "hash");
        var (createdAgain, secondPath) = await service.ImportUserPackageAsync(_archive, "name", "hash");

        Assert.Multiple(() =>
        {
            Assert.That(created, Is.True);
            Assert.That(createdAgain, Is.False);
            Assert.That(secondPath, Is.EqualTo(path));
            Assert.That(File.ReadAllText(Path.Combine(path, "content.xml")), Is.EqualTo("content"));
            Assert.That(File.Exists(Path.Combine(path, "filesMap.txt")), Is.True);
            Assert.That(File.Exists(Path.Combine(path, ".complete")), Is.True);
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Import_DeletesPartialExtractionAndReturnsError(bool diskFull)
    {
        string? extractionPath = null;
        var service = CreateService((_, path, _, _) =>
        {
            extractionPath = path;
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "partial"), "partial");
            throw diskFull ? new DiskFullException() : new InvalidDataException("Invalid archive");
        });

        var error = Assert.ThrowsAsync<ServiceException>(() => service.ImportUserPackageAsync(_archive, "name", "hash"))!;

        Assert.Multiple(() =>
        {
            Assert.That(error.ErrorCode, Is.EqualTo(diskFull ? WellKnownSIContentServiceErrorCode.StorageFull : WellKnownSIContentServiceErrorCode.BadPackageFile));
            Assert.That(error.StatusCode, Is.EqualTo(diskFull ? HttpStatusCode.InsufficientStorage : HttpStatusCode.BadRequest));
            Assert.That(Directory.Exists(extractionPath), Is.False);
            Assert.That(File.Exists(_archive), Is.True);
        });
        Assert.That(await service.TryGetPackagePathAndUpdateUsageAsync("name", "hash"), Is.Null);
    }

    [Test]
    public async Task ConcurrentImport_WaitsForFailureAndRetriesIncompletePackage()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var service = CreateService(async (_, path, _, _) =>
        {
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "partial"), "partial");
            if (Interlocked.Increment(ref attempts) == 1)
            {
                started.SetResult();
                await release.Task;
                throw new DiskFullException();
            }

            File.WriteAllText(Path.Combine(path, "filesMap.txt"), "complete");
        });

        var first = service.ImportUserPackageAsync(_archive, "name", "hash");
        await started.Task;
        var second = service.ImportUserPackageAsync(_archive, "name", "hash");
        var lookup = service.TryGetPackagePathAndUpdateUsageAsync("name", "hash");
        Assert.That(second.IsCompleted, Is.False);
        Assert.That(lookup.IsCompleted, Is.False);
        release.SetResult();

        Assert.ThrowsAsync<ServiceException>(async () => await first);
        var (created, path) = await second;
        Assert.Multiple(() =>
        {
            Assert.That(created, Is.True);
            Assert.That(attempts, Is.EqualTo(2));
            Assert.That(File.Exists(Path.Combine(path, "filesMap.txt")), Is.True);
        });
        await lookup;
    }

    [Test]
    public async Task Import_RemovesIncompleteDirectoryBeforeRetry()
    {
        var (created, path) = await CreateService().ImportUserPackageAsync(_archive, "name", "hash");
        Assert.That(created, Is.True);
        File.Delete(Path.Combine(path, "filesMap.txt"));
        File.WriteAllText(Path.Combine(path, "stale"), "stale");

        var service = CreateService((_, destination, _, _) =>
        {
            Assert.That(Directory.Exists(destination), Is.False);
            Directory.CreateDirectory(destination);
            File.WriteAllText(Path.Combine(destination, "filesMap.txt"), "complete");
            return Task.CompletedTask;
        });

        Assert.That(await service.TryGetPackagePathAndUpdateUsageAsync("name", "hash"), Is.Null);
        var (retried, _) = await service.ImportUserPackageAsync(_archive, "name", "hash");
        Assert.That(retried, Is.True);
    }

    [TestCase("")]
    [TestCase("truncated")]
    [TestCase("content.xml:content.xml:7\n")]
    public async Task Import_RebuildsLegacyMapWithoutCompletionMarker(string legacyMap)
    {
        var service = CreateService();
        var (_, path) = await service.ImportUserPackageAsync(_archive, "name", "hash");
        File.Delete(Path.Combine(path, ".complete"));
        File.WriteAllText(Path.Combine(path, "filesMap.txt"), legacyMap);
        File.WriteAllText(Path.Combine(path, "stale"), "stale");

        Assert.That(await service.TryGetPackagePathAndUpdateUsageAsync("name", "hash"), Is.Null);
        var (created, rebuiltPath) = await service.ImportUserPackageAsync(_archive, "name", "hash");

        Assert.Multiple(() =>
        {
            Assert.That(created, Is.True);
            Assert.That(rebuiltPath, Is.EqualTo(path));
            Assert.That(File.Exists(Path.Combine(path, "stale")), Is.False);
            Assert.That(File.Exists(Path.Combine(path, ".complete")), Is.True);
            Assert.That(File.ReadAllText(Path.Combine(path, "content.xml")), Is.EqualTo("content"));
        });
        Assert.That(await service.TryGetPackagePathAndUpdateUsageAsync("name", "hash"), Is.EqualTo(path));
    }

    [Test]
    public async Task Cleaner_WaitsForImportWithDotSegmentsAndRefreshesDirectoryMetadata()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Directory.CreateDirectory(Path.Combine(_root, "nested"));
        var options = new SIContentServiceOptions
        {
            ContentFolder = Path.Combine(_root, "nested", ".."),
            MaxPackageLifetime = TimeSpan.FromHours(1)
        };
        var service = CreateService(async (_, path, _, _) =>
        {
            Directory.CreateDirectory(path);
            Directory.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-1));
            started.SetResult();
            await release.Task;
            Directory.Delete(path, true);
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "filesMap.txt"), "complete");
        }, options);

        var import = service.ImportUserPackageAsync(_archive, "name", "hash");
        await started.Task;
        var cleaner = service.ClearOldPackagesAsync(CancellationToken.None);
        try
        {
            Assert.That(cleaner.IsCompleted, Is.False, "Cleaner must wait for the import lock.");
        }
        finally
        {
            release.SetResult();
        }

        var (_, path) = await import;
        await cleaner;
        Assert.That(File.Exists(Path.Combine(path, "filesMap.txt")), Is.True);
    }

    private PackageService CreateService(
        Func<string, string, ExtractionOptions, CancellationToken, Task>? extract = null,
        SIContentServiceOptions? serviceOptions = null)
    {
        var options = Options.Create(serviceOptions ?? new SIContentServiceOptions { ContentFolder = _root });
        var metrics = new OtelMetrics(_services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>());
        return extract == null
            ? new PackageService(new TestStorage(), options, metrics, NullLogger<PackageService>.Instance)
            : new PackageService(new TestStorage(), options, metrics, NullLogger<PackageService>.Instance, extract);
    }

    private sealed class TestStorage : IStorageService
    {
        public bool CheckFreeSpace() => true;
        public bool IsFreeSpaceCritical() => false;
        public void ValidatePackageFile(string filePath, bool hasQualityControl) { }
    }

    private sealed class DiskFullException : IOException
    {
        public DiskFullException() => HResult = unchecked((int)0x80070000) | (OperatingSystem.IsWindows() ? 112 : 28);
    }
}
