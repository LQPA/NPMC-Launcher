using NPMC.Launcher.Core.Content;
using NPMC.Launcher.Core.Instances;
using NPMC.Launcher.Core.Modpacks;
using NPMC.Launcher.Core.Paths;

namespace NPMC.Launcher.App.ViewModels;

/// <summary>
/// 列表里的一个实例。
///
/// 内容数量**必须和内容页签用同一套扫描逻辑**（<see cref="ContentScanner"/>）：
/// 之前这里用 "目录下文件数"，会把文件夹形式的资源包漏掉，
/// 于是左侧显示「资源包 1」而页签显示 2 —— 用户会当成 bug。
/// 因此改为可刷新对象，内容变化后由 ViewModel 调用 <see cref="RefreshContentCounts"/>。
///
/// 设置（内存 / 窗口）可在概览页直接编辑，编辑后由 <see cref="ApplySettings"/> 就地更新，
/// 不重建列表，避免选中项丢失。
/// </summary>
public sealed class InstanceListItem : ObservableObject
{
    private readonly LauncherPaths _launcher;
    private InstanceLayout _layout;
    private LauncherInstance _model;

    private int _modsCount;
    private int _resourcePackCount;
    private int _shaderPackCount;
    private int _saveCount;

    public InstanceListItem(LauncherPaths launcher, LauncherInstance instance)
    {
        _launcher = launcher;
        _model = instance;
        _layout = new InstanceLayout(launcher, instance);

        RefreshContentCounts();
        RefreshModpackInfo();
    }

    public LauncherInstance Model => _model;

    public string Id => _model.Id;

    /// <summary>实例指定的 java.exe（为空则由版本元数据决定）。</summary>
    public string? JavaPath => _model.Settings.JavaPath;

    /// <summary>实例指定的运行时组件（启动器自带的）。</summary>
    public string? JavaComponent => _model.Settings.JavaComponent;
    public string Name => string.IsNullOrWhiteSpace(_model.Name) ? _model.Id : _model.Name;
    public string VersionId => _model.VersionId;

    public string IsolationText => _model.Isolation switch
    {
        IsolationLevel.None => "不隔离",
        IsolationLevel.Full => "完全隔离",
        _ => "版本隔离",
    };

    public int MemoryMb => _model.Settings.MemoryMb;
    public int WindowWidth => _model.Settings.WindowWidth;
    public int WindowHeight => _model.Settings.WindowHeight;

    public string MemoryText
    {
        get
        {
            if (!_model.Settings.AutoMemory) return $"{MemoryMb} MB";

            var (total, available) = MemoryAutoCalculator.GetMemoryInfo();
            var recommendation = MemoryAutoCalculator.Recommend(
                ModsCount, ModpackName, total, available, _model.Settings.MemoryFloorMb);
            return $"自动 {recommendation.MemoryMb} MB";
        }
    }

    public string WindowText => _model.Settings.Fullscreen
        ? "全屏"
        : $"{WindowWidth}×{WindowHeight}";

    private InstanceModpackInfo? _modpackInfo;

    /// <summary>该实例是否来自整合包（有 .nmpc-modpack.json 标记）。</summary>
    public bool IsModpack => _modpackInfo is not null;

    public bool HasModpackInfo => _modpackInfo is not null;

    public string ModpackSummaryText => _modpackInfo?.SummaryText ?? "";
    public string? ModpackName => _modpackInfo?.Name;

    public bool HasMissingMods => _modpackInfo?.HasMissing == true;

    public int MissingModsCount => _modpackInfo?.Missing.Count ?? 0;

    /// <summary>安装完成 / 导入 blocked 文件后重新读取标记。</summary>
    public void RefreshModpackInfo()
    {
        _modpackInfo = InstanceModpackStore.Load(_layout.GameDirectory);

        OnPropertyChanged(nameof(IsModpack));
        OnPropertyChanged(nameof(HasModpackInfo));
        OnPropertyChanged(nameof(ModpackSummaryText));
        OnPropertyChanged(nameof(ModpackName));
        OnPropertyChanged(nameof(MemoryText));
        OnPropertyChanged(nameof(HasMissingMods));
        OnPropertyChanged(nameof(MissingModsCount));
    }
    public string SummaryText => $"{VersionId} · {IsolationText} · {MemoryText}";

