using System.Diagnostics;
using NPMC.Launcher.Infrastructure.Http;
using NPMC.Launcher.Infrastructure.Runtime;

namespace NPMC.Launcher.Infrastructure.Minecraft;

/// <summary>Workers only update counters. Sample incomplete transfers too, even during a stall.</summary>
public sealed class InstallMonitor : IProgress<AssetProgress>, IProgress<RuntimeProgress>, IDisposable
{
    private readonly object _sync = new();
    private readonly TransferCounters _traffic = new();
    private readonly IProgress<MinecraftInstallProgress>? _progress;
    private readonly Timer? _timer;
    private readonly Stopwatch _clock = new();
    private string? _stage;
    private int _total, _completed, _startRetries, _startReused;
    private long _startBytes, _lastBytes, _startResumed;
    private int _startSegments;
    private TimeSpan _lastTime;

    public HttpFileDownloader Downloader { get; }

    public InstallMonitor(HttpFileDownloader downloader, IProgress<MinecraftInstallProgress>? progress)
    {
        _progress = progress;
        Downloader = progress is null ? downloader : downloader.Track(_traffic);
        if (progress is not null)
            _timer = new Timer(_ => Sample(), null, 500, 500);
    }

    // Installers await all workers before switching stages.
    public void Begin(string stage, int total = 0)
    {
        lock (_sync)
        {
            End();
            _stage = stage;
            _completed = 0;
            _total = total;
            _startRetries = _traffic.Retries;
            _startSegments = _traffic.Segments;
            _startResumed = _traffic.Resumed;
            _startReused = _traffic.Reused;
            _lastBytes = _startBytes = _traffic.Bytes;
            _lastTime = TimeSpan.Zero;
            _clock.Restart();
            _progress?.Report(new MinecraftInstallProgress(stage, 0, total, 0) { ConcurrencyLimit = Downloader.ConnectionBudget });
        }
    }

    public void Report(AssetProgress value) => Update(value.Completed, value.Total);
    public void Report(RuntimeProgress value) => Update(value.Completed, value.Total);
    public void Update(int completed, int total)
    {
        lock (_sync)
        {
            _completed = Math.Max(_completed, completed);
            _total = total;
        }
    }

    private void Sample()
    {
        lock (_sync)
        {
            if (_stage is null || (_clock.Elapsed - _lastTime).TotalMilliseconds < 250) return;
            Publish(final: false, interrupted: false);
        }
    }

    private void Publish(bool final, bool interrupted)
    {
        var now = _clock.Elapsed;
        var bytes = _traffic.Bytes;
        var seconds = (final ? now : now - _lastTime).TotalSeconds;
        var delta = bytes - (final ? _startBytes : _lastBytes);
        var speed = seconds > 0 ? delta / seconds : 0;
        _progress?.Report(new MinecraftInstallProgress(_stage!, _completed, _total, bytes - _startBytes)
        {
            ConcurrencyLimit = Downloader.ConnectionBudget, Segments = _traffic.Segments - _startSegments,
            ResumedBytes = _traffic.Resumed - _startResumed,
            Elapsed = now, BytesPerSecond = speed, Retries = _traffic.Retries - _startRetries,
            SourceReport = final ? _traffic.TakeSourceReport() : "",
            IsFinal = final, Interrupted = interrupted, Reused = _traffic.Reused - _startReused
        });
        _lastBytes = bytes;
        _lastTime = now;
    }

    private void End(bool interrupted = false)
    {
        if (_stage is null) return;
        if (!interrupted && _total == 1) _completed = 1;
        Publish(final: true, interrupted);
        _stage = null;
    }

    public void Complete()
    {
        lock (_sync) End();
    }

    public void Dispose()
    {
        _timer?.Dispose();
        lock (_sync) End(interrupted: true);
    }
}
