using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using NPMC.Launcher.Core.Settings;

namespace NPMC.Launcher.Infrastructure.Http;

/// <summary>一次失败的下载尝试。</summary>
public sealed record DownloadAttempt(string Url, string Error);

/// <summary>下载结果。Url 是实际成功的地址；跳过已存在时为空字符串。</summary>
public sealed record DownloadOutcome(bool Downloaded, string Url, IReadOnlyList<DownloadAttempt> Attempts);

/// <summary>
/// 带 SHA1 校验、原子落盘、候选地址回退的下载器。
///
/// 设计要点（都是实测踩出来的）：
///   - 原子写入：先写 .tmp 再 File.Move(overwrite)，避免半截文件被当成"已安装"
///   - 已存在且 SHA1 匹配直接跳过；大文件可复用已完整写入的分段
///   - 游戏文件优先切换备用源，其他下载按顺序尝试：镜像入口会 302 到带过期签名的节点，任何一跳失败都要能退回下一个候选
///   - 显式 User-Agent：Modrinth 等 API 依赖它做限流归属
/// </summary>
public sealed partial class HttpFileDownloader
{
    private readonly HttpClient _http;

    private readonly TransferCounters? _counters;
    private readonly GameDownloadSession? _session;

    public HttpFileDownloader(HttpClient http) => _http = http;

    internal int ConnectionBudget => _session?.Slots.Limit ?? 0;

    internal HttpFileDownloader Track(TransferCounters counters) =>
        new HttpFileDownloader(_http, counters, _session);

    internal HttpFileDownloader ForGame(GameDownloadSession session) => new(_http, _counters, session);

    private HttpFileDownloader(HttpClient http, TransferCounters? counters, GameDownloadSession? session) : this(http)
    {
        _counters = counters;
        _session = session;
    }

