namespace NPMC.Launcher.Infrastructure.Http;

// Per installation, never shared by independent tasks using the same HttpClient.
internal sealed class TransferCounters
{
    private sealed class SourceTotals
    {
        public long Bytes;
        public double Milliseconds;
        public int Attempts, Failed, Disabled;
    }

    private readonly SourceTotals[] _sources = [new(), new()];

    public void RecordSource(int index, long bytes, double milliseconds, bool failed, bool disabled)
    {
        lock (_sources)
        {
            var source = _sources[index];
            source.Attempts++;
            source.Bytes += bytes;
            source.Milliseconds += milliseconds;
            if (failed) source.Failed++;
            if (disabled) source.Disabled++;
        }
    }

    public string TakeSourceReport()
    {
        lock (_sources)
        {
            var report = "";
            for (int i = 0; i < _sources.Length; i++)
            {
                var s = _sources[i];
                if (s.Attempts == 0) continue;
                var speed = s.Bytes / 1024d * 1000 / Math.Max(1, s.Milliseconds);
                report += $"  {(i == 0 ? "官方" : "BMCLAPI")} {s.Bytes / 1048576d:N2} MiB"
                    + $" 单任务平均 {speed:N1} KiB/s 失败 {s.Failed}/{s.Attempts} 冷却 {s.Disabled} 次";
                _sources[i] = new();
            }
            return report;
        }
    }

    private long _bytes, _resumed;
    private int _segments;
    public long Resumed => Interlocked.Read(ref _resumed);
    public int Segments => Volatile.Read(ref _segments);
    public void Assembled(int segments, long resumed)
    {
        Interlocked.Add(ref _segments, segments);
        Interlocked.Add(ref _resumed, resumed);
    }
    private int _retries, _reused;
    public int Reused => Volatile.Read(ref _reused);
    public void Reuse() => Interlocked.Increment(ref _reused);
    public long Bytes => Interlocked.Read(ref _bytes);
    public int Retries => Volatile.Read(ref _retries);
    public void AddBytes(int count) => Interlocked.Add(ref _bytes, count);
    public void Retry() => Interlocked.Increment(ref _retries);
}
