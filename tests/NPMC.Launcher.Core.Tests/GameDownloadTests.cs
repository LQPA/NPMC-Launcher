using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using NPMC.Launcher.Core.Mirrors;
using NPMC.Launcher.Core.Models;
using NPMC.Launcher.Core.Paths;
using NPMC.Launcher.Core.Settings;
using NPMC.Launcher.Infrastructure.Http;
using NPMC.Launcher.Infrastructure.Minecraft;
using NPMC.Launcher.Infrastructure.Storage;
using Xunit;

namespace NPMC.Launcher.Core.Tests;

public sealed class GameDownloadTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private LauncherPaths Target => new(Path.Combine(_root, "target"));
    private LauncherPaths Cache => new(Path.Combine(_root, "source"));
    private static readonly byte[] Payload = [1, 2, 3, 4];
    private static readonly string Hash = Convert.ToHexString(SHA1.HashData(Payload));
    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload) };
    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => send(request, token);
    }

    private MinecraftInstaller Installer(HttpClient http, DownloadSource mode = DownloadSource.Official, int concurrency = 4)
    {
        var router = new MirrorRouter(new MirrorSettings { Source = mode, AllowFallback = false });
        var downloader = new HttpFileDownloader(http);
        return new MinecraftInstaller(downloader, router, VersionManifestSource.Create(router, downloader),
            concurrency, Cache.Root);
    }

    private static VersionJson Version(int libraries = 0) => new()
    {
        Downloads = new VersionDownloads
        {
            Client = new DownloadArtifact { Url = "https://piston-data.mojang.com/client.jar", Sha1 = Hash }
        },
        Libraries = Enumerable.Range(0, libraries).Select(n => new Library
        {
            Name = $"example:lib{n}:1", Downloads = new LibraryDownloads
            {
                Artifact = new DownloadArtifact
                {
                    Path = $"lib{n}.jar", Url = $"https://libraries.minecraft.net/lib{n}.jar", Sha1 = Hash
                }
            }
        }).ToList()
    };

    [Fact]
    public async Task ClientAndLibrariesOverlapWithinSharedBudget()
    {
        var entered = 0;
        var peak = 0;
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Handler(async (req, ct) =>
        {
            var active = Interlocked.Increment(ref entered);
            if (active > peak) peak = active;
            if (req.RequestUri!.Host == "libraries.minecraft.net") barrier.TrySetResult();
            await barrier.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
            await Task.Delay(20, ct);
            Interlocked.Decrement(ref entered);
            return Ok();
        }));
        var result = await Installer(http, concurrency: 2).InstallAsync(Target, "test", Version(8));
        Assert.Equal(2, peak);
        Assert.Equal(8, result.LibrariesDownloaded);
    }

    [Fact]
    public async Task ValidCacheSkipsProbesAndInvalidCacheIsNeverModified()
    {
        Directory.CreateDirectory(Cache.VersionDir("test"));
        await File.WriteAllBytesAsync(Cache.ClientJar("test"), Payload);
        Directory.CreateDirectory(Cache.Libraries);
        await File.WriteAllTextAsync(Cache.LibraryFile("lib0.jar"), "corrupt");
        var requests = new ConcurrentBag<string>();
        using var http = new HttpClient(new Handler((req, _) =>
        {
            requests.Add(req.RequestUri!.AbsolutePath);
            return Task.FromResult(Ok());
        }));
        var result = await Installer(http, DownloadSource.Smart).InstallAsync(Target, "test", Version(1));
        Assert.DoesNotContain(requests, path => path.Contains("client"));
        Assert.Equal(1, result.LibrariesDownloaded);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Target.ClientJar("test")));
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Target.LibraryFile("lib0.jar")));
        Assert.Equal("corrupt", await File.ReadAllTextAsync(Cache.LibraryFile("lib0.jar")));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task SmartProbesOncePerOriginAndFallsBackOnBadHash()
    {
        var probes = 0;
        var mirrorFiles = 0;
        using var http = new HttpClient(new Handler(async (req, ct) =>
        {
            var mirror = req.RequestUri!.Host == "bmclapi2.bangbang93.com";
            if (req.Headers.Range is not null)
            {
                Interlocked.Increment(ref probes);
                if (!mirror) await Task.Delay(TimeSpan.FromSeconds(2), ct);
                return Ok();
            }
            if (mirror)
            {
                Interlocked.Increment(ref mirrorFiles);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([9]) };
            }
            return Ok();
        }));
        var version = Version(8) with { Downloads = null };
        var result = await Installer(http, DownloadSource.Smart).InstallAsync(Target, "test", version);
        Assert.Equal(2, probes);
        Assert.InRange(mirrorFiles, 1, 4);
        Assert.Equal(8, result.OfficialHits);
        Assert.Empty(result.Failures);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(Target.LibraryFile("lib7.jar")));
    }

    [Fact]
    public async Task OfficialOnlyRetriesThreeTimesAndPreservesExistingFile()
    {
        var calls = 0;
        Directory.CreateDirectory(Target.VersionDir("test"));
        await File.WriteAllTextAsync(Target.ClientJar("test"), "old");
        using var http = new HttpClient(new Handler((req, _) =>
        {
            Assert.Null(req.Headers.Range);
            Assert.Equal("piston-data.mojang.com", req.RequestUri!.Host);
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0]) });
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Installer(http).InstallAsync(Target, "test", Version()));
        Assert.Equal(3, calls);
        Assert.Equal("old", await File.ReadAllTextAsync(Target.ClientJar("test")));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task CancellationStopsQueuedRequestsWithoutRetry()
    {
        using var stop = new CancellationTokenSource();
        var calls = 0;
        using var http = new HttpClient(new Handler((_, token) =>
        {
            Interlocked.Increment(ref calls);
            stop.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(Ok());
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Installer(http, concurrency: 1).InstallAsync(Target, "test", Version(6), cancellationToken: stop.Token));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task SmartAndLocalCacheRequireExplicitSelection()
    {
        var store = new JsonSettingsStore(Target);
        var defaults = await store.LoadAsync();
        Assert.Equal(DownloadSource.Official, defaults.PreferredSource);
        Assert.False(defaults.AllowSourceFallback);
        Assert.Null(defaults.GameCacheDirectory);
        await store.SaveAsync(defaults with { PreferredSource = DownloadSource.Smart, GameCacheDirectory = Cache.Root });
        var loaded = await store.LoadAsync();
        Assert.Equal(Cache.Root, loaded.GameCacheDirectory);
        var router = new MirrorRouter(loaded.ToMirrorSettings());
        Assert.Single(router.Resolve("https://piston-meta.mojang.com/list", ResourceKind.VersionManifest));
        Assert.Equal(2, router.Resolve("https://resources.download.minecraft.net/ab/hash", ResourceKind.AssetObject).Count);
    }
}
