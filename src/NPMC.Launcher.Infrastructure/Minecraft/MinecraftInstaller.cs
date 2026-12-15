using NPMC.Launcher.Core.Settings;
using NPMC.Launcher.Core.Mirrors;
using NPMC.Launcher.Core.Models;
using NPMC.Launcher.Core.Paths;
using NPMC.Launcher.Core.Rules;
using NPMC.Launcher.Infrastructure.Http;

namespace NPMC.Launcher.Infrastructure.Minecraft;

/// <summary>安装进度。界面拿去画进度条，命令行拿去打日志。</summary>
public sealed record MinecraftInstallProgress(
    string Stage,
    int Completed,
    int Total,
    long BytesDownloaded)
{
    public TimeSpan Elapsed { get; init; }
    public double BytesPerSecond { get; init; }
    public int Retries { get; init; }
    public int Reused { get; init; }
    public int ConcurrencyLimit { get; init; }
    public int Segments { get; init; }
    public long ResumedBytes { get; init; }
    public string? ActiveStages { get; init; }
    public string SourceReport { get; init; } = "";
    public bool IsFinal { get; init; }
    public bool Interrupted { get; init; }

    internal string StageName => Stage switch
    {
        "assets" => "资源对象", "libraries" => "依赖库", "assetIndex" => "资源索引",
        "client.jar" => "客户端", "log4j" => "日志配置", "natives" => "本地库",
        _ => Stage
    };

    public string Describe()
    {
        var name = ActiveStages ?? StageName;
        var count = ActiveStages is null && Total > 1 ? $" {Completed}/{Total}" : "";
        var speed = BytesPerSecond < 1048576
            ? $"{BytesPerSecond / 1024:N1} KiB/s" : $"{BytesPerSecond / 1048576:N2} MiB/s";
        return $"{name}{count}  {BytesDownloaded / 1048576d:N2} MiB  {(IsFinal ? "平均 " : "")}{speed}"
             + $"  {Elapsed.TotalSeconds:N1} 秒  重试 {Retries} 次"
             + (ConcurrencyLimit > 0 ? $"  并发上限 {ConcurrencyLimit}" : "")
             + (Reused > 0 ? $"  复用 {Reused} 个" : "")
             + (Segments > 0 ? $"  分段 {Segments} 个" : "")
             + (ResumedBytes > 0 ? $"  续传节省 {ResumedBytes / 1048576d:N1} MiB" : "")
             + SourceReport
             + (Interrupted ? "（中断）" : "");
    }
}

/// <summary>安装结果。</summary>
public sealed record MinecraftInstallResult(
    int LibrariesDownloaded,
    int LibrariesSkipped,
    int MirrorHits,
    int OfficialHits,
    int AssetObjects,
    int AssetsDownloaded,
    long AssetBytes,
    IReadOnlyList<string> Failures)
{
    public int NativesExtracted { get; init; }
}

/// <summary>
/// 下载一个游戏版本：版本元数据就绪后并行获取客户端、依赖库、日志配置和资源，最后解压本地库。
///
/// 为什么抽成服务：这套顺序和"按资源类别回退镜像"的规则原先只写在命令行里，
/// 界面要复用就只能复制一遍；而复制之后，镜像规则一改就会出现两套行为。
///
/// 资源对象是**强制**下载的：缺了它们游戏能启动但没有字体、语言与声音，
/// 那不是"少个可选组件"，是根本没法玩。
/// </summary>
public sealed class MinecraftInstaller
{
    private readonly HttpFileDownloader _downloader;
    private readonly MirrorRouter _router;
    private readonly VersionManifestSource _source;
    private readonly int _concurrency;
    private readonly string? _cacheDirectory;

    public MinecraftInstaller(
        HttpFileDownloader downloader,
        MirrorRouter router,
        VersionManifestSource source,
        int concurrency = LauncherSettings.DefaultDownloadConcurrency,
        string? cacheDirectory = null)
    {
        _downloader = downloader;
        _router = router;
        _source = source;
        _cacheDirectory = cacheDirectory;
        _concurrency = concurrency is >= 1 and <= 64 ? concurrency : LauncherSettings.DefaultDownloadConcurrency;
    }

