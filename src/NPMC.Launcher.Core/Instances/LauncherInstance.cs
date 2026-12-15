namespace NPMC.Launcher.Core.Instances;

/// <summary>
/// 实例的隔离级别。
///
/// 三级隔离的差别只在于"哪些目录是共享的"：
///   无隔离   → 游戏目录就是启动器根目录，所有实例共用 mods / 存档 / 配置
///   版本隔离 → 每个实例有独立游戏目录，但共享 versions / libraries / assets（默认）
///   完全隔离 → 游戏目录独立，且 versions / libraries / assets 也各自独立
/// </summary>
public enum IsolationLevel
{
    /// <summary>无隔离。</summary>
    None = 0,

    /// <summary>
    /// 版本隔离（默认）。共享 versions / libraries / assets，避免每个实例重复下载数 GB；
    /// mods / 资源包 / 光影 / 存档 / 配置 各自独立。
    /// </summary>
    Version = 1,

    /// <summary>完全隔离。连 versions / libraries / assets 都在实例目录内，整个实例可单独拷走。</summary>
    Full = 2,
}

/// <summary>实例级设置，覆盖全局默认值。</summary>
public sealed record InstanceSettings
{
    /// <summary>最大堆内存（MB）。<see cref="AutoMemory"/> 为 true 时忽略这个值。</summary>
    public int MemoryMb { get; init; } = 4096;

    /// <summary>
    /// 内存下限（MB）：整合包预设（CF 的推荐内存 / MultiMC 的 MaxMemAlloc）写在这里。
    /// 仅当 <see cref="AutoMemory"/> 为 true 且自动值比它小时才生效；0 表示没有预设。
    /// </summary>
    public int MemoryFloorMb { get; init; }

    /// <summary>自动设置内存：按物理内存与模组数量估算（见 <see cref="MemoryAutoCalculator"/>）。</summary>
    public bool AutoMemory { get; init; }

    public int WindowWidth { get; init; } = 1280;
    public int WindowHeight { get; init; } = 720;
    public bool Fullscreen { get; init; }

    /// <summary>覆盖运行时组件名，例如 java-runtime-delta。为空则用版本元数据里的 javaVersion.component。</summary>
    public string? JavaComponent { get; init; }

    /// <summary>覆盖 java.exe 的绝对路径。为空则用内置运行时。</summary>
    public string? JavaPath { get; init; }

    /// <summary>
    /// 这个实例启动时用哪个账号（accounts.json 里的 Id）。
    /// 为空则用全局默认账号，再没有就用账号列表里的第一个。
    /// </summary>
    public string? AccountId { get; init; }

    public List<string> ExtraJvmArguments { get; init; } = new();

    /// <summary>额外的游戏参数（每个元素一个参数，追加在版本自带的参数之后）。</summary>
    public List<string> ExtraGameArguments { get; init; } = new();

    /// <summary>自定义游戏窗口标题；空表示保持游戏自己的标题。</summary>
    public string? CustomTitle { get; init; }

    /// <summary>
    /// 自定义横幅（主界面标题右侧的黄色标语）；空表示用原版标语。
    /// 启动时由启动器生成一个轻量资源包覆盖 splashes.txt。
    /// </summary>
    public string? SplashText { get; init; }
}

/// <summary>
/// 一个游戏实例：版本 + 独立游戏目录 + 自己的设置。
/// Id 同时是实例文件夹名，因此必须是合法的 Windows 目录名。
/// </summary>
public sealed record LauncherInstance
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string VersionId { get; init; } = "";

    public IsolationLevel Isolation { get; init; } = IsolationLevel.Version;

    public InstanceSettings Settings { get; init; } = new();

    /// <summary>
    /// 列表里的排序位置（用户拖动调整）。
    /// 旧数据没有这个字段 → 全是 0 → 仍然按名称排序，行为和以前一致；
    /// 一旦拖动过，所有实例都会被写入 0..n-1 的显式顺序。
    /// </summary>
    public int SortIndex { get; init; }

    // 旧清单可能没有创建时间。只在 Create 时赋当前时间，确保重复读取的身份一致。
    public DateTimeOffset CreatedAt { get; init; }

    public static LauncherInstance Create(
        string id, string name, string versionId,
        IsolationLevel isolation = IsolationLevel.Version,
        InstanceSettings? settings = null,
        int sortIndex = 0) => new()
        {
            Id = id,
            Name = name,
            VersionId = versionId,
            Isolation = isolation,
            Settings = settings ?? new InstanceSettings(),
            SortIndex = sortIndex,
            CreatedAt = DateTimeOffset.UtcNow,
        };
}
