using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SIContentService.Configuration;
using SIContentService.Contract.Models;
using SIContentService.Contracts;
using SIContentService.EndpointDefinitions;
using SIContentService.Metrics;
using SIContentService.Middlewares;
using SIContentService.Services;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;

namespace SIContentService.UnitTests.Services;

internal sealed class PackageEndpointTests
{
    [TestCase(false, false, false)]
    [TestCase(true, false, false)]
    [TestCase(true, true, false)]
    [TestCase(false, false, true)]
    [TestCase(true, false, true)]
    [TestCase(true, true, true)]
    public async Task DiskFull_DeletesTemporaryZipAndPartialFiles(bool externalImport, bool failDownload, bool quota)
    {
        if (quota && !OperatingSystem.IsLinux())
        {
            Assert.Ignore("EDQUOT is tested on Linux.");
        }

        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(root);
        var source = Path.Combine(root, "source.zip");
        using (var zip = ZipFile.Open(source, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("content.xml").Open()))
        {
            writer.Write("content");
        }

        string? temporaryZip = null;
        string? extractedPath = null;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var options = new SIContentServiceOptions { ContentFolder = root };
        builder.Services.AddSingleton<IOptions<SIContentServiceOptions>>(Options.Create(options));
        builder.Services.AddSingleton<IStorageService, TestStorage>();
        builder.Services.AddSingleton<IAvatarService, AvatarService>();
        builder.Services.AddSingleton<IResourceDownloader>(new TestDownloader(source, target =>
        {
            if (failDownload)
            {
                temporaryZip = target;
                throw new DiskFullException(quota);
            }
        }));
        builder.Services.AddMetrics();
        builder.Services.AddSingleton<OtelMetrics>();
        builder.Services.AddSingleton<IPackageService>(services => new PackageService(
            services.GetRequiredService<IStorageService>(),
            Options.Create(options),
            services.GetRequiredService<OtelMetrics>(),
            services.GetRequiredService<ILogger<PackageService>>(),
            (zip, path, _, _) =>
            {
                temporaryZip = zip;
                extractedPath = path;
                Directory.CreateDirectory(path);
                File.WriteAllText(Path.Combine(path, "partial"), "partial");
                throw new DiskFullException(quota);
            }));

        await using var app = builder.Build();
        try
        {
            app.UseMiddleware<ErrorHandlingMiddleware>();
            app.DefineContentEndpoint(options);
            app.DefineImportEndpoint();
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            using var content = new MultipartFormDataContent();
            content.Add(new ByteArrayContent(await File.ReadAllBytesAsync(source)), "hash", "package.siq");

            using var response = externalImport
                ? await client.PutAsJsonAsync("/api/v1/import/packages", new ImportRequest(new Uri("https://example.com/package.siq")))
                : await client.PostAsync("/api/v1/content/packages", content);
            var error = await response.Content.ReadFromJsonAsync<SIContentServiceError>();

            Assert.Multiple(() =>
            {
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InsufficientStorage));
                Assert.That(error?.ErrorCode, Is.EqualTo(WellKnownSIContentServiceErrorCode.StorageFull));
                Assert.That(temporaryZip, Is.Not.Null);
                Assert.That(File.Exists(temporaryZip), Is.False);
                Assert.That(extractedPath, failDownload ? Is.Null : Is.Not.Null);
                Assert.That(Directory.Exists(extractedPath), Is.False);
                Assert.That(File.Exists(source), Is.True);
            });
        }
        finally
        {
            await app.StopAsync();
            Directory.Delete(root, true);
        }
    }

    private sealed class TestStorage : IStorageService
    {
        public bool CheckFreeSpace() => true;
        public bool IsFreeSpaceCritical() => false;
        public void ValidatePackageFile(string filePath, bool hasQualityControl) { }
    }

    private sealed class TestDownloader(string source, Action<string> afterCopy) : IResourceDownloader
    {
        public Task DownloadResourceAsync(Uri resourceUri, string targetPath, CancellationToken cancellationToken)
        {
            File.Copy(source, targetPath, true);
            afterCopy(targetPath);
            return Task.CompletedTask;
        }
    }

    private sealed class DiskFullException : IOException
    {
        public DiskFullException(bool quota) => HResult = unchecked((int)0x80070000) | (quota ? 122 : OperatingSystem.IsWindows() ? 112 : 28);
    }
}