    /// <summary>
    /// 建共享 HttpClient。传 settings 时套用代理与超时 —— 这两项只能在建客户端时设定，
    /// 因此界面上改成"重启后生效"。
    /// </summary>
    public static HttpClient CreateClient(LauncherSettings? settings = null)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            MaxConnectionsPerServer = settings?.DownloadConcurrency ?? LauncherSettings.DefaultDownloadConcurrency,
        };

        // 代理写错时宁可直连，也不要让整个启动器发不出请求
        if (settings?.HttpProxy is { Length: > 0 } proxy
            && Uri.TryCreate(proxy.Trim(), UriKind.Absolute, out var proxyUri))
        {
            handler.Proxy = new WebProxy(proxyUri);
            handler.UseProxy = true;
        }

        var seconds = settings is { HttpTimeoutSeconds: > 0 } configured
            ? configured.HttpTimeoutSeconds
            : 600;

        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(seconds) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(DefaultUserAgent);
        return client;
    }

    private const string DefaultUserAgent = "NPMC-Launcher/0.1 (github.com/LQPA/NPMC-Launcher)";

    /// <summary>单地址便捷重载。</summary>
    public async Task<bool> EnsureAsync(string url, string destPath, string? sha1, CancellationToken ct = default)
        => (await EnsureFromAsync(new[] { url }, destPath, sha1, ct).ConfigureAwait(false)).Downloaded;

    /// <summary>
    /// 依次尝试候选地址，第一个成功的即落盘。
    /// 返回 Downloaded=false 表示本地文件已存在且校验通过、本次没有下载。
    /// 全部失败时抛 <see cref="InvalidOperationException"/>，消息里带每个候选的失败原因。
    /// </summary>
    public async Task<DownloadOutcome> EnsureFromAsync(
        IReadOnlyList<string> candidateUrls,
        string destPath,
        string? sha1,
        CancellationToken ct = default,
        long expectedSize = 0)
    {
        if (candidateUrls.Count == 0)
            throw new ArgumentException("至少需要一个候选地址。", nameof(candidateUrls));

        var directory = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        if (File.Exists(destPath) &&
            (string.IsNullOrEmpty(sha1) || await MatchesSha1Async(destPath, sha1, ct).ConfigureAwait(false)))
        {
            return new DownloadOutcome(false, string.Empty, Array.Empty<DownloadAttempt>());
        }

        ct.ThrowIfCancellationRequested();
        SmartSourcePolicy? policy = null;
        var tempPath = Path.Combine(directory ?? "", $".npmc-{Guid.NewGuid():N}.tmp");
        if (_session is not null && sha1 is { Length: 40 } && sha1.All(Uri.IsHexDigit))
        {
            if (await TryReuseAsync(destPath, tempPath, sha1, ct).ConfigureAwait(false))
            {
                _counters?.Reuse();
                return new DownloadOutcome(false, string.Empty, Array.Empty<DownloadAttempt>());
            }
            if (_session.Smart && candidateUrls.Count > 1)
            {
                if (candidateUrls.Count == 2 && Uri.TryCreate(candidateUrls[1], UriKind.Absolute, out var mirror)
                    && mirror.Scheme == Uri.UriSchemeHttps)
                    policy = await _session.PolicyAsync(_http, candidateUrls, ct).ConfigureAwait(false);
                else candidateUrls = new[] { candidateUrls[0] };
            }
        }
        else if (_session?.Smart == true && candidateUrls.Count > 1)
        {
            // Unverified files must not be sourced from the automatic mirror.
            candidateUrls = new[] { candidateUrls[0] };
        }

        var attempts = new List<DownloadAttempt>();
        var failures = new Dictionary<string, string>();
        var pending = new LinkedList<(string Url, int Attempt)>(candidateUrls.Select(url => (url, 1)));
        var requests = 0;
        var segmented = _session is not null && expectedSize is >= 8 * 1024 * 1024 and <= 16L * 1024 * 1024 * 1024
            && sha1 is { Length: 40 } && sha1.All(Uri.IsHexDigit);
        while (pending.First is { } next)
        {
            var (url, attempt) = next.Value;
            pending.RemoveFirst();
            ct.ThrowIfCancellationRequested();
            if (attempt > 1)
                await Task.Delay(200 * (attempt - 1) + Random.Shared.Next(100), ct).ConfigureAwait(false);

            if (_session is not null) await _session.Slots.WaitAsync(ct).ConfigureAwait(false);
            SourceAttempt? sample = null;
            try
            {
                if (policy is not null)
                {
                    if (requests == 0 && policy.Choose() == 1)
                    {
                        pending.Clear();
                        pending.AddLast((candidateUrls[0], 1));
                        url = candidateUrls[1];
                    }
                    sample = new SourceAttempt(policy, url == candidateUrls[0] ? 0 : 1, _counters);
                }
                if (requests++ > 0) _counters?.Retry();
                if (!segmented || !await TryRangesAsync(url, destPath, tempPath, sha1!, expectedSize, ct, sample, requests == 1).ConfigureAwait(false))
                    await DownloadOnceAsync(url, destPath, tempPath, sha1, ct, sample).ConfigureAwait(false);
                _session?.Slots.Success();
                sample?.Finish(null);
                return new DownloadOutcome(true, url, attempts);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                sample?.Finish(ex);
                _session?.Slots.Failure(ex);
                if (ex is InvalidDataException) segmented = false;
                failures[url] = ex.Message;
                if (_session is not null) attempts.Add(new DownloadAttempt(url, ex.Message));
                var max = _session is null ? MaxAttemptsPerCandidate : 3;
                if (!IsPermanentFailure(ex) && attempt < max && (_session is null || requests < 3))
                {
                    if (_session is null) pending.AddFirst((url, attempt + 1));
                    else pending.AddLast((url, attempt + 1));
                }
                else if (_session is null) attempts.Add(new DownloadAttempt(url, ex.Message));
            }
            finally
            {
                _session?.Slots.Release();
                TryDelete(tempPath);
            }
            if (_session is not null && requests >= 3) break;
        }

        var detail = string.Join(" | ", failures.Select(entry => $"{entry.Key} → {entry.Value}"));
        throw new InvalidOperationException($"全部 {candidateUrls.Count} 个候选地址都失败：{detail}");
    }

    public async Task<string> GetStringAsync(string url, CancellationToken ct = default) =>
        await _http.GetStringAsync(url, ct).ConfigureAwait(false);

    /// <summary>
    /// 每个候选地址最多尝试的次数。
    /// 实测 BMCLAPI 的每次请求会随机分配分发节点，其中一部分节点 TLS 握手会失败，
    /// 因此"同一个地址再试一次"往往就能成功 —— 这是把镜像成功率从约 90% 提到接近 100% 的关键。
    /// </summary>
    private const int MaxAttemptsPerCandidate = 2;

    private async Task DownloadOnceAsync(
        string url, string destPath, string tempPath, string? sha1, CancellationToken ct, SourceAttempt? sample)
    {
        // A healthy long download may run indefinitely. Bound only the header wait and gaps between reads.
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeout = TimeSpan.FromSeconds(_session is null ? 60 : 15);
        // Cold DNS/TLS and a burst of new connections can take longer than a mid-stream read.
        idle.CancelAfter(_session is null ? _http.Timeout : TimeSpan.FromSeconds(30));
        try
        {
            await using var source = await _http.GetStreamAsync(url, idle.Token).ConfigureAwait(false);
            await CopyVerifiedAsync(source, tempPath, sha1, idle, timeout, ct, sample: sample).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new IOException("等待下载响应或数据超时", ex);
        }
        ct.ThrowIfCancellationRequested();
        File.Move(tempPath, destPath, overwrite: true);
    }

    private async Task<bool> TryReuseAsync(string destination, string tempPath, string sha1, CancellationToken ct)
    {
        try
        {
            var candidate = _session!.CacheFile(destination);
            if (candidate is null || !File.Exists(candidate)) return false;
            await using (var source = File.OpenRead(candidate))
                await CopyVerifiedAsync(source, tempPath, sha1, null, default, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(tempPath, destination, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // The external directory is optional and read-only. Corrupt or missing entries are cache misses.
            return false;
        }
        finally { TryDelete(tempPath); }
    }

    private async Task CopyVerifiedAsync(Stream source, string tempPath, string? sha1,
        CancellationTokenSource? idle, TimeSpan timeout, CancellationToken ct, long? expected = null, SourceAttempt? sample = null)
    {
        using var hash = string.IsNullOrEmpty(sha1) ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        await using var target = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (true)
            {
                idle?.CancelAfter(timeout);
                var read = await source.ReadAsync(buffer.AsMemory(), idle?.Token ?? ct).ConfigureAwait(false);
                idle?.CancelAfter(Timeout.InfiniteTimeSpan);
                if (read == 0) break;
                if (expected is long limit && target.Position + read > limit) throw new InvalidDataException("分段长度超出预期");
                if (idle is not null) _counters?.AddBytes(read);
                sample?.Add(read);
                hash?.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
            if (expected is long length && target.Position != length) throw new IOException("下载提前结束");
            if (hash is not null && !Convert.ToHexString(hash.GetHashAndReset()).Equals(sha1, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("SHA1 校验失败");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    /// <summary>404 / 403 / 410 表示"这个地址就是没有"，重试无意义，直接换下一个候选。</summary>
    private static bool IsPermanentFailure(Exception exception) =>
        exception is HttpRequestException
        {
            StatusCode: HttpStatusCode.NotFound
                or HttpStatusCode.Forbidden
                or HttpStatusCode.Gone
                or HttpStatusCode.TooManyRequests,
        };

    private static async Task<bool> MatchesSha1Async(string path, string expected, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA1.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 清理失败不影响结论
        }
    }
}
