using System.Net;
using NPMC.Launcher.Infrastructure.Translation;
using Xunit;

namespace NPMC.Launcher.Core.Tests;

public sealed class TranslationFallbackTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("npmc-translation-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Handler(Func<int, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public int Count { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(reply(++Count));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static HttpResponseMessage Success(string text) =>
        new(HttpStatusCode.OK) { Content = new StringContent($"[[[\"{text}\"]]]") };

    [Fact]
    public async Task TransientFailureDoesNotPoisonTheSameDescription()
    {
        var handler = new Handler(n => n <= 4 ? new(HttpStatusCode.ServiceUnavailable) : Success("译文"));
        using var http = new HttpClient(handler);
        var client = new TranslationClient(http, _root);
        Assert.Null(await client.TranslateAsync("Example", "zh-CN"));
        Assert.False(client.TryGetCached("Example", "zh-CN", out _));
        Assert.Equal("译文", await client.TranslateAsync("Example", "zh-CN"));
        Assert.Equal("译文", await client.TranslateAsync("Example", "zh-CN"));
        Assert.Equal(5, handler.Count);
    }

    [Fact]
    public async Task PartialTranslationCanBeRetriedAndOnlyCompleteTextPersists()
    {
        var body = new string('a', 890) + " second paragraph";
        var handler = new Handler(n => n switch
        {
            1 or 6 => Success("第一段"),
            7 => Success("第二段"),
            _ => new(HttpStatusCode.ServiceUnavailable)
        });
        using var http = new HttpClient(handler);
        var client = new TranslationClient(http, _root);
        Assert.Contains("后文未翻译", await client.TranslateAsync(body, "zh-CN"));
        Assert.False(client.TryGetCached(body, "zh-CN", out _));
        Assert.Equal("第一段 第二段", await client.TranslateAsync(body, "zh-CN"));
        Assert.True(new TranslationClient(http, _root).TryGetCached(body, "zh-CN", out var saved));
        Assert.Equal("第一段 第二段", saved);
    }

    [Fact]
    public async Task MyMemoryInterruptedSubrequestDoesNotPersistTruncatedText()
    {
        var body = new string('a', 400) + " " + new string('b', 100);
        var handler = new Handler(n => n == 4
            ? new(HttpStatusCode.OK) { Content = new StringContent("""{"responseData":{"translatedText":"片段"}}""") }
            : new(HttpStatusCode.ServiceUnavailable));
        using var http = new HttpClient(handler);
        var client = new TranslationClient(http, _root);
        Assert.Null(await client.TranslateAsync(body, "zh-CN"));
        Assert.False(new TranslationClient(http, _root).TryGetCached(body, "zh-CN", out _));
    }

    [Fact]
    public async Task AllRateLimitedEndpointsPauseIncludingBingPage()
    {
        var handler = new Handler(n => n <= 4 ? new(HttpStatusCode.TooManyRequests) : Success("恢复"));
        using var http = new HttpClient(handler);
        var clock = new Clock();
        var client = new TranslationClient(http, _root, clock: clock);
        Assert.Null(await client.TranslateAsync("Example", "zh-CN"));
        Assert.True(client.IsCoolingDown);
        Assert.Null(await client.TranslateAsync("Another", "zh-CN"));
        Assert.Equal(4, handler.Count);
        clock.Now = clock.Now.AddMinutes(10);
        Assert.False(client.IsCoolingDown);
        Assert.Equal("恢复", await client.TranslateAsync("Example", "zh-CN"));
        Assert.Equal(5, handler.Count);
    }

    [Theory]
    [InlineData("[\"译文\",\"en\"]")]
    [InlineData("[[\"译文\",\"en\"]]")]
    public async Task TimeoutFallsBackWithoutAppendingLanguageCode(string json)
    {
        var handler = new Handler(n => n switch
        {
            1 => throw new TaskCanceledException("timeout"),
            2 => new(HttpStatusCode.Forbidden),
            _ => new(HttpStatusCode.OK) { Content = new StringContent(json) }
        });
        using var http = new HttpClient(handler);
        var client = new TranslationClient(http, _root);
        Assert.Equal("译文", await client.TranslateAsync("Example", "zh-CN"));
        Assert.Equal(3, handler.Count);
    }

    [Fact]
    public async Task CallerCancellationStopsFallback()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new Handler(_ =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        });
        using var http = new HttpClient(handler);
        var client = new TranslationClient(http, _root);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.TranslateAsync("Example", "zh-CN", cancellation.Token));
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task ChunkLimitDoesNotTurnPartialResultIntoACacheHit()
    {
        var body = string.Join(" ", Enumerable.Repeat(new string('a', 800), 7));
        var handler = new Handler(_ => Success("片段"));
        using var http = new HttpClient(handler);
        var client = new TranslationClient(http, _root);
        Assert.Contains("后文未翻译", await client.TranslateAsync(body, "zh-CN"));
        Assert.Equal(6, handler.Count);
        Assert.False(client.TryGetCached(body, "zh-CN", out _));
    }
}
