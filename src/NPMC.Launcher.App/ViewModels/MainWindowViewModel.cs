using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Avalonia.Media.Imaging;
using System.Windows.Input;
using Avalonia.Threading;
using NPMC.Launcher.App.Diagnostics;
using NPMC.Launcher.Core.Content;
using NPMC.Launcher.Core.Instances;
using NPMC.Launcher.Core.Mirrors;
using NPMC.Launcher.Core.Models;
using NPMC.Launcher.Core.Mods;
using NPMC.Launcher.Core.Modpacks;
using NPMC.Launcher.Core.Paths;
using NPMC.Launcher.Core.Settings;
using NPMC.Launcher.Infrastructure.Diagnostics;
using NPMC.Launcher.Infrastructure.Hashing;
using NPMC.Launcher.Infrastructure.Http;
using NPMC.Launcher.Infrastructure.Launch;
using NPMC.Launcher.Infrastructure.Minecraft;
using NPMC.Launcher.Infrastructure.Modrinth;
using NPMC.Launcher.Infrastructure.Mods;
using NPMC.Launcher.Infrastructure.Modpacks;
using NPMC.Launcher.Infrastructure.Runtime;
using NPMC.Launcher.Infrastructure.CurseForge;
using NPMC.Launcher.Infrastructure.Storage;
using NPMC.Launcher.Infrastructure.Translation;

