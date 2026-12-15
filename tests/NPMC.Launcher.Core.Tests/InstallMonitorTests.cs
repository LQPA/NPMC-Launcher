using System.Collections.Concurrent;
using System.Net;
using NPMC.Launcher.Core.Mirrors;
using NPMC.Launcher.Core.Models;
using NPMC.Launcher.Core.Paths;
using NPMC.Launcher.Core.Settings;
using NPMC.Launcher.Infrastructure.Http;
using NPMC.Launcher.Infrastructure.Minecraft;
using Xunit;

namespace NPMC.Launcher.Core.Tests;

public sealed class InstallMonitorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Sink : IProgress<MinecraftInstallProgress>
    {
        public ConcurrentQueue<MinecraftInstallProgress> Events { get; } = new();
        public void Report(MinecraftInstallProgress value) => Events.Enqueue(value);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => send(request, token);
    }

    [Theory]
    [InlineData(0, 32)]
    [InlineData(65, 32)]
    [InlineData(1, 1)]
    [InlineData(12, 12)]
    [InlineData(64, 64)]
    public void SettingsKeepValidLimits(int value, int expected) =>
        Assert.Equal(expected, new LauncherSettings { DownloadConcurrency = value }.DownloadConcurrency);

    [Fact]
    public async Task CountsRetryAndFallbackButExcludesCachedFilesAndOtherDownloads()
    {
        var calls = 0;
        using var http = new HttpClient(new Handler((_, _) => Task.FromResult(
            Interlocked.Increment(ref calls) switch
            {
                1 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                2 => new HttpResponseMessage(HttpStatusCode.NotFound),
                _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[81920]) }
            })));
        var sink = new Sink();
        var downloader = new HttpFileDownloader(http);
        using var monitor = new InstallMonitor(downloader, sink);
        var paths = new LauncherPaths(_root);
        const string url = "https://example.invalid/a";
        monitor.Begin("client.jar", 1);
        await monitor.Downloader.EnsureFromAsync([url, url + "2"], paths.ClientJar("test"), null);
        await downloader.EnsureAsync(url, paths.ClientJar("unrelated"), null);
        monitor.Begin("libraries", 1);
        Assert.False(await monitor.Downloader.EnsureAsync(url, paths.ClientJar("test"), null));
        monitor.Complete();
        var stages = sink.Events.Where(p => p.IsFinal).ToArray();
        Assert.Equal(2, stages.Length);
        Assert.Equal(2, stages[0].Retries);
        Assert.Equal(81920, stages[0].BytesDownloaded);
        Assert.True(stages[0].BytesPerSecond > 0);
        Assert.Equal(0, stages[1].Retries);
        Assert.Equal(0, stages[1].BytesDownloaded);
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task DefaultInstallerStarts32LibraryDownloadsAndSkipsWarmCache()
    {
        var started = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Handler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref started) == 32) release.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
        }));
        var downloader = new HttpFileDownloader(http);
        var router = new MirrorRouter();
        var installer = new MinecraftInstaller(downloader, router, VersionManifestSource.Create(router, downloader));
        var version = new VersionJson
        {
            Libraries = Enumerable.Range(0, 32).Select(n => new Library
            {
                Name = $"example:library{n}:1",
                Downloads = new LibraryDownloads
                {
                    Artifact = new DownloadArtifact { Url = $"https://example.invalid/{n}", Path = $"{n}.jar" }
                }
            }).ToList()
        };
        var paths = new LauncherPaths(_root);
        var sink = new Sink();
        var cold = await installer.InstallAsync(paths, "test", version, sink);
        var warm = await installer.InstallAsync(paths, "test", version, sink);
        Assert.Equal(32, started);
        Assert.Equal(32, cold.LibrariesDownloaded);
        Assert.Equal(32, cold.OfficialHits);
        Assert.Equal(0, warm.LibrariesDownloaded);
        Assert.Equal(32, warm.LibrariesSkipped);
        var stages = sink.Events.Where(p => p.IsFinal && p.Stage == "libraries").ToArray();
        Assert.Equal(96, stages[0].BytesDownloaded);
        Assert.Equal(32, stages[0].Completed);
        Assert.Equal(0, stages[1].BytesDownloaded);
    }

    [Fact]
    public void DisposingAnIncompleteStageReportsInterruptionOnce()
    {
        using var http = new HttpClient();
        var sink = new Sink();
        using (var monitor = new InstallMonitor(new HttpFileDownloader(http), sink))
        {
            monitor.Begin("assets");
            monitor.Update(4, 10);
            monitor.Update(3, 10);
        }
        var final = Assert.Single(sink.Events.Where(p => p.IsFinal));
        Assert.True(final.Interrupted);
        Assert.Equal(4, final.Completed);
    }
}
