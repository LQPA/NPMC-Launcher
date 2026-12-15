namespace NPMC.Launcher.Infrastructure.Http;

// One pair per official origin, scoped to this installation. Samples are real file
// attempts, including header latency. The initial probe is only a cold-start hint.
internal sealed class SmartSourcePolicy(int initial, TimeProvider clock)
{
    private sealed class Source
    {
        public int Samples, Failures;
        public double Milliseconds;
        public long? DisabledAt;
        public bool Recovering;
    }

    private readonly Source[] _sources = [new(), new()];
    private int _preferred = initial, _sequence;

    public int Choose()
    {
        lock (_sources)
        {
            var now = clock.GetTimestamp();
            for (int i = 0; i < 2; i++)
            {
                if (_sources[i].DisabledAt is not long start) continue;
                if (clock.GetElapsedTime(start, now).TotalSeconds >= 30)
                {
                    // Reserve just one recovery request even under high concurrency.
                    _sources[i].DisabledAt = now;
                    _sources[i].Recovering = true;
                    return i;
                }
            }
            if (_sources[1 - _preferred].DisabledAt.HasValue) return _preferred;
            if (_sources[_preferred].DisabledAt.HasValue) return 1 - _preferred;

            var official = _sources[0];
            var mirror = _sources[1];
            var n = _sequence++;
            // Limit exposure to a mirror that won a short probe but has no track record.
            if (mirror.Samples < 4 || official.Samples < 4)
            {
                if (n < 16) return n % 4 == (_preferred == 1 ? 0 : 3) ? 1 : 0;
                // Don't keep queuing requests on a source whose warm-up is still stalled.
                int ready = mirror.Samples > official.Samples ? 1 : 0;
                return n % 64 == 63 ? 1 - ready : ready;
            }

            // Require a meaningful advantage to switch. Occasionally sample the other
            // route with useful work so a slowdown doesn't stick for the entire install.
            if (_sources[1 - _preferred].Milliseconds < _sources[_preferred].Milliseconds * 0.8)
                _preferred = 1 - _preferred;
            return n % 64 == 63 ? 1 - _preferred : _preferred;
        }
    }

    public bool Record(int index, long bytes, double milliseconds, Exception? error)
    {
        lock (_sources)
        {
            var src = _sources[index];
            if (error is not null)
            {
                _preferred = 1 - index;
                if (++src.Failures < 3 && error is not InvalidDataException
                    && error is not HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests or System.Net.HttpStatusCode.ServiceUnavailable })
                    return false;
                var newlyDisabled = !src.DisabledAt.HasValue;
                src.DisabledAt = clock.GetTimestamp();
                src.Recovering = false;
                return newlyDisabled;
            }
            // Ignore late successes from the burst that triggered the cooldown.
            if (src.DisabledAt is long start && (!src.Recovering || clock.GetElapsedTime(start).TotalMilliseconds < milliseconds))
                return false;
            src.DisabledAt = null;
            src.Recovering = false;
            src.Failures = 0;
            // Approximate cost per 64 KiB with a small-file floor for request latency.
            var cost = Math.Max(1, milliseconds) / Math.Max(1, bytes / 65536d);
            src.Milliseconds = src.Samples++ == 0 ? cost : src.Milliseconds * 0.85 + cost * 0.15;
            return false;
        }
    }
}

internal sealed class SourceAttempt(SmartSourcePolicy policy, int index, TransferCounters? counters)
{
    private long _bytes;
    private readonly long _start = System.Diagnostics.Stopwatch.GetTimestamp();
    public void Add(int count) => Interlocked.Add(ref _bytes, count);
    public void Finish(Exception? error)
    {
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_start).TotalMilliseconds;
        var disabled = policy.Record(index, _bytes, elapsed, error);
        counters?.RecordSource(index, _bytes, elapsed, error != null, disabled);
    }
}
