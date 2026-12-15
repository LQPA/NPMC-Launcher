using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using NPMC.Launcher.Core.Mirrors;
using NPMC.Launcher.Core.Paths;
using NPMC.Launcher.Infrastructure.Http;
using NPMC.Launcher.Infrastructure.Minecraft;
using Xunit;

namespace NPMC.Launcher.Core.Tests;

public sealed class DownloadOptimizationTests : IDisposable
{
    private readonly LauncherPaths _paths = new(Directory.CreateTempSubdirectory().FullName);
    private static readonly byte[] Data = CreateData();
    private static readonly string Hash = Convert.ToHexString(SHA1.HashData(Data));
    private static byte[] CreateData()
    {
        var bytes = new byte[8 * 1024 * 1024 + 123];
        new Random(264).NextBytes(bytes);
        return bytes;
    }
    public void Dispose() => Directory.Delete(_paths.Root, true);

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => send(request, ct);
    }

    private sealed class Clock : TimeProvider
    {
        public long Now;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Now;
    }

    [Fact]
    public void GateReducesPressureAndRestoresPermitsWithoutExceedingCeiling()
    {
        var clock = new Clock();
        using var gate = new AdaptiveRequestGate(8, clock);
        for (var i = 0; i < 8; i++) Assert.True(gate.TryAcquire());
        gate.Failure(new HttpRequestException(null, null, HttpStatusCode.NotFound));
        Assert.Equal(8, gate.Limit);
        gate.Failure(new HttpRequestException(null, null, HttpStatusCode.TooManyRequests));
        Assert.Equal(4, gate.Limit);
        for (var i = 0; i < 8; i++) gate.Release();
        for (var i = 0; i < 4; i++) Assert.True(gate.TryAcquire());
        Assert.False(gate.TryAcquire());
        for (var i = 0; i < 4; i++) gate.Release();
        clock.Now += 3;
        for (var i = 0; i < 3; i++) gate.Failure(new IOException());
        Assert.Equal(2, gate.Limit);
        for (var i = 0; i < 100; i++) { clock.Now++; gate.Success(); }
        Assert.Equal(8, gate.Limit);
        for (var i = 0; i < 8; i++) Assert.True(gate.TryAcquire());
        Assert.False(gate.TryAcquire());
    }

    [Fact]
    public void SmartSwitchesOnRealPerformanceAndRechecksTheSlowerSource()
    {
        var policy = new SmartSourcePolicy(1, new Clock());
        Assert.Equal(1, policy.Choose());
        for (int i = 0; i < 4; i++)
        {
            policy.Record(0, 65536, 100, null);
            policy.Record(1, 65536, 50, null);
        }
        Assert.Equal(1, policy.Choose());
        for (int i = 0; i < 5; i++) policy.Record(1, 65536, 400, null);
        Assert.Equal(63, Enumerable.Range(0, 64).Count(_ => policy.Choose() == 0));
    }

    [Fact]
    public void SmartIsolatesFailuresAndAllowsOneRecoveryAtATime()
    {
        var clock = new Clock();
        var policy = new SmartSourcePolicy(1, clock);
        for (int i = 1; i <= 3; i++)
            Assert.Equal(i == 3, policy.Record(1, 0, 50, new IOException()));
        clock.Now = 29;
        policy.Record(1, 1024, 30, null); // Late result must not end cooldown.
        Assert.All(Enumerable.Range(0, 64), _ => Assert.Equal(0, policy.Choose()));
        clock.Now++;
        Assert.Equal(1, Enumerable.Range(0, 64).AsParallel().Count(_ => policy.Choose() == 1));
        clock.Now++;
        policy.Record(1, 1024, 30, null);
        Assert.Contains(1, Enumerable.Range(0, 8).Select(_ => policy.Choose()));
        Assert.True(policy.Record(1, 0, 1, new HttpRequestException(null, null, HttpStatusCode.TooManyRequests)));
        Assert.All(Enumerable.Range(0, 64), _ => Assert.Equal(0, policy.Choose()));
    }

    [Fact]
    public async Task SmartKeepsCompletePartsWhenMirrorRejectsLaterRanges()
    {
        using var session = new GameDownloadSession(_paths, 2, DownloadSource.Smart, null);
        var traffic = new TransferCounters();
        var official = new ConcurrentBag<long>();
        using var http = new HttpClient(new Handler(async (request, ct) =>
        {
            var range = request.Headers.Range!.Ranges.Single();
            var mirror = request.RequestUri!.Host == "mirror.invalid";
            if (range.To == 32767)
            {
                if (!mirror) await Task.Delay(2000, ct);
                return RangeResponse(request);
            }
            if (!mirror) official.Add(range.From!.Value);
            else if (range.From > 0) return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
            return RangeResponse(request);
        }));
        var downloader = new HttpFileDownloader(http).ForGame(session).Track(traffic);
        var path = _paths.ClientJar("smart");
        await downloader.EnsureFromAsync(["https://official.invalid/file", "https://mirror.invalid/file"],
            path, Hash, default, Data.Length);
        Assert.DoesNotContain(0L, official);
        Assert.Equal(4, official.Count);
        Assert.Equal(2 * 1024 * 1024, traffic.Resumed);
        Assert.Equal(Data, await File.ReadAllBytesAsync(path));
        var summary = traffic.TakeSourceReport();
        Assert.Contains("官方", summary);
        Assert.Contains("BMCLAPI", summary);
        Assert.Contains("失败 1/1", summary);
        Assert.Empty(traffic.TakeSourceReport());
    }

    private static HttpResponseMessage RangeResponse(HttpRequestMessage request)
    {
        var range = Assert.Single(request.Headers.Range!.Ranges);
        var from = (int)range.From!.Value;
        var to = (int)range.To!.Value;
        var content = new ByteArrayContent(Data, from, to - from + 1);
        content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, Data.Length);
        return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
    }

    private async Task DownloadAsync(HttpClient http, int slots, CancellationToken ct = default)
    {
        using var session = new GameDownloadSession(_paths, slots, DownloadSource.Official, null);
        var downloader = new HttpFileDownloader(http).ForGame(session);
        await downloader.EnsureFromAsync(["https://example.invalid/large"], _paths.ClientJar("test"), Hash, ct, Data.Length);
    }

    [Fact]
    public async Task ResumeUsesCompletePartsAfterCancellationAndNeverExceedsBudget()
    {
        using var stop = new CancellationTokenSource();
        using var first = new HttpClient(new Handler((r, ct) =>
        {
            if (r.Headers.Range!.Ranges.Single().From > 0) stop.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(RangeResponse(r));
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DownloadAsync(first, 1, stop.Token));
        Assert.False(File.Exists(_paths.ClientJar("test")));
        Assert.Single(Directory.GetFiles(_paths.Root, "*.part", SearchOption.AllDirectories));
        var seen = new ConcurrentBag<long>();
        var active = 0;
        var parallel = false;
        using var second = new HttpClient(new Handler(async (r, ct) =>
        {
            seen.Add(r.Headers.Range!.Ranges.Single().From!.Value);
            var current = Interlocked.Increment(ref active);
            Assert.InRange(current, 1, 2);
            if (current == 2) parallel = true;
            await Task.Delay(25, ct);
            Interlocked.Decrement(ref active);
            return RangeResponse(r);
        }));
        await DownloadAsync(second, 2);
        Assert.True(parallel);
        Assert.DoesNotContain(0L, seen);
        Assert.Equal(4, seen.Distinct().Count());
        Assert.Equal(Hash, Convert.ToHexString(SHA1.HashData(await File.ReadAllBytesAsync(_paths.ClientJar("test")))));
        Assert.Empty(Directory.GetFiles(_paths.Root, "*.part", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("ignored", 1)]
    [InlineData("bad-range", 2)]
    [InlineData("unsupported", 2)]
    public async Task RangeFallbackIsVerified(string mode, int expectedCalls)
    {
        int calls = 0;
        using var http = new HttpClient(new Handler((r, _) =>
        {
            calls++;
            if (r.Headers.Range is not null)
            {
                if (mode == "unsupported") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
                if (mode == "bad-range") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
                    { Content = new ByteArrayContent([1]) });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Data) });
        }));
        await DownloadAsync(http, 2);
        Assert.Equal(expectedCalls, calls);
        Assert.Equal(Hash, Convert.ToHexString(SHA1.HashData(await File.ReadAllBytesAsync(_paths.ClientJar("test")))));
    }

    [Fact]
    public async Task DamagedPartTriggersCleanVerifiedDownload()
    {
        var full = 0;
        using var http = new HttpClient(new Handler((r, _) =>
        {
            if (r.Headers.Range is null)
            {
                full++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Data) });
            }
            var response = RangeResponse(r);
            if (r.Headers.Range.Ranges.Single().From == 0)
            {
                var range = response.Content.Headers.ContentRange;
                response.Content = new ByteArrayContent(new byte[response.Content.Headers.ContentLength!.Value]);
                response.Content.Headers.ContentRange = range;
            }
            return Task.FromResult(response);
        }));
        await DownloadAsync(http, 3);
        Assert.Equal(1, full);
        Assert.Empty(Directory.GetFiles(_paths.Root, "*.part", SearchOption.AllDirectories));
        Assert.Equal(Hash, Convert.ToHexString(SHA1.HashData(await File.ReadAllBytesAsync(_paths.ClientJar("test")))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoaderDependenciesAreDeduplicatedParallelAndCached(bool fabric)
    {
        var profile = JsonSerializer.Serialize(new
        {
            id = "loader-test",
            libraries = new[] { "one", "two", "one", "three" }.Select(n =>
                new { name = $"example:{n}:1", url = "https://example.invalid/" })
        });
        int active = 0, calls = 0;
        bool parallel = false;
        using var http = new HttpClient(new Handler(async (req, ct) =>
        {
            if (req.RequestUri!.Host != "example.invalid")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(req.RequestUri.AbsolutePath.EndsWith("profile/json")
                        ? profile : """[{"loader":{"version":"0.20.1","stable":true}}]""")
                };
            Interlocked.Increment(ref calls);
            var current = Interlocked.Increment(ref active);
            Assert.InRange(current, 1, 2);
            if (current == 2) parallel = true;
            await Task.Delay(25, ct);
            Interlocked.Decrement(ref active);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) };
        }));
        var downloader = new HttpFileDownloader(http);
        Task<FabricInstallResult> Install() => fabric
            ? new FabricLoaderInstaller(http).InstallAsync(_paths, "test", "0.20.1", downloader, concurrency: 2)
            : new QuiltLoaderInstaller(http).InstallAsync(_paths, "test", "0.20.1", downloader, concurrency: 2);
        Assert.Equal(3, (await Install()).LibrariesDownloaded);
        Assert.True(parallel);
        Assert.Equal(3, (await Install()).LibrariesSkipped);
        Assert.Equal(3, calls);
        Assert.True(File.Exists(_paths.VersionJson("loader-test")));
    }
}
