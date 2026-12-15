using NPMC.Launcher.Core.Mirrors;

namespace NPMC.Launcher.Core.Settings;

/// <summary>
/// 启动器的全局设置。实例级设置（内存/窗口/Java 覆盖）在 <see cref="Instances.InstanceSettings"/> 里。
/// 这里只放"整个启动器共享"的选项。
/// </summary>
public sealed record LauncherSettings
{
    /// <summary>首选下载源。未指定 --source 时生效。</summary>
    public DownloadSource PreferredSource { get; init; } = DownloadSource.Official;

    /// <summary>镜像基地址，可替换成自建或其他镜像。</summary>
    public string BmclapiBaseUrl { get; init; } = "https://bmclapi2.bangbang93.com";

    /// <summary>首选源失败时是否回退到另一个源。默认仅访问选中的源。</summary>
    public bool AllowSourceFallback { get; init; }

    /// <summary>默认最大堆内存（MB）。实例没有单独设置时使用。</summary>
    public int DefaultMemoryMb { get; init; } = 4096;

    /// <summary>新建实例时默认使用自动内存（按整合包/模组/空闲内存推荐）。已有实例不受影响。</summary>
    public bool DefaultMemoryAuto { get; init; }

    /// <summary>
    /// 新建实例的隔离级别：Version（共享版本库，默认）或 Full（整包独立）。
    ///
    /// 不隔离（None）不提供 —— 那种实例与所有其它实例共用 mods/config/saves，
    /// 装不同版本的同一个模组会互相打架、存档也会串。
    /// </summary>
    public string DefaultIsolation { get; init; } = "Version";

    /// <summary>可选的只读游戏目录，只复用 SHA1 匹配的游戏文件。</summary>
    public string? GameCacheDirectory { get; init; }

    public const int DefaultDownloadConcurrency = 32;
    private int _downloadConcurrency = DefaultDownloadConcurrency;

    /// <summary>同一安装任务的文件并发数和单服务器连接上限。</summary>
    public int DownloadConcurrency
    {
        get => _downloadConcurrency;
        init => _downloadConcurrency = value is >= 1 and <= 64 ? value : DefaultDownloadConcurrency;
    }

    /// <summary>
    /// HTTP 超时（秒）。启动器与 Modrinth / 镜像 / 运行时源共用。
    /// 只在启动时读一次（HttpClient 建好之后改不了），界面上会注明"重启后生效"。
    /// </summary>
    public int HttpTimeoutSeconds { get; init; } = 600;

    /// <summary>
    /// HTTP 代理（如 http://127.0.0.1:7890）。留空 = 直连。
    /// 同样只在启动时生效。
    /// </summary>
    public string? HttpProxy { get; init; }

    /// <summary>
    /// 全局默认 Java（实例没有单独指定时使用）。留空 = 由版本元数据决定。
    /// 实例自己的 JavaPath / JavaComponent 优先级更高。
    /// </summary>
    public string? DefaultJavaPath { get; init; }

    /// <summary>
    /// 全局默认账号 Id（实例没有单独指定账号时使用）。留空 = 用账号列表里的第一个。
    /// </summary>
    public string? DefaultAccountId { get; init; }

    /// <summary>
    /// 检查更新时是否把 beta / alpha 也算作可升级项。
    ///
    /// 默认**关闭**：预发布版本可能随时出问题，不该在用户没要求时主动推荐。
    /// 但有些项目确实只发预发布（26.3 的 Sodium 就是 0.9.3 只有 beta，正式版 0.9.2
    /// 反而与当前客户端不兼容），所以给一个显式开关。
    /// </summary>
    public bool IncludePrereleaseUpdates { get; init; }

    public string Language { get; init; } = "zh-CN";

    /// <summary>转成镜像路由设置。</summary>
    public MirrorSettings ToMirrorSettings() => new()
    {
        Source = PreferredSource,
        BmclapiBaseUrl = BmclapiBaseUrl,
        AllowFallback = AllowSourceFallback,
    };
}
