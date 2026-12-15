using System.Collections.Concurrent;
using System.Net.Http.Headers;
using NPMC.Launcher.Core.Mirrors;
using NPMC.Launcher.Core.Paths;

namespace NPMC.Launcher.Infrastructure.Http;

/// <summary>One shared network budget and adaptive source selection per origin per installation.</summary>
internal sealed class GameDownloadSession(LauncherPaths paths, int concurrency, DownloadSource source,
    string? cacheDirectory) : IDisposable
{
    internal AdaptiveRequestGate Slots { get; } = new(concurrency);
    internal string RangeRoot { get; } = Path.Combine(paths.TempRoot, "ranges");
    private readonly ConcurrentDictionary<string, Lazy<Task<SmartSourcePolicy>>> _choices = new();
    internal bool Smart => source == DownloadSource.Smart;

    internal string? CacheFile(string destination)
    {
        if (string.IsNullOrWhiteSpace(cacheDirectory) || !Path.IsPathFullyQualified(cacheDirectory)) return null;
        var relative = Path.GetRelativePath(paths.SharedRoot, destination).Replace('\\', '/');
        if (!(relative.StartsWith("assets/", StringComparison.Ordinal) ||
              relative.StartsWith("libraries/", StringComparison.Ordinal) ||
              relative.StartsWith("versions/", StringComparison.Ordinal))) return null;
        var candidate = Path.GetFullPath(Path.Combine(cacheDirectory, relative));
        if (candidate.Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase)) return null;
        return candidate;
    }

    internal Task<SmartSourcePolicy> PolicyAsync(HttpClient http, IReadOnlyList<string> urls, CancellationToken ct)
    {
        var host = new Uri(urls[0]).Authority;
        return _choices.GetOrAdd(host, _ => new Lazy<Task<SmartSourcePolicy>>(async () =>
            new SmartSourcePolicy(await RaceAsync(http, urls, ct).ConfigureAwait(false), TimeProvider.System))).Value;
    }

    private async Task<int> RaceAsync(HttpClient http, IReadOnlyList<string> urls, CancellationToken ct)
    {
        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        race.CancelAfter(TimeSpan.FromSeconds(4));
        var official = ProbeAsync(http, urls[0], race.Token);
        var mirror = ProbeAsync(http, urls[1], race.Token);
        var first = await Task.WhenAny(official, mirror).ConfigureAwait(false);
        var success = await first.ConfigureAwait(false);
        if (success) race.Cancel();
        // Drain both before disposing the session or releasing waiting downloads.
        await Task.WhenAll(official, mirror).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return success ? (first == mirror ? 1 : 0) : (await mirror.ConfigureAwait(false) ? 1 : 0);
    }

    private async Task<bool> ProbeAsync(HttpClient http, string url, CancellationToken ct)
    {
        try
        {
            await Slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new RangeHeaderValue(0, 32767);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) return false;
                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var buffer = new byte[32768];
                var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, ct).ConfigureAwait(false);
                return count > 0;
            }
            finally { Slots.Release(); }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
        {
            return false;
        }
    }

    public void Dispose() => Slots.Dispose();
}