    /// <summary>可用版本列表（新的在前）。</summary>
    public async Task<IReadOnlyList<VersionManifestEntry>> GetVersionsAsync(
        CancellationToken cancellationToken = default)
    {
        var manifest = await _source.GetManifestAsync(ct: cancellationToken).ConfigureAwait(false);
        return manifest.Versions;
    }

    /// <summary>下载并解析版本 JSON（后续启动也要用到它）。</summary>
    public async Task<VersionJson> LoadVersionAsync(
        LauncherPaths paths,
        string versionId,
        CancellationToken cancellationToken = default)
    {
        var manifest = await _source.GetManifestAsync(ct: cancellationToken).ConfigureAwait(false);

        var entry = manifest.Find(versionId)
                    ?? throw new InvalidOperationException($"版本清单里没有 {versionId}");

        var jsonPath = paths.VersionJson(versionId);

        await _downloader
            .EnsureFromAsync(Candidates(entry.Url, ResourceKind.VersionMetadata), jsonPath, entry.Sha1, cancellationToken)
            .ConfigureAwait(false);

        return VersionJsonSerializer.Parse(await File.ReadAllTextAsync(jsonPath, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>执行安装。</summary>
    public async Task<MinecraftInstallResult> InstallAsync(
        LauncherPaths paths,
        string versionId,
        VersionJson version,
        IProgress<MinecraftInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var session = new GameDownloadSession(paths, _concurrency, _router.Settings.Source, _cacheDirectory);
        var downloader = _downloader.ForGame(session);
        var reports = progress is null ? null : new ParallelProgress(progress);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = linked.Token;
        var os = OsInfo.Current();
        var mirrorHits = 0;
        var officialHits = 0;
        var librariesDownloaded = 0;
        var effective = NativeVariants.SelectForArchitecture(
            version.Libraries.Where(lib => RuleEvaluator.IsAllowed(lib.Rules, os, FeatureSet.ForLaunch(true))).ToList(), os);
        var artifacts = effective.Select(lib => lib.Downloads?.Artifact).OfType<DownloadArtifact>()
            .Where(file => !string.IsNullOrEmpty(file.Url))
            .DistinctBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToList();
        AssetInstallResult? assets = null;

        async Task<bool> FetchAsync(InstallMonitor monitor, ResourceKind kind, string url, string path, string? hash, long size = 0)
        {
            var result = await monitor.Downloader.EnsureFromAsync(Candidates(url, kind), path, hash, ct, size)
                .ConfigureAwait(false);
            if (result.Downloaded)
            {
                if (IsMirrorUrl(result.Url)) Interlocked.Increment(ref mirrorHits);
                else Interlocked.Increment(ref officialHits);
            }
            return result.Downloaded;
        }

        async Task RunAsync(Func<InstallMonitor, Task> work)
        {
            using var monitor = new InstallMonitor(downloader, reports);
            try
            {
                await work(monitor).ConfigureAwait(false);
                monitor.Complete();
            }
            catch
            {
                linked.Cancel();
                throw;
            }
        }

        async Task ClientAsync(InstallMonitor monitor)
        {
            if (version.Downloads?.Client is not { } client) return;
            monitor.Begin("client.jar", 1);
            await FetchAsync(monitor, ResourceKind.ClientJar, client.Url, paths.ClientJar(versionId), client.Sha1, client.Size)
                .ConfigureAwait(false);
        }

        async Task LoggingAsync(InstallMonitor monitor)
        {
            if (version.Logging?.Client?.File is not { } file) return;
            monitor.Begin("log4j", 1);
            await FetchAsync(monitor, ResourceKind.LoggingConfig, file.Url, paths.LogConfigFile(file.Id), file.Sha1)
                .ConfigureAwait(false);
        }

        async Task LibrariesAsync(InstallMonitor monitor)
        {
            monitor.Begin("libraries", artifacts.Count);
            var done = 0;
            await Parallel.ForEachAsync(artifacts,
                new ParallelOptions { MaxDegreeOfParallelism = _concurrency, CancellationToken = ct },
                async (file, _) =>
                {
                    if (await FetchAsync(monitor, ResourceKind.Library, file.Url, paths.LibraryFile(file.Path), file.Sha1, file.Size)
                        .ConfigureAwait(false))
                        Interlocked.Increment(ref librariesDownloaded);
                    monitor.Update(Interlocked.Increment(ref done), artifacts.Count);
                }).ConfigureAwait(false);
        }

        async Task AssetsAsync(InstallMonitor monitor)
        {
            if (version.AssetIndex is not { } index) return;
            monitor.Begin("assetIndex", 1);
            await FetchAsync(monitor, ResourceKind.AssetIndex, index.Url, paths.AssetIndexFile(index.Id), index.Sha1)
                .ConfigureAwait(false);
            monitor.Begin("assets");
            assets = await new AssetInstaller(monitor.Downloader, _router)
                .InstallAsync(paths, index.Id, _concurrency, progress: monitor, ct: ct).ConfigureAwait(false);
        }

        await Task.WhenAll(RunAsync(ClientAsync), RunAsync(AssetsAsync), RunAsync(LoggingAsync), RunAsync(LibrariesAsync))
            .ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        // Legacy native extraction depends on library files being complete.
        using var nativesMonitor = new InstallMonitor(downloader, reports);
        nativesMonitor.Begin("natives");
        Directory.CreateDirectory(paths.NativesDir(versionId));
        var natives = await new NativesInstaller(nativesMonitor.Downloader)
            .EnsureAsync(paths, versionId, version, os, ct).ConfigureAwait(false);
        nativesMonitor.Complete();
        var failures = new List<string>(natives.Failures);
        if (assets is not null) failures.AddRange(assets.Failures);
        return new MinecraftInstallResult(librariesDownloaded, effective.Count - librariesDownloaded,
            mirrorHits, officialHits, assets?.Total ?? 0, assets?.Downloaded ?? 0,
            assets?.BytesDownloaded ?? 0, failures) { NativesExtracted = natives.Extracted };
    }

    // Preserve individual final reports for the log, but keep one stable progress line during overlap.
    private sealed class ParallelProgress(IProgress<MinecraftInstallProgress> target) : IProgress<MinecraftInstallProgress>
    {
        private readonly Dictionary<string, MinecraftInstallProgress> _stages = new();
        private readonly System.Diagnostics.Stopwatch _elapsed = System.Diagnostics.Stopwatch.StartNew();
        private TimeSpan _last;

        public void Report(MinecraftInstallProgress value)
        {
            lock (_stages)
            {
                _stages[value.Stage] = value;
                if (value.IsFinal) target.Report(value);

                // Each worker samples independently. Coalesce their ticks for the UI.
                var now = _elapsed.Elapsed;
                if (!value.IsFinal && value.Elapsed > TimeSpan.Zero && now - _last < TimeSpan.FromMilliseconds(200)) return;
                var active = _stages.Values.Where(p => !p.IsFinal).ToArray();
                if (active.Length == 0) return;
                _last = now;
                var main = active.MaxBy(p => p.Total)!;
                target.Report(main with
                {
                    ActiveStages = string.Join(" + ", active.Select(p =>
                        p.Total > 1 ? $"{p.StageName} {p.Completed}/{p.Total}" : p.StageName)),
                    BytesDownloaded = _stages.Values.Sum(p => p.BytesDownloaded),
                    BytesPerSecond = active.Sum(p => p.BytesPerSecond),
                    Retries = _stages.Values.Sum(p => p.Retries),
                    Reused = _stages.Values.Sum(p => p.Reused),
                    Segments = _stages.Values.Sum(p => p.Segments),
                    ResumedBytes = _stages.Values.Sum(p => p.ResumedBytes),
                    ConcurrencyLimit = value.ConcurrencyLimit,
                    Elapsed = now
                });
            }
        }
    }

    private IReadOnlyList<string> Candidates(string url, ResourceKind kind)
        => _router.Resolve(url, kind).Select(target => target.Url).ToList();

    private bool IsMirrorUrl(string url)
        => url.StartsWith(_router.Settings.BmclapiBaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
}
