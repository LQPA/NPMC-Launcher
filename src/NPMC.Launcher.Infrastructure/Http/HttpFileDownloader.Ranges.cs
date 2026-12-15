using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace NPMC.Launcher.Infrastructure.Http;

public sealed partial class HttpFileDownloader
{
    private const int PartSize = 2 * 1024 * 1024;
    private const int MaxRangeWorkers = 4;

    // The caller already holds a permit. Extra workers borrow only immediately available
    // permits so that multiple large files cannot deadlock a saturated installation.
    private async Task<bool> TryRangesAsync(string url, string destination, string temp,
        string sha1, long size, CancellationToken ct, SourceAttempt? sample, bool firstAttempt)
    {
        var session = _session!;
        var folder = Path.Combine(session.RangeRoot, $"{sha1.ToLowerInvariant()}-{size}-{PartSize}");
        // Multiple launchers may use the same data root. Never merge or remove another writer's parts.
        using var lease = TryLockParts(folder);
        if (lease is null) return false;
        // A terminated process can leave an unfinished scratch file behind.
        foreach (var scratch in Directory.EnumerateFiles(folder, "*.tmp"))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(scratch), "N", out _))
                TryDelete(scratch);
        var count = (int)((size + PartSize - 1) / PartSize);
        string Part(int n) => Path.Combine(folder, $"{n}.part");
        long Length(int n) => Math.Min(PartSize, size - (long)n * PartSize);
        var missing = new List<int>();
        for (int n = 0; n < count; n++)
        {
            var file = new FileInfo(Part(n));
            if (!file.Exists || file.Length != Length(n)) missing.Add(n);
        }

        void ClearParts()
        {
            for (int n = 0; n < count; n++) TryDelete(Part(n));
            try { Directory.Delete(folder); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        async Task<bool> ReceiveAsync(int n, bool first, CancellationToken token)
        {
            var start = (long)n * PartSize;
            var end = start + Length(n) - 1;
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Range = new RangeHeaderValue(start, end);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if (first && response.StatusCode == HttpStatusCode.OK)
            {
                // Range ignored: keep the full response rather than issuing a second GET.
                await using var full = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                await CopyVerifiedAsync(full, temp, sha1, deadline, TimeSpan.FromSeconds(15), token, size, sample)
                    .ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                File.Move(temp, destination, true);
                return false;
            }
            if (response.StatusCode is HttpStatusCode.RequestedRangeNotSatisfiable or HttpStatusCode.BadRequest or HttpStatusCode.Forbidden)
                throw new InvalidDataException("文件源不支持分段");
            response.EnsureSuccessStatusCode();
            var range = response.Content.Headers.ContentRange;
            if (response.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes" ||
                range.From != start || range.To != end || range.Length != size ||
                (response.Content.Headers.ContentLength is long actual && actual != Length(n)))
                throw new InvalidDataException("下载分段范围与请求不一致");

            var scratch = Path.Combine(folder, $"{Guid.NewGuid():N}.tmp");
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                await CopyVerifiedAsync(stream, scratch, null, deadline, TimeSpan.FromSeconds(15), token, Length(n), sample)
                    .ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                File.Move(scratch, Part(n), true);
            }
            finally { TryDelete(scratch); }
            return true;
        }

        bool assembling = false;
        try
        {
            if (missing.Count > 0)
            {
                // Confirm 206 support once before starting parallel requests.
                if (!await ReceiveAsync(missing[0], true, ct).ConfigureAwait(false))
                {
                    ClearParts();
                    return true;
                }
                var next = 0;
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                async Task WorkerAsync(bool borrowed)
                {
                    try
                    {
                        while (true)
                        {
                            var position = Interlocked.Increment(ref next);
                            if (position >= missing.Count) return;
                            stop.Token.ThrowIfCancellationRequested();
                            await ReceiveAsync(missing[position], false, stop.Token).ConfigureAwait(false);
                        }
                    }
                    catch { stop.Cancel(); throw; }
                    finally { if (borrowed) session.Slots.Release(); }
                }

                var workers = new List<Task>();
                int limit = Math.Min(MaxRangeWorkers, missing.Count - 1);
                for (int n = 1; n < limit && session.Slots.TryAcquire(); n++)
                    workers.Add(WorkerAsync(true));
                workers.Add(WorkerAsync(false));
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            assembling = true;
            await AssembleAsync(temp, Enumerable.Range(0, count).Select(Part), sha1, size, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, destination, true);
            _counters?.Assembled(count, size - missing.Sum(Length));
            ClearParts();
            return true;
        }
        catch (InvalidDataException ex) when (!assembling && sample != null && firstAttempt)
        {
            // A bad range response doesn't invalidate previous complete parts. Try the
            // other source before falling back to a full GET. Assembly still checks SHA1.
            throw new IOException("当前下载源分段异常，尝试备用源", ex);
        }
        catch (InvalidDataException)
        {
            // A changed server, malformed response or damaged local part must never be published.
            _counters?.Retry();
            ClearParts();
            TryDelete(temp);
            return false;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new IOException("分段下载超时", ex);
        }
    }

    private static FileStream? TryLockParts(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            return new FileStream(folder + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None,
                1, FileOptions.DeleteOnClose);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A busy or unwritable checkpoint directory must not block ordinary downloads.
            return null;
        }
    }

    private static async Task AssembleAsync(string temp, IEnumerable<string> parts, string sha1, long size, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        await using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            foreach (var part in parts)
            {
                await using var input = File.OpenRead(part);
                int read;
                while ((read = await input.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }
            if (output.Position != size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(sha1, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("分段合并校验失败");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