    public string CreatedText => _model.CreatedAt == default
        ? "未知" : _model.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd");

    public string GameDirectory => _layout.GameDirectory;
    public string ModsDirectory => _layout.Mods;
    public string ResourcePacksDirectory => _layout.ResourcePacks;
    public string ShaderPacksDirectory => _layout.ShaderPacks;
    public string SavesDirectory => _layout.Saves;

    private bool _isRunning;

    /// <summary>本启动器进程里这个实例是否正在运行（多实例启动时按实例区分）。</summary>
    public bool IsRunning => _isRunning;

    public void SetRunning(bool running)
    {
        if (_isRunning == running) return;

        _isRunning = running;
        OnPropertyChanged(nameof(IsRunning));
    }

    private bool _isFavorite;

    /// <summary>
    /// 是否收藏。由 ViewModel 统一写（改动即时落到 favorites.json），
    /// 列表上的星标与「只显示收藏」过滤都读它。
    /// </summary>
    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            if (!SetProperty(ref _isFavorite, value)) return;
            OnPropertyChanged(nameof(FavoriteGlyph));
            OnPropertyChanged(nameof(FavoriteTip));
            OnPropertyChanged(nameof(FavoriteAccent));
            OnPropertyChanged(nameof(FavoriteGlyphColor));
        }
    }

    /// <summary>实心星 = 已收藏，空心星 = 未收藏。</summary>
    public string FavoriteGlyph => _isFavorite ? "★" : "☆";

    public string FavoriteTip => _isFavorite ? "取消收藏" : "收藏这个实例";

    /// <summary>
    /// 收藏实例左侧的竖条颜色。列表里星标小、又常被滚动条挤到边上，
    /// 加一条固定位置的色条，扫一眼就能认出哪些是收藏的（不需要去找那颗星）。
    /// </summary>
    public string FavoriteAccent => _isFavorite ? "#E0A94A" : "Transparent";

    /// <summary>星标颜色：已收藏用亮橙，未收藏用低调的灰蓝，避免每行都有一点橙色噪点。</summary>
    public string FavoriteGlyphColor => _isFavorite ? "#E0A94A" : "#5C6470";

    public int ModsCount { get => _modsCount; private set => SetProperty(ref _modsCount, value); }    public int ResourcePackCount { get => _resourcePackCount; private set => SetProperty(ref _resourcePackCount, value); }
    public int ShaderPackCount { get => _shaderPackCount; private set => SetProperty(ref _shaderPackCount, value); }
    public int SaveCount { get => _saveCount; private set => SetProperty(ref _saveCount, value); }

    /// <summary>
    /// 该实例是否有模组加载器。列表里每项都要判断，所以只看版本号，不做文件 IO。
    ///
    /// **统一走 <see cref="LoaderVersionName.DetectLoader"/>**，不再用
    /// <c>VersionId.Contains("forge")</c> 这种子串判断 —— 子串法会把任何含 "forge" 字样的
    /// 版本名都当成装了加载器（例如 "vanilla-forge-test"），也把四家的格式差异散落在各处。
    /// </summary>
    public bool HasModLoader
        => LoaderVersionName.DetectLoader(VersionId).LoaderKey != LoaderVersionInfo.Vanilla.LoaderKey;

    private bool _hasShaderProvider;

    /// <summary>mods 里是否有 Iris / OptiFine：没有的话光影这一栏对用户没有意义。</summary>
    public bool HasShaderProvider => _hasShaderProvider;

    /// <summary>
    /// 列表第二行的内容统计。
    ///
    /// 只显示"这个实例用得上"的项：没有加载器就不显示 mods，
    /// 没有 Iris/OptiFine 就不显示光影 —— 否则原版实例会一直挂着
    /// "mods 0 · 光影 0"，看起来像是坏了。
    /// </summary>
    public string ContentText
    {
        get
        {
            var parts = new List<string>();

            if (HasModLoader) parts.Add($"mods {ModsCount}");
            parts.Add($"资源包 {ResourcePackCount}");
            if (HasShaderProvider) parts.Add($"光影 {ShaderPackCount}");
            parts.Add($"存档 {SaveCount}");

            return string.Join(" · ", parts);
        }
    }

    /// <summary>某个内容类型对应的目录。</summary>
    public string DirectoryFor(ContentKind kind) => kind switch
    {
        ContentKind.Mod => ModsDirectory,
        ContentKind.ResourcePack => ResourcePacksDirectory,
        _ => ShaderPacksDirectory,
    };

    /// <summary>就地替换设置并通知相关显示属性（不重建列表，选中项不受影响）。</summary>
    public void ApplySettings(InstanceSettings settings)
    {
        _model = _model with { Settings = settings };

        OnPropertyChanged(nameof(Model));
        OnPropertyChanged(nameof(MemoryMb));
        OnPropertyChanged(nameof(WindowWidth));
        OnPropertyChanged(nameof(WindowHeight));
        OnPropertyChanged(nameof(MemoryText));
        OnPropertyChanged(nameof(WindowText));
        OnPropertyChanged(nameof(SummaryText));
    }

    /// <summary>就地改名：不重建列表，选中项与拖拽顺序都不受影响。</summary>
    public void ApplyName(string name)
    {
        _model = _model with { Name = name };

        OnPropertyChanged(nameof(Model));
        OnPropertyChanged(nameof(Name));
    }

    /// <summary>
    /// 整个实例换掉（改名时 Id / 目录都会变）：重算布局、刷新路径与内容统计。
    /// 不重建列表项，选中项与拖拽顺序都不受影响。
    /// </summary>
    public void ApplyModel(LauncherInstance model)
    {
        _model = model;
        _layout = new InstanceLayout(_launcher, model);

        OnPropertyChanged(nameof(Model));
        OnPropertyChanged(nameof(Id));
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(VersionId));
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(GameDirectory));
        OnPropertyChanged(nameof(ModsDirectory));
        OnPropertyChanged(nameof(ResourcePacksDirectory));
        OnPropertyChanged(nameof(ShaderPacksDirectory));
        OnPropertyChanged(nameof(SavesDirectory));

        RefreshContentCounts();
    }

    /// <summary>重新统计各内容目录与存档数。启用/禁用/删除后调用。</summary>
    public void RefreshContentCounts()
    {
        ModsCount = ContentScanner.Scan(ModsDirectory, ContentKind.Mod).Count;
        ResourcePackCount = ContentScanner.Scan(ResourcePacksDirectory, ContentKind.ResourcePack).Count;
        ShaderPackCount = ContentScanner.Scan(ShaderPacksDirectory, ContentKind.ShaderPack).Count;

        SaveCount = Directory.Exists(SavesDirectory)
            ? Directory.EnumerateDirectories(SavesDirectory).Count()
            : 0;

        // 光影支持只看有没有 Iris / OptiFine（整合包常放在 mods/<版本>/ 子目录里，要递归）
        try
        {
            _hasShaderProvider = Directory.Exists(ModsDirectory)
                && Directory.EnumerateFiles(ModsDirectory, "*.jar", SearchOption.AllDirectories)
                    .Any(path =>
                    {
                        var name = Path.GetFileName(path);
                        return name.Contains("iris", StringComparison.OrdinalIgnoreCase)
                               || name.Contains("optifine", StringComparison.OrdinalIgnoreCase);
                    });
        }
        catch
        {
            _hasShaderProvider = false;
        }

        OnPropertyChanged(nameof(HasShaderProvider));
        OnPropertyChanged(nameof(ContentText));
        OnPropertyChanged(nameof(MemoryText));
        OnPropertyChanged(nameof(SummaryText));
    }
}
