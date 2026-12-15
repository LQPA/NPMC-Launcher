using System.Net;

namespace NPMC.Launcher.Infrastructure.Http;

/// <summary>Withhold permits on congestion, never cancel work that already owns a permit.</summary>
internal sealed class AdaptiveRequestGate : IDisposable
{
    private readonly SemaphoreSlim _slots;
    private readonly int _maximum;
    private readonly TimeProvider _time;
    private readonly object _sync = new();
    private int _held, _healthy, _errors, _limit;
    private long? _lastChange;
    private long _windowStart;

    internal AdaptiveRequestGate(int maximum, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _maximum = _limit = Math.Clamp(maximum, 1, 64);
        _slots = new(_maximum, _maximum);
    }

    internal int Limit => Volatile.Read(ref _limit);
    internal Task WaitAsync(CancellationToken ct) => _slots.WaitAsync(ct);
    internal bool TryAcquire() => _slots.Wait(0);

    internal void Release()
    {
        lock (_sync)
        {
            if (_held < _maximum - _limit) _held++;
            else _slots.Release();
        }
    }

    internal void Failure(Exception error)
    {
        if (error is not (HttpRequestException or IOException or OperationCanceledException)) return;
        var status = (error as HttpRequestException)?.StatusCode;
        var busy = status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;
        if (!busy && status is not null && (int)status < 500 && status != HttpStatusCode.RequestTimeout) return;
        lock (_sync)
        {
            _healthy = 0;
            var now = _time.GetTimestamp();
            if (_lastChange is long last && _time.GetElapsedTime(last, now).TotalSeconds < 2) return;
            if (_errors == 0 || _time.GetElapsedTime(_windowStart, now).TotalSeconds > 5)
            {
                _windowStart = now;
                _errors = 0;
            }
            if (!busy && ++_errors < 3) return;
            _errors = 0;
            _lastChange = now;
            _limit = Math.Max(1, _limit / 2);
            while (_held < _maximum - _limit && _slots.Wait(0)) _held++;
        }
    }

    internal void Success()
    {
        lock (_sync)
        {
            if (_limit >= _maximum || ++_healthy < _limit * 2) return;
            var now = _time.GetTimestamp();
            if (_lastChange is long last && _time.GetElapsedTime(last, now).TotalSeconds < 2) return;
            _healthy = _errors = 0;
            _lastChange = now;
            _limit = Math.Min(_maximum, _limit + Math.Max(1, _maximum / 8));
            var release = _held - (_maximum - _limit);
            if (release <= 0) return;
            _held -= release;
            _slots.Release(release);
        }
    }

    public void Dispose() => _slots.Dispose();
}