namespace NPMC.Launcher.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly LauncherPaths _launcher;
    private readonly ContentManager _contentManager = new();
    private DispatcherTimer? _memoryTraceTimer;

    // Modrinth / CurseForge 查询与文件下载共用同一份 HttpClient（连接池复用，UA 统一）。
    // 代理与超时只能在建客户端时设定，所以这里先同步读一次 settings.json。
    private readonly HttpClient _http;
    private readonly HttpFileDownloader _downloader;
    private readonly ModsUpdateService _updateService;
    private readonly ModrinthClient _modrinth;
    private readonly ModInstaller _installer;
    private readonly IconLoader _icons;
    private readonly ContentMetadataCache _contentMetadata;
    private readonly HashSet<string> _autoIdentifiedInstances = new(StringComparer.OrdinalIgnoreCase);
    private readonly TranslationClient _translation;
    private string? _descriptionLanguage;
    private CurseForgeClient? _curseForge;
    private CurseForgeInstaller? _curseForgeInstaller;

    private ContentTabItem _selectedTab;
    private string _status = "正在读取实例…";
    private bool _isBusy;
    private int _contentScanVersion;
    private string _exportStatus = "";

    public MainWindowViewModel(LauncherPaths launcher)
        : this(launcher, CurseForgeClient.ResolveApiKey()) { }

    internal MainWindowViewModel(LauncherPaths launcher, string? initialCurseForgeKey, HttpClient? http = null)
    {
        _launcher = launcher;

        // 启动时读一次全局设置：代理 / 超时只在这时能生效，界面上的其它项也先按文件里的值显示。
        _startupSettings = new JsonSettingsStore(launcher).Load();
        _http = http ?? HttpFileDownloader.CreateClient(_startupSettings);
        _loaderDiskCache = new LoaderAvailabilityCache(launcher.Root);
        ApplySettingsToFields(_startupSettings);
        _settingsLoaded = true;

        ContentTabs = new ObservableCollection<ContentTabItem>
        {
            new("概览", DetailTabKind.Overview),
            new("模组", DetailTabKind.Content, ContentKind.Mod),
            new("资源包", DetailTabKind.Content, ContentKind.ResourcePack),
            new("光影", DetailTabKind.Content, ContentKind.ShaderPack),
            new("存档", DetailTabKind.Content, ContentKind.DataPack),
            new("日志", DetailTabKind.Log),
            new("导出", DetailTabKind.Export),
        };
        _selectedTab = ContentTabs[0];

        // 日志页在显示时每 2 秒重新读取一次文件尾部；游戏运行时能看到实时输出
        _logTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _logTimer.Tick += (_, _) => _ = RefreshLogAsync();

        _downloader = new HttpFileDownloader(_http);
        _updateService = new ModsUpdateService(_http);
        _modrinth = new ModrinthClient(_http);
        _installer = ModInstaller.Create(_http);
        _icons = new IconLoader(
            _http,
            Path.Combine(_launcher.Root, "cache", "icons"),
            message => LauncherLog.Write(_launcher.Root, message));

        _contentMetadata = new ContentMetadataCache(Path.Combine(_launcher.Root, "cache"));
        _categoryCache = new SearchCategoryCache(Path.Combine(_launcher.Root, "cache"));
        _translation = new TranslationClient(
            _http,
            Path.Combine(_launcher.Root, "cache", "translations"),
            message => LauncherLog.Write(_launcher.Root, message));

        // 导出规则文件：启动时读一次（不存在就写一份默认的），导出页直接显示规则条数。
        LoadExportRules();

        // 分类筛选的默认值（模组类 14 项）；切到资源包/光影时再换成对应的标签。
        ApplyCategories(ContentKind.Mod, null);

        // NPMC_MEMORY_TRACE=1 时把关键节点的内存快照写入 <root>\logs\memory.log
        MemoryTrace.Configure(launcher.Root);

        // 排查真实鼠标操作时，关键节点太少；开启 trace 时再加每秒一条时间线线。
        if (MemoryTrace.IsEnabled)
        {
            _memoryTraceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _memoryTraceTimer.Tick += (_, _) => CaptureMemory("tick");
            _memoryTraceTimer.Start();
        }

        ConfigureCurseForgeClient(initialCurseForgeKey);

        RefreshCommand = new AsyncRelayCommand(LoadAsync, onError: ex => Status = $"刷新失败：{ex.Message}");

        OpenGameFolderCommand = new AsyncRelayCommand(OpenGameDirectory,
            () => SelectedInstance is not null, OnOpenError);
        OpenModsFolderCommand = new AsyncRelayCommand(OpenModsFolder,
            () => HasModsDirectory, OnOpenError);
        OpenResourcePacksFolderCommand = new AsyncRelayCommand(OpenResourcePacksFolder,
            () => HasResourcePacksDirectory, OnOpenError);
        OpenShaderPacksFolderCommand = new AsyncRelayCommand(OpenShaderPacksFolder,
            () => HasShaderPacksDirectory, OnOpenError);
        // 回收站（.trash）是删除/升级模组时的备份目录，会悄悄吃掉磁盘；
        // 这里给一个显式入口，点两次才真删（第一次只是把按钮文案换成确认）
        EmptyTrashCommand = new AsyncRelayCommand(EmptyTrashAsync, () => HasTrash);
        ManageDataPacksCommand = new AsyncRelayCommand(ManageDataPacksAsync,
            () => SelectedWorld is not null, OnOpenError);
        BackToWorldsCommand = new RelayCommand(BackToWorlds);

        OpenSavesFolderCommand = new AsyncRelayCommand(OpenSavesFolder,
            () => HasSavesDirectory, OnOpenError);

        OpenContentFolderCommand = new AsyncRelayCommand(OpenContentFolder,
            () => CurrentContentDirectory is not null, OnOpenError);

        DisableAllCommand = new AsyncRelayCommand(() => ToggleAllAsync(enable: false), () => CanBulk);
        EnableAllCommand = new AsyncRelayCommand(() => ToggleAllAsync(enable: true), () => CanBulk);

        CheckUpdatesCommand = new AsyncRelayCommand(CheckModUpdatesAsync, () => CanCheckUpdates);
        UpgradeAllCommand = new AsyncRelayCommand(UpgradeAllConfirmedAsync, () => CanUpgradeAll);

        SearchCommand = new AsyncRelayCommand(() => SearchModsAsync(resetPage: true), () => CanSearch);
        PreviousSearchPageCommand = new AsyncRelayCommand(
            PreviousSearchPageAsync, () => _searchPageIndex > 0 && !IsSearching);
        NextSearchPageCommand = new AsyncRelayCommand(
            NextSearchPageAsync, () => _searchHasNextPage && !IsSearching);
        ConfirmInstallCommand = new AsyncRelayCommand(ConfirmInstallAsync, () => CanConfirmInstall);
        CancelPlanCommand = new RelayCommand(CancelPlan);

        ShowInstancesCommand = new RelayCommand(() => Navigate(NavPage.Instances));
        ShowDownloadsCommand = new RelayCommand(() => Navigate(NavPage.Downloads));
        ShowSettingsCommand = new RelayCommand(() => Navigate(NavPage.Settings));
        // 联机入口保留但不可用：CanExecute 恒为 false，按钮因此是灰的
        ShowP2PCommand = new RelayCommand(() => Navigate(NavPage.P2P), () => P2PFeatureEnabled);
        ResetSettingsCommand = new AsyncRelayCommand(ResetSettingsAsync);
        OpenSettingsFolderCommand = new AsyncRelayCommand(OpenSettingsFolder, () => true, OnOpenError);
        InstallRuntimeCommand = new AsyncRelayCommand(InstallRuntimeAsync, () => CanInstallRuntime);
        ClearCacheCommand = new AsyncRelayCommand(ClearCacheAsync);
        TranslateDetailCommand = new AsyncRelayCommand(TranslateDetailNowAsync);
        ConfirmIsolationChangeCommand = new RelayCommand(ConfirmIsolationChange);
        CancelIsolationChangeCommand = new RelayCommand(CancelIsolationChange);
        MigrateIsolationCommand = new AsyncRelayCommand(MigrateIsolationAsync, () => IsSelectedInstanceUnisolated && !_changingStorage);
        DownloadCommand = new AsyncRelayCommand(DownloadAsync, () => CanDownload);
        DeleteInstanceCommand = new AsyncRelayCommand(
            DeleteInstanceAsync,
            IsSelectedInstanceIdle);
        CopyInstanceCommand = new AsyncRelayCommand(
            CopyInstanceAsync,
            IsSelectedInstanceIdle);

        ClearSearchCategoriesCommand = new RelayCommand(ClearSearchCategories);
        ShowOverviewTabCommand = new RelayCommand(ShowOverviewTab);


        BeginRenameCommand = new RelayCommand(
            BeginRename, IsSelectedInstanceIdle);
        ConfirmRenameCommand = new AsyncRelayCommand(ConfirmRenameAsync);
        CancelRenameCommand = new RelayCommand(CancelRename);

        OpenDetailInBrowserCommand = new RelayCommand(OpenDetailInBrowser);

        ShowVersionsModeCommand = new RelayCommand(() => SetDownloadMode(DownloadMode.Versions));
        ShowModpacksModeCommand = new RelayCommand(() => SetDownloadMode(DownloadMode.Modpacks));
        ShowMapsModeCommand = new RelayCommand(SwitchToMapsMode);
        RefreshLoadersCommand = new RelayCommand(RefreshLoadersNow);

        InitializeAccountCommands();
        InitializeModpackOnlineCommands();
        InitializeMapCommands();
        InitializeBlockedModCommands();
        InitializeContentViewCommands();
        InstallModpackCommand = new AsyncRelayCommand(
            InstallModpackAsync,
            () => HasModpackPlan && !IsInstallingModpack);
        CancelModpackInstallCommand = new RelayCommand(
            CancelModpackInstall,
            () => IsInstallingModpack);

        RefreshLogCommand = new AsyncRelayCommand(RefreshLogAsync, () => SelectedInstance is not null);
        DismissLaunchDiagnosisCommand = new RelayCommand(ClearLaunchDiagnosis);
        OpenLaunchDiagnosisLogCommand = new RelayCommand(OpenLaunchDiagnosisLog);
        OpenLaunchDiagnosisModsCommand = new RelayCommand(OpenLaunchDiagnosisMods);
        OpenLaunchLogCommand = new RelayCommand(OpenLaunchLog);
        ExportLaunchLogCommand = new RelayCommand(ExportLaunchLog);

        LaunchGameCommand = new AsyncRelayCommand(LaunchGameAsync,
            IsSelectedInstanceIdle, OnOpenError);
        DetailedDiagnosisCommand = new AsyncRelayCommand(DiagnoseLaunchAsync,
            IsSelectedInstanceIdle, OnOpenError);
    }

    /// <summary>
    /// 官方安装器（Forge / NeoForge 1.13+）要用的 Java。
    ///
    /// 安装阶段缺 Java 是硬阻塞，所以这里：
    ///   1. 先找该版本声明的运行时 / 同主版本的系统 Java。
    ///   2. 找不到就自动补装；
    ///   3. 补装也失败时，错误信息直接指到「设置」→「预下载 Java 运行时」，
    ///      别只丢一句 缺少 Java"。
    /// </summary>
    private async Task<string> EnsureLoaderJavaAsync(VersionJson version, string loaderName)
    {
        var component = version.JavaVersion?.Component is { Length: > 0 } name ? name : "java-runtime-gamma";
        var requiredMajor = version.JavaVersion?.MajorVersion ?? 21;

        var java = ForgeInstaller.ResolveInstallerJava(_launcher, version);
        if (java is not null) return java;

        DownloadStatus = $"本机缺少 {loaderName} 安装所需的 Java {requiredMajor}（{component}），正在补装…"
                         + "（也可以先在「设置」页预下载该运行时）";

        var problem = await EnsureJavaForVersionAsync(version);
        java = ForgeInstaller.ResolveInstallerJava(_launcher, version);

        if (problem is null && java is not null) return java;

        throw new InvalidOperationException(
            $"{loaderName} 的官方安装器需要 Java {requiredMajor}（{component}）："
            + $"{problem ?? "找不到可用的 java.exe"}。"
            + "请先在「设置」→「预下载 Java 运行时」里装好对应运行时，再重新下载安装。");
    }

    /// <summary>导出格式：MultiMC 实例包 / Modrinth 整合包 / CurseForge 整合包。</summary>
    public ObservableCollection<string> ExportFormats { get; } = new()
    {
        "MultiMC 实例包",
        "Modrinth 整合包（.mrpack）",
        "CurseForge 整合包（.zip）",
    };

    private bool _exportIncludeSaves;

    /// <summary>
    /// 导出 MultiMC 包时是否连存档一起打进去。
    /// 默认不带：整合包通常是"拿去分享"的，存档属于个人数据，不该默认带走。
    /// </summary>
    public bool ExportIncludeSaves
    {
        get => _exportIncludeSaves;
        set
        {
            if (!SetProperty(ref _exportIncludeSaves, value)) return;
            OnPropertyChanged(nameof(ExportSelectionHint));
        }
    }

    /// <summary>第 0 项是 MultiMC 实例包（完整文件 + 两个启动器清单）。</summary>
    public bool IsMultiMcExport => _exportFormatIndex == 0;

    private int _exportFormatIndex;

    public int ExportFormatIndex
    {
        get => _exportFormatIndex;
        set
        {
            if (!SetProperty(ref _exportFormatIndex, value)) return;
            OnPropertyChanged(nameof(IsMrpackExport));
            OnPropertyChanged(nameof(IsCurseForgeExport));
            OnPropertyChanged(nameof(IsPackExport));
            OnPropertyChanged(nameof(ExportFormatHint));
            OnPropertyChanged(nameof(ExportFormatDetails));
        }
    }

    public bool IsMrpackExport => _exportFormatIndex == 1;

    public bool IsCurseForgeExport => _exportFormatIndex == 2;

    /// <summary>两种整合包格式共用“名称/版本/作者/内容选择”表单。</summary>
    public bool IsPackExport => IsMrpackExport || IsCurseForgeExport;

    public string ExportFormatHint => _exportFormatIndex switch
    {
        0 => "生成 MultiMC 实例包：文件全部打进 .minecraft/，外加 mmc-pack.json（游戏版本 + 加载器）"
             + "与 instance.cfg（名字 / 内存 / 窗口）。导入时按这两个清单重建版本与加载器环境。",
        1 => "生成 Modrinth 整合包：能在 Modrinth 找到的文件只写下载地址（包很小），"
             + "勾选的内容原样打包进 overrides。导入时需要联网。",
        2 => "生成 CurseForge 整合包：按指纹把文件换成 projectID/fileID，写 manifest.json。"
             + "认不出来的文件进 overrides。需 CurseForge API key。",
        _ => "把当前实例的 mods / config / resourcepacks / shaderpacks / saves 等打包成 ZIP。"
             + "不会包含 logs 和 crash-reports。",
    };

    /// <summary>
    /// 导出格式的「原理 + 用途」说明，显示在格式下拉旁的 ❓ 悬停里。
    ///
    /// 为什么单独写：下拉框自带的提示太隐蔽（很多人不会去悬停下拉框），
    /// 而"这个包是怎么生成的、拿去干什么"恰恰是导出页最需要交代的信息。
    /// </summary>
    public string ExportFormatDetails => _exportFormatIndex switch
    {
        1 => "原理：只生成下载清单（modrinth.index.json 里记每个文件的路径、哈希与下载地址），"
             + "配置等小文件放进 overrides。\n"
             + "用途：体积最小，适合在 Modrinth 生态里分发。\n"
             + "导入时需要联网把文件重新下载回来。",
        2 => "原理：把文件按指纹换成 CurseForge 的 projectID/fileID 写进 manifest.json，"
             + "认不出的文件放进 overrides。\n"
             + "用途：适合在 CurseForge 生态里分发。\n"
             + "导入时用 CurseForge API 解析下载地址，需要 API key。",
        _ => "原理：把实例目录原样打包成 .minecraft/，外加两个清单——"
             + "mmc-pack.json 记录游戏版本与加载器（导入方据此重建运行环境），"
             + "instance.cfg 记录名字 / 内存 / 窗口。\n"
             + "用途：备份、迁移或分享整个实例；文件全在包里，导入时直接解压，不需要联网下载模组。\n"
             + "不含日志与崩溃报告；存档默认不带，需要时勾选。",
    };
    // ---- 整合包内容选择（照着「整合包制作」的表单）---

    private string _exportPackName = "";
    private string _exportPackVersion = "1.0.0";
    private string _exportPackAuthor = "NPMC Launcher";

    /// <summary>整合包名称；选实例时默认填实例名。</summary>
    public string ExportPackName
    {
        get => _exportPackName;
        set => SetProperty(ref _exportPackName, value);
    }

    public string ExportPackVersion
    {
        get => _exportPackVersion;
        set => SetProperty(ref _exportPackVersion, value);
    }

    /// <summary>CurseForge 的 manifest 要写作者名；Modrinth 的 mrpack 不需要。</summary>
    public string ExportPackAuthor
    {
        get => _exportPackAuthor;
        set => SetProperty(ref _exportPackAuthor, value);
    }

    private bool _exportIncludeMods = true;
    private bool _exportIncludeResourcePacks = true;
    private bool _exportIncludeShaderPacks = true;
    private bool _exportBundleExtra = true;

    public bool ExportIncludeMods
    {
        get => _exportIncludeMods;
        set { if (SetProperty(ref _exportIncludeMods, value)) OnPropertyChanged(nameof(ExportSelectionHint)); }
    }

    public bool ExportIncludeResourcePacks
    {
        get => _exportIncludeResourcePacks;
        set { if (SetProperty(ref _exportIncludeResourcePacks, value)) OnPropertyChanged(nameof(ExportSelectionHint)); }
    }

    public bool ExportIncludeShaderPacks
    {
        get => _exportIncludeShaderPacks;
        set { if (SetProperty(ref _exportIncludeShaderPacks, value)) OnPropertyChanged(nameof(ExportSelectionHint)); }
    }

    /// <summary>把 overrides（按规则文件）打进整合包；关掉只生成下载清单。</summary>
    public bool ExportBundleExtra
    {
        get => _exportBundleExtra;
        set { if (SetProperty(ref _exportBundleExtra, value)) OnPropertyChanged(nameof(ExportSelectionHint)); }
    }

    // ---- 导出规则（export-rules.txt，参照 PCL 的导出配置格式）----

    /// <summary>规则文件：与设置同目录，用户可编辑；不存在时进入导出页会自动写一份默认规则。</summary>
    public string ExportRulesPath => Path.Combine(_launcher.Root, "export-rules.txt");

    private IReadOnlyList<string> _exportRuleLines = Array.Empty<string>();

    private bool _exportIncludeInstanceJvmArgs = true;
    private string _exportExtraJvmArgs = "";

    /// <summary>导出时是否带上实例自己的 JVM 参数（高级选项里那串）。</summary>
    public bool ExportIncludeInstanceJvmArgs
    {
        get => _exportIncludeInstanceJvmArgs;
        set
        {
            if (!SetProperty(ref _exportIncludeInstanceJvmArgs, value)) return;
            OnPropertyChanged(nameof(ExportSelectionHint));
        }
    }

    /// <summary>作者额外追加的 JVM 参数（一行文本，允许为空）。</summary>
    public string ExportExtraJvmArgs
    {
        get => _exportExtraJvmArgs;
        set
        {
            if (!SetProperty(ref _exportExtraJvmArgs, value ?? "")) return;
            OnPropertyChanged(nameof(ExportSelectionHint));
        }
    }

    /// <summary>
    /// 合并"实例自带 + 追加"的 JVM 参数。重复项去掉，同键参数（-Xmx/-Xms）后者生效。
    /// 不做阻塞式校验：用这类功能的用户清楚自己在填什么，合并结果写进导出状态里。
    /// </summary>
    private IReadOnlyList<string> ResolveExportJvmArguments(InstanceListItem instance)
    {
        IReadOnlyList<string> instanceArgs = ExportIncludeInstanceJvmArgs
            ? instance.Model.Settings.ExtraJvmArguments
            : Array.Empty<string>();

        var merged = JvmArgumentMerger.Merge(instanceArgs, JvmArgumentMerger.Parse(ExportExtraJvmArgs));

        if (merged.Arguments.Count == 0)
        {
            // 未勾「导出实例内的 JVM 参数」且追加为空：包里不会写 JVM 参数
            ExportStatus = "未包含 JVM 参数（没有勾选实例参数，追加也为空）";
            return merged.Arguments;
        }

        if (merged.DuplicatesRemoved > 0 || merged.Overridden > 0)
        {
            ExportStatus = $"JVM 参数已合并：去重 {merged.DuplicatesRemoved} 项"
                           + (merged.Overridden > 0 ? $"，覆盖 {merged.Overridden} 项（后者生效）" : "");
        }

        return merged.Arguments;
    }
    private bool _advancedExportEnabled;

    /// <summary>
    /// 「高级导出选项」总开关：关着时打包规则整块隐藏、也**不生效**
    /// （导出只按上面勾选的内容打包，不额外按规则补 config 之类）。
    /// </summary>
    public bool AdvancedExportEnabled
    {
        get => _advancedExportEnabled;
        set
        {
            if (!SetProperty(ref _advancedExportEnabled, value)) return;
            OnPropertyChanged(nameof(ExportSelectionHint));
        }
    }
    public int ExportRuleCount => ExportRules.Split(_exportRuleLines).Rules.Count;

    public int ExportExternalCount => ExportRules.Split(_exportRuleLines).External.Count;

    public string ExportRulesSummary =>
        $"规则 {ExportRuleCount} 条、额外文件 {ExportExternalCount} 个（{Path.GetFileName(ExportRulesPath)}）";

    private string _newExportExtraPath = "";

    public string NewExportExtraPath
    {
        get => _newExportExtraPath;
        set => SetProperty(ref _newExportExtraPath, value);
    }

    public ICommand AddExportExtraPathCommand { get; private set; }
    public ICommand OpenExportRulesCommand { get; private set; }
    public ICommand ReloadExportRulesCommand { get; private set; }

    /// <summary>读规则文件（不存在就写一份默认的），刷新界面上的规则数。</summary>
    private void LoadExportRules()
    {
        var path = ExportRulesPath;

        try
        {
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllLines(path, ExportRules.DefaultLines);
            }

            _exportRuleLines = ExportRules.Load(path);
        }
        catch
        {
            _exportRuleLines = ExportRules.DefaultLines;
        }

        OnPropertyChanged(nameof(ExportRuleCount));
        OnPropertyChanged(nameof(ExportExternalCount));
        OnPropertyChanged(nameof(ExportRulesSummary));
        OnPropertyChanged(nameof(ExportSelectionHint));
    }

    /// <summary>
    /// 把「投影地图」这类目录快速加进规则文件（等价于手写一行 `schematics/`）。
    /// 路径必须是实例目录内的相对路径；直接写文件而不是存内存，用户之后可以自己改。
    /// </summary>
    private void AddExportExtraPath()
    {
        if (SelectedInstance is not { } instance)
        {
            ExportStatus = "先选一个实例";
            return;
        }

        var input = NewExportExtraPath.Trim().Replace('\\', '/').Trim('/');
        if (input.Length == 0) return;

        var full = MrpackExporter.ResolveInside(instance.GameDirectory, input);
        if (full is null)
        {
            ExportStatus = "只能填实例目录内的相对路径，例如 schematics 或 config/iris";
            return;
        }

        if (!Directory.Exists(full) && !File.Exists(full))
        {
            ExportStatus = $"找不到这个路径：{input}";
            return;
        }

        var rule = Directory.Exists(full) ? input + "/" : input;

        try
        {
            var lines = File.Exists(ExportRulesPath)
                ? File.ReadAllLines(ExportRulesPath).ToList()
                : ExportRules.DefaultLines.ToList();

            if (lines.Any(line => string.Equals(line.Trim(), rule, StringComparison.OrdinalIgnoreCase)))
            {
                ExportStatus = $"规则里已经有 {rule} 条。";
                return;
            }

            lines.Add(rule);
            File.WriteAllLines(ExportRulesPath, lines);

            LoadExportRules();
            NewExportExtraPath = "";
            ExportStatus = $"已加入规则：{rule}";
        }
        catch (Exception ex)
        {
            ExportStatus = $"写入规则失败：{ex.GetBaseException().Message}";
        }
    }

    private void ReloadExportRules()
    {
        LoadExportRules();
        ExportStatus = $"已重新读取规则：{ExportRulesSummary}";
    }

    private void OpenExportRules()
    {
        try
        {
            LoadExportRules();
            Process.Start(new ProcessStartInfo(ExportRulesPath) { UseShellExecute = true });
            ExportStatus = $"已打开 {Path.GetFileName(ExportRulesPath)}";
        }
        catch (Exception ex)
        {
            ExportStatus = $"打不开规则文件：{ex.GetBaseException().Message}";
        }
    }
    /// <summary>一行摘要，说明这次会导出什么（勾选规则变化时刷新）。</summary>
    public string ExportSelectionHint
    {
        get
        {
            if (SelectedInstance is not { } instance) return "";

            if (!ExportBundleExtra)
            {
                // 只生成下载清单：规则里那些文件一个都不会打包
                var downloads = new List<string>();

                if (ExportIncludeMods)
                    downloads.Add($"{CountFiles(instance.ModsDirectory, "*.jar", "*.jar.disabled")} 个 Mod");
                if (ExportIncludeResourcePacks)
                    downloads.Add($"{CountFiles(instance.ResourcePacksDirectory, "*.zip", "*.zip.disabled")} 个资源包");
                if (ExportIncludeShaderPacks)
                    downloads.Add($"{CountFiles(instance.ShaderPacksDirectory, "*.zip", "*.zip.disabled")} 个光影");

                return (downloads.Count == 0
                           ? "只生成下载清单，但什么都没勾选。"
                           : "只生成下载清单：" + string.Join("、", downloads))
                       + "；规则里的文件与无法识别的文件都不会打包（导入后没有配置）";
            }

            var parts = new List<string>();

            if (ExportIncludeMods)
                parts.Add($"{CountFiles(instance.ModsDirectory, "*.jar", "*.jar.disabled")} 个 Mod");
            if (ExportIncludeResourcePacks)
                parts.Add($"{CountFiles(instance.ResourcePacksDirectory, "*.zip", "*.zip.disabled")} 个资源包");
            if (ExportIncludeShaderPacks)
                parts.Add($"{CountFiles(instance.ShaderPacksDirectory, "*.zip", "*.zip.disabled")} 个光影");

            if (parts.Count == 0) return "什么都没勾选：导出的整合包里不会有任何内容。";

            return "将导出：" + string.Join("、", parts)
                   + DescribeAdvancedExtras();
        }
    }

    /// <summary>
    /// 高级导出部分的摘要：规则是否启用、JVM 参数到底会不会写进包。
    ///
    /// JVM 这一项不能只看开关 —— 没勾「导出实例内的 JVM 参数」且追加框为空时，
    /// 实际上不会往包里写任何 JVM 参数，摘要必须如实说明，否则容易误以为带上了。
    /// </summary>
    private string DescribeAdvancedExtras()
    {
        var extraCount = JvmArgumentMerger.Parse(ExportExtraJvmArgs).Count;
        var writesJvm = AdvancedExportEnabled && (ExportIncludeInstanceJvmArgs || extraCount > 0);

        var jvmText = writesJvm ? DescribeJvmExtras() : "JVM 参数不写进包";

        if (!AdvancedExportEnabled) return $"，未启用高级导出选项（规则补的配置、{jvmText}）";

        return $"，另有 {ExportRuleCount} 条规则打包配置；{jvmText}";
    }

    /// <summary>JVM 参数的摘要文字：带上几个、追加几个。</summary>
    private string DescribeJvmExtras()
    {
        var parts = new List<string>();

        if (ExportIncludeInstanceJvmArgs && SelectedInstance is { } instance)
        {
            var count = instance.Model.Settings.ExtraJvmArguments.Count;
            parts.Add(count == 0 ? "实例暂无 JVM 参数" : $"带实例 JVM 参数 {count} 项");
        }

        var extra = JvmArgumentMerger.Parse(ExportExtraJvmArgs);
        if (extra.Count > 0) parts.Add($"追加 {extra.Count} 项");

        return parts.Count == 0 ? "JVM 参数不写进包" : string.Join(" + ", parts);
    }

    /// <summary>统计某目录下的文件（跳过 mods/.trash 回收站；支持 *.ext 和 *.ext.disabled）。</summary>
    private static int CountFiles(string directory, params string[] patterns)
    {
        try
        {
            if (!Directory.Exists(directory)) return 0;

            return Directory
                .EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Count(path =>
                {
                    if (path.Split(Path.DirectorySeparatorChar)
                        .Any(part => part.Equals(".trash", StringComparison.OrdinalIgnoreCase)))
                        return false;

                    var name = Path.GetFileName(path);
                    return patterns.Any(pattern => name.EndsWith(pattern.TrimStart('*'), StringComparison.OrdinalIgnoreCase));
                });
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>进入导出页/ 切换实例时把表单填成当前实例的默认值。</summary>
    private void RefreshExportForm(bool force = false)
    {
        if (SelectedInstance is { } instance && (force || string.IsNullOrWhiteSpace(_exportPackName)))
            ExportPackName = instance.Name;

        OnPropertyChanged(nameof(ExportSelectionHint));
    }

    /// <summary>
    /// 导出与 Modrinth 整合包（.mrpack）。
    ///
    /// 能被 Modrinth 按哈希认出来的文件只写下载地址（包很小）；认不出来的进 overrides。
    /// 否则导入方会缺文件。依赖写当前实例的游戏版本与加载器版本。
    /// </summary>
    public async Task ExportMrpackAsync(string targetPath)
    {
        if (SelectedInstance is not { } instance) return;

        // 规则文件可能刚被用户改过（甚至没进过导出页就直接导出）：每次导出前重读一次
        LoadExportRules();

        ExportStatus = $"正在导出「{instance.Name}」…";

        try
        {
            var version = await GameLauncher.TryLoadInstalledVersionAsync(_launcher, instance.VersionId);
            var loader = version is null ? null : LoaderDetector.DetectWithVersion(version);
            var gameVersion = await ResolveGameVersionAsync(instance);

            var exporter = new MrpackExporter(_modrinth);

            var progress = new Progress<string>(text => ExportStatus = text);

            var options = new MrpackExportOptions
            {
                IncludeMods = ExportIncludeMods,
                IncludeResourcePacks = ExportIncludeResourcePacks,
                IncludeShaderPacks = ExportIncludeShaderPacks,
                BundleExtra = ExportBundleExtra,
                Rules = AdvancedExportEnabled ? ExportRules.Split(_exportRuleLines).Rules : Array.Empty<string>(),
                ExternalPaths = AdvancedExportEnabled ? ExportRules.Split(_exportRuleLines).External : Array.Empty<string>(),
                JvmArguments = ResolveExportJvmArguments(instance),
            };

            var result = await exporter.ExportAsync(
                instance.GameDirectory,
                targetPath,
                string.IsNullOrWhiteSpace(ExportPackName) ? instance.Name : ExportPackName.Trim(),
                string.IsNullOrWhiteSpace(ExportPackVersion) ? "1.0.0" : ExportPackVersion.Trim(),
                $"用 NPMC Launcher 导出（{DateTimeOffset.Now:yyyy-MM-dd HH:mm}）",
                gameVersion,
                loader?.Key,
                loader?.Version,
                options,
                progress);

            ExportStatus = $"已导出 .mrpack：{result.FileCount} 个下载项、"
                           + $"{result.OverrideCount} 个打包文件、{result.UnresolvedCount} 个无法识别"
                           + $"（{result.Bytes / 1024.0 / 1024.0:F1} MB）"
                           + (ExportBundleExtra ? "" : "；只生成了下载清单，没有打包任何文件");
            Status = ExportStatus;
            LauncherLog.Write(_launcher.Root, $"导出 mrpack {instance.Name} → {targetPath}");
        }
        catch (Exception ex)
        {
            ExportStatus = $"导出失败：{ex.GetBaseException().Message}";
            Status = ExportStatus;
            LauncherLog.Write(_launcher.Root, $"导出 mrpack 失败：{ex}");
        }
    }

    /// <summary>
    /// 导出 CurseForge 格式整合包（manifest.json + overrides）。需要 CF API key。
    /// manifest 只认 (projectID, fileID)，文件要先算 MurmurHash2 指纹再查 CF。
    /// </summary>
    public async Task ExportCurseForgeAsync(string targetPath)
    {
        if (SelectedInstance is not { } instance) return;

        LoadExportRules();
        ExportStatus = $"正在导出 CurseForge 整合包「{instance.Name}」…";

        try
        {
            if (!CurseForgeClient.TryResolveApiKey(out var key, out var problem) || key is null)
            {
                ExportStatus = $"导出 CurseForge 整合包需要 API key：{problem ?? "未配置"}";
                Status = ExportStatus;
                return;
            }

            var version = await GameLauncher.TryLoadInstalledVersionAsync(_launcher, instance.VersionId);
            var loader = version is null ? null : LoaderDetector.DetectWithVersion(version);
            var gameVersion = await ResolveGameVersionAsync(instance);

            var exporter = new CurseForgePackExporter(new CurseForgeClient(_http, key));
            var progress = new Progress<string>(text => ExportStatus = text);

            var options = new MrpackExportOptions
            {
                IncludeMods = ExportIncludeMods,
                IncludeResourcePacks = ExportIncludeResourcePacks,
                IncludeShaderPacks = ExportIncludeShaderPacks,
                BundleExtra = ExportBundleExtra,
                Rules = AdvancedExportEnabled ? ExportRules.Split(_exportRuleLines).Rules : Array.Empty<string>(),
                ExternalPaths = AdvancedExportEnabled ? ExportRules.Split(_exportRuleLines).External : Array.Empty<string>(),
                JvmArguments = ResolveExportJvmArguments(instance),
            };

            var result = await exporter.ExportAsync(
                instance.GameDirectory,
                targetPath,
                string.IsNullOrWhiteSpace(ExportPackName) ? instance.Name : ExportPackName.Trim(),
                string.IsNullOrWhiteSpace(ExportPackVersion) ? "1.0.0" : ExportPackVersion.Trim(),
                string.IsNullOrWhiteSpace(ExportPackAuthor) ? "NPMC Launcher" : ExportPackAuthor.Trim(),
                gameVersion,
                loader?.Key,
                loader?.Version,
                options,
                progress);

            ExportStatus = $"已导出 CurseForge 整合包：{result.FileCount} 个下载项、"
                           + $"{result.OverrideCount} 个覆盖文件、{result.UnresolvedCount} 个未识别"
                           + $"（{result.Bytes / 1024.0 / 1024.0:F1} MB）"
                           + (ExportBundleExtra ? "" : "；只生成了 manifest，没有打包任何文件");
            Status = ExportStatus;
            LauncherLog.Write(_launcher.Root,
                $"导出 CurseForge 整合包 {instance.Name} → {targetPath}");
        }
        catch (Exception ex)
        {
            ExportStatus = $"导出失败：{ex.GetBaseException().Message}";
            Status = ExportStatus;
            LauncherLog.Write(_launcher.Root, $"导出 CurseForge 整合包失败：{ex}");
        }
    }

    /// <summary>把当前实例的游戏目录（不含日志/崩溃报告）打包成 ZIP。</summary>
    public async Task ExportInstanceAsync(string targetPath)
    {
        if (SelectedInstance is not { } instance) return;

        ExportStatus = $"正在导出「{instance.Name}」…";

        try
        {
            var version = await GameLauncher.TryLoadInstalledVersionAsync(_launcher, instance.VersionId);
            var loader = version is null ? null : LoaderDetector.DetectWithVersion(version);
            var gameVersion = await ResolveGameVersionAsync(instance);

            var request = new MultiMcExportRequest(
                InstanceDirectory: instance.GameDirectory,
                TargetPath: targetPath,
                Name: instance.Name,
                GameVersion: gameVersion,
                LoaderKey: loader?.Key,
                LoaderVersion: loader?.Version,
                MemoryMb: instance.Model.Settings.MemoryMb,
                WindowWidth: instance.Model.Settings.WindowWidth,
                WindowHeight: instance.Model.Settings.WindowHeight,
                IncludeSaves: ExportIncludeSaves,
                Notes: $"用 NPMC Launcher 导出（{DateTimeOffset.Now:yyyy-MM-dd HH:mm}）",
                IncludeMods: ExportIncludeMods,
                IncludeResourcePacks: ExportIncludeResourcePacks,
                IncludeShaderPacks: ExportIncludeShaderPacks,
                JvmArguments: ResolveExportJvmArguments(instance),
                QuickPlayServer: ExtractQuickPlayServer(instance.Model.Settings.ExtraGameArguments));

            var progress = new Progress<(int Done, int Total, string Path)>(p =>
                ExportStatus = $"正在打包 {p.Done}/{p.Total}：{p.Path}");

            var result = await Task.Run(() => MultiMcPackExporter.Export(
                request,
                (done, total, path) => ((IProgress<(int, int, string)>)progress).Report((done, total, path))));

            ExportStatus = $"已导出 MultiMC 实例包：{result.Files} 个文件"
                           + $"（{result.Bytes / 1024.0 / 1024.0:F1} MB）"
                           + (ExportIncludeSaves ? "" : "；未包含存档")
                           + (loader is null ? "；原版（无加载器）" : $"；{loader.Value.Key} {loader.Value.Version}");
            Status = ExportStatus;
            LauncherLog.Write(_launcher.Root,
                $"导出 MultiMC 实例包 {instance.Name} → {targetPath}（{result.Files} 个文件）");
        }
        catch (Exception ex)
        {
            ExportStatus = $"导出失败：{ex.GetBaseException().Message}";
            Status = ExportStatus;
        }
    }

    // ---- 顶部信息 ----

    public string RootPath => _launcher.Root;

    public string RootHint => $"用 --root <目录> 或环境变量 {LauncherRoot.EnvironmentVariable} 指定";

    /// <summary>
    /// 当前进程的完整性级别。
    ///
    /// 直接显示在标题栏下方：Low（S-1-16-4096）时系统不允许调起资源管理器。
    /// 有了这行，用户一眼就能确认 是环境受限 还是"功能坏了"。
    /// 也能区分窗口是从哪个终端启动的。
    /// </summary>
    public string IntegrityText => $"权限 {ProcessContext.Describe()}";

    // ---- 实例能力（决定哪些内容页签可用）----

    private bool _hasModLoader;
    private bool _hasShaderSupport;
    private IReadOnlyList<string> _detectedLoaders = Array.Empty<string>();

    public bool HasModLoader => _hasModLoader;

    public bool HasShaderSupport => _hasShaderSupport;
    /// <summary>检测到的加载器名（fabric / forge / neoforge / quilt）。</summary>
    public string DetectedLoadersText =>
        _detectedLoaders.Count == 0 ? "无（原版）" : string.Join(", ", _detectedLoaders);

    private string _gameVersion = "";

    // ---- 数据包（按世界）----

    /// <summary>该实例可用的世界（saves 下的目录）。</summary>
    public ObservableCollection<WorldItem> Worlds { get; } = new();

    private WorldItem? _selectedWorld;

    public WorldItem? SelectedWorld
    {
        get => _selectedWorld;
        set
        {
            if (!SetProperty(ref _selectedWorld, value)) return;

            // 换了世界，数据包列表就变了
            if (SelectedTab.ContentKind == ContentKind.DataPack) _ = RefreshContentAsync();
        }
    }

    public bool HasWorlds => Worlds.Count > 0;

    /// <summary>正在管理哪个世界的数据包；为 null 时显示世界列表。</summary>
    public WorldItem? DataPackWorld { get; private set; }

    public bool IsManagingDataPacks => DataPackWorld is not null;

    /// <summary>存档页签的 世界列表"视图（还没进入某个世界时）。</summary>
    public bool ShowWorldPicker => IsDataPackTab && !IsManagingDataPacks;

    public ICommand ManageDataPacksCommand { get; }
    public ICommand BackToWorldsCommand { get; }

    /// <summary>清空当前内容目录下的 .trash（删除/升级模组时的备份）。需要点两次确认。</summary>
    public ICommand EmptyTrashCommand { get; }

    private string _trashText = string.Empty;
    private bool _hasTrash;
    private bool _trashConfirmPending;

    /// <summary>回收站摘要（"回收站：3 个文件，12.4 MB"）。没有内容时为空串。</summary>
    public string TrashText
    {
        get => _trashText;
        private set => SetProperty(ref _trashText, value);
    }

    /// <summary>当前内容目录是否有回收站内容（决定是否显示清空入口）。</summary>
    public bool HasTrash
    {
        get => _hasTrash;
        private set
        {
            if (!SetProperty(ref _hasTrash, value)) return;
            (EmptyTrashCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// 统计 / 刷新回收站信息。
    /// .trash 是"删除 / 升级模组"时的兜底备份，用户平时看不到，容易一直占着磁盘。
    /// </summary>
    private void RefreshTrashInfo(string? directory)
    {
        _trashConfirmPending = false;

        if (string.IsNullOrWhiteSpace(directory))
        {
            HasTrash = false;
            TrashText = string.Empty;
            return;
        }

        try
        {
            var trash = Path.Combine(directory, ContentScanner.TrashDirectoryName);
            if (!Directory.Exists(trash))
            {
                HasTrash = false;
                TrashText = string.Empty;
                return;
            }

            var count = 0;
            long bytes = 0;
            foreach (var file in Directory.EnumerateFiles(trash, "*", SearchOption.AllDirectories))
            {
                count++;
                try
                {
                    bytes += new FileInfo(file).Length;
                }
                catch
                {
                    // 统计不到大小的文件只影响显示
                }
            }

            if (count == 0)
            {
                HasTrash = false;
                TrashText = string.Empty;
                return;
            }

            HasTrash = true;
            TrashText = $"回收站：{count} 个文件，{FormatBytes(bytes)}";
        }
        catch
        {
            HasTrash = false;
            TrashText = string.Empty;
        }
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / 1024d / 1024d / 1024d:N1} GB",
        >= 1024L * 1024 => $"{bytes / 1024d / 1024d:N1} MB",
        >= 1024 => $"{bytes / 1024d:N0} KB",
        _ => $"{bytes} B",
    };

    /// <summary>清空回收站：第一次点只切换成确认文案，第二次才真的删。</summary>
    private async Task EmptyTrashAsync()
    {
        var instance = SelectedInstance;
        var kind = SelectedTab.ContentKind;
        if (instance is null || kind is not { } contentKind) return;

        var directory = ResolveContentDirectory(contentKind);
        if (directory is null) return;

        var trash = Path.Combine(directory, ContentScanner.TrashDirectoryName);

        if (!_trashConfirmPending)
        {
            _trashConfirmPending = true;
            TrashText = "再点一次「清空回收站」确认彻底删除（不可恢复）";
            return;
        }

        _trashConfirmPending = false;
        try
        {
            await Task.Run(() =>
            {
                if (Directory.Exists(trash)) Directory.Delete(trash, recursive: true);
            });
            Status = "已清空回收站";
        }
        catch (Exception ex)
        {
            Status = $"清空回收站失败：{ex.Message}";
        }

        RefreshTrashInfo(directory);
    }

    /// <summary>进入某个世界的数据包管理页。</summary>
    private async Task ManageDataPacksAsync()
    {
        if (SelectedWorld is not { } world) return;

        DataPackWorld = world;

        // 换世界= 换安装目标：上一轮的搜索结果与待确认计划都不再适用
        IsContentDownloadMode = false;
        ResetSearchState();

        RaiseWorldViewChanged();

        Status = $"正在管理「{world.Name}」的数据包…";
        await RefreshContentAsync();
    }

    /// <summary>返回存档（世界列表）。</summary>
    private void BackToWorlds()
    {
        DataPackWorld = null;

        // 离开世界：下载模式与搜索结果都跟着作废（结果只对那个世界有效）
        IsContentDownloadMode = false;
        ResetSearchState();

        RaiseWorldViewChanged();

        Content.Clear();
        OnPropertyChanged(nameof(IsContentEmpty));
        OnPropertyChanged(nameof(IsContentEmptyOrNotList));
        RaiseCommandStates();
        UpdateDataPackTabCount();

        Status = "已返回存档列表";
    }

    private void RaiseWorldViewChanged()
    {
        (OpenContentFolderCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(DataPackWorld));
        OnPropertyChanged(nameof(IsManagingDataPacks));
        OnPropertyChanged(nameof(ShowWorldPicker));
        OnPropertyChanged(nameof(ContentEmptyHint));
        RaisePaneVisibilityChanged();
    }

    /// <summary>
    /// 面板 / 操作条/ 空提示的可见性。
    ///
    /// 这些都是派生属性（`=>` 现算），XAML 只在收到通知时才会重新求值。
    /// 因此**任何**输入变化（页面、选中实例、页签、数据包视图）都必须走这里，
    /// 否则就会留下"上了旧面板 / 两排按钮叠在一起 / 日志页签点不开"这类回归。
    /// </summary>
    private void RaisePaneVisibilityChanged()
    {
        OnPropertyChanged(nameof(ShowOverview));
        OnPropertyChanged(nameof(ShowContentPane));
        OnPropertyChanged(nameof(ShowContentList));
        OnPropertyChanged(nameof(ShowContentRows));
        OnPropertyChanged(nameof(IsSearchPanelVisible));
        OnPropertyChanged(nameof(IsContentFilterVisible));
        OnPropertyChanged(nameof(IsContentEmptyOrNotList));
        OnPropertyChanged(nameof(ShowLog));
        OnPropertyChanged(nameof(ShowExport));
    }

    /// <summary>数据包是 1.13 才有的功能。</summary>
    private bool _supportsDataPacks;

    public bool IsDataPackTab => SelectedTab.ContentKind == ContentKind.DataPack;

    /// <summary>重新枚举世界，并给每一行挂上操作（打开目录 / 数据包// 删除）。</summary>
    private void LoadWorlds()
    {
        Worlds.Clear();

        if (SelectedInstance is { } instance && Directory.Exists(instance.SavesDirectory))
        {
            try
            {
                foreach (var directory in new DirectoryInfo(instance.SavesDirectory)
                             .EnumerateDirectories()
                             .OrderByDescending(item => item.LastWriteTimeUtc))
                {
                    // 只认真正的世界：有 level.dat
                    if (!File.Exists(Path.Combine(directory.FullName, "level.dat"))) continue;

                    Worlds.Add(new WorldItem(
                        directory.Name,
                        directory.FullName,
                        directory.LastWriteTime,
                        _supportsDataPacks,
                        OpenWorldFolder,
                        ManageWorldDataPacks,
                        DeleteWorld));
                }
            }
            catch
            {
                // 读不了就当没有世界
            }
        }

        OnPropertyChanged(nameof(HasWorlds));
        OnPropertyChanged(nameof(ContentEmptyHint));
        UpdateDataPackTabCount();
    }

    /// <summary>
    /// 存档页签上的数字。
    ///
    /// 没进世界时是"世界数"（这一页列的就是世界），进了世界才是 该世界的数据包数"。
    /// 以前这个数字只在扫描成功时才被赋值，所以 先看过某个世界的数据包、再切到没有存档的实例
    /// 会把上一个实例的数字留在页签上（实例明明 0 个存档，页签却写「存档 1」）。
    /// </summary>
    private void UpdateDataPackTabCount()
    {
        var tab = ContentTabs.FirstOrDefault(item => item.ContentKind == ContentKind.DataPack);
        if (tab is null) return;

        tab.Count = SelectedInstance is null
            ? 0
            : DataPackWorld is null
                // 用实例自己的存档数：停在「日志」页换实例时 Worlds 还没加载、
                // 读 Worlds.Count 会把页签数字清成 0。
                ? SelectedInstance.SaveCount
                : Content.Count;
    }

    /// <summary>世界行上的「打开目录」：打开世界本身（里面才有 datapacks/、region/、level.dat）。</summary>
    private async void OpenWorldFolder(WorldItem world)
        => await OpenDirectoryAsync(world.Directory);

    /// <summary>进入某个世界的数据包管理页。</summary>
    private async void ManageWorldDataPacks(WorldItem world)
    {
        if (!world.CanManageDataPacks)
        {
            Status = $"「{world.Name}」的游戏版本没有数据包功能（1.13 起才有）";
            return;
        }

        DataPackWorld = world;
        RaiseWorldViewChanged();

        Status = $"正在管理「{world.Name}」的数据包…";
        await RefreshContentAsync();
    }

    /// <summary>仅供诊断：外部改动了 saves 之后重新枚举。</summary>
    public void LoadWorldsForTest() => LoadWorlds();

    private string? _pendingWorldDelete;

    /// <summary>删除世界：两次点击确认（会删掉 level.dat 与所有区块数据，不可恢复）。</summary>
    private void DeleteWorld(WorldItem world)
    {
        if (IsSelectedInstanceRunning)
        {
            Status = "这个实例正在运行，先关闭游戏再删除存档。";
            return;
        }

        if (!string.Equals(_pendingWorldDelete, world.Directory, StringComparison.OrdinalIgnoreCase))
        {
            _pendingWorldDelete = world.Directory;
            Status = $"将删除世界「{world.Name}」（含所有区块与数据包，不可恢复）。再点一次确认。";
            return;
        }

        _pendingWorldDelete = null;

        try
        {
            Directory.Delete(world.Directory, recursive: true);
            LoadWorlds();

            if (DataPackWorld is { } managed &&
                string.Equals(managed.Directory, world.Directory, StringComparison.OrdinalIgnoreCase))
            {
                DataPackWorld = null;
                RaiseWorldViewChanged();
            }

            Status = $"已删除世界「{world.Name}」";
            LauncherLog.Write(_launcher.Root, $"已删除世界「{world.Name}」：{world.Directory}");
        }
        catch (Exception ex)
        {
            Status = $"删除世界失败：{ex.GetBaseException().Message}";
            LauncherLog.Write(_launcher.Root, $"删除世界失败 → {ex.GetBaseException().Message}");
        }
    }
    /// <summary>
    /// 内容类型对应的实际目录。
    ///
    /// 数据包是 <c>saves/&lt;世界&gt;/datapacks</c>，所以这里要落到当前选中的世界上。
    /// 其余类型就是实例目录下的固定子目录。
    /// </summary>
    private string? ResolveContentDirectory(ContentKind kind)
    {
        if (SelectedInstance is not { } instance) return null;

        if (!kind.IsPerWorld()) return instance.DirectoryFor(kind);

        return DataPackWorld is { } world
            ? Path.Combine(world.Directory, kind.DirectoryName())
            : null;
    }

    /// <summary>
    /// 真正用于查询模组平台的游戏版本号。
    /// 加载器实例的 VersionId 是 fabric-loader-0.20.1-1.20.1，而平台只认 1.20.1。
    /// </summary>
    public string GameVersionText => _gameVersion;

    /// <summary>
    /// 重新计算实例能力并刷新页签可用性。
    ///
    /// 为什么要禁用而不是隐藏：
    ///   - 隐藏会让人以为"这个启动器不支持模组"；禁用 + 提示能说清"缺的是加载器"。
    ///   - 模组需要加载器；光影还需要 Iris/OptiFine —— 原版客户端根本不读 shaderpacks。
    ///   - 资源包原版就支持，永远可用。
    /// </summary>
    public async Task RefreshCapabilitiesAsync(InstanceListItem instance)
    {
        var loaders = await DetectLoadersAsync(instance);
        _gameVersion = await ResolveGameVersionAsync(instance);
        OnPropertyChanged(nameof(GameVersionText));

        var hasShaderProvider = false;
        try
        {
            if (Directory.Exists(instance.ModsDirectory))
            {
                hasShaderProvider = Directory
                    .EnumerateFiles(instance.ModsDirectory, "*.jar", SearchOption.AllDirectories)
                    .Select(Path.GetFileName)
                    .Any(name => name is not null
                                 && (name.Contains("iris", StringComparison.OrdinalIgnoreCase)
                                     || name.Contains("optifine", StringComparison.OrdinalIgnoreCase)));
            }
        }
        catch
        {
            // 目录读不了就当没有 
        }

        _detectedLoaders = loaders;
        _hasModLoader = loaders.Count > 0;
        // OptiFine 独立版同样会读 shaderpacks，所以不再强调 必须有加载器";
        _hasShaderSupport = hasShaderProvider;
        OnPropertyChanged(nameof(HasModLoader));
        OnPropertyChanged(nameof(DetectedLoadersText));
        OnPropertyChanged(nameof(HasShaderSupport));
        _supportsDataPacks = Version.TryParse(NormalizeGameVersion(_gameVersion), out var dataPackVersion)
                              && dataPackVersion >= new Version(1, 13);
        if (SelectedInstance is { } worldInstance) LoadWorlds();

        ApplyTabAvailability();
        RaiseFolderVisibilityChanged();
        RaiseCommandStates();   // 入口的 CanExecute 也依赖能力，必须一并刷新。
    }

    private void ApplyTabAvailability()
    {
        foreach (var tab in ContentTabs)
        {
            if (tab.ContentKind is not { } kind) continue;

            var (enabled, hint) = kind switch
            {
                ContentKind.Mod => (
                    _hasModLoader,
                    "该实例没有安装模组加载器（Fabric / Forge / NeoForge / Quilt），"
                    + "模组不会被游戏加载。请先安装加载器。"),

                ContentKind.ShaderPack => (
                    _hasShaderSupport,
                    "该实例缺少光影支持（Iris 或 OptiFine），原版客户端不会读 shaderpacks。"
                    + "安装 Iris 后即可使用。"),

                ContentKind.DataPack => (
                    true,
                    ""),

                _ => (true, ""),
            };

            tab.SetAvailability(enabled, hint);
        }

        // 当前页签恰好被禁用（换了实例、或删掉了 Iris）→ 退回概览
        if (SelectedTab.ContentKind is { } selectedKind
            && ContentTabs.FirstOrDefault(tab => tab.ContentKind == selectedKind) is { IsEnabled: false })
        {
            SelectedTab = ContentTabs[0];
        }
    }


    // 除了目录存在，还要 该实例真的用得上"：没有加载器不给「打开 mods」，没有 Iris/OptiFine 不给「打开光影」。
    // 只有目录真实存在才显示入口：用户没装光影就不该看到一个点了也只会新建空文件夹的按钮。

    public bool HasModsDirectory =>
        SelectedInstance is not null && HasModLoader && Directory.Exists(SelectedInstance.ModsDirectory);

    public bool HasResourcePacksDirectory =>
        SelectedInstance is not null && Directory.Exists(SelectedInstance.ResourcePacksDirectory);

    public bool HasShaderPacksDirectory =>
        SelectedInstance is not null && HasShaderSupport && Directory.Exists(SelectedInstance.ShaderPacksDirectory);

    // ---- 实例设置（概览页直接编辑）---

    private const int MinimalMemoryMb = 512;
    private const int MaximalMemoryMb = 65536;
    private const int MinimalWindowSide = 320;
    private const int MaximalWindowSide = 7680;

    private ResolutionPreset? _selectedPreset;    public decimal MinimalMemory => MinimalMemoryMb;
    public decimal MaximalMemory => MaximalMemoryMb;
    public decimal MinimalWindowSideValue => MinimalWindowSide;
    public decimal MaximalWindowSideValue => MaximalWindowSide;

    public ObservableCollection<ResolutionPreset> ResolutionPresets { get; } = new()
    {
        new("854 × 480", 854, 480),
        new("1024 × 768", 1024, 768),
        new("1280 × 720", 1280, 720),
        new("1366 × 768", 1366, 768),
        new("1600 × 900", 1600, 900),
        new("1920 × 1080", 1920, 1080),
        new("2560 × 1440", 2560, 1440),
        new("3840 × 2160", 3840, 2160),
    };

    /// <summary>内存（MB）。用 decimal? 是为了直接绑到 NumericUpDown.Value，省掉转换器。</summary>
    public decimal? MemoryMb
    {
        get => SelectedInstance?.MemoryMb;
        set
        {
            if (SelectedInstance is not { } item || value is not { } raw) return;

            var memory = Math.Clamp((int)Math.Round(raw), MinimalMemoryMb, MaximalMemoryMb);
            if (item.MemoryMb == memory) return;

            item.ApplySettings(item.Model.Settings with { MemoryMb = memory });
            OnPropertyChanged();
            OnPropertyChanged(nameof(EffectiveMemoryMb));
            ScheduleInstanceSave();
        }
    }

    /// <summary>自动内存：按当前空闲内存与模组数量估算最大堆。</summary>
    public bool AutoMemory
    {
        get => SelectedInstance?.Model.Settings.AutoMemory ?? false;
        set
        {
            if (SelectedInstance is not { } item) return;
            if (item.Model.Settings.AutoMemory == value) return;

            item.ApplySettings(item.Model.Settings with { AutoMemory = value });
            OnPropertyChanged();
            OnPropertyChanged(nameof(MemoryAutoHint));
            OnPropertyChanged(nameof(EffectiveMemoryMb));
            ScheduleInstanceSave();
        }
    }

    /// <summary>
    /// 概览页「内存」输入框显示的值。
    ///
    /// 以前直接绑 MemoryMb：开了自动内存后框里仍是存储值（例如 4096），
    /// 用户会以为自动没生效（2026-11-09 用户实测反馈）。
    /// 现在自动模式显示自动算出来的值（含整合包预设下限），手动模式显示并可编辑 MemoryMb。
    /// </summary>
    public decimal? EffectiveMemoryMb
    {
        get
        {
            if (SelectedInstance is not { } item) return null;
            if (!item.Model.Settings.AutoMemory) return item.Model.Settings.MemoryMb;

            var (total, available) = MemoryAutoCalculator.GetMemoryInfo();
            return MemoryAutoCalculator
                .Recommend(item.ModsCount, item.ModpackName, total, available, item.Model.Settings.MemoryFloorMb)
                .MemoryMb;
        }
        set
        {
            if (SelectedInstance is not { } item || value is not { } raw) return;
            if (item.Model.Settings.AutoMemory) return;   // 自动模式下框是禁用的，不该写

            var memory = Math.Clamp((int)Math.Round(raw), MinimalMemoryMb, MaximalMemoryMb);
            if (item.MemoryMb == memory) return;

            item.ApplySettings(item.Model.Settings with { MemoryMb = memory });
            OnPropertyChanged();
            OnPropertyChanged(nameof(EffectiveMemoryMb));
            ScheduleInstanceSave();
        }
    }
    /// <summary>自动内存的说明文字（只在开启时显示）。</summary>
    public string MemoryAutoHint
    {
        get
        {
            if (SelectedInstance is not { } item || !item.Model.Settings.AutoMemory) return "";

            var (total, available) = MemoryAutoCalculator.GetMemoryInfo();
            var recommendation = MemoryAutoCalculator.Recommend(
                item.ModsCount, item.ModpackName, total, available,
                item.Model.Settings.MemoryFloorMb);
            return MemoryAutoCalculator.Describe(recommendation, total, available);
        }
    }

    public decimal? WindowWidth
    {
        get => SelectedInstance?.WindowWidth;
        set
        {
            if (SelectedInstance is not { } item || value is not { } raw) return;

            var width = Math.Clamp((int)Math.Round(raw), MinimalWindowSide, MaximalWindowSide);
            if (item.WindowWidth == width) return;

            item.ApplySettings(item.Model.Settings with { WindowWidth = width });
            OnPropertyChanged();
            SyncPresetFromInstance();
            ScheduleInstanceSave();
        }
    }

    public decimal? WindowHeight
    {
        get => SelectedInstance?.WindowHeight;
        set
        {
            if (SelectedInstance is not { } item || value is not { } raw) return;

            var height = Math.Clamp((int)Math.Round(raw), MinimalWindowSide, MaximalWindowSide);
            if (item.WindowHeight == height) return;

            item.ApplySettings(item.Model.Settings with { WindowHeight = height });
            OnPropertyChanged();
            SyncPresetFromInstance();
            ScheduleInstanceSave();
        }
    }

    /// <summary>下拉选择预设分辨率：选中即填入宽高，其余逻辑和手动输入一致。</summary>
    public ResolutionPreset? SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            // 下拉在实例切换时会被清空（赋 null），那不算用户操作。
            if (!SetProperty(ref _selectedPreset, value) || value is null) return;
            if (SelectedInstance is not { } item) return;

            item.ApplySettings(item.Model.Settings with
            {
                WindowWidth = value.Width,
                WindowHeight = value.Height,
            });

            OnPropertyChanged(nameof(WindowWidth));
            OnPropertyChanged(nameof(WindowHeight));
            ScheduleInstanceSave();
        }
    }

    private void SyncPresetFromInstance()
    {
        var item = SelectedInstance;
        _selectedPreset = item is null
            ? null
            : ResolutionPresets.FirstOrDefault(preset =>
                preset.Width == item.WindowWidth && preset.Height == item.WindowHeight);

        OnPropertyChanged(nameof(SelectedPreset));
    }

    // ---- 实例高级选项（概览页，默认收起）----

    private bool _isAdvancedOptionsOpen;

    /// <summary>高级选项面板是否展开（纯界面状态，不落盘）。</summary>
    public bool IsAdvancedOptionsOpen
    {
        get => _isAdvancedOptionsOpen;
        set => SetProperty(ref _isAdvancedOptionsOpen, value);
    }

    /// <summary>额外的 JVM 参数，一行一个。</summary>
    public string InstanceJvmArgumentsText
    {
        get => SelectedInstance is { } item
            ? string.Join('\n', item.Model.Settings.ExtraJvmArguments)
            : "";
        set
        {
            if (SelectedInstance is not { } item) return;

            var arguments = ParseArgumentLines(value);
            if (arguments.SequenceEqual(item.Model.Settings.ExtraJvmArguments)) return;

            item.ApplySettings(item.Model.Settings with { ExtraJvmArguments = arguments });
            OnPropertyChanged();
            ScheduleInstanceSave();
        }
    }

    /// <summary>额外的游戏参数，一行一个。</summary>
    public string InstanceGameArgumentsText
    {
        get => SelectedInstance is { } item
            ? string.Join('\n', item.Model.Settings.ExtraGameArguments)
            : "";
        set
        {
            if (SelectedInstance is not { } item) return;

            var arguments = ParseArgumentLines(value);
            if (arguments.SequenceEqual(item.Model.Settings.ExtraGameArguments)) return;

            item.ApplySettings(item.Model.Settings with { ExtraGameArguments = arguments });
            OnPropertyChanged();
            ScheduleInstanceSave();
        }
    }

    /// <summary>自定义游戏窗口标题；留空表示不修改。</summary>
    public string InstanceCustomTitle
    {
        get => SelectedInstance?.Model.Settings.CustomTitle ?? "";
        set
        {
            if (SelectedInstance is not { } item) return;

            var title = (value ?? "").Trim();
            if (string.Equals(title, item.Model.Settings.CustomTitle ?? "", StringComparison.Ordinal)) return;

            item.ApplySettings(item.Model.Settings with { CustomTitle = title.Length == 0 ? null : title });
            OnPropertyChanged();
            ScheduleInstanceSave();
        }
    }

    /// <summary>自定义横幅（主界面标题右侧的黄色标语）；留空表示用原版。</summary>
    public string InstanceSplashText
    {
        get => SelectedInstance?.Model.Settings.SplashText ?? "";
        set
        {
            if (SelectedInstance is not { } item) return;

            // splashes.txt 是逐行列表；这里只取第一行，避免用户输入换行后游戏随机挑到一条
            var text = (value ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (string.Equals(text, item.Model.Settings.SplashText ?? "", StringComparison.Ordinal)) return;

            item.ApplySettings(item.Model.Settings with { SplashText = text.Length == 0 ? null : text });
            OnPropertyChanged();
            ScheduleInstanceSave();
        }
    }

    private static List<string> ParseArgumentLines(string? text) =>
        (text ?? "")
        .Split('\n')
        .Select(line => line.Trim())
        .Where(line => line.Length > 0)
        .ToList();

    private void NotifyAdvancedOptionsChanged()
    {
        OnPropertyChanged(nameof(InstanceJvmArgumentsText));
        OnPropertyChanged(nameof(InstanceGameArgumentsText));
        OnPropertyChanged(nameof(InstanceCustomTitle));
        OnPropertyChanged(nameof(InstanceSplashText));
    }
    /// <summary>
    /// 立刻落盘。
    ///
    /// 不做防抖定时器：文件只有几 KB，逐次写入的代价可以忽略；
    /// 而定时器会带来 改完立刻关窗口就丢设置 的问题，得不偿失。
    /// 并发写入用一个信号量串行化，「*写入时重新读取当前值***。
    /// 这样即使多次保存交错，最后落盘的一定是最新状态。
    /// </summary>
    private void ScheduleInstanceSave() => _ = SaveInstanceSettingsAsync();

    private readonly SemaphoreSlim _saveLock = new(1, 1);

    private async Task SaveInstanceSettingsAsync()
    {
        await _saveLock.WaitAsync();
        try
        {
            if (SelectedInstance is not { } item) return;

            var store = new JsonInstanceStore(_launcher);
            var catalog = new InstanceCatalog(await store.LoadAsync());

            if (catalog.UpdateSettings(item.Model.Id, item.Model.Settings) is null) return;
            await store.SaveAsync(catalog.Instances);

            Status = $"已保存：{item.Name} · {item.MemoryMb} MB · {item.WindowWidth}×{item.WindowHeight}";
        }
        catch (Exception ex)
        {
            Status = $"保存设置失败：{ex.GetBaseException().Message}";
            LauncherLog.Write(_launcher.Root, $"保存实例设置失败 → {ex.GetBaseException().Message}");
        }
        finally
        {
            _saveLock.Release();
        }
    }

    /// <summary>供诊断测试用：等待一次落盘完成（正常界面路径是即发即忘）。</summary>
    public Task SaveSettingsNowAsync() => SaveInstanceSettingsAsync();

    // ---- 页签与内容----

    public ObservableCollection<ContentTabItem> ContentTabs { get; }

    public ContentTabItem SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (value is null) return;

            // 不可用的页签点了也不进去：只给原因，不改选中项。
            //
            // 控件那边的选中项已经被点成这个页签了，靠这里发 PropertyChanged 推不回去
            // （源值没变，绑定不会回写目标值），所以回退放在 MainWindow 的
            // SelectionChanged 里做 —— 见 OnTabSelectionChanged。
            if (!value.IsEnabled)
            {
                Status = value.TabTip ?? "该页签当前不可用";
                return;
            }

            var previousKind = _selectedTab.ContentKind;
            if (!SetProperty(ref _selectedTab, value)) return;

            // 换了内容类型就等于退出下载模式（下面会把结果与计划一起清掉）
            if (previousKind != value.ContentKind) IsContentDownloadMode = false;

            OnPropertyChanged(nameof(IsOverview));
            OnPropertyChanged(nameof(IsContentList));
            OnPropertyChanged(nameof(IsLogTab));
            OnPropertyChanged(nameof(IsExportTab));
            OnPropertyChanged(nameof(ShowExport));
            OnPropertyChanged(nameof(IsModsTab));
            OnPropertyChanged(nameof(IsDataPackTab));
            OnPropertyChanged(nameof(IsCategoryFilterVisible));
            OnPropertyChanged(nameof(CategoryFilterTip));
            OnPropertyChanged(nameof(IsSecondaryCategoryVisible));
            OnPropertyChanged(nameof(SecondaryCategoryLabel));
            OnPropertyChanged(nameof(SecondaryCategoryTip));

            // 进导出页时把表单填成当前实例的默认值（名称、勾选摘要）
            if (value.Kind == DetailTabKind.Export) RefreshExportForm();

            // 分类清单跟着内容类型走：模组是内容类 14 项，资源包/光影用 Modrinth 标签
            if (value.ContentKind is { } contentType && contentType.SupportsDownload())
                _ = EnsureCategoriesForKindAsync(contentType);
            else if (_searchCategoryIndex != 0)
                SearchCategoryIndex = 0;
            if (value.ContentKind == ContentKind.DataPack)
            {
                DataPackWorld = null;
                LoadWorlds();
            }
            else if (DataPackWorld is not null)
            {
                // 离开存档页签：清掉"正在管理的世界"，否则返回存档"头部会留在别的页签上
                DataPackWorld = null;
                Content.Clear();
            }
            RaiseWorldViewChanged();
            OnPropertyChanged(nameof(SearchPlaceholder));
            RaiseContentKindTextChanged();
            RaiseCommandStates();
            UpdateLogTimer();

            // 内容类型变了（模组 → 资源包）→ 搜索结果与待确认计划都不再适用
            if (previousKind != value.ContentKind)
            {
                ResetSearchState();

                // CurseForge 没有光影分类，切到光影时把来源切到 Modrinth
                if (value.ContentKind is { } tabKind && tabKind.CurseForgeClassId() is null)
                    SearchSourceIndex = 0;
            }

            // 回到内容页签：上一轮的结果还在就恢复下载模式 —— 那批结果只在这个模式里有入口。
            // 不恢复等于把它们藏起来了（页签上没有任何按钮能再打开它们）。
            if (IsContentList
                && SearchResults.Count > 0
                && SelectedTab.ContentKind is { } restorable
                && restorable.SupportsDownload()
                && (!restorable.IsPerWorld() || ResolveContentDirectory(restorable) is not null))
                IsContentDownloadMode = true;

            if (IsLogTab) _ = RefreshLogAsync();
            else if (!IsExportTab) _ = RefreshContentAsync();
        }
    }

    public bool IsOverview => SelectedTab.Kind == DetailTabKind.Overview;

    public bool IsContentList => SelectedTab.Kind == DetailTabKind.Content;

    public bool IsLogTab => SelectedTab.Kind == DetailTabKind.Log;

    public bool IsExportTab => SelectedTab.Kind == DetailTabKind.Export;

    public bool ShowExport => IsInstancePage && HasSelection && IsExportTab;

    /// <summary>当前是否在模组页签（"检查更新" 只对模组有意义）。</summary>
    public bool IsModsTab => SelectedTab.ContentKind == ContentKind.Mod;

    public bool ShowOverview => IsInstancePage && HasSelection && IsOverview;
    /// <summary>内容面板整体：实例页 + 选中实例 + 内容类页签。切页面/切页签/换实例都会通知。</summary>
    public bool ShowContentPane => IsInstancePage && HasSelection && IsContentList;

    public bool ShowContentList =>
        IsInstancePage && HasSelection && IsContentList && (!IsDataPackTab || IsManagingDataPacks);
    public bool ShowLog => IsInstancePage && HasSelection && IsLogTab;

    /// <summary>空列表提示：只在这个面板里、且确实为空时显示。</summary>
    public bool IsContentEmptyOrNotList => ShowContentRows && IsContentEmpty;



    public ObservableCollection<ContentEntryItem> Content { get; } = new();

    /// <summary>
    /// 列表里高亮选中的项（ListBox 多选）。批量启用/禁用/升级。
    /// 有选中时只作用于选中项，没有选中时作用于全部。
    /// </summary>
    private readonly List<ContentEntryItem> _selectedContent = new();

    public int ContentSelectionCount => _selectedContent.Count;

    public bool HasContentSelection => ContentSelectionCount > 0;

    public string ContentSelectionText => HasContentSelection ? $"已选 {ContentSelectionCount} 页" : "";

    /// <summary>由窗口的 SelectionChanged 同步（避免在 VM 里依赖Avalonia 控件）。</summary>
    public void SetSelectedContent(IEnumerable<ContentEntryItem> items)
    {
        _selectedContent.Clear();
        _selectedContent.AddRange(items);

        OnPropertyChanged(nameof(ContentSelectionCount));
        OnPropertyChanged(nameof(HasContentSelection));
        OnPropertyChanged(nameof(ContentSelectionText));
        RaiseCommandStates();
    }

    /// <summary>
    /// 内容页签的后台图标 识别任务。正常界面不等它；诊断（--exercise-memory）
    /// 需要等它跑完才能拿到 图标全加载完"的那一刻。
    /// 用列表是因为折叠/筛选会连续触发多次刷新，不能只等最后一次。
    /// </summary>
    private readonly List<Task> _contentMetadataTasks = new();

    private void TrackContentMetadata(Task task)
    {
        lock (_contentMetadataTasks)
        {
            _contentMetadataTasks.RemoveAll(item => item.IsCompleted);
            _contentMetadataTasks.Add(task);
        }
    }

    internal async Task WaitForContentMetadataAsync(TimeSpan timeout)
    {
        Task[] pending;
        lock (_contentMetadataTasks)
            pending = _contentMetadataTasks.Where(item => !item.IsCompleted).ToArray();

        if (pending.Length == 0) return;

        try
        {
            await Task.WhenAll(pending).WaitAsync(timeout);
        }
        catch
        {
            // 超时/失败都继续往下走，快照里会反映实际状态
        }
    }

    /// <summary>诊断入口：输出一行内存快照（可选先强制 GC），并写入 memory.log（若已启用）。</summary>
    public string CaptureMemory(string label, bool forceCollect = false)
    {
        if (forceCollect) MemorySnapshot.ForceCollect();

        var context =
            $"instance={SelectedInstance?.Id ?? "-"} tab={SelectedTab?.Title ?? "-"} "
            + $"content={Content.Count} rows={_modItemCache.Count} "
            + $"iconRows={Content.Count(item => item.Icon is not null)} "
            + $"iconCache={_icons.CachedCount} iconLeases={_icons.LeaseCount}";

        var snapshot = MemorySnapshot.Capture(label, context);
        MemoryTrace.Write(label, context);
        return snapshot.ToLine();
    }

    public bool IsContentEmpty => Content.Count == 0;

    /// <summary>
    /// 列表为空时显示什么。
    ///
    /// 关键区分：文件夹里 *有文件*、只是被筛选/折叠挡住时，不能说 文件夹是空的" —— 
    /// 用户会以为文件丢了（数据包页输入搜索词后显示"这个世界还没有数据包"就是这个坑）。
    /// </summary>
    public string ContentEmptyHint
    {
        get
        {
            var kindName = SelectedTab.ContentKind?.DisplayName() ?? "内容";

            // 有筛选词时先报 "没匹配"，哪怕文件夹本来就是空的 —— 
            // 否则用户输入完搜索词却被告知"文件夹是空的"，会以为文件丢了。
            if (!string.IsNullOrWhiteSpace(_contentFilterQuery))
            {
                return _contentFileTotal > 0
                    ? $"没有匹配「{_contentFilterQuery.Trim()}」的{kindName}"
                      + $"（共 {_contentFileTotal} 个）；清空筛选框就能看到全部。"
                    : $"没有匹配「{_contentFilterQuery.Trim()}」的{kindName}。"
                      + "这里还没有任何文件，清空筛选框可以去下载。";
            }

            if (_contentFileTotal > 0)
            {
                // 有文件却全被挡住：模组页最常见的是"隐藏整合包自带模组"
                return SelectedTab.ContentKind == ContentKind.Mod
                    ? $"已折叠 {_contentFileTotal} 个整合包自带模组；取消勾选「隐藏整合包自带模组」即可看到。"
                    : $"有 {_contentFileTotal} 个{kindName}，但当前都被过滤掉了（检查筛选条件）。";
            }

            return SelectedTab.ContentKind switch
            {
                ContentKind.Mod => "mods 文件夹是空的。把 .jar 放进这个文件夹（或将来自动安装），就会出现在这里。",
                ContentKind.ResourcePack => "resourcepacks 文件夹是空的。支持 .zip 和文件夹两种形式。",
                ContentKind.ShaderPack => "shaderpacks 文件夹是空的。光影通常需要配合 Iris / OptiFine 使用。",
                ContentKind.DataPack => "这个世界还没有数据包。点「下载数据包」从 Modrinth 安装，或把 .zip 放进该世界的 datapacks 文件夹。",
                _ => "",
            };
        }
    }

    /// <summary>本次扫描在筛选前找到的文件总数（判断 是 否被筛选 用）。</summary>
    private int _contentFileTotal;

    // ---- 状态----

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public string Status
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    public string ExportStatus
    {
        get => _exportStatus;
        private set => SetProperty(ref _exportStatus, value);
    }

    // ---- 命令 ----

    public ICommand RefreshCommand { get; }
    public ICommand OpenGameFolderCommand { get; }
    public ICommand OpenModsFolderCommand { get; }
    public ICommand OpenResourcePacksFolderCommand { get; }
    public ICommand OpenShaderPacksFolderCommand { get; }
    public ICommand OpenSavesFolderCommand { get; }
    public ICommand OpenContentFolderCommand { get; }
    public ICommand DisableAllCommand { get; }
    public ICommand EnableAllCommand { get; }

    private bool CanBulk => IsContentList && SelectedInstance is not null && Content.Count > 0;

    // ---- 内容加载 ----

    /// <summary>重新扫描当前页签对应的目录。公开是为了让无头诊断（--dump-instances）也能走同一条路径。</summary>
    public async Task RefreshContentAsync()
    {
        var instance = SelectedInstance;
        var kind = SelectedTab.ContentKind;

        await RefreshCountsAsync(instance);

        var directory = kind is { } contentKind ? ResolveContentDirectory(contentKind) : null;

        // 回收站就挂在内容目录下，跟着这次刷新一起统计
        RefreshTrashInfo(directory);

        if (instance is null || kind is not { } resolvedKind || directory is null)
        {
            // 注意：这里**不*递增版本号；
            // 否则"切页签到存档（还没进入世界）"的这次刷新会把稍后那次
            // 真正带世界的扫描结果判为过期并丢弃，列表就永远是空的。
            Content.Clear();
            _contentFileTotal = 0;
            RefreshTrashInfo(null);
            OnPropertyChanged(nameof(IsContentEmpty));
            OnPropertyChanged(nameof(IsContentEmptyOrNotList));
            OnPropertyChanged(nameof(ContentEmptyHint));
            RaiseCommandStates();
            UpdateDataPackTabCount();
            return;
        }

        // 只有"确实要扫描"时才取版本号：最后一次有效扫描获。
        var version = ++_contentScanVersion;

        IReadOnlyList<ContentEntry> entries;
        try
        {
            entries = await Task.Run(() => ContentScanner.Scan(directory, resolvedKind));
        }
        catch (Exception ex)
        {
            Status = $"读取内容失败：{ex.Message}";
            return;
        }


        if (version != _contentScanVersion) return;

        // 模组页：保存扫描结果，折叠/筛选只在内存里移动行对象（见 RebuildModContent）
        if (resolvedKind == ContentKind.Mod)
        {
            RememberModSnapshot(instance, entries);
            RebuildModContent();
        }
        else
        {
            Content.Clear();
            SetSelectedContent(Array.Empty<ContentEntryItem>());
            UpdateCount = 0;   // 列表重建后旧的升级标记已失效

            // 资源包 / 光影同样支持本地筛选：和模组页一致的"筛当选 X"手感。
            // 否则列表上的搜索框对它们就是摆设。
            var query = _contentFilterQuery.Trim();

            // 记住筛选前的总数：为空时要用它区分 "文件夹是空的"和"筛选后没有结果"
            _contentFileTotal = entries.Count;

            foreach (var entry in entries)
            {
                if (query.Length > 0
                    && !entry.FileName.Contains(query, StringComparison.OrdinalIgnoreCase))
                    continue;

                Content.Add(new ContentEntryItem(entry, ToggleAsync, DeleteAsync, UpgradeModAsync, OpenDownloadForAsync));
            }

            RaisePackModFilterChanged();
            OnPropertyChanged(nameof(IsContentEmpty));
            OnPropertyChanged(nameof(ContentEmptyHint));
            OnPropertyChanged(nameof(IsContentEmptyOrNotList));
            RaiseCommandStates();
        }

        UpdateDataPackTabCount();

        // 徽标/R·B·A/图标都不依赖"检查更新：先用缓存，再后台识别一次。
        // 资源包与光影同样适用 —— 它们也能按哈希被认领，只是不按加载器过滤。
        if (Content.Count > 0)
            TrackContentMetadata(LoadContentMetadataAsync(instance, resolvedKind, Content.ToList()));

        MemoryTrace.Write("content-refresh", $"kind={resolvedKind} count={Content.Count}");
    }

    /// <summary>刷新左侧实例行的数量、三个页签的数量，以及概览处目录入口的可见性。</summary>
    private async Task RefreshCountsAsync(InstanceListItem? instance)
    {
        instance?.RefreshContentCounts();
        RaiseFolderVisibilityChanged();

        foreach (var tab in ContentTabs)
        {
            if (tab.ContentKind is not { } kind || instance is null)
            {
                tab.Count = 0;
                continue;
            }

            // 数据包按世界算，数字由UpdateDataPackTabCount 统一维护。
            // 这里再扫一遍只会把"上一个世界的数字"留在页签上。
            if (kind.IsPerWorld()) continue;

            var directory = ResolveContentDirectory(kind);
            if (directory is null)
            {
                tab.Count = 0;
                continue;
            }

            tab.Count = await Task.Run(() => ContentScanner.Scan(directory, kind).Count);
        }

        UpdateDataPackTabCount();
    }

    // ---- 内容操作 ----

    private async Task ToggleAsync(ContentEntryItem item)
    {
        if (SelectedInstance is null || SelectedTab.ContentKind is not { } kind) return;

        var wasEnabled = item.IsEnabled;
        var instance = SelectedInstance;

        try
        {
            var directory = ResolveContentDirectory(kind);
            if (directory is null) return;   // 数据包：还没选世界
            var updated = await Task.Run(() => _contentManager.Toggle(item.Entry, directory));

            // 就地更新这一行：绝不重建集合，否则 ListBox 会丢失选中项（高亮乱跳）
            item.ApplyEntry(updated);
            Status = wasEnabled ? $"已禁用「{updated.Name}" : $"已启用「{updated.Name}";
        }
        catch (Exception ex)
        {
            Status = $"操作失败：{ex.GetBaseException().Message}";
        }

        await RefreshCountsAsync(instance);
        RaiseCommandStates();
    }

    private async Task DeleteAsync(ContentEntryItem item)
    {
        if (SelectedInstance is null || SelectedTab.ContentKind is not { } kind) return;

        var instance = SelectedInstance;

        try
        {
            var directory = ResolveContentDirectory(kind);
            if (directory is null) return;   // 数据包：还没选世界
            var movedTo = await Task.Run(() => _contentManager.Delete(item.Entry, directory));

            Content.Remove(item);
            OnPropertyChanged(nameof(IsContentEmpty));
        OnPropertyChanged(nameof(IsContentEmptyOrNotList));

            Status = $"已移入回收站：{Path.GetFileName(movedTo)}（可从 .trash 恢复）";
        }
        catch (Exception ex)
        {
            Status = $"删除失败：{ex.GetBaseException().Message}";
        }

        await RefreshCountsAsync(instance);
        await RefreshContentAsync();
        RaiseCommandStates();
    }

    private async Task ToggleAllAsync(bool enable)
    {
        if (SelectedInstance is null || SelectedTab.ContentKind is not { } kind) return;

        var instance = SelectedInstance;
        var directory = ResolveContentDirectory(kind);
            if (directory is null) return;   // 数据包：还没选世界
        var scope = _selectedContent.Count > 0 ? _selectedContent.ToList() : Content.ToList();
        var targets = scope.Where(item => item.IsEnabled != enable).ToList();
        var changed = 0;

        try
        {
            foreach (var item in targets)
            {
                var updated = await Task.Run(() => _contentManager.Toggle(item.Entry, directory));
                item.ApplyEntry(updated);
                changed++;
            }

            Status = changed == 0
                ? "没有需要变更的条目"
                : $"{(enable ? "已启用" : "已禁用")} {changed} 个条目"
                  + (_selectedContent.Count > 0 ? $"（选中 {_selectedContent.Count} 项）" : "");
        }
        catch (Exception ex)
        {
            Status = $"批量操作失败（已完成 {changed} 个）：{ex.GetBaseException().Message}";
        }

        await RefreshCountsAsync(instance);
        RaiseCommandStates();
    }

    // ---- 模组升级 ----

    private bool _isCheckingUpdates;
    private int _updateCount;

    public bool IsCheckingUpdates
    {
        get => _isCheckingUpdates;
        private set
        {
            if (!SetProperty(ref _isCheckingUpdates, value)) return;
            OnPropertyChanged(nameof(CheckUpdatesText));
            RaiseCommandStates();
        }
    }

    public int UpdateCount
    {
        get => _updateCount;
        private set
        {
            if (!SetProperty(ref _updateCount, value)) return;
            OnPropertyChanged(nameof(HasUpdates));
            OnPropertyChanged(nameof(UpdateSummaryText));
            OnPropertyChanged(nameof(UpgradeAllText));
            UpgradeAllCommand.RaiseCanExecuteChanged();
        }
    }

    public bool HasUpdates => UpdateCount > 0;

    public string UpdateSummaryText => UpdateCount > 0 ? $"{UpdateCount} 个可升级" : "";

    public string CheckUpdatesText => IsCheckingUpdates ? "检查中…" : "检查更新";

    public ICommand CheckUpdatesCommand { get; }

    public AsyncRelayCommand UpgradeAllCommand { get; }

    private bool _isUpgradingAll;

    public bool IsUpgradingAll
    {
        get => _isUpgradingAll;
        private set
        {
            if (!SetProperty(ref _isUpgradingAll, value)) return;
            OnPropertyChanged(nameof(UpgradeAllText));
            RaiseCommandStates();
        }
    }

    private bool _upgradeAllConfirmPending;

    /// <summary>
    /// 按钮文案：第一次点是"全部升级（N）"，再点一次才真的升。
    /// 批量升级会真的下载新版本并删旧 jar（整合包自带的还可能破坏作者钉的版本组合），
    /// 所以按删除实例那套"两次点击确认"处理。
    /// </summary>
    public string UpgradeAllText => IsUpgradingAll
        ? "升级中…"
        : _upgradeAllConfirmPending
            ? $"再点一次确认升级 {UpdateCount} 个"
            : $"全部升级（{UpdateCount}）";

    private bool CanUpgradeAll => UpdateCount > 0 && !IsUpgradingAll && !IsCheckingUpdates && IsModsTab;

    private bool CanCheckUpdates =>
        SelectedTab.ContentKind == ContentKind.Mod
        && SelectedInstance is not null
        && Content.Count > 0
        && !IsCheckingUpdates
        && !IsUpgradingAll;

    /// <summary>
    /// 检查 mods 目录里的模组是否有新版本。
    ///
    /// 流程：本地 SHA1 → 批量反查 Modrinth → 按实例的游戏版本与加载器取版本列表。
    /// → 判定 → 把结果就地贴到对应的行上（不重建列表）。
    /// </summary>
    private async Task CheckModUpdatesAsync()
    {
        if (SelectedInstance is not { } instance || SelectedTab.ContentKind != ContentKind.Mod) return;

        IsCheckingUpdates = true;

        // 重新检查后旧的确认态作废（数量可能变了）
        _upgradeAllConfirmPending = false;
        OnPropertyChanged(nameof(UpgradeAllText));

        try
        {
            var items = Content.ToList();

            // 整合包自带的模组默认不检查更新（作者钉的是整套版本），只查手动添加的。
            // 但用户把「隐藏整合包自带模组」取消勾选（= 展开查看整合包模组）时，
            // 说明他想连这些一起看，这时也检查它们。
            var modpack = InstanceModpackStore.Load(instance.GameDirectory);
            var packNames = modpack?.PackFiles
                .Select(file => PackFileCollector.LogicalName(file.FileName))
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
                ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            bool IsPackFile(ContentEntryItem item) =>
                packNames.Contains(PackFileCollector.LogicalName(Path.GetFileName(item.Entry.Path)));

            var includePackMods = packNames.Count > 0 && !HidePackMods;

            var checkItems = includePackMods
                ? items.ToList()
                : items.Where(item => !IsPackFile(item)).ToList();

            // 整合包自带的模组优先用整合包自己的平台查：
            // Modrinth 包里的文件基本都在 Modrinth，CF 包里的基本都在 CurseForge。
            // MultiMC 包没有上游平台（ResolvePackSource 返回 null），两边都查。
            var packSource = ResolvePackSource(modpack);
            var packCheckItems = checkItems.Where(IsPackFile).ToList();
            var manualCheckItems = checkItems.Where(item => !IsPackFile(item)).ToList();

            if (items.Count == 0)
            {
                Status = modpack is not null
                    ? "整合包实例：整合包内模组不做单独更新检查（只检查手动添加的模组）"
                    : "mods 目录里没有文件";
                return;
            }

            if (modpack is not null && checkItems.Count == 0)
            {
                // 只清"可升级"标记：识别徽标是哈希算出来的，跟更不更新没关系（清了会变 `?`。
                foreach (var item in items) item.SetUpdate(null);

                UpdateCount = 0;
                _lastCheckedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Status = "整合包实例：整合包内模组不做单独更新检查（只检查手动添加的模组）。";
                LauncherLog.Write(_launcher.Root,
                    $"检查更新 {instance.Id}：整合包实例，跳过 {items.Count} 个自带模组");
                return;
            }

            Status = $"正在检查 {checkItems.Count} 个模组…"
                     + (packNames.Count == 0
                         ? ""
                         : includePackMods
                             ? $"（含 {packCheckItems.Count} 个整合包自带）"
                             : $"（已跳过 {items.Count - checkItems.Count} 个整合包自带模组）")
                     + $"（{DescribeCheckPlatforms(packSource, includePackMods)}）…";

            // 查询要用**游戏版本（*1.20.1），不是加载器 profile 名（fabric-loader-...）
            var gameVersion = await ResolveGameVersionAsync(instance);

            // 加载器：不按加载器过滤会把 Fabric 版本推给 Forge 整合包
            IReadOnlyList<string> loaders = Array.Empty<string>();
            var version = await GameLauncher.TryLoadInstalledVersionAsync(_launcher, instance.VersionId);
            if (version is not null) loaders = LoaderDetector.Detect(version);

            // 手动添加的模组：**不套用整合包的平台偏好**，两个平台都查（Modrinth 先查、CF 补缺口）。
            // 用户自己装的模组跟整合包来源无关，可能来自任何一个平台。
            // 整合包自带的模组：优先走整合包自己的平台 —— CF 包就只查 CurseForge，
            // 避免把 CF 上的模组又拿去 Modrinth 猜一遍（既慢又容易认错）。
            var manualReport = manualCheckItems.Count == 0
                ? EmptyReport(loaders)
                : await _updateService.CheckAsync(
                    manualCheckItems.Select(item => item.Entry.Path).ToList(),
                    gameVersion,
                    loaders,
                    includePrerelease: _settingsIncludePrereleaseUpdates,
                    curseForgeOnly: false);

            var packReport = packCheckItems.Count == 0
                ? EmptyReport(loaders)
                : await _updateService.CheckAsync(
                    packCheckItems.Select(item => item.Entry.Path).ToList(),
                    gameVersion,
                    loaders,
                    includePrerelease: _settingsIncludePrereleaseUpdates,
                    curseForgeOnly: packSource == UpdateSource.CurseForge);

            var report = MergeReports(manualReport, packReport);
            _lastCheckedPaths = checkItems
                .Select(item => item.Entry.Path)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            // 整合包自带的文件明确清掉"可升级"标记，避免旧检查结果残留；
            // ***不能**清识别徽标—— 那是哈希识别的结果，会变。`?`
            foreach (var item in items.Except(checkItems)) item.SetUpdate(null);

            // 就地贴到行上，不重建列表（升级提级 + 识别来源）
            var byPath = report.LocalMods.ToDictionary(local => local.Path, StringComparer.OrdinalIgnoreCase);

            foreach (var item in checkItems)
            {
                item.SetUpdate(report.Updates.FirstOrDefault(update => update.LocalPath == item.Entry.Path));
                item.SetIdentification(
                    byPath.TryGetValue(item.Entry.Path, out var local) ? local.Matched?.Source : null,
                    byPath.TryGetValue(item.Entry.Path, out var matchedLocal) ? matchedLocal.Matched?.Channel : null);
            }

            UpdateCount = report.Updates.Count;
            OnPropertyChanged(nameof(UpgradeAllText));
            Status = DescribeReport(checkItems.Count, report, _settingsIncludePrereleaseUpdates);

            // 图标后补：不影响列表出现
            _ = SaveMetadataAsync(checkItems, report);

            LauncherLog.Write(_launcher.Root,
                $"检查更新 {instance.Id}：文件 {checkItems.Count}，Modrinth {report.ModrinthMatches}、"
                + $"CurseForge {report.CurseForgeMatches}，可升级 {report.Updates.Count}、"
                + $"加载器 [{(loaders.Count == 0 ? "原版" : string.Join(",", loaders))}]"
                + (report.CurseForgeNote is { } note ? $"，CF 说明 {note}" : ""));
        }
        catch (Exception ex)
        {
            Status = $"检查更新失败：{ex.GetBaseException().Message}";
            LauncherLog.Write(_launcher.Root, $"检查更新失败 {instance.Id} → {ex.GetBaseException().Message}");
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    /// <summary>
    /// 从实例的额外游戏参数里还原"一键进服"地址，导出时写进包清单。
    /// 支持 --quickPlayMultiplayer host:port 与 --server host --port p 两种写法。
    /// </summary>
    public static string? ExtractQuickPlayServer(IReadOnlyList<string> gameArguments)
    {
        for (var i = 0; i < gameArguments.Count; i++)
        {
            var arg = gameArguments[i];
            if (i + 1 >= gameArguments.Count) break;

            if (string.Equals(arg, "--quickPlayMultiplayer", StringComparison.OrdinalIgnoreCase))
            {
                return gameArguments[i + 1];
            }

            if (string.Equals(arg, "--server", StringComparison.OrdinalIgnoreCase))
            {
                var host = gameArguments[i + 1];
                var port = i + 3 < gameArguments.Count
                           && string.Equals(gameArguments[i + 2], "--port", StringComparison.OrdinalIgnoreCase)
                    ? gameArguments[i + 3]
                    : "25565";

                return $"{host}:{port}";
            }
        }

        return null;
    }

    /// <summary>
    /// 把整合包预设的启动参数写进实例设置。
    ///
    /// 只在实例还没有自定义参数时写入（避免覆盖用户自己的设置）。
    /// </summary>
    private static InstanceSettings ApplyPackPresets(InstanceSettings settings, ModpackPlan plan)
    {
        var extras = plan.Extras;
        if (extras.IsEmpty) return settings;

        if (extras.JvmArguments.Count > 0 && settings.ExtraJvmArguments.Count == 0)
        {
            settings = settings with { ExtraJvmArguments = extras.JvmArguments.ToList() };
        }

        var gameArgs = ModpackExtras.BuildQuickPlayArguments(extras.QuickPlayServer, plan.Index.GameVersion);
        if (gameArgs.Count > 0 && settings.ExtraGameArguments.Count == 0)
        {
            settings = settings with { ExtraGameArguments = gameArgs };
        }

        return settings;
    }

    /// <summary>空报告：某一组没有要检查的文件时占位，合并逻辑就不用到处判空。</summary>
    private static ModUpdateReport EmptyReport(IReadOnlyList<string> loaders) => new()
    {
        Updates = Array.Empty<ModUpdate>(),
        LocalMods = Array.Empty<LocalModInfo>(),
        ModrinthMatches = 0,
        CurseForgeMatches = 0,
        UnmatchedCount = 0,
        Loaders = loaders,
    };

    /// <summary>把"手动添加的模组"与"整合包自带模组"两份报告合成一份。</summary>
    private static ModUpdateReport MergeReports(ModUpdateReport manual, ModUpdateReport pack) => new()
    {
        Updates = manual.Updates.Concat(pack.Updates).ToList(),
        LocalMods = manual.LocalMods.Concat(pack.LocalMods).ToList(),
        ModrinthMatches = manual.ModrinthMatches + pack.ModrinthMatches,
        CurseForgeMatches = manual.CurseForgeMatches + pack.CurseForgeMatches,
        UnmatchedCount = manual.UnmatchedCount + pack.UnmatchedCount,
        Loaders = manual.Loaders.Count > 0 ? manual.Loaders : pack.Loaders,
        CurseForgeNote = manual.CurseForgeNote ?? pack.CurseForgeNote,
    };

    /// <summary>状态栏里"查哪些平台"的说明。</summary>
    private string DescribeCheckPlatforms(UpdateSource? packSource, bool includePackMods)
    {
        var platforms = _updateService.CurseForgeEnabled ? "Modrinth + CurseForge" : "Modrinth";

        if (!includePackMods || packSource is null) return platforms;

        return packSource == UpdateSource.CurseForge
            ? $"整合包自带走 CurseForge，其余 {platforms}"
            : $"整合包自带走 Modrinth，其余 {platforms}";
    }
    /// <summary>供诊断用：直接触发一次更新检查并等待完成。</summary>
    public Task CheckUpdatesAsync() => CheckModUpdatesAsync();

    /// <summary>
    /// 把检查结果组织成一句人能读的话。
    ///
    /// 三个数字必须分开说清楚："已识别"（平台能认出这是哪个项目的哪个版本）。
    /// "可升级"、以及 未识别"（两个平台都查不到，通常是自制或未上传的模组）。
    /// 早先只报"都已是当前版本"，会把认不出来"错说成"已是最新"。
    /// </summary>
    private static string DescribeReport(int fileCount, ModUpdateReport report, bool includePrerelease)
    {
        // 状态栏只有一行，用 · 分隔并把"已识别"的两个来源压在括号里，尽量不触发省略。
        var upgrades = includePrerelease
            ? $"{report.Updates.Count} 可升级（含测试版）"
            : $"{report.Updates.Count} 可升级";

        var text = $"更新检查：{fileCount} 个文件 · {upgrades} · "
                 + $"{report.MatchedCount} 已识别（Modrinth {report.ModrinthMatches} / CurseForge {report.CurseForgeMatches}）";

        if (report.UnmatchedCount > 0)
            text += $" · {report.UnmatchedCount} 无法识别";

        if (report.CurseForgeNote is { } problem)
            text += $" · CF 不可用（{problem}）";

        return text;
    }

    /// <summary>
    /// 升级单个模组：下载新版 → 旧版移入 .trash ，刷新列表。
    /// 注意新版文件名通常与旧版不同（版本号在文件名里），所以是"新增 + 移除+"。
    /// 不是覆盖。下载失败时不会动任何现有文件。
    /// </summary>
    private async Task UpgradeModAsync(ContentEntryItem item)
    {
        if (SelectedInstance is not { } instance || item.PendingUpdate is not { } update) return;
        if (string.IsNullOrWhiteSpace(update.Latest.DownloadUrl)) return;

        var modsDirectory = instance.ModsDirectory;
        var destination = Path.Combine(modsDirectory, update.Latest.FileName);

        try
        {
            Status = $"正在下载 {update.Latest.FileName}…";

            // CurseForge 通常没有 SHA1，此时只能靠下载器自身的一致性（大小 + 原子落盘）
            var sha1 = string.IsNullOrWhiteSpace(update.Latest.Sha1) ? null : update.Latest.Sha1;
            await _downloader.EnsureFromAsync(new[] { update.Latest.DownloadUrl }, destination, sha1);

            // 下载成功之后才动旧文件
            var movedTo = _contentManager.Delete(item.Entry, modsDirectory);

            Status = $"已升级 {item.Name}：{update.Current.VersionLabel} → {update.Latest.VersionLabel}"
                   + $"（旧版在 {ContentScanner.TrashDirectoryName}\\{Path.GetFileName(movedTo)}）";

            LauncherLog.Write(_launcher.Root,
                $"升级 {item.Entry.FileName} → {update.Latest.FileName}（{update.Current.VersionLabel} → {update.Latest.VersionLabel}，来源 {update.Source}）");
        }
        catch (Exception ex)
        {
            Status = $"升级失败：{ex.GetBaseException().Message}";
            LauncherLog.Write(_launcher.Root, $"升级失败 {item.Entry.FileName} → {ex.GetBaseException().Message}");
        }
        finally
        {
            // 文件集合变了（新增一个新版本、移走一个旧版本），整表刷新
            await RefreshContentAsync();
        }
    }

    /// <summary>
    /// 一键升级所有标记为可升级的模组：逐个下载新版 → → 删旧、，最后统一刷新列表。
    /// 失败不会中断后续项，结束时汇总多少个成功、多少个失败。
    /// </summary>
    /// <summary>
    /// 上一次"检查更新"实际覆盖的文件路径。
    ///
    /// 「全部升级」只升这些 —— 否则会出现"隐藏整合包自带模组、只查了 1 个，
    /// 点全部升级却把展开时残留的 29 个也升了"这种不一致。
    /// </summary>
    private HashSet<string> _lastCheckedPaths = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// 「全部升级」的入口：第一次点只切到确认态并把影响范围写清楚（几个待升级、
    /// 其中几个属于整合包自带），再点一次才真正执行。8 秒不动自动取消。
    /// </summary>
    private async Task UpgradeAllConfirmedAsync()
    {
        if (!_upgradeAllConfirmPending)
        {
            var target = SelectedInstance;
            var scope = _selectedContent.Count > 0 ? _selectedContent.ToList() : Content.ToList();

            var pending = scope
                .Where(item => item.PendingUpdate?.Latest.DownloadUrl is { Length: > 0 })
                .Where(item => _lastCheckedPaths.Count == 0 || _lastCheckedPaths.Contains(item.Entry.Path))
                .ToList();

            if (pending.Count == 0)
            {
                Status = "没有可升级的模组";
                return;
            }

            // 数一下其中有多少是整合包自带的：升级它们可能破坏作者钉好的版本组合
            var packCount = 0;
            if (target is not null && InstanceModpackStore.Load(target.GameDirectory) is { } modpack)
            {
                var packNames = modpack.PackFiles
                    .Select(file => PackFileCollector.LogicalName(file.FileName))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                packCount = pending.Count(item =>
                    packNames.Contains(PackFileCollector.LogicalName(Path.GetFileName(item.Entry.Path))));
            }

            _upgradeAllConfirmPending = true;
            OnPropertyChanged(nameof(UpgradeAllText));

            Status = $"将升级 {pending.Count} 个模组"
                     + (packCount > 0 ? $"（其中 {packCount} 个是整合包自带，升级后可能偏离作者的版本组合）" : "")
                     + "。再点一次确认。";

            // 8 秒没确认就复原，避免按钮一直停在确认态
            _ = Task.Delay(TimeSpan.FromSeconds(8)).ContinueWith(_ =>
            {
                if (!_upgradeAllConfirmPending) return;

                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    _upgradeAllConfirmPending = false;
                    OnPropertyChanged(nameof(UpgradeAllText));
                });
            });

            return;
        }

        _upgradeAllConfirmPending = false;
        OnPropertyChanged(nameof(UpgradeAllText));

        await UpgradeAllAsync();
    }
    private async Task UpgradeAllAsync()
    {
        if (SelectedInstance is not { } instance || IsUpgradingAll) return;

        var scope = _selectedContent.Count > 0 ? _selectedContent.ToList() : Content.ToList();

        // 与"检查更新"保持一致：只升级上次**实际检查过**的那些文件。
        // 否则隐藏整合包自带模组时只查了 N 个，点全部升级却会把展开时残留的更新一起升掉。
        var pending = scope
            .Where(item => item.PendingUpdate?.Latest.DownloadUrl is { Length: > 0 })
            .Where(item => _lastCheckedPaths.Count == 0 || _lastCheckedPaths.Contains(item.Entry.Path))
            .ToList();

        if (pending.Count == 0)
        {
            Status = "没有可升级的模组";
            return;
        }

        IsUpgradingAll = true;
        var succeeded = 0;
        var failures = new List<string>();

        try
        {
            for (var index = 0; index < pending.Count; index++)
            {
                var item = pending[index];
                var update = item.PendingUpdate!;

                Status = $"全部升级 {index + 1}/{pending.Count}：{item.Name} → {update.Latest.VersionLabel}";

                try
                {
                    var destination = Path.Combine(instance.ModsDirectory, update.Latest.FileName);
                    var sha1 = string.IsNullOrWhiteSpace(update.Latest.Sha1) ? null : update.Latest.Sha1;

                    await _downloader.EnsureFromAsync(
                        new[] { update.Latest.DownloadUrl }, destination, sha1);

                    // 下载成功后才删旧文件
                    _contentManager.Delete(item.Entry, instance.ModsDirectory);
                    item.SetUpdate(null);
                    succeeded++;

                    LauncherLog.Write(_launcher.Root,
                        $"批量升级 {item.Entry.FileName} → {update.Latest.FileName}"
                        + $"（{update.Current.VersionLabel} → {update.Latest.VersionLabel}，来源 {update.Source}）");
                }
                catch (Exception ex)
                {
                    failures.Add($"{item.Name}：{ex.GetBaseException().Message}");
                    LauncherLog.Write(_launcher.Root,
                        $"批量升级失败 {item.Entry.FileName} → {ex.GetBaseException().Message}");
                }
            }
        }
        finally
        {
            await RefreshContentAsync();

            IsUpgradingAll = false;
            UpdateCount = 0;

            Status = failures.Count == 0
                ? $"全部升级完成：{succeeded} 个模组"
                : $"升级完成 {succeeded} 个，失败 {failures.Count} 个："
                  + string.Join("、", failures.Take(3))
                  + (failures.Count > 3 ? " …" : "");
        }
    }

    // ---- 搜索与安装----

    private string _searchQuery = "";
    private string _searchSummaryText = "";
    private bool _isSearching;
    private bool _isPlanVisible;
    private bool _isInstalling;
    private InstallPlan? _pendingPlan;
    private string? _pendingDirectory;
    private int _searchSourceIndex;
    private int _searchCategoryIndex;
    private int _searchPageIndex;
    private bool _searchHasNextPage;
    private const int SearchPageSize = 20;
    private bool _suppressVersionReload;
    private ModSearchResultItem? _pendingItem;
    private InstallVersionChoice? _selectedInstallVersion;
    private IReadOnlyList<string> _pendingLoaders = Array.Empty<string>();
    private ContentKind _pendingKind = ContentKind.Mod;
    private string _pendingGameVersion = "";

    /// <summary>该项目在当前游戏版本下可安装的所有版本。</summary>
    public ObservableCollection<InstallVersionChoice> InstallVersions { get; } = new();

    public bool HasInstallVersions => InstallVersions.Count > 0;

    /// <summary>切换版本会重新解析依赖并刷新计划。</summary>
    public InstallVersionChoice? SelectedInstallVersion
    {
        get => _selectedInstallVersion;
        set
        {
            if (!SetProperty(ref _selectedInstallVersion, value)) return;
            if (_suppressVersionReload || value is null) return;

            _ = ResolvePlanForVersionAsync(value);
        }
    }

    /// <summary>搜索分类；模组是固定 14 项，资源包/光影用 Modrinth 标签动态填（首项都是「全部」）。</summary>
    public ObservableCollection<SearchCategoryOption> SearchCategories { get; } = new();

    /// <summary>模组分类的可多选标签（Modrinth 维度，取交集）。</summary>
    public ObservableCollection<SearchCategoryChip> SearchCategoryChips { get; } = new();

    public IReadOnlyList<string> SelectedModrinthCategories =>
        SearchCategoryChips.Where(chip => chip.IsSelected).Select(chip => chip.Slug).ToList();

    /// <summary>模组 + Modrinth 时用标签多选；CurseForge 保持平台原生的单分类下拉。</summary>
    public bool IsModCategoryChipsVisible =>
        SelectedTab?.ContentKind == ContentKind.Mod
        && SelectedSearchSource == UpdateSource.Modrinth
        && SearchCategoryChips.Count > 0;

    public bool IsCategoryComboVisible => IsCategoryFilterVisible && !IsModCategoryChipsVisible;

    /// <summary>下拉按钮上的文字：没选 = 「分类（可多选）」，选了显示前几个。</summary>
    public string SearchCategoryButtonText
    {
        get
        {
            var selected = SearchCategoryChips.Where(chip => chip.IsSelected).Select(chip => chip.Display).ToList();
            if (selected.Count == 0) return "分类（可多选）";

            var shown = string.Join(" + ", selected.Take(3));
            return selected.Count <= 3 ? $"分类：{shown}" : $"分类：{shown} 等 {selected.Count} 项";
        }
    }

    public RelayCommand ClearSearchCategoriesCommand { get; }

    private void ClearSearchCategories()
    {
        foreach (var chip in SearchCategoryChips) chip.IsSelected = false;
        OnPropertyChanged(nameof(SearchCategoryButtonText));
    }

    /// <summary>当前 SearchCategories 属于哪类项目， 1 表示还没按类型填过。</summary>
    private ContentKind? _categoryKind;

    private readonly SearchCategoryCache _categoryCache;

    /// <summary>模组类 14 个分类：中文显示名 + Modrinth slug + CurseForge categoryId。</summary>
    private static IEnumerable<SearchCategoryOption> ModCategoryOptions()
    {
        yield return new("全部", null, null);
        yield return new("科技", "technology", 412);
        yield return new("辅助 / 实用", "utility", 5191);
        yield return new("生存 / 冒险", "adventure", 422);
        yield return new("世界生成", "worldgen", 406);
        yield return new("魔法", "magic", 419);
        yield return new("存储", "storage", 420);
        yield return new("优化 / 性能", "optimization", 6814);
        yield return new("食物 / 农业", "food", 436);
        yield return new("装备 / 工具", "equipment", 434);
        yield return new("运输", "transportation", 414);
        yield return new("生物", "mobs", 411);
        yield return new("装饰", "decoration", 424);
        yield return new("库/ API", "library", 421);
    }

    /// <summary>
    /// 切成某类项目的分类列表。
    /// 模组用内置列表；资源包/光影先用缓存（没有就先只有「全部」），再后台用 Modrinth 刷新。
    /// 资源包/光影的标签按 header 拆成两个下拉：主分类（风格/特性）+ 次要维度（分辨率/性能）。
    /// </summary>
    private void ApplyCategories(ContentKind kind, IReadOnlyList<ModrinthCategoryTag>? tags)
    {
        if (_categoryKind == kind && tags is null && SearchCategories.Count > 0) return;

        _categoryKind = kind;

        SearchCategories.Clear();
        SearchSecondaryCategories.Clear();

        if (kind == ContentKind.Mod)
        {
            foreach (var option in ModCategoryOptions()) SearchCategories.Add(option);

            BuildCategoryChips(tags
                               ?? _categoryCache.Get(ContentKind.Mod.ModrinthProjectType())
                               ?? FallbackModCategoryTags());
        }
        else
        {
            BuildCategoryChips(Array.Empty<ModrinthCategoryTag>());
            var resolved = tags
                           ?? _categoryCache.Get(kind.ModrinthProjectType())
                           ?? Array.Empty<ModrinthCategoryTag>();

            SearchCategories.Add(new SearchCategoryOption("全部", null, null));
            SearchSecondaryCategories.Add(new SearchCategoryOption("全部", null, null));

            foreach (var tag in OrderCategories(resolved, primary: true))
                SearchCategories.Add(new SearchCategoryOption(tag.Name, tag.Name, null));

            foreach (var tag in OrderCategories(resolved, primary: false))
                SearchSecondaryCategories.Add(new SearchCategoryOption(tag.Name, tag.Name, null));
        }

        // 重建后原来的下标没有意义了，都回到「全部」
        SearchCategoryIndex = 0;
        SearchSecondaryIndex = 0;

        OnPropertyChanged(nameof(HasSearchCategories));
        OnPropertyChanged(nameof(IsSecondaryCategoryVisible));
        OnPropertyChanged(nameof(SecondaryCategoryLabel));
        OnPropertyChanged(nameof(SecondaryCategoryTip));
        OnPropertyChanged(nameof(IsModCategoryChipsVisible));
        OnPropertyChanged(nameof(IsCategoryComboVisible));
    }

    /// <summary>
    /// 拉不到Modrinth 分类时的兜底：用我们中文表里已知的模组分类。
    /// 这样断网/接口失败时仍然能多选，只是列表少了几个冷门分类。
    /// </summary>
    private static IReadOnlyList<ModrinthCategoryTag> FallbackModCategoryTags()
        => ModCategoryOptions()
            .Skip(1)
            .Where(option => option.ModrinthCategory is not null)
            .Select(option => new ModrinthCategoryTag(option.ModrinthCategory!, "categories"))
            .ToList();

    /// <summary>
    /// 按 Modrinth 官方的模组分类重建标签；*分类本身不自行发布***。
    /// 这里只是把 slug 换成中文名与说明；多选时搜索层会按 facet 取交集。
    /// </summary>
    private void BuildCategoryChips(IReadOnlyList<ModrinthCategoryTag> tags)
    {
        foreach (var chip in SearchCategoryChips) chip.Changed -= OnCategoryChipChanged;
        SearchCategoryChips.Clear();

        foreach (var tag in tags
                     .Where(tag => tag.Header.Equals("categories", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(tag => ModCategoryInfo.Order(tag.Name))
                     .ThenBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase))
        {
            var (display, description) = ModCategoryInfo.Describe(tag.Name);
            var chip = new SearchCategoryChip(tag.Name, display, description);
            chip.Changed += OnCategoryChipChanged;
            SearchCategoryChips.Add(chip);
        }

        OnPropertyChanged(nameof(IsModCategoryChipsVisible));
        OnPropertyChanged(nameof(IsCategoryComboVisible));
        OnPropertyChanged(nameof(SelectedModrinthCategories));
        OnPropertyChanged(nameof(SearchCategoryButtonText));
    }

    private void OnCategoryChipChanged(SearchCategoryChip chip)
    {
        // 标签用 Modrinth 的 facet；选了就把来源切回 Modrinth（CF 只有单分类）
        if (chip.IsSelected && SearchSourceIndex != 0) SearchSourceIndex = 0;

        OnPropertyChanged(nameof(SelectedModrinthCategories));
        OnPropertyChanged(nameof(SearchCategoryButtonText));
    }

    /// <summary>第二个分类维度：资源包的分辨率、光影的性能档位。</summary>
    public ObservableCollection<SearchCategoryOption> SearchSecondaryCategories { get; } = new();

    private int _searchSecondaryIndex;

    public int SearchSecondaryIndex
    {
        get => _searchSecondaryIndex;
        set
        {
            if (!SetProperty(ref _searchSecondaryIndex, value)) return;

            // 和主分类一样：这一维度只有 Modrinth 有，选了就切回Modrinth
            if (value > 0
                && SelectedTab.ContentKind is { } kind
                && kind != ContentKind.Mod
                && _searchSourceIndex != 0)
                SearchSourceIndex = 0;
        }
    }

    public bool IsSecondaryCategoryVisible =>
        SelectedTab.ContentKind is ContentKind.ResourcePack or ContentKind.ShaderPack;

    public string SecondaryCategoryLabel =>
        SelectedTab.ContentKind == ContentKind.ShaderPack ? "性能" : "分辨率";

    public string SecondaryCategoryTip =>
        SelectedTab.ContentKind == ContentKind.ShaderPack
            ? "按光影的性能档位筛选（potato 最低、high 最高）"
            : "按资源包的分辨率筛选";

    public bool HasSearchCategories => SearchCategories.Count > 0;

    /// <summary>
    /// 按 Modrinth 的 header 拆出两个维度并排序：
    /// 主分类 = categories（风格）+ features（特性）；次维 = resolutions 和 performance impact。
    /// </summary>
    private static IEnumerable<ModrinthCategoryTag> OrderCategories(
        IReadOnlyList<ModrinthCategoryTag> tags,
        bool primary)
    {
        var selected = tags.Where(tag => primary
            ? tag.Header is "categories" or "features"
            : tag.Header is "resolutions" or "performance impact");

        if (!primary)
        {
            // 分辨率按数字排（字符串排会把 16x 排在 128x 前面）；性能、 potato / high /
            return selected
                .OrderBy(tag => tag.Header == "resolutions"
                    ? ResolutionRank(tag.Name)
                    : PerformanceRank(tag.Name))
                .ThenBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase);
        }

        return selected
            .OrderBy(tag => tag.Header == "categories" ? 0 : 1)
            .ThenBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase);
    }

    private static int ResolutionRank(string name)
    {
        // 标签形如 8x- / 16x / 48x / 512x+
        var digits = new string(name.TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digits, out var value) ? value : int.MaxValue;
    }

    private static int PerformanceRank(string name) => name.ToLowerInvariant() switch
    {
        "potato" => 0,
        "low" => 1,
        "medium" => 2,
        "high" => 3,
        "screenshot" => 4,
        _ => 5,
    };

    /// <summary>
    /// 确保当前页签有对应分类。断网时退回缓存；缓存也没有就只剩「全部」。
    /// </summary>
    private async Task EnsureCategoriesForKindAsync(ContentKind kind)
    {
        ApplyCategories(kind, null);

        var projectType = kind.ModrinthProjectType();

        try
        {
            var tags = await _modrinth.GetCategoriesAsync(projectType);

            if (tags.Count == 0) return;

            _categoryCache.Set(projectType, tags);
            if (SelectedTab.ContentKind == kind) ApplyCategories(kind, tags);
        }
        catch
        {
            // 拉不到就用缓存只剩「全部」，不影响搜索本文
        }
    }

    /// <summary>搜索排序；默认按相关度，空查询时也允许显式选下载量。</summary>
    public ObservableCollection<SearchSortOption> SearchSorts { get; } = new()
    {
        new("相关度", "relevance", 1),
        new("最多下载", "downloads", 6),
        new("最近更新", "updated", 3),
    };

    private int _searchSortIndex;

    public int SearchSortIndex
    {
        get => _searchSortIndex;
        set
        {
            if (!SetProperty(ref _searchSortIndex, value)) return;
            OnPropertyChanged(nameof(SelectedSearchSortName));
        }
    }

    public string SelectedSearchSortName =>
        _searchSortIndex >= 0 && _searchSortIndex < SearchSorts.Count
            ? SearchSorts[_searchSortIndex].Display
            : "相关度";

    public int SearchCategoryIndex
    {
        get => _searchCategoryIndex;
        set
        {
            if (!SetProperty(ref _searchCategoryIndex, value)) return;
            OnPropertyChanged(nameof(SelectedSearchCategoryName));

            // 资源包/光影的分类只有 Modrinth 有（CurseForge 那套 id 不同且我们没映射），
            // 选了具体分类就把来源切回 Modrinth，否则筛选会被静默忽略。
            if (value > 0
                && SelectedTab.ContentKind is { } kind
                && kind != ContentKind.Mod
                && _searchSourceIndex != 0)
                SearchSourceIndex = 0;
        }
    }

    public string SelectedSearchCategoryName =>
        _searchCategoryIndex >= 0 && _searchCategoryIndex < SearchCategories.Count
            ? SearchCategories[_searchCategoryIndex].Display
            : "全部";

    /// <summary>分类筛选：模组/资源包/光影都有，但三者的分类完全不是一套。</summary>
    public bool IsCategoryFilterVisible =>
        SelectedTab.ContentKind is ContentKind.Mod or ContentKind.ResourcePack or ContentKind.ShaderPack;

    public string CategoryFilterTip => $"按分类筛选{ContentKindName}（资源包/光影只用 Modrinth 分类）";

    /// <summary>搜索来源：1  = Modrinth，2  = CurseForge。</summary>
    public int SearchSourceIndex
    {
        get => _searchSourceIndex;
        set
        {
            if (!SetProperty(ref _searchSourceIndex, value)) return;
            OnPropertyChanged(nameof(SelectedSearchSource));
            OnPropertyChanged(nameof(IsModCategoryChipsVisible));
            OnPropertyChanged(nameof(IsCategoryComboVisible));
        }
    }

    public UpdateSource SelectedSearchSource =>
        _searchSourceIndex == 1 ? UpdateSource.CurseForge : UpdateSource.Modrinth;

    /// <summary>未配置 key 时 CurseForge 来源不可用，界面上据此禁用选项。</summary>
    public bool IsCurseForgeSearchAvailable => _curseForge is not null;

    public bool IsCurseForgeKeyMissing => !IsCurseForgeSearchAvailable;

    /// <summary>设置页保存key 后重建客户端；环境变量优先级仍高于文件。</summary>
    private void ReloadCurseForgeClient() => ConfigureCurseForgeClient(CurseForgeClient.ResolveApiKey());

    private void ConfigureCurseForgeClient(string? key)
    {
        if (key is not null)
        {
            _curseForge = new CurseForgeClient(_http, key);
            _curseForgeInstaller = new CurseForgeInstaller(_curseForge);
        }
        else
        {
            _curseForge = null;
            _curseForgeInstaller = null;
        }

        OnPropertyChanged(nameof(IsCurseForgeSearchAvailable));
        OnPropertyChanged(nameof(IsCurseForgeKeyMissing));
        OnPropertyChanged(nameof(IsCurseForgeSearchAvailableForModpacks));
        OnPropertyChanged(nameof(IsMapSearchAvailable));
    }

    public ObservableCollection<ModSearchResultItem> SearchResults { get; } = new();
    public ObservableCollection<InstallPlanLineItem> PlanLines { get; } = new();

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (!SetProperty(ref _searchQuery, value)) return;

            // 空查询时按钮文案变成"热门"
            OnPropertyChanged(nameof(SearchButtonText));
            (SearchCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public string SearchSummaryText
    {
        get => _searchSummaryText;
        private set
        {
            if (!SetProperty(ref _searchSummaryText, value)) return;
            OnPropertyChanged(nameof(HasSearchSummary));
            OnPropertyChanged(nameof(ShowSearchSummary));
        }
    }

    public bool HasSearchSummary => _searchSummaryText.Length > 0;

    public bool HasSearchResults => SearchResults.Count > 0;

    public bool HasNextSearchPage => _searchHasNextPage;

    public bool CanGoPreviousSearchPage => _searchPageIndex > 0;

    public string SearchPageText => $"第 {_searchPageIndex + 1} 页";

    public bool ShowSearchPagination => IsContentList
        && (SearchResults.Count > 0 || _searchPageIndex > 0);

    private void RaiseSearchPageState()
    {
        OnPropertyChanged(nameof(HasNextSearchPage));
        OnPropertyChanged(nameof(CanGoPreviousSearchPage));
        OnPropertyChanged(nameof(SearchPageText));
        OnPropertyChanged(nameof(ShowSearchPagination));
        (PreviousSearchPageCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (NextSearchPageCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
    }

    private async Task PreviousSearchPageAsync()
    {
        if (_searchPageIndex <= 0 || IsSearching) return;
        _searchPageIndex--;
        await SearchModsAsync(resetPage: false);
    }

    private async Task NextSearchPageAsync()
    {
        if (!_searchHasNextPage || IsSearching) return;
        _searchPageIndex++;
        await SearchModsAsync(resetPage: false);
    }

    public bool IsSearching
    {
        get => _isSearching;
        private set
        {
            if (!SetProperty(ref _isSearching, value)) return;
            OnPropertyChanged(nameof(SearchButtonText));
            (SearchCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (PreviousSearchPageCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (NextSearchPageCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public string SearchButtonText => _isSearching
        ? "搜索中…"
        : _searchQuery.Trim().Length == 0 ? "热门" : "搜索";

    public bool IsPlanVisible
    {
        get => _isPlanVisible;
        private set
        {
            if (!SetProperty(ref _isPlanVisible, value)) return;
            OnPropertyChanged(nameof(ShowSearchSummary));
        }
    }

    /// <summary>
    /// 摘要那一行要不要显示。确认安装时把它让出来：
    /// 依赖计划出现后纵向空间本来就紧张，这一行（加上行距）省下来正好多放一条结果。
    /// </summary>
    public bool ShowSearchSummary => HasSearchSummary && !_isPlanVisible;

    /// <summary>搜索框的占位提示随当前页签变化；查询为空时按钮会去取热门。</summary>
    public string SearchPlaceholder => SelectedTab.ContentKind is { } kind
        ? $"搜索{kind.DisplayName()}…（留空则看热门）"
        : "搜索…（留空则看热门）";

    // ---- 搜索结果详情 ----

    private ModSearchResultItem? _selectedSearchResult;
    private bool _isDetailVisible;
    private string _detailTitle = "";
    private string _detailSubtitle = "";
    private string _detailBody = "";
    private string _detailUrl = "";

    /// <summary>正文摘要缓存：同一项目反复点开不重复请求。</summary>
    private readonly Dictionary<string, string> _detailBodyCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 选中一条搜索结果 → 拉取并显示详情。
    ///
    /// 为什么要有这个：同类模组的名字经常只差一两个字（Sodium / Sodium Extra /
    /// Sodium Options API…），只有一行摘要根本分不清该装哪个。
    /// </summary>
    public ModSearchResultItem? SelectedSearchResult
    {
        get => _selectedSearchResult;
        set
        {
            if (!SetProperty(ref _selectedSearchResult, value)) return;
            if (value is not null) _ = LoadSearchDetailAsync(value);
        }
    }

    public bool IsDetailVisible
    {
        get => _isDetailVisible;
        private set => SetProperty(ref _isDetailVisible, value);
    }

    public string DetailTitle
    {
        get => _detailTitle;
        private set => SetProperty(ref _detailTitle, value);
    }

    public string DetailSubtitle
    {
        get => _detailSubtitle;
        private set => SetProperty(ref _detailSubtitle, value);
    }

    public string DetailBody
    {
        get => _detailBody;
        private set
        {
            if (!SetProperty(ref _detailBody, value)) return;
            OnPropertyChanged(nameof(CanTranslateDetail));
            (TranslateDetailCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    private string _detailTranslation = "";

    /// <summary>简介的机器翻译。为空表示"不需要 "/ 翻不出来"，界面据此隐藏这一块。</summary>
    public string DetailTranslation
    {
        get => _detailTranslation;
        private set
        {
            if (!SetProperty(ref _detailTranslation, value)) return;
            OnPropertyChanged(nameof(HasDetailTranslation));
            OnPropertyChanged(nameof(CanTranslateDetail));
            (TranslateDetailCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public bool HasDetailTranslation => _detailTranslation.Length > 0;

    private string _translationHint = "";
    public string TranslationHint
    {
        get => _translationHint;
        private set => SetProperty(ref _translationHint, value);
    }

    private bool _isTranslatingDetail;

    /// <summary>正在翻当前简介（按钮转圈/禁用用）。</summary>
    public bool IsTranslatingDetail
    {
        get => _isTranslatingDetail;
        private set
        {
            if (!SetProperty(ref _isTranslatingDetail, value)) return;
            OnPropertyChanged(nameof(CanTranslateDetail));
            (TranslateDetailCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// 有原文且尚无完整译文时允许手动翻译或重试。
    /// 详情打开时**不会自动请求**翻译接口（公共端点按 IP 限流），必须用户点一下。
    /// </summary>
    public bool CanTranslateDetail =>
        !IsTranslatingDetail
        && (!HasDetailTranslation || TranslationClient.IsPartial(DetailTranslation))
        && !string.IsNullOrWhiteSpace(DetailBody)
        && !DetailBody.StartsWith("正在加载", StringComparison.Ordinal)
        && !LooksChinese(DetailBody);

    public ICommand TranslateDetailCommand { get; }

    /// <summary>点「机翻」：真正去请求翻译接口。</summary>
    private async Task TranslateDetailNowAsync()
    {
        if (!CanTranslateDetail) return;

        TranslationHint = "";
        IsTranslatingDetail = true;
        try
        {
            await TranslateDetailAsync(_detailToken, DetailBody);
        }
        finally
        {
            IsTranslatingDetail = false;
            OnPropertyChanged(nameof(CanTranslateDetail));
            (TranslateDetailCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    /// <summary>只看缓存：命中就显示译文，没命中什么都不做（按钮会露出来）。</summary>
    private async Task ShowCachedTranslationAsync(int token, string body)
    {
        DetailTranslation = "";
        if (string.IsNullOrWhiteSpace(body)) return;
        if (LooksChinese(body)) return;

        var language = await DescriptionLanguageAsync();
        if (string.IsNullOrWhiteSpace(language)) return;
        if (language.StartsWith("en", StringComparison.OrdinalIgnoreCase)) return;

        if (!_translation.TryGetCached(body, language, out var cached)) return;

        if (token != _detailToken) return;
        DetailTranslation = cached;
    }

    public string DetailUrl
    {
        get => _detailUrl;
        private set => SetProperty(ref _detailUrl, value);
    }

    public ICommand OpenDetailInBrowserCommand { get; }

    /// <summary>详情面板里的项目图标。</summary>
    private Bitmap? _detailIcon;

    public Bitmap? DetailIcon
    {
        get => _detailIcon;
        private set => SetProperty(ref _detailIcon, value);
    }

    /// <summary>
    /// 把简介翻成用户的语言（默认简体中文）。
    ///
    /// 三个"不做"的判据：
    ///   - 正文已经是中文时，不必。
    ///   - 目标语言是英文 时，原文就是英文，不必翻
    ///   - 翻译端点失败 时，只显示原文（翻译是附加信息，不是必需品）
    /// </summary>
    private async Task TranslateDetailAsync(int token, string body)
    {
        var language = await DescriptionLanguageAsync();
        if (token != _detailToken) return;
        if (language.StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            TranslationHint = "当前翻译语言为英语，已保留原文。";
            return;
        }

        var blockedBefore = _translation.QuotaBlockedCount;
        var translated = await _translation.TranslateAsync(body, language);

        // 关键：用户在等待期间可能已经点了别的项目，A 的译文不能写到 B 上
        if (token != _detailToken) return;

        if (!string.IsNullOrWhiteSpace(translated)) DetailTranslation = translated;
        if (translated is null || TranslationClient.IsPartial(translated))
            TranslationHint = _translation.IsCoolingDown
                ? "翻译服务限流，请稍后重试。原文仍可阅读。"
                : _translation.QuotaBlockedCount > blockedBefore
                    ? "已达到本地每小时翻译请求上限，请稍后重试。"
                    : "翻译未完成，可重试或阅读原文。";
    }

    /// <summary>目标语言来自全局设置（暂时没有设置页，默认 zh-CN）。</summary>
    private async Task<string> DescriptionLanguageAsync()
    {
        if (_descriptionLanguage is not null) return _descriptionLanguage;

        try
        {
            _descriptionLanguage = (await new JsonSettingsStore(_launcher).LoadAsync()).Language;
        }
        catch
        {
            _descriptionLanguage = "zh-CN";
        }

        if (string.IsNullOrWhiteSpace(_descriptionLanguage)) _descriptionLanguage = "zh-CN";
        return _descriptionLanguage;
    }

    /// <summary>粗略判断是否中文：汉字占比超过 5% 就算（避免把个别符号当文本）。</summary>
    private static bool LooksChinese(string text)
    {
        var han = 0;
        foreach (var character in text)
            if (character is >= '\u4E00' and <= '\u9FFF') han++;

        return han > text.Length / 20;
    }

    /// <summary>
    /// 内容列表的图标（打开页签就显示，**不需要点"检查更新"**）。
    ///
    /// 分两步：
    ///   1. 用记住的"文件→ → 图标地址"直接取图标（位图已在磁盘缓存里，零网络）
    ///   2. 该实例的该页签首次打开时，后台识别一次（只认领项目，不查版本），
    ///      补上徽标并记住图标地址
    ///
    /// 模组、资源包、光影用的是同一套逻辑：哈希认领与图标都与内容类型无关。
    /// 唯一的差别是**只有模组按加载器过滤**。
    /// </summary>
    private async Task LoadContentMetadataAsync(
        InstanceListItem instance,
        ContentKind kind,
        IReadOnlyList<ContentEntryItem> items)
    {
        // 整合包自带的模组：直接归属整合包来源，不查哈希、不加载图标（95 个图标很吃内存）
        var packInfo = kind == ContentKind.Mod
            ? InstanceModpackStore.Load(instance.GameDirectory)
            : null;

        var packNames = packInfo?.PackFiles
            .Select(file => PackFileCollector.LogicalName(file.FileName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 只有清单里的文件才是平台托管过的；overrides/ 带进来的自制模组要保留 `?`
        var packIndexNames = packInfo?.PackFiles
            .Where(file => file.FromIndex)
            .Select(file => PackFileCollector.LogicalName(file.FileName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 整合包清单里的文件按**来源平台**打徽标；但 MultiMC 实例包没有上游工程
        // （文件是别的启动器打包进来的，可能根本没上传到任何平台），
        // 这时不能冒充 Modrinth —— 留 null，让它走"哈希识别"，识别不到就显示 `?`。
        var packSource = ResolvePackSource(packInfo);

        // 1) 先用记住的结果：徽标、R/B/A 离线可用。
        //    图标不在这里统一加载—— 495 行一次解码：495 个位图是内存尖峰的主因；
        //    改由行进入可视树时按需加载（MainWindow.OnContentRowAttached → EnsureIconAsync）。
        foreach (var item in items)
        {
            if (!Content.Contains(item)) continue;
            var name = Path.GetFileName(item.Entry.Path);
            var logical = PackFileCollector.LogicalName(name);
            var isPack = packNames.Contains(logical);

            // 整合包清单里的文件：能确定来源平台就直接用；MultiMC 包不确定，
            // 交给后面的哈希识别（未上传的模组会保持 `?`，不再被误标成 Modrinth）
            if (packSource is { } source && packIndexNames.Contains(logical))
            {
                item.SetIdentification(source);
            }

            if (!_contentMetadata.TryGet(item.Entry.FileName, out var remembered)) continue;

            // 哈希识别的结果：真在平台上有就认，认不出来就保留 `?`。
            //  - mrpack / CF：清单里的文件按整合包归属，不再用识别结果覆盖；
            //  - MultiMC：没有上游工程，清单文件也必须用识别结果（否则永远不打徽标）
            var useRemembered = packSource is null || !packIndexNames.Contains(logical);
            if (remembered.Identified && useRemembered)
                item.SetIdentification(remembered.Source, remembered.Channel);
        }

        MemoryTrace.Write("icons-cached", $"kind={kind} items={items.Count}");

        // 图标识别：整合包自带的文件也参与（只查项目与图标，不查更新），结果落盘缓存；\n        // 切换实例时会释放图标内存，下次从磁盘缓存直接加载。\n        if (items.Count == 0) return;

        // 2) 该实例的该页签首次打开时，后台识别一次（只认领，不查版本）
        if (!_autoIdentifiedInstances.Add($"{instance.Id}:{kind}")) return;

        try
        {
            var loaders = kind.UsesLoaderFilter()
                ? await DetectLoadersAsync(instance)
                : Array.Empty<string>();

            var gameVersion = await ResolveGameVersionAsync(instance);

            var report = await _updateService.CheckAsync(
                items.Select(item => item.Entry.Path).ToList(),
                gameVersion,
                loaders,
                includeProjectVersions: false);

            var byPath = report.LocalMods.ToDictionary(local => local.Path, StringComparer.OrdinalIgnoreCase);

            var projectIds = report.LocalMods
                .Where(local => local.Matched?.Source == UpdateSource.Modrinth)
                .Select(local => local.Matched!.ProjectId)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var projects = projectIds.Count == 0
                ? new Dictionary<string, ModrinthProject>()
                : (IReadOnlyDictionary<string, ModrinthProject>)await _modrinth.GetProjectsAsync(projectIds);

            foreach (var item in items)
            {
                if (!Content.Contains(item)) continue;
                if (!byPath.TryGetValue(item.Entry.Path, out var local)) continue;

                // 只补还没识别过的徽标：完整检查的结果比这里更权威，不覆盖
                if (!item.IsIdentified)
                    item.SetIdentification(local.Matched?.Source, local.Matched?.Channel);

                var iconUrl = "";
                var projectTitle = "";

                if (local.Matched is { Source: UpdateSource.Modrinth } matched
                    && projects.TryGetValue(matched.ProjectId, out var project))
                {
                    iconUrl = project.IconUrl;
                    projectTitle = project.DisplayName;
                    // 图标地址只落盘，不在这里解码：行可见时由 EnsureIconAsync 补
                }

                // 落盘：来源与版本通道也要记住，否则重启后徽标又得重新联网识别
                _contentMetadata.Set(item.Entry.FileName, new ContentMetadata(
                    Identified: true,
                    local.Matched?.Source,
                    local.Matched?.Channel,
                    iconUrl)
                {
                    ProjectRef = local.Matched?.ProjectId ?? "",
                    Title = projectTitle,
                });

                // 这一行正好在屏幕上（识别结果刚回来），补一次图标；其余行等滚到可见时再补
                if (item.IsRowVisible) await EnsureIconAsync(item);
            }

            _contentMetadata.Save();
        }
        catch (Exception ex)
        {
            LauncherLog.Write(_launcher.Root, $"自动识别内容失败 → {ex.GetBaseException().Message}");
        }
        finally
        {
            MemoryTrace.Write("icons-identified", $"kind={kind} items={items.Count}");
        }
    }

    /// <summary>逐个补齐搜索结果图标；取不到的留空，不阻塞列表。</summary>
    private async Task LoadSearchIconsAsync(IReadOnlyList<ModSearchResultItem> items)
    {
        foreach (var item in items)
        {
            var icon = await _icons.GetAsync(item.IconUrl);
            if (icon is not null) item.Icon = icon;
        }
    }

    /// <summary>
    /// 完整检查之后，把认领结果（来源 / R·B·A / 图标）写进持久缓存。
    /// 这样下次启动不用再联网，徽标与通道立即可见。
    /// </summary>
    private async Task SaveMetadataAsync(
        IReadOnlyList<ContentEntryItem> items,
        ModUpdateReport report)
    {
        try
        {
            var projectIds = report.LocalMods
                .Where(local => local.Matched?.Source == UpdateSource.Modrinth)
                .Select(local => local.Matched!.ProjectId)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var projects = projectIds.Count == 0
                ? new Dictionary<string, ModrinthProject>()
                : (IReadOnlyDictionary<string, ModrinthProject>)await _modrinth.GetProjectsAsync(projectIds);

            var byPath = report.LocalMods.ToDictionary(local => local.Path, StringComparer.OrdinalIgnoreCase);

            foreach (var item in items)
            {
                if (!Content.Contains(item)) continue;
                if (!byPath.TryGetValue(item.Entry.Path, out var local)) continue;

                var iconUrl = "";
                var projectTitle = "";

                if (local.Matched is { Source: UpdateSource.Modrinth } matched
                    && projects.TryGetValue(matched.ProjectId, out var project))
                {
                    iconUrl = project.IconUrl;
                    projectTitle = project.DisplayName;
                    // 同上：只记地址，不在这里解码（495 个图）
                }

                _contentMetadata.Set(item.Entry.FileName, new ContentMetadata(
                    Identified: true,
                    local.Matched?.Source,
                    local.Matched?.Channel,
                    iconUrl)
                {
                    ProjectRef = local.Matched?.ProjectId ?? "",
                    Title = projectTitle,
                });

                if (item.IsRowVisible) await EnsureIconAsync(item);
            }

            _contentMetadata.Save();

            LauncherLog.Write(_launcher.Root,
                $"内容识别已缓存：{items.Count} 个文件，Modrinth 项目 {projectIds.Count} 个");
        }
        catch (Exception ex)
        {
            LauncherLog.Write(_launcher.Root, $"缓存内容识别失败 → {ex.GetBaseException().Message}");
        }
    }

    /// <summary>
    /// 详情加载的序号。
    ///
    /// 详情与翻译都是异步的：用户可能在看 A 的时候已经点了 B。
    /// 看 A 的请求晚于 B 返回 —— 不做判断就会把 A 的内容写到 B 的界面上。
    /// 每次发起加载都递增，只用 最后一次 才允许写回。
    /// </summary>
    private int _detailToken;

    private async Task LoadSearchDetailAsync(ModSearchResultItem item)
    {
        var token = ++_detailToken;

        IsDetailVisible = true;

        DetailTitle = item.Title;
        DetailSubtitle = $"{item.SourceLabel} · {item.MetaText}";
        DetailUrl = item.PageUrl;
        DetailTranslation = "";
        TranslationHint = "";

        // 先用列表里已有的图标，等详情回来再按项目图标刷新
        DetailIcon = item.Icon;

        // CurseForge 的详情页在网页上；我们只拿到摘要，就不假装有正文
        if (item.Source == UpdateSource.CurseForge)
        {
            DetailBody = "点「在浏览器中打开」查看完整详情（CurseForge 的正文不通过 API 提供）。";
            return;
        }

        if (_detailBodyCache.TryGetValue(item.ProjectRef, out var cached))
        {
            DetailBody = cached;

            // 打开详情时只查译文缓存：命中就直接显示，没命中等用户点「机翻」
            await ShowCachedTranslationAsync(token, cached);
            return;
        }

        try
        {
            DetailBody = "正在加载详情…";

            var detail = await _modrinth.GetProjectAsync(item.ProjectRef);
            if (token != _detailToken) return;

            if (detail is null)
            {
                DetailBody = "无法获取该项目详情";
                return;
            }

            var body = detail.BodySummary;
            if (string.IsNullOrWhiteSpace(body)) body = detail.Description;

            DetailTitle = detail.DisplayName;
            DetailSubtitle = $"Modrinth · {detail.Downloads:N0} 次下载"
                             + (detail.UpdatedAt == default ? "" : $" · 更新于 {detail.UpdatedAt.ToLocalTime():yyyy-MM-dd}")
                             + (detail.Categories.Count > 0 ? $" · {string.Join(", ", detail.Categories)}" : "");
            DetailUrl = detail.PageUrl;
            DetailBody = string.IsNullOrWhiteSpace(body) ? "(该项目没有提供描述)" : body;

            var icon = await _icons.GetAsync(detail.IconUrl);

            // 用户可能已经切到别的项目：晚到的结果不能覆盖当前界面
            if (token != _detailToken) return;

            if (icon is not null) DetailIcon = icon;

            _detailBodyCache[item.ProjectRef] = DetailBody;

            await ShowCachedTranslationAsync(token, DetailBody);
        }
        catch (Exception ex)
        {
            if (token != _detailToken) return;
            DetailBody = $"获取详情失败：{ex.GetBaseException().Message}";
        }
    }

    private void OpenDetailInBrowser()
    {
        if (string.IsNullOrWhiteSpace(_detailUrl)) return;

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_detailUrl)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Status = $"无法打开浏览器：{ex.GetBaseException().Message}";
        }
    }

    public bool IsInstalling
    {
        get => _isInstalling;
        private set
        {
            if (!SetProperty(ref _isInstalling, value)) return;
            OnPropertyChanged(nameof(InstallButtonText));
            (ConfirmInstallCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public string InstallButtonText => _isInstalling ? "安装中…" : "确认安装";

    public ICommand SearchCommand { get; }
    public ICommand ConfirmInstallCommand { get; }
    public ICommand CancelPlanCommand { get; }

    public ICommand PreviousSearchPageCommand { get; }

    public ICommand NextSearchPageCommand { get; }

    /// <summary>
    /// 清空搜索结果与待确认的安装计划。
    ///
    /// 只在**切换实例**时调用。同一个实例内切页签（模组 → 资源包 → 模组）不清，
    /// 否则每次来回都要重搜一遍，很烦。
    /// 查询词保留，方便直接再搜一次。
    /// </summary>
    private void ResetSearchState()
    {
        SearchResults.Clear();
        _searchPageIndex = 0;
        _searchHasNextPage = false;
        OnPropertyChanged(nameof(HasSearchResults));
        RaiseSearchPageState();

        // 连搜索词一起清掉：切换内容类型后旧关键词已经没有意义，
        // 留着会让人以为"这个搜索在新页签里也生效"。
        SearchQuery = "";

        // 让还在路上的详情/翻译结果作废：否则晚到的 DetailIcon 可能引用已被清空的缓存位置
        _detailToken++;

        SelectedSearchResult = null;
        IsDetailVisible = false;
        DetailIcon = null;
        DetailTitle = "";
        DetailSubtitle = "";
        DetailBody = "";
        TranslationHint = "";
        DetailUrl = "";

        SearchSummaryText = "";

        _pendingPlan = null;
        _pendingItem = null;
        PlanLines.Clear();
        InstallVersions.Clear();
        OnPropertyChanged(nameof(HasInstallVersions));
        IsPlanVisible = false;
        (ConfirmInstallCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
    }

    // 空查询也允许 —— 那是"浏览热门"，不是无效操作
    private bool CanSearch => !IsSearching && SelectedInstance is not null;

    private bool CanConfirmInstall => !IsInstalling && _pendingPlan is not null;

    /// <summary>
    /// 搜索***查询为空时改为浏览热门***（按下载量排序）—— 
    /// 用户往往不知道该搜什么，先看当前版本/加载器下最常用的项目更有用。
    /// </summary>
    private async Task SearchModsAsync(bool resetPage = true)
    {
        if (SelectedInstance is not { } instance) return;

        if (resetPage) _searchPageIndex = 0;
        var offset = _searchPageIndex * SearchPageSize;

        var query = _searchQuery.Trim();
        var browsing = query.Length == 0;

        IsSearching = true;
        try
        {
            // 日志页签没有内容类型 —— 那里不显示搜索面板，走到这里直接退出
            if (SelectedTab.ContentKind is not { } kind) return;

            // 只有模组按加载器过滤。资源包/光影不带 loaders （"minecraft"）
            // 用 "fabric/forge 过滤会一条都搜不到"
            var loaders = kind.UsesLoaderFilter()
                ? await DetectLoadersAsync(instance)
                : Array.Empty<string>();

            var source = SelectedSearchSource;

            var category = SearchCategoryIndex > 0
                           && SearchCategoryIndex < SearchCategories.Count
                ? SearchCategories[SearchCategoryIndex]
                : null;

            // Modrinth 模组：用可多选标签（多选 = facet 交集）；
            // CurseForge 与资源包/光影仍走单个分类下拉。
            IReadOnlyList<string>? modrinthCategories = null;

            if (kind == ContentKind.Mod && source == UpdateSource.Modrinth)
            {
                if (SelectedModrinthCategories is { Count: > 0 } selectedCategories)
                    modrinthCategories = selectedCategories;
            }
            else if (category?.ModrinthCategory is { } categorySlug)
            {
                modrinthCategories = new[] { categorySlug };
            }

            // 第二个维度：资源包分辨率 / 光影性能；Modrinth 里它们是独立的 facet 。
            var secondary = SearchSecondaryIndex > 0
                            && SearchSecondaryIndex < SearchSecondaryCategories.Count
                ? SearchSecondaryCategories[SearchSecondaryIndex].ModrinthCategory
                : null;

            var sort = SearchSortIndex >= 0 && SearchSortIndex < SearchSorts.Count
                ? SearchSorts[SearchSortIndex]
                : SearchSorts[0];

            // 搜索要用游戏版本号（1.20.1）；实例版本可能是 fabric-loader-0.20.1-1.20.1
            var gameVersion = await ResolveGameVersionAsync(instance);

            if (source == UpdateSource.CurseForge && !IsCurseForgeSearchAvailable)
            {
                SearchSummaryText = "CurseForge 搜索需要配置 CURSEFORGE_API_KEY";
                Status = SearchSummaryText;
                return;
            }

            if (source == UpdateSource.CurseForge && kind.CurseForgeClassId() is not { } classId)
            {
                SearchSummaryText = $"CurseForge 没有{kind.DisplayName()}分类，请把来源切到 Modrinth";
                Status = SearchSummaryText;
                return;
            }

            // 资源包/光影的分类来自 Modrinth，CurseForge 没有对应的 id：明说，别静默忽略筛选
            if (source == UpdateSource.CurseForge
                && ((category is { ModrinthCategory: { Length: > 0 }, CurseForgeCategoryId: null })
                    || !string.IsNullOrWhiteSpace(secondary)))
            {
                var picked = secondary is { Length: > 0 } ? secondary : category?.Display ?? "";
                SearchSummaryText = $"CurseForge 不支持「{picked}」这个筛选，请把来源切回 Modrinth";
                Status = SearchSummaryText;
                return;
            }

            Status = browsing
                ? $"正在 {source} 获取热门{kind.DisplayName()}…"
                : $"正在 {source} 搜索「{query}」…";

            SearchResults.Clear();
            SelectedSearchResult = null;
            IsDetailVisible = false;

            if (source == UpdateSource.CurseForge)
            {
                var hits = await _curseForge!.SearchAsync(
                    query, gameVersion, loaders, SearchPageSize + 1, kind.CurseForgeClassId()!.Value,
                    categoryId: category?.CurseForgeCategoryId,
                    offset: offset,
                    sortField: sort.CurseForgeSortField);

                // 多取 1 条来判断"还有没有下一页"：恰好整页时若用 >=，
                // 「下一页」会亮着，点进去却是一页空白（2026-10-31 已知问题）。
                _searchHasNextPage = hits.Count > SearchPageSize;
                if (hits.Count > SearchPageSize) hits = hits.Take(SearchPageSize).ToList();

                var pageSegment = kind == ContentKind.ResourcePack ? "texture-packs" : "mc-mods";

                foreach (var hit in hits)
                {
                    SearchResults.Add(new ModSearchResultItem(
                        UpdateSource.CurseForge,
                        hit.ModId.ToString(),
                        hit.DisplayName,
                        hit.Slug,
                        hit.DownloadCount,
                        BeginInstallAsync)
                    {
                        PageUrl = $"https://www.curseforge.com/minecraft/{pageSegment}/{hit.Slug}",
                        IconUrl = hit.LogoUrl,
                    });
                }
            }
            else
            {
                var hits = await _modrinth.SearchAsync(
                    query, gameVersion, loaders, SearchPageSize + 1, kind.ModrinthProjectType(),
                    sort.ModrinthIndex,
                    offset: offset,
                    categories: modrinthCategories,
                    secondaryCategory: secondary);

                // 同上：用"多取的那 1 条"判断是否真的有下一页
                _searchHasNextPage = hits.Count > SearchPageSize;
                if (hits.Count > SearchPageSize) hits = hits.Take(SearchPageSize).ToList();

                foreach (var hit in hits)
                {
                    SearchResults.Add(new ModSearchResultItem(
                        UpdateSource.Modrinth,
                        hit.Slug,
                        hit.DisplayName,
                        hit.Slug,
                        hit.Downloads,
                        BeginInstallAsync)
                    {
                        PageUrl = $"https://modrinth.com/{kind.ModrinthProjectType()}/{hit.Slug}",
                        IconUrl = hit.IconUrl,
                    });
                }
            }

            OnPropertyChanged(nameof(HasSearchResults));

            // 图标是次要信息：先让列表出来，再逐个把图标填上
            _ = LoadSearchIconsAsync(SearchResults.ToList());

            SearchSummaryText = SearchResults.Count == 0
                ? browsing
                    ? $"{source} 上没有找到适用于 {gameVersion} 的{kind.DisplayName()}"
                    : $"{source} 上没有找到适用于 {gameVersion} 的{kind.DisplayName()}"
                : browsing
                    ? $"热门{kind.DisplayName()}（{source} · {gameVersion}"
                      + (loaders.Count > 0 ? " / " + string.Join(",", loaders) : "") + " · 按下载量排序"
                    : $"找到 {SearchResults.Count} 个{kind.DisplayName()}"
                      + $"（{source} · {gameVersion}"
                      + (loaders.Count > 0 ? " / " + string.Join(",", loaders) : "") + "。";

            if (category is not null)
                SearchSummaryText += $" · 分类：{category.Display}";

            if (!string.IsNullOrWhiteSpace(secondary))
                SearchSummaryText += $" · {SecondaryCategoryLabel}：{secondary}";

            RaiseSearchPageState();
            Status = SearchSummaryText;
        }
        catch (Exception ex)
        {
            _searchHasNextPage = false;
            RaiseSearchPageState();
            SearchSummaryText = $"搜索失败：{ex.GetBaseException().Message}";
            Status = SearchSummaryText;
            LauncherLog.Write(_launcher.Root, $"搜索失败 {query} → {ex.GetBaseException().Message}");
        }
        finally
        {
            IsSearching = false;
        }
    }

    /// <summary>解析依赖并展示安装计划，等用户确认后才真正下载。</summary>
    private async Task BeginInstallAsync(ModSearchResultItem item)
    {
        if (SelectedInstance is not { } instance) return;
        if (SelectedTab.ContentKind is not { } kind) return;

        try
        {
            // 加载器：数据包固定用 "datapack"（把同一项目的模组版排除掉）。
            // 模组按实例检测，资源包/光影不过滤。
            var loaders = kind.UsesLoaderFilter()
                ? await DetectLoadersAsync(instance)
                : kind.PlatformLoaders();

            // 解析项目版本、装依赖，用的都用 ***游戏版本***，不是加载器 profile 名
            var gameVersion = await ResolveGameVersionAsync(instance);
            _pendingGameVersion = gameVersion;

            Status = $"正在查询 {item.Title} 的可用版本…";

            var choices = await LoadVersionChoicesAsync(item, gameVersion, loaders);

            if (choices.Count == 0)
            {
                Status = $"{item.Title} 没有适用于 {gameVersion} 的版本";
                return;
            }

            _pendingItem = item;
            _pendingKind = kind;
            _pendingLoaders = loaders;
            // 用统一的目录解析：数据包按世界存放，模组/资源包/光影是实例子目录
            _pendingDirectory = ResolveContentDirectory(kind);

            if (_pendingDirectory is null)
            {
                Status = kind.IsPerWorld()
                    ? "数据包是按世界生效的：先进入一个世界，再下载"
                    : "找不到这个内容类型的安装目录";
                return;
            }

            // 填充下拉时不要触发 选中即重新解析，否则会解析两遍
            _suppressVersionReload = true;

            InstallVersions.Clear();
            foreach (var choice in choices) InstallVersions.Add(choice);

            _selectedInstallVersion = choices[0];
            OnPropertyChanged(nameof(SelectedInstallVersion));
            OnPropertyChanged(nameof(HasInstallVersions));

            _suppressVersionReload = false;

            await ResolvePlanForVersionAsync(choices[0]);
        }
        catch (Exception ex)
        {
            Status = $"解析失败：{ex.GetBaseException().Message}";
            LauncherLog.Write(_launcher.Root, $"解析安装计划失败 {item.ProjectRef} → {ex.GetBaseException().Message}");
        }
    }

    /// <summary>列出该项目在当前游戏版本下的所有可安装版本（含预发布，标出来）。</summary>
    private async Task<IReadOnlyList<InstallVersionChoice>> LoadVersionChoicesAsync(
        ModSearchResultItem item,
        string gameVersion,
        IReadOnlyList<string> loaders)
    {
        if (item.Source == UpdateSource.CurseForge)
        {
            if (_curseForge is null || !int.TryParse(item.ProjectRef, out var modId))
                return Array.Empty<InstallVersionChoice>();

            var files = await _curseForge.GetFilesAsync(modId, gameVersion, loaders);

            return files
                .Select(file => new InstallVersionChoice(
                    file.FileId.ToString(),
                    string.IsNullOrWhiteSpace(file.DisplayName) ? file.FileName : file.DisplayName,
                    ReleaseChannelExtensions.FromCurseForgeReleaseType(file.ReleaseType),
                    PublishedAt: file.FileDate))
                .ToList();
        }

        var versions = await _modrinth.GetProjectVersionsAsync(item.ProjectRef, gameVersion, loaders);

        // 光影/资源包常解 六个文件都叫 2.02"：只有版本号重复时才补上变体号
        // （Extreme / High / Lite…），否则模组列表会变成"版本可 "· 重复说了遍的版本"。
        var duplicateLabels = versions
            .GroupBy(version => version.VersionNumber, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return versions
            .Select(version => new InstallVersionChoice(
                version.Id,
                version.VersionNumber,
                ReleaseChannelExtensions.FromModrinthType(version.VersionType),
                duplicateLabels.Contains(version.VersionNumber)
                    ? VariantDetail(version.Name, item.Title, version.VersionNumber, version.PrimaryFile?.FileName)
                      ?? "（无变体说明）"
                    : null,
                version.PublishedAt))
            .ToList();
    }

    /// <summary>
    /// 从 Modrinth 的版本名里剥出 "变体说明"：去掉项目名、去掉版本号，剩下的才是
    /// Extreme / High / Lite 这类真正能区分的部分；剥完为空就返回 null。
    /// </summary>
    private static string? VariantDetail(string? name, string title, string versionNumber, string? fileName)
    {
        var detail = name?.Trim();

        if (string.IsNullOrWhiteSpace(detail))
            return FileVariant(fileName, title, versionNumber);

        if (detail.StartsWith(title, StringComparison.OrdinalIgnoreCase))
            detail = detail[title.Length..].Trim();

        if (detail.StartsWith(versionNumber, StringComparison.OrdinalIgnoreCase))
            detail = detail[versionNumber.Length..].Trim(' ', '-', '·', ',', '_');

        if (detail.Length == 0 || detail.Equals(versionNumber, StringComparison.OrdinalIgnoreCase))
            return FileVariant(fileName, title, versionNumber);

        return detail;
    }

    /// <summary>版本名没有信息量时，从文件名里剥：去掉扩展名、项目名与版本号。</summary>
    private static string? FileVariant(string? fileName, string title, string versionNumber)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;

        var stem = Path.GetFileNameWithoutExtension(fileName);

        if (stem.StartsWith(title, StringComparison.OrdinalIgnoreCase))
            stem = stem[title.Length..].Trim();

        foreach (var token in new[] { versionNumber, "v" + versionNumber })
        {
            if (stem.StartsWith(token, StringComparison.OrdinalIgnoreCase))
                stem = stem[token.Length..].Trim(' ', '-', '_');
        }

        return stem.Length == 0 ? null : stem;
    }

    /// <summary>按指定版本重新解析计划（包括该版本声明的依赖）。</summary>
    private async Task ResolvePlanForVersionAsync(InstallVersionChoice choice)
    {
        if (_pendingItem is not { } item || SelectedInstance is not { } instance) return;

        try
        {
            Status = $"正在解析 {item.Title} {choice.Display} 的依赖…";

            InstallPlan plan;

            if (item.Source == UpdateSource.CurseForge)
            {
                if (_curseForgeInstaller is null || !int.TryParse(item.ProjectRef, out var modId))
                {
                    Status = "CurseForge 不可用（未配置 CURSEFORGE_API_KEY）";
                    return;
                }

                plan = await _curseForgeInstaller.ResolveAsync(
                    modId,
                    _pendingGameVersion,
                    _pendingLoaders,
                    includeDependencies: _pendingKind.HasDependencies(),
                    rootTitle: item.Title,
                    fileId: int.TryParse(choice.Ref, out var fileId) ? fileId : null);
            }
            else
            {
                plan = await _installer.ResolveAsync(
                    item.ProjectRef,
                    _pendingGameVersion,
                    _pendingLoaders,
                    versionId: choice.Ref);
            }

            _pendingPlan = plan;

            PlanLines.Clear();
            foreach (var target in plan.Main) PlanLines.Add(new InstallPlanLineItem(target));
            foreach (var target in plan.Dependencies) PlanLines.Add(new InstallPlanLineItem(target));

            IsPlanVisible = true;
            (ConfirmInstallCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();

            Status = $"待确认：{item.Title} {choice.Display} ， {plan.Targets.Count} 个文件";
        }
        catch (Exception ex)
        {
            Status = $"解析失败：{ex.GetBaseException().Message}";
            LauncherLog.Write(_launcher.Root,
                $"解析安装计划失败 {item.ProjectRef} {choice.Ref} → {ex.GetBaseException().Message}");
        }
    }

    private async Task ConfirmInstallAsync()
    {
        if (_pendingPlan is not { } plan || SelectedInstance is not { } instance) return;

        IsInstalling = true;
        try
        {
            Status = "正在下载…";
            var outcome = await _installer.InstallAsync(
                plan, _pendingDirectory ?? instance.ModsDirectory);

            Status = DescribeInstallOutcome(outcome, plan);

            LauncherLog.Write(_launcher.Root,
                $"安装 {string.Join(",", plan.Targets.Select(target => target.FileName))}"
                + $" 、新增 {outcome.Installed.Count}，跳过 {outcome.Skipped.Count}，失败 {outcome.Failed.Count}");

            IsPlanVisible = false;
            _pendingPlan = null;
            PlanLines.Clear();

            // 装完**不清空***搜索结果。
            //
            // 用户常连着装好几个（主体、依赖，再回头装另一个），清掉列表后只剩搜索框和
            // "第 N 页"，看上去就是搜索列表自己收起来了 —— 查询词、分类、排序、页码全都
            // 还在，只有结果没了，是最难理解的一种状态。这批结果在同一个实例下依然成立
            // （同一游戏版本 + 加载器），所以原样留着，让用户接着看、接着装。
            //
            // 顺手把 这一批文件是否 写进识别缓存：本地列表里的 M 徽标与图标全靠它。
            // 不写的话新文件要等重启（后台识别一个实例一个页签只跑一次）才亮起来。
            RememberInstalledIdentity(plan, outcome);

            await RefreshContentAsync();
            await RefreshCountsAsync(instance);
        }
        catch (Exception ex)
        {
            Status = $"安装失败：{ex.GetBaseException().Message}";
            LauncherLog.Write(_launcher.Root, $"安装失败 → {ex.GetBaseException().Message}");
        }
        finally
        {
            IsInstalling = false;
        }
    }

    /// <summary>
    /// 把刚装完的文件直接记进识别缓存：来源取这次搜索用的平台，版本通道取用户选的那个版本。
    /// 图标取搜索结果里的图标地址。依赖只知道来源（它们不在搜索结果里），图标留给后台识别补。
    ///
    /// 不这么做，新装的文件在本会话里永远是"没认出来"：后台自动识别按
    /// <c>实例:页签</c> 只跑一次，装完不会重跑 —— 要等下次启动或手动「检查更新」
    /// 才会亮起 M / C 徽标，用户看到的就是一行空着。
    /// </summary>
    private void RememberInstalledIdentity(InstallPlan plan, InstallOutcome outcome)
    {
        if (_pendingItem is not { } item || outcome.Installed.Count == 0) return;

        var rootFiles = plan.Main
            .Select(target => Path.GetFileName(target.FileName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var channel = _selectedInstallVersion?.Channel;

        foreach (var target in outcome.Installed)
        {
            var name = Path.GetFileName(target.FileName);
            var isRoot = rootFiles.Contains(name);

            _contentMetadata.Set(name, new ContentMetadata(
                Identified: true,
                item.Source,
                isRoot ? channel : null,
                isRoot ? item.IconUrl : "")
            {
                // 刚下载的文件一定属于这次搜索到的项目：把项目id 与标题记住，
                // 之后在本地列表里点图标就能直接跳回该项目的其他版本。
                ProjectRef = item.ProjectRef,
                Title = item.Title,
            });
        }

        _contentMetadata.Save();
    }

    /// <summary>
    /// 从本地列表跳到 这个项目的下载界面 ：点行前的图标 即 进入下载模式 ，直接把这个项目的
    /// 版本下拉与安装计划摆出来，换版本/补依赖都不用重新搜一遍。
    ///
    /// 项目身份来自识别缓存（安装时写入，或哈希识别时写入 ProjectRef）；实在没有才退回按名字搜索。
    /// </summary>
    private async Task OpenDownloadForAsync(ContentEntryItem entry)
    {
        if (SelectedTab.ContentKind is not { } kind || !kind.SupportsDownload()) return;
        if (SelectedInstance is null) return;

        var metadata = _contentMetadata.TryGet(entry.Entry.FileName, out var cached) ? cached : null;
        var source = metadata?.Source
                     ?? (entry.IsFromCurseForge ? UpdateSource.CurseForge : UpdateSource.Modrinth);

        // 文件名叫 sodium-neoforge-0.9.2+mc26.3，填进搜索框又长又搜不准；有项目标题就用它
        var title = string.IsNullOrWhiteSpace(metadata?.Title) ? entry.Name : metadata!.Title;

        if (!IsContentDownloadMode) IsContentDownloadMode = true;

        SearchQuery = title;
        SearchSourceIndex = source == UpdateSource.CurseForge ? 1 : 0;

        var projectRef = metadata?.ProjectRef ?? "";
        if (string.IsNullOrWhiteSpace(projectRef))
        {
            // 认不出是哪个平台项目：按名字搜一次，剩下的交给用户点"安装"
            Status = $"{title} 还没识别到平台项目，先按名字搜索吧";
            await SearchModsAsync();
            return;
        }

        var item = new ModSearchResultItem(
            source,
            projectRef,
            title,
            title,
            0,
            BeginInstallAsync)
        {
            PageUrl = source == UpdateSource.Modrinth
                ? $"https://modrinth.com/{kind.ModrinthProjectType()}/{projectRef}"
                : $"https://www.curseforge.com/minecraft/"
                  + (kind == ContentKind.ResourcePack ? "texture-packs" : "mc-mods") + $"/{projectRef}",
            IconUrl = metadata?.IconUrl ?? "",
        };

        Status = $"正在读取 {title} 的版本…";
        await BeginInstallAsync(item);

        if (IsPlanVisible)
            SearchSummaryText = $"已定位到「{title}」，换版本后点确认安装；也可以直接改上面的搜索词";
    }

    /// <summary>
    /// 给安装结果写一句人话。
    ///
    /// 关键是把"一个都没下、全被跳过 "说清楚：那通常是下拉里选的版本和已安装的是同一个，
    /// 只报"新增 0，跳过 1"很容易被当成 bug（用户就遇到过 —— 看着像静默失败，其实是版本没变）。
    /// </summary>
    private static string DescribeInstallOutcome(InstallOutcome outcome, InstallPlan plan)
    {
        if (outcome.Installed.Count == 0 && outcome.Failed.Count == 0 && outcome.Skipped.Count > 0)
        {
            var names = string.Join("、", outcome.Skipped.Select(target => target.FileName).Take(2));
            var more = outcome.Skipped.Count > 2 ? " …" : "";

            return plan.Targets.Count == 1
                ? $"没有下载：{names}{more} 已经在 mods 里了 —你 选的版本和已装的是同一个？"
                : $"没有下载：{outcome.Skipped.Count} 个文件都已存在（{names}{more}）—请 换一个版本再试";
        }

        if (outcome.Installed.Count == 0 && outcome.Failed.Count > 0)
        {
            var (target, error) = outcome.Failed[0];
            return $"安装失败：{target.FileName} → {error}"
                   + (outcome.Failed.Count > 1 ? $"（共 {outcome.Failed.Count} 个失败）" : "");
        }

        return $"安装完成：新增 {outcome.Installed.Count} 个，跳过 {outcome.Skipped.Count} 个"
               + (outcome.Failed.Count > 0 ? $"，失败 {outcome.Failed.Count} 个" : "");
    }

    private void CancelPlan()
    {
        _pendingPlan = null;
        _pendingItem = null;
        PlanLines.Clear();
        InstallVersions.Clear();
        OnPropertyChanged(nameof(HasInstallVersions));
        IsPlanVisible = false;
        (ConfirmInstallCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        Status = "已取消安装";
    }

    /// <summary>供诊断用：直接触发一次搜索并等待完成。</summary>
    public Task SearchForDiagnosticsAsync(string query)
    {
        SearchQuery = query;
        return SearchModsAsync();
    }

    /// <summary>供诊断用：解析某个搜索结果的依赖计划（不下载）。</summary>
    public Task PrepareInstallForDiagnosticsAsync(ModSearchResultItem item) => BeginInstallAsync(item);

    /// <summary>
    /// 供诊断用：走与界面「确认安装」完全相同的链路（***会真的下载***）。
    /// 用来验证"装完之后搜索结果还在"——这条曾经断在 ConfirmInstallAsync 里）
    /// </summary>
    public Task ConfirmInstallForDiagnosticsAsync() => ConfirmInstallAsync();

    /// <summary>供诊断用：选中前 N 个可用版本并等待计划重新解析完成。</summary>
    public async Task SelectInstallVersionForDiagnosticsAsync(int index)
    {
        if (index < 0 || index >= InstallVersions.Count) return;

        var choice = InstallVersions[index];

        // 走与界面相同的路径，但不让属性回调再触发一次解析
        _suppressVersionReload = true;
        _selectedInstallVersion = choice;
        OnPropertyChanged(nameof(SelectedInstallVersion));
        _suppressVersionReload = false;

        await ResolvePlanForVersionAsync(choice);
    }

    /// <summary>从已安装的版本 JSON 推断加载器；判断不出来时返回空（不按加载器过滤）。</summary>
    private async Task<IReadOnlyList<string>> DetectLoadersAsync(InstanceListItem instance)
    {
        var version = await GameLauncher.TryLoadInstalledVersionAsync(_launcher, instance.VersionId);
        return version is null ? Array.Empty<string>() : LoaderDetector.Detect(version);
    }

    /// <summary>
    /// 实例的 ***游戏版本***（如 1.20.1），用 inheritsFrom 解析。
    /// 直接用实例的 VersionId 去问 Modrinth 是不行的 —— 那可能是 fabric-loader-0.20.1-1.20.1。
    /// </summary>
    private Task<string> ResolveGameVersionAsync(InstanceListItem instance)
        => GameLauncher.ResolveGameVersionAsync(_launcher, instance.VersionId);

    // ---- 导航与下载页 ----

    private NavPage _navPage = NavPage.Instances;
    private int _versionFilterIndex;
    private bool _isDownloading;
    // 默认不装加载器：直接玩原版是最常见的路径，加载器应当由用户主动勾选
    private bool _versionsLoaded;
    private string _downloadStatus = "尚未加载版本清单";    private string _downloadProgressText = "";
    private string _downloadInstanceName = "";
    private DownloadVersionItem? _selectedDownloadVersion;

    public bool IsInstancesPage => _navPage == NavPage.Instances;

    public bool IsDownloadsPage => _navPage == NavPage.Downloads;

    /// <summary>
    /// 联机（P2P）模块是否开放。
    ///
    /// 开发已暂停，但代码与界面都保留：入口在导航栏里可见、置灰、点了没反应，
    /// 这样用户知道「有这个功能但暂时不能用」，也不会误入一个半成品页面。
    /// 恢复开发时把这里改成 true 即可，不需要改任何界面或命令。
    /// </summary>
    public static readonly bool P2PFeatureEnabled = false;

    public bool IsP2PEnabled => P2PFeatureEnabled;

    public string P2PToolTip => P2PFeatureEnabled ? "联机大厅" : "联机模块已暂停开发";

    public bool IsP2PPage => _navPage == NavPage.P2P;

    public string P2PNavBackground => IsP2PPage ? "#2B3A55" : "Transparent";

    public string P2PNavForeground => !P2PFeatureEnabled
        ? "#5A616B"
        : IsP2PPage ? "#DCE4F5" : "#949CA9";

    /// <summary>导航栏「P2P」小徽标的配色：模块关闭时一并置灰，避免看着像"可用"。</summary>
    public string P2PBadgeBackground => P2PFeatureEnabled ? "#2E6F52" : "#2A2E35";

    public string P2PBadgeForeground => P2PFeatureEnabled ? "#DDF5E8" : "#6B7280";

    /// <summary>当前是否在实例页（实例的标题与内容页签只在这个页面显示）。</summary>
    public bool IsInstancePage => _navPage == NavPage.Instances;

    /// <summary>实例页的标题与内容页签：只有"在实例页且选中了实例"时出现。</summary>
    public bool ShowInstanceHeader => IsInstancePage && HasSelection;



    public string InstancesNavBackground => IsInstancesPage ? "#2B3A55" : "Transparent";

    public string DownloadsNavBackground => IsDownloadsPage ? "#2B3A55" : "Transparent";

    public string InstancesNavForeground => IsInstancesPage ? "#DCE4F5" : "#949CA9";

    public string DownloadsNavForeground => IsDownloadsPage ? "#DCE4F5" : "#949CA9";

    public ObservableCollection<DownloadVersionItem> DownloadVersions { get; } = new();

    public DownloadVersionItem? SelectedDownloadVersion
    {
        get => _selectedDownloadVersion;
        set
        {
            if (!SetProperty(ref _selectedDownloadVersion, value)) return;

            // 没选中版本（例如某类筛选结果为空）：加载器区域回到"无内容"状态，
            // 不能留着 _checkingLoaders=true —— 那会永远卡在"正在检查"。
            if (value is null)
            {
                FabricLoaderVersions.Clear();
                ForgeLoaderVersions.Clear();
                NeoForgeLoaderVersions.Clear();
                SelectedFabricLoader = null;
                SelectedForgeLoader = null;
                SelectedNeoForgeLoader = null;

                _checkingLoaders = false;
                NotifyLoaderAvailabilityChanged();
                RefreshLoaderHint();

                OnPropertyChanged(nameof(DownloadVersionSubtitle));
                (DownloadCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
                return;
            }

            OnPropertyChanged(nameof(DownloadVersionSubtitle));
            OnPropertyChanged(nameof(DownloadConflictsWithExisting));

            // 名称默认跟随版本；用户手改过就不再覆盖
            SyncInstanceNameFromSelection();


            // 换了游戏版本，旧加载器清单不再适用：先清空并置灰，再异步查三家。
            // 不清 _selectedLoader：新版本也支持同一个加载器时就保持选择。
            // 不支持的会 ApplyLoaderAvailability 会退回原版。
            FabricLoaderVersions.Clear();
            ForgeLoaderVersions.Clear();
            NeoForgeLoaderVersions.Clear();
            SelectedFabricLoader = null;
            SelectedForgeLoader = null;
            SelectedNeoForgeLoader = null;

            _checkingLoaders = true;
            NotifyLoaderAvailabilityChanged();
            RefreshLoaderHint();
            _ = RefreshLoadersAsync();

            (DownloadCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    /// <summary>详情页标题下的一行说明。</summary>
    public string DownloadVersionSubtitle => _selectedDownloadVersion is { } version
        ? $"{version.TypeLabel} · 发布于 {version.ReleasedText}"
        : "请选择一个版本";

    // ---- 模组加载器：原版 / Fabric / Forge / NeoForge（四选一）---
    //
    // 为什么是互斥单选而不是三个独立勾选：一个实例只能挂一个加载器 的 profile。
    // 勾了 Fabric 又勾 Forge 根本没有意义。当前游戏版本没有某加载器的版本时，
    // 那一项直接置灰 —— 选都选不了，而 选了再报得 清楚。

    private bool _instanceNameEdited;
    private bool _suppressNameEdit;

    private FabricLoaderVersion? _selectedFabricLoader;
    private ForgeVersionChoice? _selectedForgeLoader;
    private ForgeLoaderVersion? _selectedNeoForgeLoader;
    private QuiltLoaderVersion? _selectedQuiltLoader;

    private LoaderKind _selectedLoader = LoaderKind.Vanilla;
    private bool _checkingLoaders = true;
    private string _loaderHint = "正在检查该版本可用的加载器…";

    /// <summary>加载器清单的磁盘缓存：切回看过的版本不用再查三家 API。</summary>
    private readonly LoaderAvailabilityCache _loaderDiskCache;

    private int _loaderCheckToken;

    /// <summary>按游戏版本缓存的加载器清单：切来切去不必重复请求三家 API。</summary>
    private readonly Dictionary<string, LoaderAvailability> _loaderCache = new(StringComparer.Ordinal);

    public ObservableCollection<FabricLoaderVersion> FabricLoaderVersions { get; } = new();

    public ObservableCollection<ForgeVersionChoice> ForgeLoaderVersions { get; } = new();

    public ObservableCollection<ForgeLoaderVersion> NeoForgeLoaderVersions { get; } = new();

    public ObservableCollection<QuiltLoaderVersion> QuiltLoaderVersions { get; } = new();

    public bool HasFabricLoaderVersions => FabricLoaderVersions.Count > 0;
    public bool HasForgeLoaderVersions => ForgeLoaderVersions.Count > 0;
    public bool HasNeoForgeLoaderVersions => NeoForgeLoaderVersions.Count > 0;
    public bool HasQuiltLoaderVersions => QuiltLoaderVersions.Count > 0;

    public FabricLoaderVersion? SelectedFabricLoader
    {
        get => _selectedFabricLoader;
        set
        {
            if (!SetProperty(ref _selectedFabricLoader, value)) return;

            // 名称里带加载器版本，两个不同加载器的实例才不会同名
            SyncInstanceNameFromSelection();
        }
    }

    public ForgeVersionChoice? SelectedForgeLoader
    {
        get => _selectedForgeLoader;
        set
        {
            if (!SetProperty(ref _selectedForgeLoader, value)) return;
            SyncInstanceNameFromSelection();
        }
    }

    public ForgeLoaderVersion? SelectedNeoForgeLoader
    {
        get => _selectedNeoForgeLoader;
        set
        {
            if (!SetProperty(ref _selectedNeoForgeLoader, value)) return;
            SyncInstanceNameFromSelection();
        }
    }

    public QuiltLoaderVersion? SelectedQuiltLoader
    {
        get => _selectedQuiltLoader;
        set
        {
            if (!SetProperty(ref _selectedQuiltLoader, value)) return;
            SyncInstanceNameFromSelection();
        }
    }

    /// <summary>当前选中的加载器。</summary>
    public LoaderKind SelectedLoader
    {
        get => _selectedLoader;
        set
        {
            if (_selectedLoader == value) return;

            // 不可用的加载器不接受选中（界面那边也已经置灰）
            if (value != LoaderKind.Vanilla && !IsLoaderAvailable(value)) return;

            _selectedLoader = value;
            _ = ShowForgeDatesAsync();

            OnPropertyChanged(nameof(IsVanillaSelected));
            OnPropertyChanged(nameof(IsFabricSelected));
            OnPropertyChanged(nameof(IsForgeSelected));
            OnPropertyChanged(nameof(IsNeoForgeSelected));
            OnPropertyChanged(nameof(IsQuiltSelected));
            OnPropertyChanged(nameof(ShowFabricVersions));
            OnPropertyChanged(nameof(ShowForgeVersions));
            OnPropertyChanged(nameof(ShowNeoForgeVersions));
            OnPropertyChanged(nameof(ShowQuiltVersions));

            RefreshLoaderHint();
            SyncInstanceNameFromSelection();
        }
    }

    public bool IsVanillaSelected
    {
        get => _selectedLoader == LoaderKind.Vanilla;
        set { if (value) SelectedLoader = LoaderKind.Vanilla; }
    }

    public bool IsFabricSelected
    {
        get => _selectedLoader == LoaderKind.Fabric;
        set { if (value) SelectedLoader = LoaderKind.Fabric; }
    }

    public bool IsForgeSelected
    {
        get => _selectedLoader == LoaderKind.Forge;
        set { if (value) SelectedLoader = LoaderKind.Forge; }
    }

    public bool IsNeoForgeSelected
    {
        get => _selectedLoader == LoaderKind.NeoForge;
        set { if (value) SelectedLoader = LoaderKind.NeoForge; }
    }

    public bool IsQuiltSelected
    {
        get => _selectedLoader == LoaderKind.Quilt;
        set { if (value) SelectedLoader = LoaderKind.Quilt; }
    }

    public bool IsCheckingLoaders => _checkingLoaders;

    public bool CanSelectFabric => !_checkingLoaders && HasFabricLoaderVersions;
    public bool CanSelectForge => !_checkingLoaders && HasForgeLoaderVersions;
    public bool CanSelectNeoForge => !_checkingLoaders && HasNeoForgeLoaderVersions;
    public bool CanSelectQuilt => !_checkingLoaders && HasQuiltLoaderVersions;

    public bool ShowFabricVersions => _selectedLoader == LoaderKind.Fabric && HasFabricLoaderVersions;
    public bool ShowForgeVersions => _selectedLoader == LoaderKind.Forge && HasForgeLoaderVersions;
    public bool ShowNeoForgeVersions => _selectedLoader == LoaderKind.NeoForge && HasNeoForgeLoaderVersions;
    public bool ShowQuiltVersions => _selectedLoader == LoaderKind.Quilt && HasQuiltLoaderVersions;

    /// <summary>加载器那一行的说明：为什么某些项是灰色 / 的 Forge 系要注意 Java。</summary>
    public string LoaderHint => _loaderHint;

    public bool HasLoaderHint => !string.IsNullOrWhiteSpace(_loaderHint);

    private bool IsLoaderAvailable(LoaderKind kind) => kind switch
    {
        LoaderKind.Fabric => HasFabricLoaderVersions,
        LoaderKind.Forge => HasForgeLoaderVersions,
        LoaderKind.NeoForge => HasNeoForgeLoaderVersions,
        LoaderKind.Quilt => HasQuiltLoaderVersions,
        _ => true,
    };

    private void RefreshLoaderHint()
    {
        var parts = new List<string>();

        if (_checkingLoaders)
        {
            parts.Add("正在检查该版本可用的加载器…");
        }
        else
        {
            if (!HasFabricLoaderVersions) parts.Add("Fabric：该版本没有可用版本");
            if (!HasForgeLoaderVersions) parts.Add("Forge：该版本没有可用版本");
            if (!HasNeoForgeLoaderVersions) parts.Add("NeoForge：该版本没有可用版本");
            if (!HasQuiltLoaderVersions) parts.Add("Quilt：该版本没有可用版本");
        }

        // Forge / NeoForge 1.13+ 要跑官方安装器，安装阶段需要 Java
        if (_selectedLoader is LoaderKind.Forge or LoaderKind.NeoForge)
        {
            parts.Add("Forge / NeoForge 由官方安装器安装，安装阶段需要 Java。"
                      + "本机缺少时会先自动补装，也可以在「设置」页预下载对应运行时");
        }

        if (_selectedLoader == LoaderKind.Quilt)
        {
            parts.Add("Quilt 直接从 meta.quiltmc.org 拿 profile，不需要 Java 安装器；"
                      + "它兼容 Fabric 模组，加载器版本带 beta 的是预览版。");
        }

        _loaderHint = string.Join("　·　", parts);

        OnPropertyChanged(nameof(LoaderHint));
        OnPropertyChanged(nameof(HasLoaderHint));
    }

    /// <summary>默认实例名：版本号；选了加载器时再带上加载器版本。</summary>
    private string DefaultInstanceName()
    {
        var version = _selectedDownloadVersion?.Id ?? "";
        if (string.IsNullOrWhiteSpace(version)) return "";

        return _selectedLoader switch
        {
            LoaderKind.Fabric when _selectedFabricLoader is { } fabric => $"{version}-fabric-{fabric.Version}",
            LoaderKind.Forge when _selectedForgeLoader is { } forge => $"{version}-forge-{forge.Loader}",
            LoaderKind.NeoForge when _selectedNeoForgeLoader is { } neo => $"{version}-neoforge-{neo.Loader}",
            LoaderKind.Quilt when _selectedQuiltLoader is { } quilt => $"{version}-quilt-{quilt.Version}",
            _ => version,
        };
    }

    /// <summary>用户没手改过名称时，让它跟着版本/加载器走。</summary>
    private void SyncInstanceNameFromSelection()
    {
        if (_instanceNameEdited) return;

        var name = DefaultInstanceName();
        if (string.IsNullOrWhiteSpace(name) || name == _downloadInstanceName) return;

        _suppressNameEdit = true;
        DownloadInstanceName = name;
        _suppressNameEdit = false;
    }

    /// <summary>
    /// 查当前游戏版本可用的加载器。三级缓存：
    ///   1. 内存（切走再切回，同一版本立刻就有）；
    ///   2. 磁盘（lt;root&gt;\cache\loader-versions.json，重开启动器也不用再查）；
    ///   3. 联网（Fabric launcher meta + Forge / NeoForge  的 maven-metadata，并行查）。
    /// 「重新检查」按钮走 force=true，跳过两级缓存。
    ///
    /// 用 token 丢弃过期结果：连着切两个版本时，先发出去的那次回来也不能覆盖当前界面。
    /// </summary>
    private async Task RefreshLoadersAsync(bool force = false)
    {
        if (_selectedDownloadVersion is not { } version)
        {
            _checkingLoaders = false;
            NotifyLoaderAvailabilityChanged();
            RefreshLoaderHint();
            return;
        }

        var minecraft = version.Id;
        var token = ++_loaderCheckToken;
        if (force) _forgeDates.Remove(minecraft);

        // 1) 内存缓存
        if (!force && _loaderCache.TryGetValue(minecraft, out var cached))
        {
            _checkingLoaders = false;
            ApplyLoaderAvailability(cached);
            NotifyLoaderAvailabilityChanged();
            RefreshLoaderHint();
            return;
        }

        // 2) 磁盘缓存（旧缓存没有 Quilt 段：那是引入 Quilt 之前写的，当作过期重查）
        if (!force && _loaderDiskCache.TryGet(minecraft, out var snapshot) && snapshot.Quilt is not null)
        {
            var fromDisk = new LoaderAvailability(
                snapshot.Fabric,
                snapshot.Forge,
                snapshot.NeoForge,
                snapshot.Quilt ?? new List<QuiltLoaderVersion>());
            _loaderCache[minecraft] = fromDisk;

            if (token != _loaderCheckToken) return;

            _checkingLoaders = false;
            ApplyLoaderAvailability(fromDisk);
            NotifyLoaderAvailabilityChanged();
            RefreshLoaderHint();
            return;
        }

        // 3) 联网查询
        _checkingLoaders = true;
        NotifyLoaderAvailabilityChanged();
        RefreshLoaderHint();

        try
        {
            var fabricTask = new FabricLoaderInstaller(_http).GetLoaderVersionsAsync(minecraft);
            var quiltTask = new QuiltLoaderInstaller(_http).GetLoaderVersionsAsync(minecraft);
            var forgeTask = ForgeVersions.GetAsync(_downloader.GetStringAsync, minecraft);
            var neoTask = NeoForgeVersions.GetAsync(_downloader.GetStringAsync, minecraft);

            await Task.WhenAll(fabricTask, quiltTask, forgeTask, neoTask);

            // 中途又切了版本：这次结果作废，别去改界面
            if (token != _loaderCheckToken) return;

            var availability = new LoaderAvailability(
                fabricTask.Result, forgeTask.Result, neoTask.Result, quiltTask.Result);
            _loaderCache[minecraft] = availability;

            _loaderDiskCache.Store(new LoaderAvailabilitySnapshot(
                minecraft,
                DateTimeOffset.UtcNow,
                fabricTask.Result.ToList(),
                forgeTask.Result.ToList(),
                neoTask.Result.ToList(),
                quiltTask.Result.ToList()));

            if (_selectedDownloadVersion?.Id == minecraft) ApplyLoaderAvailability(availability);
        }
        catch (Exception ex)
        {
            if (token == _loaderCheckToken)
            {
                DownloadStatus = $"检查加载器失败：{ex.GetBaseException().Message}";
                _loaderHint = "检查加载器失败，可先按原版安装，或点「重新检查」再试";
            }
        }
        finally
        {
            if (token == _loaderCheckToken)
            {
                _checkingLoaders = false;
                NotifyLoaderAvailabilityChanged();
                RefreshLoaderHint();
            }
        }
    }

    /// <summary>跳过缓存重查当前版本（加载器清单里的「重新检查」）。</summary>
    private void RefreshLoadersNow()
    {
        if (_selectedDownloadVersion is not { } version) return;

        _loaderCache.Remove(version.Id);
        _loaderDiskCache.Remove(version.Id);

        _ = RefreshLoadersAsync(force: true);
    }

    private void ApplyLoaderAvailability(LoaderAvailability availability)
    {
        FabricLoaderVersions.Clear();
        foreach (var loader in availability.Fabric) FabricLoaderVersions.Add(loader);

        ForgeLoaderVersions.Clear();
        foreach (var loader in availability.Forge) ForgeLoaderVersions.Add(new ForgeVersionChoice(loader));

        NeoForgeLoaderVersions.Clear();
        foreach (var loader in availability.NeoForge) NeoForgeLoaderVersions.Add(loader);

        QuiltLoaderVersions.Clear();
        foreach (var loader in availability.Quilt) QuiltLoaderVersions.Add(loader);

        SelectedFabricLoader = FabricLoaderVersions.FirstOrDefault(loader => loader.Stable)
                               ?? FabricLoaderVersions.FirstOrDefault();

        // 默认选最新的**正式版***；没有正式版才退回最新的预发布版
        SelectedForgeLoader = ForgeLoaderVersions.FirstOrDefault(loader => loader.Version.Channel == ReleaseChannel.Release)
                              ?? ForgeLoaderVersions.FirstOrDefault();

        SelectedNeoForgeLoader = NeoForgeLoaderVersions.FirstOrDefault(loader => loader.Channel == ReleaseChannel.Release)
                                 ?? NeoForgeLoaderVersions.FirstOrDefault();

        SelectedQuiltLoader = QuiltLoaderVersions.FirstOrDefault(loader => loader.Stable)
                              ?? QuiltLoaderVersions.FirstOrDefault();

        OnPropertyChanged(nameof(HasFabricLoaderVersions));
        OnPropertyChanged(nameof(HasForgeLoaderVersions));
        _ = ShowForgeDatesAsync();
        OnPropertyChanged(nameof(HasNeoForgeLoaderVersions));
        OnPropertyChanged(nameof(HasQuiltLoaderVersions));

        // 当前选中的加载器在这个游戏版本没有 ，退回原版，别留一个灰色的选中项
        if (_selectedLoader != LoaderKind.Vanilla && !IsLoaderAvailable(_selectedLoader))
            _selectedLoader = LoaderKind.Vanilla;

        NotifyLoaderAvailabilityChanged();
        RefreshLoaderHint();
        SyncInstanceNameFromSelection();
    }

    private void NotifyLoaderAvailabilityChanged()
    {
        OnPropertyChanged(nameof(IsCheckingLoaders));
        OnPropertyChanged(nameof(CanSelectFabric));
        OnPropertyChanged(nameof(CanSelectForge));
        OnPropertyChanged(nameof(CanSelectNeoForge));
        OnPropertyChanged(nameof(CanSelectQuilt));
        OnPropertyChanged(nameof(ShowFabricVersions));
        OnPropertyChanged(nameof(ShowForgeVersions));
        OnPropertyChanged(nameof(ShowNeoForgeVersions));
        OnPropertyChanged(nameof(ShowQuiltVersions));
        OnPropertyChanged(nameof(IsVanillaSelected));
        OnPropertyChanged(nameof(IsFabricSelected));
        OnPropertyChanged(nameof(IsForgeSelected));
        OnPropertyChanged(nameof(IsNeoForgeSelected));
        OnPropertyChanged(nameof(IsQuiltSelected));
    }

    /// <summary>实际会用的实例名：留空就用默认名（版本号 / 带加载器版本）。</summary>
    public string EffectiveInstanceName =>
        string.IsNullOrWhiteSpace(_downloadInstanceName)
            ? DefaultInstanceName()
            : _downloadInstanceName.Trim();

    /// <summary>是否与已有实例重名（重名会让人分不清哪个是新的）。</summary>
    public bool DownloadConflictsWithExisting =>
        EffectiveInstanceName.Length > 0
        && Instances.Any(item =>
            string.Equals(item.Name, EffectiveInstanceName, StringComparison.OrdinalIgnoreCase));

    /// <summary>新实例名。留空表示使用默认名；手改后不再跟随版本/加载器。</summary>
    public string DownloadInstanceName
    {
        get => _downloadInstanceName;
        set
        {
            if (!SetProperty(ref _downloadInstanceName, value)) return;

            // 只有"非空输入"才算用户改名。
            // TextBox 挂载时会先把它自己的空值写回来，若把那也算改名—— 
            // 后续"跟随版本"就全部失效—— 名称会一直是空、按钮也永远灰着。
            if (!_suppressNameEdit && !string.IsNullOrWhiteSpace(value)) _instanceNameEdited = true;

            OnPropertyChanged(nameof(EffectiveInstanceName));
            OnPropertyChanged(nameof(DownloadConflictsWithExisting));
            (DownloadCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// 版本类型过滤： 正式版**/ 1 快照版本 / 2 早期版本 / 3 愚人节版本（四选一）。
    ///
    /// 愚人节版本在 Mojang 的清单里就是 snapshot，只能靠已知清单认；
    /// 2010 年前后的早期版本（old_alpha / old_beta，单独一类。
    /// 清单在第一次进下载页时已经全量拉回来了，切换筛选只在本地过滤。
    /// </summary>
    public int VersionFilterIndex
    {
        get => _versionFilterIndex;
        set
        {
            if (!SetProperty(ref _versionFilterIndex, value)) return;

            OnPropertyChanged(nameof(VersionFilterText));

            if (_allVersions is null) _ = LoadDownloadVersionsAsync();
            else ApplyVersionFilter();
        }
    }

    /// <summary>供诊断用：加载器清单磁盘缓存的位置。</summary>
    public string LoaderCachePath => _loaderDiskCache.FilePath;

    /// <summary>供诊断用：列出某个游戏版本可用的 Forge / NeoForge 加载器（不下载安装包）。</summary>
    public Task<IReadOnlyList<ForgeLoaderVersion>> ListForgeVersionsAsync(string minecraftVersion)
        => ForgeVersions.GetAsync(_downloader.GetStringAsync, minecraftVersion);

    public Task<IReadOnlyList<ForgeLoaderVersion>> ListNeoForgeVersionsAsync(string minecraftVersion)
        => NeoForgeVersions.GetAsync(_downloader.GetStringAsync, minecraftVersion);

    public bool IsDownloading
    {
        get => _isDownloading;
        private set
        {
            if (!SetProperty(ref _isDownloading, value)) return;
            (DownloadCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public string DownloadStatus
    {
        get => _downloadStatus;
        private set => SetProperty(ref _downloadStatus, value);
    }

    public string DownloadProgressText
    {
        get => _downloadProgressText;
        private set => SetProperty(ref _downloadProgressText, value);
    }

    // ---- 进度条（版本下载 / 整合包安装各一条） ----

    private double _downloadProgress;
    private bool _downloadProgressIndeterminate = true;
    private double _modpackProgressPercent;
    private bool _modpackProgressIndeterminate = true;

    /// <summary>版本下载进度 0-100。</summary>
    public double DownloadProgress
    {
        get => _downloadProgress;
        private set => SetProperty(ref _downloadProgress, value);
    }

    /// <summary>总量未知（例如还在拿版本信息、或装加载器）时显示滚动条。</summary>
    public bool DownloadProgressIndeterminate
    {
        get => _downloadProgressIndeterminate;
        private set => SetProperty(ref _downloadProgressIndeterminate, value);
    }

    /// <summary>整合包安装进度 0-100。</summary>
    public double ModpackProgressPercent
    {
        get => _modpackProgressPercent;
        private set => SetProperty(ref _modpackProgressPercent, value);
    }

    public bool ModpackProgressIndeterminate
    {
        get => _modpackProgressIndeterminate;
        private set => SetProperty(ref _modpackProgressIndeterminate, value);
    }

    public ICommand ShowInstancesCommand { get; }
    public ICommand ShowDownloadsCommand { get; }
    public ICommand ShowP2PCommand { get; }
    public ICommand DownloadCommand { get; }

    // 名字为空或与已有实例重名时不允许开始下载 —— 先把名字改好再装

    private bool CanDownload => !IsDownloading
                                && _selectedDownloadVersion is not null
                                && EffectiveInstanceName.Length > 0
                                && !DownloadConflictsWithExisting;

    /// <summary>供诊断用：切到指定页面。</summary>
    public void NavigateForTest(NavPage page) => Navigate(page);

    private void Navigate(NavPage page)
    {
        // 联机模块开发暂停：入口保留（可见但置灰），任何路径都不许真的切进去
        if (page == NavPage.P2P && !P2PFeatureEnabled) return;

        if (_navPage == page) return;

        _navPage = page;

        OnPropertyChanged(nameof(IsInstancesPage));
        OnPropertyChanged(nameof(IsDownloadsPage));
        OnPropertyChanged(nameof(IsP2PPage));
        OnPropertyChanged(nameof(IsInstancePage));
        OnPropertyChanged(nameof(ShowInstanceHeader));
        RaisePaneVisibilityChanged();
        OnPropertyChanged(nameof(InstancesNavBackground));
        OnPropertyChanged(nameof(DownloadsNavBackground));
        OnPropertyChanged(nameof(P2PNavBackground));
        OnPropertyChanged(nameof(P2PNavForeground));
        OnPropertyChanged(nameof(InstancesNavForeground));
        OnPropertyChanged(nameof(DownloadsNavForeground));
        OnPropertyChanged(nameof(IsSettingsPage));
        OnPropertyChanged(nameof(SettingsNavBackground));
        OnPropertyChanged(nameof(SettingsNavForeground));
        OnPropertyChanged(nameof(IsAccountsPage));
        OnPropertyChanged(nameof(AccountsNavBackground));
        OnPropertyChanged(nameof(AccountsNavForeground));

        // 下载页两个分区的可见性 高亮也依赖 "在不在下载页"，必须一起通知。
        // 只通知 IsVersionsMode 会留下 "内容出来了、左侧「游戏本体」没高亮"。
        RaiseDownloadModeChanged();

        if (page == NavPage.Downloads) _ = LoadDownloadVersionsAsync();
        if (page == NavPage.Accounts) _ = EnsureAccountsLoadedAsync();
        else CancelAccountDraft();
        if (page == NavPage.Settings) _ = EnsureSettingsPageDataAsync();
    }

    /// <summary>
    /// 下载页两个分区（游戏本体 / 整合包）的可见性与高亮。
    ///
    /// 这些属性都是 `=>` 现算的，输入有两个：在不在下载页、选了哪个分区。
    /// 两处变化都要走这里 —— 否则首屏进下载页会出现 "显示游戏本体、左侧没高亮"。
    /// </summary>
    private void RaiseDownloadModeChanged()
    {
        OnPropertyChanged(nameof(IsVersionsMode));
        OnPropertyChanged(nameof(IsModpacksMode));
        OnPropertyChanged(nameof(IsMapsMode));
        OnPropertyChanged(nameof(ShowVersionList));
        OnPropertyChanged(nameof(VersionsModeBackground));
        OnPropertyChanged(nameof(ModpacksModeBackground));
        OnPropertyChanged(nameof(MapsModeBackground));
        OnPropertyChanged(nameof(VersionsModeForeground));
        OnPropertyChanged(nameof(ModpacksModeForeground));
        OnPropertyChanged(nameof(MapsModeForeground));
    }

    /// <summary>
    /// 版本清单的原始全量列表（第一次进下载页时拉一次）。
    /// 之后切换「正式版 / 快照 / 早期 / 愚人节」只在本地过滤，不再联网 ——
    /// 反复切筛选不该每次都等一遍网络。
    /// </summary>
    private List<VersionManifestEntry>? _allVersions;

    /// <summary>拉取版本清单。只在下拉页可见时才做，避免启动时多一次网络请求。</summary>
    private async Task LoadDownloadVersionsAsync()
    {
        if (IsDownloading) return;

        try
        {
            if (_allVersions is null)
            {
                DownloadStatus = "正在获取版本清单…";
                var downloadSettings = await new JsonSettingsStore(_launcher).LoadAsync();
                using var downloadClient = CreateDownloadOverride(downloadSettings.DownloadConcurrency);
                var installer = CreateMinecraftInstaller(downloadSettings, downloadClient);

                var versions = await installer.GetVersionsAsync();
                _allVersions = versions.ToList();
                _versionsLoaded = _allVersions.Count > 0;
            }

            ApplyVersionFilter();
        }
        catch (Exception ex)
        {
            DownloadStatus = $"获取版本清单失败：{ex.GetBaseException().Message}";
            LauncherLog.Write(_launcher.Root, $"获取版本清单失败 → {ex.GetBaseException().Message}");
        }
    }

    /// <summary>按当前筛选条件从全量清单重建列表（纯本地操作，不发请求）。</summary>
    private void ApplyVersionFilter()
    {
        if (_allVersions is null) return;

        var previousId = _selectedDownloadVersion?.Id;

        DownloadVersions.Clear();
        foreach (var entry in _allVersions)
        {
            if (!AcceptVersion(entry)) continue;
            DownloadVersions.Add(new DownloadVersionItem(entry));
        }

        // 原来的选择还在新分类里就保留，否则选这个分类里最新的一个
        SelectedDownloadVersion = DownloadVersions.FirstOrDefault(item => item.Id == previousId)
                                  ?? DownloadVersions.FirstOrDefault();

        (DownloadCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();

        DownloadStatus = DownloadVersions.Count == 0
            ? $"「{VersionFilterText}」里没有版本（清单共 {_allVersions.Count} 个）"
            : $"共 {DownloadVersions.Count} 个版本（{VersionFilterText}，清空后 {_allVersions.Count} 个）";
    }

    /// <summary>
    /// 下载版本 →（可选）装 Fabric → 建实例并选中。
    ///
    /// 三步是一体的：只下本体不建实例，用户还得再手动建一次；
    /// 而装了 Fabric 却不建对应版本的实例，模组依然不会被加载。
    /// </summary>
    private async Task DownloadAsync()
    {
        if (_selectedDownloadVersion is not { } choice) return;

        IsDownloading = true;
        DownloadProgressText = "";
        DownloadProgress = 0;
        DownloadProgressIndeterminate = true;

        try
        {
            var downloadSettings = await new JsonSettingsStore(_launcher).LoadAsync();
            using var downloadClient = CreateDownloadOverride(downloadSettings.DownloadConcurrency);
            var installer = CreateMinecraftInstaller(downloadSettings, downloadClient);

            DownloadStatus = $"正在获取 {choice.Id} 的版本信息…";
            var metadataTimer = Stopwatch.StartNew();
            var version = await installer.LoadVersionAsync(_launcher, choice.Id);
            LauncherLog.Write(_launcher.Root, $"下载 {choice.Id}  版本信息 {metadataTimer.Elapsed.TotalSeconds:N1} 秒");

            var progress = InstallProgress(choice.Id, p =>
            {
                DownloadProgressText = p.Describe();

                // 有总数就按比例推进，没有就退回滚动条
                if (p.Total > 1)
                {
                    DownloadProgress = p.Completed * 100.0 / p.Total;
                    DownloadProgressIndeterminate = false;
                }
                else
                {
                    DownloadProgressIndeterminate = true;
                }
            });

            DownloadStatus = $"正在下载 {choice.Id}…";
            LauncherLog.Write(_launcher.Root, $"下载 {choice.Id}  并发 {downloadSettings.DownloadConcurrency}  首选源 {downloadSettings.PreferredSource}");
            var result = await installer.InstallAsync(_launcher, choice.Id, version, progress);

            DownloadStatus = $"本体完成：库 {result.LibrariesDownloaded} 个，资源对象 {result.AssetObjects} 个"
                             + $"（新下载 {result.AssetsDownloaded} 个 / {result.AssetBytes / 1024d / 1024d:N1} MB）"
                             + (result.Failures.Count > 0 ? $"，失败 {result.Failures.Count} 个" : "");


            // 可选：装一个模组加载器，并把实例指向它的 profile 版本
            var instanceVersionId = choice.Id;
            var loaderHttp = downloadClient ?? _http;
            using var loaderMonitor = new InstallMonitor(
                downloadClient is null ? _downloader : new HttpFileDownloader(loaderHttp), progress);

            if (_selectedLoader == LoaderKind.Fabric)
            {
                DownloadStatus = $"正在安装 Fabric 加载器（游戏 {choice.Id}）…";
                DownloadProgressText = "";

                loaderMonitor.Begin(_selectedLoader.ToString());
                var fabric = new FabricLoaderInstaller(loaderHttp);
                // 用界面上选定的加载器版本；未选则让安装器取最新 stable
                var fabricResult = await fabric.InstallAsync(
                    _launcher, choice.Id, _selectedFabricLoader?.Version, loaderMonitor.Downloader,
                    concurrency: downloadSettings.DownloadConcurrency);

                instanceVersionId = fabricResult.ProfileId;
                DownloadStatus = $"Fabric {fabricResult.LoaderVersion} 已安装（库 {fabricResult.LibrariesDownloaded} 个）";
            }
            else if (_selectedLoader == LoaderKind.Forge && _selectedForgeLoader is { } forgeChoice)
            {
                DownloadStatus = $"正在安装 Forge {forgeChoice.Loader}（游戏 {choice.Id}）…";
                DownloadProgressText = "";

                loaderMonitor.Begin(_selectedLoader.ToString());
                var forge = new ForgeInstaller(loaderMonitor.Downloader);
                var forgePlan = await forge.PrepareAsync(
                    choice.Id, forgeChoice.Loader, Path.Combine(_launcher.Root, "cache", "forge"));

                var forgeJava = await EnsureLoaderJavaAsync(version, "Forge");

                var forgeProgress = new Progress<string>(message => DownloadStatus = message);
                var forgeResult = await forge.InstallAsync(
                    _launcher, forgePlan, forgeProgress, javaPath: forgeJava);

                instanceVersionId = forgeResult.VersionId;
                DownloadStatus = forgeResult.UsedOfficialInstaller
                    ? $"Forge {forgeChoice.Loader} 已安装（官方安装器，版本 {forgeResult.VersionId}）"
                    : $"Forge {forgeChoice.Loader} 已安装（库 {forgeResult.LibrariesDownloaded} 个）";
            }
            else if (_selectedLoader == LoaderKind.Quilt)
            {
                DownloadStatus = $"正在安装 Quilt 加载器（游戏 {choice.Id}）…";
                DownloadProgressText = "";

                loaderMonitor.Begin(_selectedLoader.ToString());
                var quilt = new QuiltLoaderInstaller(loaderHttp);
                var quiltResult = await quilt.InstallAsync(
                    _launcher, choice.Id, _selectedQuiltLoader?.Version, loaderMonitor.Downloader,
                    concurrency: downloadSettings.DownloadConcurrency);

                instanceVersionId = quiltResult.ProfileId;
                DownloadStatus = $"Quilt {quiltResult.LoaderVersion} 已安装（库 {quiltResult.LibrariesDownloaded} 个）";
            }
            else if (_selectedLoader == LoaderKind.NeoForge && _selectedNeoForgeLoader is { } neoChoice)
            {
                DownloadStatus = $"正在安装 NeoForge {neoChoice.Loader}（游戏 {choice.Id}）…";
                DownloadProgressText = "";

                loaderMonitor.Begin(_selectedLoader.ToString());
                var neo = new NeoForgeInstaller(loaderMonitor.Downloader);
                var neoPlan = await neo.PrepareAsync(
                    choice.Id, neoChoice.Loader, Path.Combine(_launcher.Root, "cache", "forge"));

                var neoJava = await EnsureLoaderJavaAsync(version, "NeoForge");

                var neoProgress = new Progress<string>(message => DownloadStatus = message);
                var neoResult = await neo.InstallAsync(
                    _launcher, neoPlan, neoProgress, javaPath: neoJava);

                instanceVersionId = neoResult.VersionId;
                DownloadStatus = $"NeoForge {neoChoice.Loader} 已安装（官方安装器，版本 {neoResult.VersionId}）";
            }

            loaderMonitor.Complete();

            // 建实例：版本指向 fabric profile（若有），这样页签能力检测能识别到加载器
            var store = new JsonInstanceStore(_launcher);
            var catalog = new InstanceCatalog(await store.LoadAsync());

            var name = EffectiveInstanceName;
            var instance = catalog.Add(name, instanceVersionId, NewInstanceIsolation, NewInstanceSettings());

            await store.SaveAsync(catalog.Instances);

            DownloadStatus = $"完成：已创建实例「{instance.Name}」（版本 {instanceVersionId}）";
            DownloadProgressText = "";

            // 回到实例页并选中新建的那个；页签显式落回概览。
            // 否则新实例若不支持当前页签（比如原版打开着"模组"），会没有选中项
            await LoadAsync();
            Navigate(NavPage.Instances);
            SelectedTab = ContentTabs[0];

            SelectedInstance = FindInstance(instance.Id);
        }
        catch (Exception ex)
        {
            DownloadStatus = $"下载失败：{ex.GetBaseException().Message}";
            LauncherLog.Write(_launcher.Root, $"下载 {choice.Id} 失败 → {ex.GetBaseException().Message}");
        }
        finally
        {
            IsDownloading = false;
            (DownloadCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// 当前过滤条件是否接受该版本。四类互斥：
    ///   0 正式版（type = release）
    ///   1 快照版本（type = snapshot，且不是愚人节）
    ///   2 早期版本（old_alpha / old_beta）
    ///   3 愚人节版本（清单里也是 snapshot，只能靠已知清单认）
    /// 愚人节版本要从快照里排除，否则 愚人节版本 这一类会和快照重复。
    /// </summary>
    private bool AcceptVersion(VersionManifestEntry entry)
    {
        var isRelease = string.Equals(entry.Type, "release", StringComparison.OrdinalIgnoreCase);
        var isSnapshot = string.Equals(entry.Type, "snapshot", StringComparison.OrdinalIgnoreCase);
        var isEarly = string.Equals(entry.Type, "old_alpha", StringComparison.OrdinalIgnoreCase)
                      || string.Equals(entry.Type, "old_beta", StringComparison.OrdinalIgnoreCase);
        var isAprilFools = AprilFoolsVersions.IsAprilFools(entry.Id, entry.ReleaseTime, entry.Type);

        return _versionFilterIndex switch
        {
            0 => isRelease,
            1 => isSnapshot && !isAprilFools,
            2 => isEarly,
            3 => isAprilFools,
            _ => isRelease,
        };
    }

    /// <summary>过滤条件的中文描述（用于状态行）。</summary>
    public string VersionFilterText => _versionFilterIndex switch
    {
        0 => "正式版",
        1 => "快照版本",
        2 => "早期版本（alpha / beta）",
        _ => "愚人节版本",
    };

    private IProgress<MinecraftInstallProgress> InstallProgress(
        string version, Action<MinecraftInstallProgress> update) =>
        new Progress<MinecraftInstallProgress>(p =>
        {
            if (p.IsFinal)
                LauncherLog.Write(_launcher.Root, $"下载 {version}  {p.Describe()}");
            else
                update(p);
        });

    private async Task<RuntimeInstallResult> DownloadJavaAsync(
        string component, int concurrency, Action<MinecraftInstallProgress> update)
    {
        using var client = CreateDownloadOverride(concurrency);
        var downloader = client is null ? _downloader : new HttpFileDownloader(client);
        using var monitor = new InstallMonitor(downloader, InstallProgress(component, update));
        var installer = new MojangRuntimeInstaller(monitor.Downloader, downloader.GetStringAsync);
        monitor.Begin("Java");
        var result = await installer.InstallAsync("windows-x64", component, _launcher, concurrency, monitor);
        monitor.Complete();
        return result;
    }

    // 已启动的任务保留原连接池。并发设置变更后，新的安装任务独立使用匹配的连接上限。
    private HttpClient? CreateDownloadOverride(int concurrency) =>
        concurrency == _startupSettings.DownloadConcurrency ? null :
            HttpFileDownloader.CreateClient(_startupSettings with { DownloadConcurrency = concurrency });

    private MinecraftInstaller CreateMinecraftInstaller(LauncherSettings settings, HttpClient? client)
    {
        var downloader = client is null ? _downloader : new HttpFileDownloader(client);
        var router = new MirrorRouter(settings.ToMirrorSettings());
        var source = VersionManifestSource.Create(router, downloader);
        return new MinecraftInstaller(downloader, router, source, settings.DownloadConcurrency, settings.GameCacheDirectory);
    }

    // ---- 下载页：区域切换与本地整合包 ----

    private DownloadMode _downloadMode = DownloadMode.Versions;
    private ModpackPlan? _modpackPlan;
    private bool _isInstallingModpack;
    private CancellationTokenSource? _modpackInstallCts;
    private string _modpackStatus = "选择一 .mrpack / CurseForge .zip 整合包，或直接把它拖到本页任意位置";
    private string _modpackProgress = "";

    // 必须同时判断"在下载页""选了哪个区块"：只判断区块的话。
    // 这两个面板在实例页也会显示，直接压在实例详情上面。

    public bool IsVersionsMode => IsDownloadsPage && _downloadMode == DownloadMode.Versions;

    public bool IsModpacksMode => IsDownloadsPage && _downloadMode == DownloadMode.Modpacks;

    public bool IsMapsMode => IsDownloadsPage && _downloadMode == DownloadMode.Maps;

    /// <summary>下载页左侧版本列表只在 "游戏版本"区域显示。</summary>
    public bool ShowVersionList => IsVersionsMode;

    public string VersionsModeBackground => IsVersionsMode ? "#2B3A55" : "Transparent";

    public string ModpacksModeBackground => IsModpacksMode ? "#2B3A55" : "Transparent";

    public string MapsModeBackground => IsMapsMode ? "#2B3A55" : "Transparent";

    public string VersionsModeForeground => IsVersionsMode ? "#DCE4F5" : "#949CA9";

    public string ModpacksModeForeground => IsModpacksMode ? "#DCE4F5" : "#949CA9";

    public string MapsModeForeground => IsMapsMode ? "#DCE4F5" : "#949CA9";

    public ICommand ShowVersionsModeCommand { get; }
    public ICommand ShowModpacksModeCommand { get; }
    public ICommand ShowMapsModeCommand { get; }
    public ICommand RefreshLoadersCommand { get; }
    public ICommand InstallModpackCommand { get; }

    /// <summary>整合包状态行（选择文件后显示解析结果）。</summary>
    public string ModpackStatus
    {
        get => _modpackStatus;
        private set => SetProperty(ref _modpackStatus, value);
    }

    public string ModpackProgress
    {
        get => _modpackProgress;
        private set => SetProperty(ref _modpackProgress, value);
    }

    public ICommand CancelModpackInstallCommand { get; private set; }

    public bool IsInstallingModpack
    {
        get => _isInstallingModpack;
        private set
        {
            if (!SetProperty(ref _isInstallingModpack, value)) return;
            (InstallModpackCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            (CancelModpackInstallCommand as RelayCommand)?.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(IsModpackBusy));
            (DownloadModpackCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public bool HasModpackPlan => _modpackPlan is not null;

    /// <summary>整合包清单里需要用户注意的条目（主要是作者禁止 API 下载的模组）。</summary>
    public bool HasModpackWarnings => _modpackPlan is { Problems.Count: > 0 };

    public string ModpackWarnings => _modpackPlan is { Problems.Count: > 0 } plan
        ? string.Join(Environment.NewLine, plan.Problems)
        : "";

    public string ModpackTitle => _modpackPlan?.Name ?? "尚未选择整合包";

    /// <summary>
    /// 包内预设参数的一次性提示（JVM 参数 / 一键进服地址）。
    ///
    /// 只在导入时展示一次：这类整合包通常是作者有意做的一键进服包，
    /// 用户既然在用就是知情的；但参数本身是任意代码执行入口，必须列出原文。
    /// </summary>
    public string ModpackPresetNotice
    {
        get
        {
            if (_modpackPlan?.Extras is not { IsEmpty: false } extras) return "";

            var lines = new List<string> { "该整合包包含预设启动参数（安装后会写入实例的高级选项）：" };

            if (extras.JvmArguments.Count > 0)
                lines.Add("JVM：" + string.Join(" ", extras.JvmArguments));

            if (!string.IsNullOrWhiteSpace(extras.QuickPlayServer))
                lines.Add("一键进服：" + extras.QuickPlayServer);

            return string.Join(Environment.NewLine, lines);
        }
    }

    /// <summary>是否要显示上面那条提示。</summary>
    public bool HasModpackPresetNotice => ModpackPresetNotice.Length > 0;

    /// <summary>解析出来的关键信息：游戏版本、加载器、文件数、大小。</summary>
    public string ModpackSummary => _modpackPlan is not { } plan
        ? ""
        : $"游戏版本 {plan.Index.GameVersion} · 加载器 {plan.Index.LoaderText}"
          + $" · {plan.Index.Files.Count} 个文件（{plan.Index.ModCount} 个模组）"
          + (plan.Index.TotalBytes > 0
              ? $" · 共 {plan.Index.TotalBytes / 1024d / 1024d:N0} MB"
              : " · 大小未知")
          + (plan.RecommendedRamMb > 0 ? $" · 推荐内存 {plan.RecommendedRamMb} MB" : "")
          + (plan.VersionLabel.Length > 0 ? $" · 版本 {plan.VersionLabel}" : "");

    private void SetDownloadMode(DownloadMode mode)
    {
        if (_downloadMode == mode) return;

        _downloadMode = mode;
        RaiseDownloadModeChanged();
    }

    /// <summary>
    /// 进入地图区域：顺带按当前地图版本重建可选的实例列表。
    ///
    /// 实例列表是懒加载的，切到地图页时可能还是空的；直接绑定空集合会让用户
    /// 以为"没有可用实例"，所以进来就重建一次。
    /// </summary>
    private void SwitchToMapsMode()
    {
        SetDownloadMode(DownloadMode.Maps);
        RebuildMapTargets();
    }

    /// <summary>界面侧的错误（例如拖入的不是 .mrpack）也要能显示出来。</summary>
    public void ReportModpackFailure(string message) => ModpackStatus = message;

    /// <summary>
    /// 载入本地整合包（文件对话框或拖入都会走这里）。
    /// 只解析、不安装 —— 先给用户看清清楚 这是什么包、要什么版本 。
    /// </summary>
    public async Task LoadModpackFileAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || IsInstallingModpack) return;

        // 本地选拖文件后切到「本地安装」，让用户看到解析状态与计划
        ModpackModeIndex = 1;

        try
        {
            ModpackStatus = $"正在解析 {Path.GetFileName(path)}…";
            ModpackProgress = "";

            var plan = await PrepareLocalModpackAsync(path);

            _modpackPlan = plan;

            OnPropertyChanged(nameof(HasModpackPlan));
            OnPropertyChanged(nameof(ModpackTitle));
            OnPropertyChanged(nameof(ModpackSummary));
            OnPropertyChanged(nameof(HasModpackWarnings));
            OnPropertyChanged(nameof(ModpackWarnings));
            OnPropertyChanged(nameof(ModpackPresetNotice));
            OnPropertyChanged(nameof(HasModpackPresetNotice));
            (InstallModpackCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();

            ModpackStatus = plan.Problems.Count == 0
                ? $"已就绪：{plan.Name}"
                : $"已就绪：{plan.Name}（{plan.Problems.Count} 条提示，见安装计划）";
        }
        catch (Exception ex)
        {
            _modpackPlan = null;

            OnPropertyChanged(nameof(HasModpackPlan));
            OnPropertyChanged(nameof(ModpackTitle));
            OnPropertyChanged(nameof(ModpackSummary));
            OnPropertyChanged(nameof(HasModpackWarnings));
            OnPropertyChanged(nameof(ModpackWarnings));
            OnPropertyChanged(nameof(ModpackPresetNotice));
            OnPropertyChanged(nameof(HasModpackPresetNotice));
            (InstallModpackCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();

            ModpackStatus = $"无法读取该文件：{ex.GetBaseException().Message}";
            LauncherLog.Write(_launcher.Root, $"解析整合包失败 {path} → {ex.GetBaseException().Message}");
        }
    }

    /// <summary>
/// 本地整合包按格式分派：mrpack 直接解析；CF 的 zip 只有 (projectID,fileID)，
    /// 需要 API key 把文件换成下载地址，再走同一套安装流程。
    /// </summary>
    private async Task<ModpackPlan> PrepareLocalModpackAsync(string path)
    {
        var format = ModpackArchiveFormatDetector.Detect(path);
        var cacheDirectory = Path.Combine(_launcher.Root, "cache", "modpacks");

        // 给实例标记来源：CF 包标 curseforge、MultiMC 系列标 multimc，其余才是 Modrinth。
        // 标错会让概览徽标显示成"Modrinth 整合包"（2026-11-09 用户实测踩到）
        _modpackSource = format switch
        {
            ModpackArchiveFormat.CurseForge => "curseforge",
            ModpackArchiveFormat.MultiMc => "multimc",
            _ => "modrinth",
        };
        _modpackProjectId = "";

        if (format == ModpackArchiveFormat.CurseForge)
        {
            if (!CurseForgeClient.TryResolveApiKey(out var key, out _) || key is null)
            {
                throw new InvalidOperationException(
                    "本地 CurseForge 整合包需要 CurseForge API key：请先在设置里填写。"  +
                    "（manifest.json 里只有 projectID/fileID，没有下载地址）");
            }

            var preparer = new CurseForgeModpackPreparer(
                _downloader, new CurseForgeClient(_http, key), _modrinth);

            var progress = new Progress<string>(text => ModpackStatus = text);

            return await preparer.PrepareFromFileAsync(path, cacheDirectory, progress);
        }

        if (format == ModpackArchiveFormat.Modrinth)
        {
            return await CreateModpackInstaller().PrepareFromFileAsync(path, cacheDirectory);
        }

        if (format == ModpackArchiveFormat.MultiMc)
        {
            return PrepareMultiMcPack(path);
        }

        throw new InvalidDataException(
            "无法识别的整合包。支持三种格式："
            + "Modrinth（.mrpack，需 modrinth.index.json）、"
            + "CurseForge（.zip，需 manifest.json）、"
            + "MultiMC / Prism / HMCL（.zip，需 mmc-pack.json 或 instance.cfg）");
    }

    /// <summary>
    /// MultiMC / Prism / HMCL 的实例包：文件全在包里，不用下载模组，
    /// 但**加载器版本严格按包内 mmc-pack.json**（换版本可能有模组不兼容）。
    /// 真正的安装由 ModpackInstaller 的"解压载荷"分支完成，这里只负责解析与校验。
    /// </summary>
    private ModpackPlan PrepareMultiMcPack(string path)
    {
        var manifest = MultiMcPackManifest.TryRead(path)
                       ?? throw new InvalidDataException(
                           "无法解析这个 MultiMC 包：mmc-pack.json 里没有 net.minecraft 组件。");

        if (manifest.LoaderName is not null && string.IsNullOrWhiteSpace(manifest.LoaderVersion))
        {
            throw new InvalidDataException(
                $"{manifest.LoaderName} 组件缺少 version，无法确定要装哪个加载器版本。");
        }

        // 显示用：把载荷文件当清单条目（没有下载地址，只用于统计与进度）
        var files = new List<ModpackFile>(manifest.PayloadFiles.Count);
        try
        {
            using var archive = System.IO.Compression.ZipFile.OpenRead(path);
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                if (name.EndsWith('/')) continue;
                if (manifest.PayloadPrefix.Length > 0
                    && !name.StartsWith(manifest.PayloadPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var relative = manifest.PayloadPrefix.Length > 0
                    ? name[manifest.PayloadPrefix.Length..]
                    : name;
                if (MultiMcPackManifest.IsLauncherMetadata(relative)) continue;

                files.Add(new ModpackFile(relative, string.Empty, entry.Length, Array.Empty<string>()));
            }
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"读取整合包内容失败：{ex.GetBaseException().Message}");
        }

        var index = new ModpackIndex(
            manifest.Name,
            manifest.VersionLabel,
            manifest.GameVersion,
            manifest.LoaderName,
            manifest.LoaderVersion,
            files);

        return new ModpackPlan(
            manifest.Name,
            manifest.VersionLabel,
            index,
            path,
            OverridesRoot: string.Empty,
            Problems: Array.Empty<string>())
        {
            PackedPayload = new PackedPayload(manifest.PayloadPrefix),
            RecommendedRamMb = manifest.MaxMemoryMb ?? 0,
            RecommendedWindowWidth = manifest.WindowWidth ?? 0,
            RecommendedWindowHeight = manifest.WindowHeight ?? 0,
            Extras = manifest.Extras,
        };
    }

    /// <summary>
    /// 导入页 ❓ 的说明：三种整合包格式分别是**怎么被认出来**的、导入时做什么、要不要联网。
    /// 放在悬停里，避免把格式判断规则铺满整页。
    /// </summary>
    public string ModpackImportDetails =>
        "识别方式：读包里的清单文件判断格式——\n"
        + "· modrinth.index.json → Modrinth 整合包（按清单逐项下载，导入时需要联网）\n"
        + "· manifest.json → CurseForge 整合包（用 API 把 projectID/fileID 换成下载地址，需要 API key）\n"
        + "· mmc-pack.json 或 instance.cfg → MultiMC 实例包"
        + "（常见于其它启动器导出实例时生成的 MMC 包；文件全在包里，导入时直接解压，不需要联网下载模组）\n"
        + "三者都没有 → 提示无法识别。\n\n"
        + "来源：格式由包内清单决定。MMC 包通常由别的启动器导出，"
        + "因此会带上对方的实例名、内存与窗口设置——导入时会照这些值建实例，之后可以在实例页自行调整。\n\n"
        + "用途：导入后按清单里的版本/加载器重建运行环境，再把包内文件写进一个新实例。";
    /// <summary>
    /// 整合包来源 → 徽标用的平台。
    ///
    /// MultiMC 实例包返回 null：它没有上游工程，文件是别的启动器整包带进来的，
    /// 可能从未上传到任何平台。之前这里一律回落成 Modrinth，导致用户导入的
    /// 自制/未公开模组全被打上"M"（2026-11-09 用户实测反馈），现在必须交给哈希识别，
    /// 认不出来就保持 `?`。
    /// </summary>
    public static UpdateSource? ResolvePackSource(InstanceModpackInfo? info) => info switch
    {
        null => null,
        { IsCurseForge: true } => UpdateSource.CurseForge,
        { IsMultiMc: true } => null,
        _ => UpdateSource.Modrinth,
    };
    /// <summary>概览页显示缺失文件面板；从别的页签点「查看缺失」时切回去。</summary>
    public RelayCommand ShowOverviewTabCommand { get; }

    private void ShowOverviewTab()
    {
        if (ContentTabs.Count > 0) SelectedTab = ContentTabs[0];
    }

    private ModpackInstaller CreateModpackInstaller()
        => new(_downloader, _modrinth);

    /// <summary>
    /// 安装本地整合包：本体 → 加载器 → 建实例 → 文件与覆盖层。
    ///
    /// 顺序很重要：实例必须先存在，文件才有地方放；而本体与加载器是共享的，
    /// 装一次即可被多个实例复用。
    /// </summary>
    private async Task InstallModpackAsync()
    {
        if (_modpackPlan is not { } plan || IsInstallingModpack) return;

        var gameVersion = plan.Index.GameVersion;
        if (string.IsNullOrWhiteSpace(gameVersion))
        {
            ModpackStatus = "该整合包没有声明游戏版本，无法安装";
            return;
        }

        using var cts = new CancellationTokenSource();
        _modpackInstallCts = cts;
        var cancellationToken = cts.Token;

        IsInstallingModpack = true;

        try
        {
            ModpackProgressPercent = 0;
            ModpackProgressIndeterminate = true;

            // 装不上就别先下几十上百 MB 的本体：先确认这个 (游戏版本, 加载器版本) 组合有 profile。
            // 实测踩过：Fabulously Optimized 14.1.2 声明 26.2 + fabric-loader 0.20.1，
            // 以前的代码把 26.x 的 intermediary 占位符当成"不支持"，白下了 86 MB 才报错。
            // Forge / NeoForge 走官方安装器：安装包本身只有几 MB，提前拉下来即可验证，
            // 也顺手把它复用给后面真正的安装步骤，不会重复下载。
            var loaderName = plan.Index.LoaderName;
            var forgeLike = loaderName?.Contains("forge", StringComparison.OrdinalIgnoreCase) == true;
            var isNeoForgePack = loaderName?.Contains("neoforge", StringComparison.OrdinalIgnoreCase) == true;
            ForgeInstallPlan? preparedForgePlan = null;

            if (plan.Index.IsFabric || plan.Index.IsQuilt)
            {
                var isFabric = plan.Index.IsFabric;
                var label = isFabric ? "Fabric" : "Quilt";
                var preflight = isFabric
                    ? await new FabricLoaderInstaller(_http)
                        .TryCheckInstallableAsync(gameVersion, plan.Index.LoaderVersion, cancellationToken)
                    : await new QuiltLoaderInstaller(_http)
                        .TryCheckInstallableAsync(gameVersion, plan.Index.LoaderVersion, cancellationToken);

                if (preflight is not null)
                {
                    ModpackStatus = $"装不了：{preflight}。换一个整合包版本（游戏版本更低、{label} 已发布），"
                                    + $"或等 {label} 支持后再装。";
                    return;
                }
            }
            else if (forgeLike)
            {
                var label = isNeoForgePack ? "NeoForge" : "Forge";
                var forgeCache = Path.Combine(_launcher.Root, "cache", "forge");

                ModpackStatus = $"正在准备 {label} {plan.Index.LoaderVersion}…";
                try
                {
                    preparedForgePlan = isNeoForgePack
                        ? await new NeoForgeInstaller(_downloader).PrepareAsync(
                            gameVersion, plan.Index.LoaderVersion ?? "", forgeCache, cancellationToken)
                        : await new ForgeInstaller(_downloader).PrepareAsync(
                            gameVersion, plan.Index.LoaderVersion ?? "", forgeCache, cancellationToken);
                }
                catch (Exception ex)
                {
                    ModpackStatus = $"装不了：{label} {plan.Index.LoaderVersion} 没有适用于 {gameVersion} 的安装包"
                                    + $"（{ex.GetBaseException().Message}）。换一个整合包版本试试。";
                    return;
                }
            }

            // 本体下载：与版本下载同一套进度
            var bodyProgress = InstallProgress(gameVersion, p =>
            {
                if (p.Total <= 0)
                {
                    ModpackProgressIndeterminate = true;
                    ModpackProgress = p.Describe();
                    return;
                }

                ModpackProgress = p.Describe();

                ModpackProgressPercent = p.Completed * 100.0 / p.Total;
                ModpackProgressIndeterminate = false;
            });

            ModpackStatus = $"正在下载游戏本体 {gameVersion}…";
            var downloadSettings = await new JsonSettingsStore(_launcher).LoadAsync();
            using var downloadClient = CreateDownloadOverride(downloadSettings.DownloadConcurrency);
            var installer = CreateMinecraftInstaller(downloadSettings, downloadClient);
            var version = await installer.LoadVersionAsync(_launcher, gameVersion);
            await installer.InstallAsync(_launcher, gameVersion, version, bodyProgress, cancellationToken);

            var instanceVersion = gameVersion;
            var packDownloader = downloadClient is null ? _downloader : new HttpFileDownloader(downloadClient);

            if (plan.Index.IsFabric)
            {
                ModpackStatus = $"正在安装 Fabric {plan.Index.LoaderVersion}…";

                var fabric = new FabricLoaderInstaller(downloadClient ?? _http);
                var fabricResult = await fabric.InstallAsync(
                    _launcher, gameVersion, plan.Index.LoaderVersion, packDownloader, cancellationToken,
                    downloadSettings.DownloadConcurrency);

                instanceVersion = fabricResult.ProfileId;
            }
            else if (plan.Index.IsQuilt)
            {
                ModpackStatus = $"正在安装 Quilt {plan.Index.LoaderVersion}…";

                var quilt = new QuiltLoaderInstaller(downloadClient ?? _http);
                var quiltResult = await quilt.InstallAsync(
                    _launcher, gameVersion, plan.Index.LoaderVersion, packDownloader, cancellationToken,
                    downloadSettings.DownloadConcurrency);

                instanceVersion = quiltResult.ProfileId;
                ModpackStatus = $"Quilt {quiltResult.LoaderVersion} 已安装（库 {quiltResult.LibrariesDownloaded} 个）";
            }
            else if (plan.Index.LoaderName is { } otherLoader
                     && otherLoader.Contains("forge", StringComparison.OrdinalIgnoreCase))
            {
                // Forge / NeoForge1 .12 及以前解安装包即可；1.13+ 要跑官方安装器（需要 Java）
                var isNeoForge = otherLoader.Contains("neoforge", StringComparison.OrdinalIgnoreCase);
                var loaderLabel = isNeoForge ? "NeoForge" : "Forge";
                var forgeCache = Path.Combine(_launcher.Root, "cache", "forge");

                ModpackStatus = $"正在安装 {loaderLabel} {plan.Index.LoaderVersion}…";
                ModpackProgressPercent = 0;
                ModpackProgressIndeterminate = true;

                try
                {
                    // 预检阶段已经拉过安装包，这里直接复用；万一为空（旧路径/异常）再补一次
                    var forgePlan = preparedForgePlan
                        ?? (isNeoForge
                            ? await new NeoForgeInstaller(_downloader).PrepareAsync(
                                gameVersion, plan.Index.LoaderVersion ?? "", forgeCache, cancellationToken)
                            : await new ForgeInstaller(_downloader).PrepareAsync(
                                gameVersion, plan.Index.LoaderVersion ?? "", forgeCache, cancellationToken));

                    // 1.13+ 的安装器是 java 程序：缺运行时会先补装，并提示可去设置页预下载 
                    var forgeJava = await EnsureLoaderJavaAsync(version, loaderLabel);

                    var forgeProgress = new Progress<string>(message => ModpackProgress = message);

                    var forgeResult = isNeoForge
                        ? await new NeoForgeInstaller(_downloader)
                            .InstallAsync(_launcher, forgePlan, forgeProgress,
                                cancellationToken, javaPath: forgeJava)
                        : await new ForgeInstaller(_downloader)
                            .InstallAsync(_launcher, forgePlan, forgeProgress,
                                cancellationToken, javaPath: forgeJava);

                    instanceVersion = forgeResult.VersionId;

                    ModpackProgress = "";
                    ModpackStatus = forgeResult.UsedOfficialInstaller
                        ? $"{loaderLabel} {plan.Index.LoaderVersion} 已安装（由官方安装器完成，版本 {forgeResult.VersionId}）"
                        : $"{loaderLabel} {plan.Index.LoaderVersion} 已安装（库 {forgeResult.LibrariesDownloaded} 个"
                          + (forgeResult.Failures.Count > 0 ? $"，失败 {forgeResult.Failures.Count} 个" : "")
                          + "。";
                }
                catch (Exception ex)
                {
                    // 加载器装不上时不能继续按原版建实例：模组会因为缺少加载器全部不生效，
                    // 用户看到的是"装完了但游戏里什么都没有"。
                    ModpackStatus = $"安装 {loaderLabel} 失败：{ex.GetBaseException().Message}"
                                    + "1 .13+ 的 Forge / NeoForge 需要 Java 与官方安装器。";
                    LauncherLog.Write(_launcher.Root, $"整合包 {loaderLabel} 安装失败 → {ex.GetBaseException().Message}");
                    return;
                }
            }
            else if (plan.Index.LoaderName is { } unsupportedLoader)
            {
                ModpackStatus = $"该整合包需要 {unsupportedLoader}，目前只能自动安装 Fabric / Quilt / Forge / NeoForge。";
                return;
            }

            // 同一个整合包重跑（比如上次下载中断）时复用已有实例，避免建出「ATM10 (2)」
            var store = new JsonInstanceStore(_launcher);
            var catalog = new InstanceCatalog(await store.LoadAsync());

            var existing = catalog.Instances.FirstOrDefault(item =>
                string.Equals(item.Name, plan.Name, StringComparison.OrdinalIgnoreCase));

            LauncherInstance instance;

            if (existing is not null)
            {
                instance = existing;

                // 上次可能失败在加载器那一步，实例记的是原版版本号；这次装好了要改回来
                if (!string.Equals(existing.VersionId, instanceVersion, StringComparison.OrdinalIgnoreCase))
                {
                    instance = catalog.UpdateVersionId(existing.Id, instanceVersion) ?? existing;
                    await store.SaveAsync(catalog.Instances);
                }

                ModpackStatus = $"检测到已有实例「{instance.Name}」，继续写入文件…";
            }
            else
            {
                var name = UniqueName(catalog, plan.Name);

                // 作者在 CF manifest 里给了推荐内存就用它（关掉自动内存，装完即作者建议值）
                var settings = ModpackInstallMemory.Apply(NewInstanceSettings(), plan.RecommendedRamMb);

                // MultiMC 系列包会把窗口尺寸写在 instance.cfg 里，照着用，省得用户再调
                if (plan.RecommendedWindowWidth > 0 && plan.RecommendedWindowHeight > 0)
                {
                    settings = settings with
                    {
                        WindowWidth = plan.RecommendedWindowWidth,
                        WindowHeight = plan.RecommendedWindowHeight,
                    };
                }

                // 包内预设参数（JVM / 一键进服）：导入时已提示过一次，这里写进实例设置
                settings = ApplyPackPresets(settings, plan);
                instance = catalog.Add(name, instanceVersion, NewInstanceIsolation, settings);
                await store.SaveAsync(catalog.Instances);
            }

            ModpackStatus = $"正在写入整合包文件（{plan.Index.Files.Count} 个）…";
            ModpackProgressPercent = 0;
            ModpackProgressIndeterminate = plan.Index.Files.Count == 0;
            var layout = new InstanceLayout(_launcher, instance);

            var fileProgress = new Progress<ModpackInstallProgress>(p =>
            {
                ModpackProgress = $"文件 {p.Completed}/{p.Total}  {p.Path}";

                if (p.Percent is { } percent)
                {
                    ModpackProgressPercent = percent;
                    ModpackProgressIndeterminate = false;
                }
            });

            var result = await CreateModpackInstaller()
                .InstallIntoAsync(plan, layout.GameDirectory, fileProgress,
                    Math.Clamp(_startupSettings.DownloadConcurrency, 1, 16), cancellationToken);

            // 作者禁止 API 下载的文件：安装完成后显示列表并开始监听下载目录
            ShowBlockedMods(plan, layout.GameDirectory);

            ModpackProgress = "";
            ModpackProgressPercent = 100;
            ModpackProgressIndeterminate = false;

            ModpackStatus = plan.PackedPayload is not null
                ? $"完成：已创建「{instance.Name}」（解压 {result.OverrideFiles} 个文件"
                  + (result.Failures.Count > 0 ? $"，失败 {result.Failures.Count} 个" : "")
                  + "）"
                : $"完成：已创建「{instance.Name}」"
                            + $"（文件 {result.FilesDownloaded} 个，跳过 {result.FilesSkipped} 个，"
                            + $"覆盖 {result.OverrideFiles} 个"
                            + (result.Failures.Count > 0 ? $"，失败 {result.Failures.Count} 个" : "")
                            + "）";

            LauncherLog.Write(_launcher.Root,
                $"安装整合包 {plan.Name} → 实例 {instance.Name}：文件 {result.FilesDownloaded}、"
                + $"覆盖 {result.OverrideFiles}，失败 {result.Failures.Count}");

            // 实例标记：来源+ 还缺哪些被作者禁止下载的模组
            var missing = plan.Blocked
                .Where(file => !BlockedFileMatches(layout.GameDirectory, file))
                .ToList();

            // 整合包自带文件：清单里的 + overrides/ 带进来的（模组 资源包/光影都算），
            // 否则它们会被当成用户自己加的内容
            var packFiles = PackFileCollector.Collect(
                plan.Index.Files.Select(file => new PackFileEntry(Path.GetFileName(file.Path), file.Sha1)),
                layout.GameDirectory);

            InstanceModpackStore.Save(layout.GameDirectory, new InstanceModpackInfo(
                _modpackSource, _modpackProjectId, plan.Name, plan.VersionLabel, missing)
            {
                PackFiles = packFiles,
            });

            // 回到实例页并选中实例
            await LoadAsync();
            Navigate(NavPage.Instances);
            SelectedTab = ContentTabs[0];
            SelectedInstance = FindInstance(instance.Id);
        }
        catch (OperationCanceledException)
        {
            ModpackStatus = "已取消整合包安装";
            ModpackProgress = "";
        }
        catch (Exception ex)
        {
            ModpackStatus = $"安装失败：{ex.GetBaseException().Message}";
            LauncherLog.Write(_launcher.Root, $"安装整合包失败：{ex.GetBaseException().Message}");
        }
        finally
        {
            _modpackInstallCts = null;
            IsInstallingModpack = false;
        }
    }

    private void CancelModpackInstall()
    {
        _modpackInstallCts?.Cancel();
        ModpackStatus = "正在取消整合包安装…";
    }

    // ---- 实例的Java 选择 ----

    private JavaChoice? _selectedJavaChoice;
    private string _javaHint = "";
    private int _requiredJavaForInstance;
    private string _javaRequirementText = "";

    /// <summary>
    /// 候选列表填好、且已按实例设置选中之后才允许写回。
    /// 否则下拉初始化时会把"自动"写进实例，把安装时记录的运行时清掉。
    /// </summary>
    private bool _javaChoicesReady;

    /// <summary>可选的 Java：自动、启动器自带的运行时、系统里发现的。</summary>
    public ObservableCollection<JavaChoice> JavaChoices { get; } = new();

    public JavaChoice? SelectedJavaChoice
    {
        get => _selectedJavaChoice;
        set
        {
            if (!SetProperty(ref _selectedJavaChoice, value)) return;

            UpdateJavaHint(value);

            // 列表还在填充（或绑定刚初始化）时不要写回
            if (!_javaChoicesReady) return;

            _ = ApplyJavaChoiceAsync(value);
        }
    }

    /// <summary>当前选择的说明（路径：由版本决定 ）。</summary>
    public string JavaHint
    {
        get => _javaHint;
        private set
        {
            if (!SetProperty(ref _javaHint, value)) return;
            OnPropertyChanged(nameof(HasJavaHint));
        }
    }

    /// <summary>有提示文字时才占那一行，没有就完全不占空间。</summary>
    public bool HasJavaHint => !string.IsNullOrWhiteSpace(_javaHint);

    /// <summary>该实例的游戏版本需要哪个 Java（例如 需要 Java 21（java-runtime-delta）。</summary>
    public string JavaRequirementText
    {
        get => _javaRequirementText;
        private set
        {
            if (!SetProperty(ref _javaRequirementText, value)) return;
            OnPropertyChanged(nameof(HasJavaHint));
        }
    }

    /// <summary>把 路径 + 版本需要 + 不匹配警告 合成一行提示。</summary>
    private void UpdateJavaHint(JavaChoice? choice)
    {
        var parts = new List<string>();

        if (choice?.Path is { Length: > 0 } path) parts.Add(path);
        if (JavaRequirementText.Length > 0) parts.Add(JavaRequirementText);

        // 选中的 Java 比游戏要求的版本 —— 启动会失败，必须提示
        if (choice is { Major: > 0 } && _requiredJavaForInstance > 0 && choice.Major < _requiredJavaForInstance)
            parts.Add($"选 这个 Java 是 {choice.Major}，低于游戏要求的 {_requiredJavaForInstance}");

        JavaHint = parts.Count == 0
            ? "由版本元数据决定（缺了会在下载页自动补）"
            : string.Join("　·　", parts);
    }

    /// <summary>为某实例列出候选 Java，并选中它当前用的那个。</summary>
    /// <summary>
    /// 列出候选 Java，按用户期望的优先级分三档：
    ///   1. 启动器目录附近（runtime/* 、jre/ 、java/）—— 最可能的 就是为这个启动器准备的
    ///   2. 系统默认安装位置（Program Files 各厂商、PATH、JAVA_HOME）
    ///   3. 用户曾经手动指定的非常规路径
    /// </summary>
    private int _javaChoicesToken;

    /// <summary>一个实例的 Java 候选缓存：切来切去不必每次都读版本、跑 java -version。</summary>
    private sealed record CachedJavaChoices(
        IReadOnlyList<JavaChoice> Choices,
        string Requirement,
        int RequiredMajor);

    /// <summary>
    /// 用 实例 + 运行时数量 做键：装了新运行时会自动失效。
    /// 而普通的实例切换直接命中缓存。
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedJavaChoices> JavaChoiceCache = new(StringComparer.Ordinal);

    private string BuildJavaChoiceCacheKey(InstanceListItem? instance)
    {
        var runtimeCount = Directory.Exists(_launcher.Runtime)
            ? Directory.GetDirectories(_launcher.Runtime).Length
            : 0;

        return $"{instance?.Id ?? "(none)"}|{runtimeCount}";
    }

    /// <summary>按实例设置挑出当前应该选中的那一项。</summary>
    private JavaChoice? MatchCurrentJavaChoice(InstanceListItem? instance)
    {
        if (JavaChoices.Count == 0) return null;

        return JavaChoices.FirstOrDefault(choice =>
                   instance?.JavaPath is { } path
                   && choice.Path is not null
                   && JavaLocator.Normalize(choice.Path) == JavaLocator.Normalize(path))
               ?? JavaChoices.FirstOrDefault(choice =>
                   instance?.JavaComponent is { } component
                   && string.Equals(choice.Component, component, StringComparison.OrdinalIgnoreCase))
               ?? JavaChoices[0];
    }

    private async Task LoadJavaChoicesAsync(InstanceListItem? instance)
    {
        // 这个方法会被多处触发（选中实例、刷新内容、加载完成）。
        // 直接往 JavaChoices 里填会让并发的几次调用互相叠加，出现重复项；
        // 因此先建本地列表，最后用序号确认"我仍是最新的一次"再整体替换。
        var cacheKey = BuildJavaChoiceCacheKey(instance);

        // 命中缓存：直接套用，不再读版本 JSON、也不再跑 java -version
        if (JavaChoiceCache.TryGetValue(cacheKey, out var cachedChoices))
        {
            JavaChoices.Clear();
            foreach (var choice in cachedChoices.Choices) JavaChoices.Add(choice);

            JavaRequirementText = cachedChoices.Requirement;
            _requiredJavaForInstance = cachedChoices.RequiredMajor;

            var cachedSelection = MatchCurrentJavaChoice(instance);
            _selectedJavaChoice = cachedSelection;
            OnPropertyChanged(nameof(SelectedJavaChoice));
            UpdateJavaHint(cachedSelection);
            _javaChoicesReady = true;
            return;
        }

        var token = ++_javaChoicesToken;
        _javaChoicesReady = false;
        var built = new List<JavaChoice> { new() { Label = "自动（用该版本要求的 Java）" } };

        try
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);

            void AddUnique(string label, string exe, string? component, int major = 0)
            {
                if (!File.Exists(exe)) return;
                if (!seen.Add(JavaLocator.Normalize(exe))) return;

                built.Add(new JavaChoice { Label = label, Path = exe, Component = component, Major = major });
            }

            // 主版本要跑 java -version 才知道，启动进程有开销，统一放到线程池里。
            var local = EnumerateLocalJava().ToList();
            var majors = await Task.Run(() => local
                .Select(entry => JavaLocator.ReadMajorVersion(entry.Exe) ?? 0)
                .ToList());

            // ---- 1) 启动器目录----
            for (var index = 0; index < local.Count; index++)
            {
                var entry = local[index];
                var major = majors[index];
                var parent = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(entry.Exe)));

                var name = entry.Component ?? parent ?? "java";
                var suffix = major > 0 ? $"（Java {major}）" : "";

                AddUnique($"本地 · {name}{suffix}", entry.Exe, entry.Component, major);
            }

            // ---- 2) 系统默认位置 ----
            var system = await Task.Run(() => JavaLocator.DiscoverSystem());
            foreach (var java in system)
                AddUnique($"系统 · Java {java.MajorVersion} · {java.Path}", java.Path, null, java.MajorVersion);

            // ---- 3) 用户指定的非常规路径 ----
            if (instance?.JavaPath is { Length: > 0 } custom)
            {
                var major = JavaLocator.ReadMajorVersion(custom);
                AddUnique($"指定 · {(major is null ? "Java" : $"Java {major}")} · {custom}", custom, null, major ?? 0);
            }

            if (token != _javaChoicesToken) return;

            JavaChoices.Clear();
            foreach (var choice in built) JavaChoices.Add(choice);

            // 该实例的游戏版本要求哪个 Java（合并inheritsFrom 后的元数据才有）
            if (instance is not null)
            {
                try
                {
                    var version = await GameLauncher.TryLoadInstalledVersionAsync(_launcher, instance.VersionId);
                    if (version?.JavaVersion is { } required)
                    {
                        _requiredJavaForInstance = required.MajorVersion;
                        JavaRequirementText = $"该版本需要 Java {required.MajorVersion}（{required.Component}）";
                    }
                }
                catch
                {
                    // 版本没装好就只显示候选，不挡住界面
                }
            }

            // 选中实例现有的设置
            var current = JavaChoices.FirstOrDefault(choice =>
                              instance?.JavaPath is { } path
                              && choice.Path is not null
                              && JavaLocator.Normalize(choice.Path) == JavaLocator.Normalize(path))
                          ?? JavaChoices.FirstOrDefault(choice =>
                              instance?.JavaComponent is { } component
                              && string.Equals(choice.Component, component, StringComparison.OrdinalIgnoreCase))
                          ?? JavaChoices[0];

            _selectedJavaChoice = current;
            OnPropertyChanged(nameof(SelectedJavaChoice));
            UpdateJavaHint(current);

            JavaChoiceCache[cacheKey] = new CachedJavaChoices(
                JavaChoices.ToList(), JavaRequirementText, _requiredJavaForInstance);
            _javaChoicesReady = true;
        }
        catch (Exception ex)
        {
            JavaHint = $"枚举 Java 失败：{ex.GetBaseException().Message}";
        }
    }

    /// <summary>启动器目录里能直接用的 Java：runtime/&lt;组件&gt;、jre、java。</summary>
    private IEnumerable<(string Exe, string? Component)> EnumerateLocalJava()
    {
        if (Directory.Exists(_launcher.Runtime))
        {
            foreach (var directory in Directory.EnumerateDirectories(_launcher.Runtime).OrderBy(path => path))
            {
                var exe = Path.Combine(directory, "bin", "java.exe");
                if (File.Exists(exe)) yield return (exe, Path.GetFileName(directory));
            }
        }

        foreach (var name in new[] { "jre", "java", "jdk" })
        {
            var exe = Path.Combine(_launcher.Root, name, "bin", "java.exe");
            if (File.Exists(exe)) yield return (exe, null);
        }
    }

    /// <summary>用户通过"浏览"指定的 java.exe。</summary>
    public void SetCustomJava(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || SelectedInstance is null) return;

        var normalized = JavaLocator.Normalize(path);
        var existing = JavaChoices.FirstOrDefault(choice =>
            choice.Path is not null && JavaLocator.Normalize(choice.Path) == normalized);

        if (existing is null)
        {
            var major = JavaLocator.ReadMajorVersion(path);
            existing = new JavaChoice
            {
                Label = $"指定 · {(major is null ? "Java" : $"Java {major}")} · {path}",
                Path = path,
            };

            JavaChoices.Add(existing);
        }

        SelectedJavaChoice = existing;
    }
    /// <summary>把选择写回实例设置。</summary>
    private async Task ApplyJavaChoiceAsync(JavaChoice? choice)
    {
        if (choice is null || SelectedInstance is not { } instance) return;

        try
        {
            var store = new JsonInstanceStore(_launcher);
            var catalog = new InstanceCatalog(await store.LoadAsync());

            var current = catalog.Find(instance.Id);
            if (current is null) return;

            // 没有变化就不写盘：避免下拉初始化时把记录清成空。
            if (string.Equals(current.Settings.JavaPath, choice.Path, StringComparison.OrdinalIgnoreCase)
                && string.Equals(current.Settings.JavaComponent, choice.Component, StringComparison.OrdinalIgnoreCase))
                return;

            // 只改 Java 两项，其余设置（内存、分辨率、附加参数）原样保留
            var settings = current.Settings with
            {
                JavaPath = choice.Path,
                JavaComponent = choice.Component,
            };

            catalog.UpdateSettings(instance.Id, settings);
            await store.SaveAsync(catalog.Instances);

            UpdateJavaHint(choice);

            LauncherLog.Write(_launcher.Root,
                $"实例 {instance.Name} 的 Java 设为：{choice.Label}");
        }
        catch (Exception ex)
        {
            JavaHint = $"保存失败：{ex.GetBaseException().Message}";
        }
    }
    /// <summary>
    /// 拖入的统一入口：同一个"存档"页签，处在世界列表时拖进来的是 *世界**。
    /// 进到某个世界的数据包页之后拖进来的是**数据包*** —— 按当前层级决定语义。
    /// </summary>
    public Task ImportDroppedAsync(IReadOnlyList<string> paths)
    {
        if (SelectedTab.ContentKind == ContentKind.DataPack && !IsManagingDataPacks)
            return ImportWorldsAsync(paths);

        return ImportFilesAsync(paths);
    }
    // ---- 拖入"世界存档" ----

    /// <summary>
/// 把拖进存档列表的文件或 zip 变成世界
    ///
    /// 判定标准只有一条：里面有 level.dat。没有就不是世界，宁可拒绝也不要往 saves 里塞垃圾。
    /// 支持两种布局：level.dat 在根，或者包内只有一个带 level.dat 的目录。
    /// </summary>
    public async Task ImportWorldsAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;

        if (SelectedInstance is not { } instance)
        {
            Status = "先选择一个实例。";
            return;
        }

        var saves = instance.SavesDirectory;
        var imported = new List<string>();
        var problems = new List<string>();

        foreach (var path in paths)
        {
            var name = Path.GetFileNameWithoutExtension(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(name)) continue;

            var target = Path.Combine(saves, name);

            try
            {
                if (Directory.Exists(path))
                {
                    if (!File.Exists(Path.Combine(path, "level.dat")))
                    {
                        problems.Add($"{Path.GetFileName(path)}：不是世界（缺 level.dat）");
                        continue;
                    }

                    if (Directory.Exists(target))
                    {
                        problems.Add($"{name}：已存在同名世界");
                        continue;
                    }

                    CopyDirectory(path, target);
                    imported.Add(name);
                }
                else if (File.Exists(path))
                {
                    var extension = Path.GetExtension(path);

                    if (!string.Equals(extension, ".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        problems.Add($"{Path.GetFileName(path)}：{extension} 暂不支持（可先解压成文件夹，或压成 zip）");
                        continue;
                    }

                    if (Directory.Exists(target))
                    {
                        problems.Add($"{name}：已存在同名世界");
                        continue;
                    }

                    var outcome = ExtractWorldArchive(path, target, saves);

                    if (outcome is null) imported.Add(name);
                    else problems.Add($"{name}：{outcome}");
                }
            }
            catch (Exception ex)
            {
                problems.Add($"{Path.GetFileName(path)}：{ex.GetBaseException().Message}");
            }
        }

        LoadWorlds();

        var parts = new List<string>();
        if (imported.Count > 0) parts.Add($"已导入 {imported.Count} 个世界（{string.Join("、", imported.Take(3))}）");
        if (problems.Count > 0) parts.Add($"跳过 {problems.Count} 个");

        Status = parts.Count == 0 ? "没有可导入的存档。" : string.Join("；", parts);

        if (problems.Count > 0)
            LauncherLog.Write(_launcher.Root, $"导入世界跳过：{string.Join("；", problems.Take(10))}");
        if (imported.Count > 0)
            LauncherLog.Write(_launcher.Root, $"已导入世界到 {saves}：{string.Join("、", imported)}");

        await Task.CompletedTask;
    }

    /// <summary>复制整个目录（世界可能很大，但存档通常在几百 MB 级）。</summary>
    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);

        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: false);

        foreach (var directory in Directory.EnumerateDirectories(source))
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }

    /// <summary>
    /// 解开世界压缩包。返回 null 表示成功，否则返回不能导入的原因。
    ///
    /// 条目路径必须落在目标目录内 —— 压缩包里写 `..\..\` 就能把文件写到别处，
    /// 这是 zip 解压最经典的漏洞，这里逐个条目校验。
    /// </summary>
    private static string? ExtractWorldArchive(string archive, string target, string savesRoot)
    {
        var root = Path.GetFullPath(target);
        var savesFull = Path.GetFullPath(savesRoot);

        if (!root.StartsWith(savesFull, StringComparison.OrdinalIgnoreCase))
            return "目标路径不合法";

        Directory.CreateDirectory(root);

        try
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(archive);

            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;   // 目录条目

                var destination = Path.GetFullPath(Path.Combine(root, entry.FullName));

                if (!destination.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return "压缩包内路径越界（含 ..）";

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using (var input = entry.Open())
                using (var output = File.Create(destination))
                    input.CopyTo(output);
            }
        }
        catch (Exception ex)
        {
            TryDeleteDirectory(root);
            return $"无法解压（{ex.GetBaseException().Message}）";
        }

        // 布局一：level.dat 就在根目录
        if (File.Exists(Path.Combine(root, "level.dat"))) return null;

        // 布局二：包内只有一个带 level.dat 的目录
        var candidates = Directory
            .EnumerateDirectories(root)
            .Where(directory => File.Exists(Path.Combine(directory, "level.dat")))
            .ToList();

        if (candidates.Count == 1)
        {
            var inner = candidates[0];

            try
            {
                foreach (var file in Directory.EnumerateFiles(inner))
                    File.Move(file, Path.Combine(root, Path.GetFileName(file)));

                foreach (var directory in Directory.EnumerateDirectories(inner))
                    Directory.Move(directory, Path.Combine(root, Path.GetFileName(directory)));

                Directory.Delete(inner);
            }
            catch (Exception ex)
            {
                TryDeleteDirectory(root);
                return $"压缩包结构异常（{ex.GetBaseException().Message}）";
            }

            return File.Exists(Path.Combine(root, "level.dat")) ? null : "不是世界（解压后没有 level.dat）";
        }

        TryDeleteDirectory(root);
        return "不是世界（没有 level.dat）";
    }


    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // 清理失败不影响结果
        }
    }
    // ---- 拖入导入 ----

    /// <summary>
    /// 把拖进来的文件导入当前页签对应的目录。
    ///
/// 只接受该类型该有的扩展名（模组 .jar，其他 .zip）；
    /// 数据包要先进到某个世界，因为它是按世界存放的。
    /// </summary>
    public async Task ImportFilesAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;

        if (SelectedTab.ContentKind is not { } kind || SelectedInstance is null)
        {
            Status = "当前页签不能导入文件（先进入模组 / 资源包 / 光影 / 存档页签）。";
            return;
        }

        var directory = ResolveContentDirectory(kind);
        if (directory is null)
        {
            Status = "数据包是按世界安装的：先进入某个世界再拖入。";
            return;
        }

        var expectedExtension = kind == ContentKind.Mod ? ".jar" : ".zip";

        var imported = 0;
        var skipped = 0;
        var wrongType = 0;
        var failed = new List<string>();

        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex)
        {
            Status = $"无法写入 {directory}：{ex.GetBaseException().Message}";
            return;
        }

        foreach (var path in paths)
        {
            var name = Path.GetFileName(path);

            if (!string.Equals(Path.GetExtension(path), expectedExtension, StringComparison.OrdinalIgnoreCase))
            {
                wrongType++;
                continue;
            }

            var destination = Path.Combine(directory, name);

            try
            {
                // 同名文件不覆盖：重复拖入不该把用户已启用的东西替换掉
                if (File.Exists(destination) || Directory.Exists(destination))
                {
                    skipped++;
                    continue;
                }

                File.Copy(path, destination);
                imported++;
            }
            catch (Exception ex)
            {
                failed.Add($"{name}：{ex.GetBaseException().Message}");
            }
        }

        await RefreshContentAsync();

        var parts = new List<string>();
        if (imported > 0) parts.Add($"已导入 {imported} 个");
        if (skipped > 0) parts.Add($"同名跳过 {skipped} 个");
        if (wrongType > 0) parts.Add($"类型不符 {wrongType} 个（需要 {expectedExtension}）");
        if (failed.Count > 0) parts.Add($"失败 {failed.Count} 个");

        Status = parts.Count == 0 ? "没有可导入的文件。" : string.Join("；", parts);

        if (failed.Count > 0)
            LauncherLog.Write(_launcher.Root, $"拖入导入失败：{string.Join("；", failed.Take(10))}");

        if (imported > 0)
            LauncherLog.Write(_launcher.Root, $"拖入导入 {kind.DisplayName()}：{imported} 个→ {directory}");
    }
    // ---- 打开目录 ----

    /// <summary>由窗口注入的剪贴板写入器。全部打开方式都失败时，把路径复制给用户兜底。</summary>
    public Func<string, Task>? CopyToClipboard { get; set; }

    private void OnOpenError(Exception ex) => Status = $"打开目录失败：{ex.GetBaseException().Message}";

    private Task OpenGameDirectory()
        => SelectedInstance is null ? Task.CompletedTask : OpenDirectoryAsync(SelectedInstance.GameDirectory);

    private Task OpenModsFolder()
        => SelectedInstance is null ? Task.CompletedTask : OpenDirectoryAsync(SelectedInstance.ModsDirectory);

    private Task OpenResourcePacksFolder()
        => SelectedInstance is null ? Task.CompletedTask : OpenDirectoryAsync(SelectedInstance.ResourcePacksDirectory);

    private Task OpenShaderPacksFolder()
        => SelectedInstance is null ? Task.CompletedTask : OpenDirectoryAsync(SelectedInstance.ShaderPacksDirectory);

    private Task OpenSavesFolder()
        => SelectedInstance is null ? Task.CompletedTask : OpenDirectoryAsync(SelectedInstance.SavesDirectory);

    /// <summary>存档目录入口：目录存在就显示（原版也有存档）。</summary>
    public bool HasSavesDirectory =>
        SelectedInstance is not null && Directory.Exists(SelectedInstance.SavesDirectory);

    /// <summary>数据包是 1.13 才有的功能。</summary>
    private bool SupportsDatapacks =>
        Version.TryParse(NormalizeGameVersion(_gameVersion), out var version) && version >= new Version(1, 13);

/// <summary>"1.20.1" 这类版本号直接能用；快照等无法解析的就当不支持。</summary>
    private static string NormalizeGameVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        var match = System.Text.RegularExpressions.Regex.Match(text, @"^\d+(\.\d+)?(\.\d+)?");
        return match.Success ? match.Value : "";
    }

    private string? CurrentContentDirectory =>
        IsContentList && SelectedTab.ContentKind is { } kind ? ResolveContentDirectory(kind) : null;

    private Task OpenContentFolder()
        => CurrentContentDirectory is { } directory ? OpenDirectoryAsync(directory) : Task.CompletedTask;

    private async Task OpenDirectoryAsync(string directory)
    {
        string target;
        try
        {
            Directory.CreateDirectory(directory);
            // 只去掉 根目录之外 的尾部反斜杠；C:\" 仍是 "C:\""— 
            // 否则会变成 "C:" 或被拼成 \" 导致命令行解析错误
            target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        }
        catch (Exception ex)
        {
            Status = $"创建目录失败：{ex.GetBaseException().Message}（{directory}）";
            return;
        }

        // Low 完整性下这几种方式全都会被系统拒绝，直接给出可执行的建议。
        // 而不是把三条失败信息堆在状态栏里让用户猜。
        if (ProcessContext.IsLowIntegrity)
        {
            var reason = "当前进程处于受限模式（Low 完整性），系统不允许它调起资源管理器。"
                       + "请改用仓库根目录的 launch.cmd 启动（通过 dotnet 宿主运行，可获得 Medium 权限）；"
                       + "路径已复制到剪贴板，也可直接粘贴到资源管理器地址栏。";

            LauncherLog.Write(_launcher.Root,
                $"打开目录被跳过（{ProcessContext.Describe()}）：{target}");

            if (CopyToClipboard is not null)
            {
                try { await CopyToClipboard(target); } catch { /* 剪贴板不可用就算了 */ }
            }

            Status = $"{reason}  路径 {target}";
            return;
        }

        // 依次尝试 shell32（交给已有外壳）、shell；两者都不会弹窗。详见 FolderLauncher
        var attempts = await Interop.FolderLauncher.OpenAsync(target);

        var report = string.Join(" | ", attempts.Select(a => $"{a.Strategy}={(a.Success ? "OK" : a.Error)}"));
        LauncherLog.Write(_launcher.Root,
            $"打开目录 {target} → {report}   [权限 {ProcessContext.Describe()}]");

        if (attempts[^1].Success)
        {
            Status = $"已打开 {target}";
            return;
        }

        var detail = string.Join("；", attempts.Select(attempt => $"{attempt.Strategy}=({attempt.Error})"));

        // 全部失败时至少把路径交给用户：粘到资源管理器地址栏就能打开
        if (CopyToClipboard is not null)
        {
            try
            {
                await CopyToClipboard(target);
                Status = $"无法调起资源管理器（{detail}）。路径已复制到剪贴板，粘贴到地址栏即可打开：{target}";
                return;
            }
            catch
            {
                // 剪贴板也不可用就走下面的纯报告
            }
        }

        Status = $"打开目录失败：{detail}；路径 {target}";
    }

    private void RaiseFolderVisibilityChanged()
    {
        OnPropertyChanged(nameof(HasModsDirectory));
        OnPropertyChanged(nameof(HasResourcePacksDirectory));
        OnPropertyChanged(nameof(HasShaderPacksDirectory));
        OnPropertyChanged(nameof(HasSavesDirectory));
    }

    private void RaiseCommandStates()
    {
        (LaunchGameCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (DetailedDiagnosisCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (CheckUpdatesCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        UpgradeAllCommand.RaiseCanExecuteChanged();

        // 搜索的可用性取决于"有没有选中实例" —— 选中前按钮会一直是灰的。
        // 所以实例变化时也必须通知它（否则空查询时「热门」永远点不动）。
        (SearchCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (DownloadCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (RefreshLogCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (OpenGameFolderCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (OpenModsFolderCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (OpenResourcePacksFolderCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (OpenShaderPacksFolderCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (OpenContentFolderCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (MigrateIsolationCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (DeleteInstanceCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (CopyInstanceCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (PreviousSearchPageCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (NextSearchPageCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (BeginRenameCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (OpenSavesFolderCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (DisableAllCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (EnableAllCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
    }
}

/// <summary>下载页可选的模组加载器。四选一：一个实例只能挂一个加载器 的 profile。</summary>
public enum LoaderKind
{
    Vanilla = 0,
    Fabric = 1,
    Forge = 2,
    NeoForge = 3,
    Quilt = 4,
}

/// <summary>某个游戏版本的加载器可用清单（三家并行查回来的结果）。</summary>
internal sealed record LoaderAvailability(
    IReadOnlyList<FabricLoaderVersion> Fabric,
    IReadOnlyList<ForgeLoaderVersion> Forge,
    IReadOnlyList<ForgeLoaderVersion> NeoForge,
    IReadOnlyList<QuiltLoaderVersion> Quilt);
