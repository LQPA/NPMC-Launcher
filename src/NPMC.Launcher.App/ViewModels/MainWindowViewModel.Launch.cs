using System.Diagnostics;
using System.Windows.Input;
using Avalonia.Threading;
using NPMC.Launcher.App.Diagnostics;
using NPMC.Launcher.App.Mods;
using NPMC.Launcher.Core.Accounts;
using NPMC.Launcher.Core.Instances;
using NPMC.Launcher.Core.Models;
using NPMC.Launcher.Core.Settings;
using NPMC.Launcher.Infrastructure.Accounts;
using NPMC.Launcher.Infrastructure.Auth;
using NPMC.Launcher.Infrastructure.Launch;
using NPMC.Launcher.Infrastructure.Runtime;
using NPMC.Launcher.Infrastructure.Storage;

namespace NPMC.Launcher.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // ---- 启动游戏 ----

    /// <summary>本启动器进程里正在运行的实例（不同实例可以同时启动）。</summary>
    private readonly RunningInstances _running = new();
    private readonly Dictionary<string, LaunchProgress> _launches = new(StringComparer.Ordinal);
    public LaunchProgress? CurrentLaunch => SelectedInstance is { } item ? _launches.GetValueOrDefault(item.Id) : null;

    /// <summary>任意实例正在运行（全局行为，例如状态栏/日志轮询用）。</summary>
    public bool IsGameRunning => _running.Count > 0;

    /// <summary>选中的实例是否在运行：启动、改名、删除和复制只看这一项。</summary>
    public bool IsSelectedInstanceRunning => SelectedInstance is { } item && _running.Contains(item.Model.Id);

    public string LaunchButtonText => IsSelectedInstanceRunning ? "运行中…" : "启动游戏";

    /// <summary>把运行状态同步到列表项、按钮文案与命令可用性。</summary>
    private void SyncRunningState()
    {
        foreach (var item in Instances) item.SetRunning(_running.Contains(item.Model.Id));

        OnPropertyChanged(nameof(IsGameRunning));
        OnPropertyChanged(nameof(IsSelectedInstanceRunning));
        OnPropertyChanged(nameof(LaunchButtonText));
        RaiseCommandStates();
    }

    public ICommand LaunchGameCommand { get; }

    /// <summary>
    /// 启动前确保该版本所需的 Java 存在。
    ///
    /// 先告诉用户 需要哪个 Java、本机没有 ，再带着进度下载 —— 而不是让人对着
    /// "缺少 Java 运行时"一句话不知道下一步该做什么。
    /// </summary>
    /// <returns>出错时的说明；成功（或本来就有）返回 null。</returns>
    private async Task<string?> EnsureJavaForVersionAsync(VersionJson version)
    {
        var component = version.JavaVersion?.Component is { Length: > 0 } value
            ? value
            : "java-runtime-gamma";

        var major = version.JavaVersion?.MajorVersion ?? 21;
        var exe = _launcher.JavaExe(component);

        if (File.Exists(exe)) return null;

        Status = $"该版本需要 Java {major}（{component}），本机未找到 — 即将下载";

        try
        {
            var settings = await LoadLauncherSettingsAsync();
            var result = await DownloadJavaAsync(component, settings.DownloadConcurrency,
                p => Status = $"正在下载 Java {major}  {p.Describe()}");

            LauncherLog.Write(_launcher.Root,
                $"启动前补齐 Java：{component}，{result.TotalFiles} 个文件，失败 {result.Failures.Count} 个");

            if (!File.Exists(exe))
                return $"Java 运行时 {component} 下载完成，但没找到 {exe}";

            Status = $"Java {major} 已就绪，继续启动…";
            return null;
        }
        catch (Exception ex)
        {
            return $"缺少 Java {major}（{component}），自动下载失败：{ex.GetBaseException().Message}";
        }
    }

    public Func<Task<OfflineNoticeChoice>>? ConfirmOffline { get; init; }

    private Task LaunchGameAsync() => LaunchGameCoreAsync(detailedDiagnostics: false);

    private Task DiagnoseLaunchAsync() => LaunchGameCoreAsync(detailedDiagnostics: true);

    private async Task LaunchGameCoreAsync(bool detailedDiagnostics)
    {
        var instance = SelectedInstance;
        if (instance is null) return;

        var versionId = instance.VersionId;
        Status = $"正在准备启动 {instance.Name}…";
        ClearLaunchDiagnosis();

        PreparedLaunch prepared;
        try
        {
            var launcherSettings = await LoadLauncherSettingsAsync();

            // 启动不依赖网络：版本 JSON 在 install 阶段就已落盘
            var version = await GameLauncher.TryLoadInstalledVersionAsync(_launcher, versionId);
            if (version is null)
            {
                Status = $"版本 {versionId} 尚未安装（缺少 version json）。先运行 npmc install {versionId}";
                ShowLaunchDiagnosis(LaunchDiagnostics.ForPreparation(
                    "游戏版本未安装",
                    $"当前实例需要版本 {versionId}，但本地缺少版本 JSON。",
                    "先在下载页安装该版本，或把实例切换到已安装的版本。"));
                return;
            }


            // 缺 Java 就在这里补：启动是唯一必须保证"能进游戏"的入口，
            // 不该要求用户先在下载页勾选。先明确告知需求，再开始下载。
            var javaProblem = await EnsureJavaForVersionAsync(version);
            if (javaProblem is not null)
            {
                Status = javaProblem;
                ShowLaunchDiagnosis(LaunchDiagnostics.ForPreparation(
                    "Java 运行时问题",
                    javaProblem,
                    "在设置页预下载对应 Java，或检查实例指定的 Java 路径。"));
                return;
            }

            var account = await ResolveLaunchAccountAsync(instance.Model);
            var notice = new OfflineNotice(_launcher.Root);
            if (notice.ShouldShow(account, _accountCatalog) && ConfirmOffline is not null)
            {
                if (!notice.ApplyChoice(await ConfirmOffline()))
                {
                    Status = "已取消离线启动";
                    return;
                }
            }
            LaunchAccountName = account?.Username ?? "Player";

            string? accessToken = null;
            if (account is { Kind: AccountKind.Microsoft })
            {
                Status = $"正在刷新微软令牌（{account.Username}）…";
                var token = await new MicrosoftAccountService(_launcher).GetMinecraftAsync(account);
                accessToken = token.MinecraftAccessToken;
            }

            prepared = GameLauncher.Prepare(
                _launcher, instance.Model, version, launcherSettings, account, accessToken);

            if (detailedDiagnostics)
            {
                var diagnosticArgs = new[]
                {
                    "-Dmixin.debug=true",
                    "-Dmixin.debug.verbose=true",
                    "-Dmixin.debug.export=true",
                    "-Dmixin.checks.interfaces=true",
                    "-Dforge.logging.mixin.debug=true",
                };
                prepared = prepared with
                {
                    Plan = prepared.Plan with
                    {
                        JvmArguments = prepared.Plan.JvmArguments.Concat(diagnosticArgs).ToList(),
                    },
                };
                LauncherLog.Write(_launcher.Root, "详细诊断启动：已启用 Mixin verbose/export");
            }
        }
        catch (Exception ex)
        {
            Status = $"准备启动失败：{ex.GetBaseException().Message}";
            ShowLaunchDiagnosis(LaunchDiagnostics.ForPreparation(
                "启动准备失败",
                ex.GetBaseException().Message,
                "查看启动器日志；如果是文件/权限错误，检查实例目录是否可写。"));
            return;
        }

        if (!prepared.CanLaunch)
        {
            Status = string.Join("；", prepared.Problems);
            ShowLaunchDiagnosis(LaunchDiagnostics.ForPreparation(
                "启动条件不满足",
                string.Join("；", prepared.Problems),
                "按上面的原因处理后再启动。"));
            return;
        }

        // 环境修正（例如提升 Java 的完整性标签、夹紧了整合包的 -Xmx）记进启动器日志，
        // 同时在界面上提示一次：用户得知道启动用的内存和整合包要求的不一样。
        foreach (var notice in prepared.Notices)
        {
            LauncherLog.Write(_launcher.Root, notice);
        }

        var heapNotice = prepared.Notices.FirstOrDefault(notice =>
            notice.Contains("夹紧", StringComparison.Ordinal)
            || notice.Contains("整合包要求", StringComparison.Ordinal));

        if (heapNotice is not null)
        {
            Status = heapNotice;
            ShowLaunchDiagnosis(LaunchDiagnostics.ForPreparation(
                "内存已按本机情况调整",
                heapNotice,
                "整合包作者写的 -Xmx 超出本机极限值，本次启动的堆内存已夹紧到极限值；其它 JVM 参数照常生效。"
                + "如果仍卡顿，可在实例概览里关闭「自动」并手动调小内存。"));
        }

        // 同一个实例只能有一个游戏进程；不同实例互不影响（真正启动前的最后一道检查）
        var instanceId = instance.Model.Id;
        if (!_running.TryAdd(instanceId))
        {
            Status = "这个实例已经在运行了，不能同时启动两次。";
            return;
        }

        SyncRunningState();

        Process process;
        var output = new LaunchOutput();
        LaunchLogSession logSession;
        try
        {
            logSession = LaunchLogSession.Create(
                _launcher.Root,
                instance.Name,
                instance.VersionId,
                instance.GameDirectory,
                prepared.Plan.JavaPath,
                DateTimeOffset.UtcNow,
                detailedDiagnostics, prepared.Plan.Redactor);
            process = GameLauncher.Start(prepared, instance.Model.Settings.CustomTitle, output.Receive);
        }
        catch (Exception ex)
        {
            _running.Remove(instanceId);
            SyncRunningState();
            Status = $"启动失败：{ex.GetBaseException().Message}";
            ShowLaunchDiagnosis(LaunchDiagnostics.ForPreparation(
                "启动失败",
                ex.GetBaseException().Message,
                "检查 Java 路径、实例目录权限和版本文件是否完整。"));
            LauncherLog.Write(_launcher.Root, $"启动失败 {instance.Id} → {ex.GetBaseException().Message}");
            return;
        }

        Status = $"Java 进程已启动（{instance.Name}，PID {process.Id}）";
        bool HasWindow()
        {
            process.Refresh();
            return !process.HasExited && process.MainWindowHandle != IntPtr.Zero;
        }

        LaunchProgress? progress = null;
        progress = new LaunchProgress(process.Id, output, HasWindow,
            () => ReferenceEquals(CurrentLaunch, progress),
            () =>
            {
                // 始终使用本次启动持有的进程对象，不按名称或 PID 重新查找。
                if (HasWindow() || process.HasExited) throw new InvalidOperationException();
                process.Kill(entireProcessTree: false);
            },
            () =>
            {
                if (IsLogTab) _ = RefreshLogAsync();
                else SelectedTab = ContentTabs.First(tab => tab.Kind == DetailTabKind.Log);
            });
        _launches[instanceId] = progress;
        OnPropertyChanged(nameof(CurrentLaunch));
        if (IsLogTab && CurrentLaunch == progress) _ = RefreshLogAsync();

        // 这里必须**立刻返回**：如果在这里 await 到游戏退出，AsyncRelayCommand 会一直
        // 处于"执行中"的禁用状态，界面上就再也点不动启动按钮，也就没法启动第二个实例。
        _ = AwaitGameExitAsync(process, instanceId, instance, logSession, progress);
    }

    /// <summary>后台等待某个实例结束：更新状态栏并清掉它的 运行中 标记。</summary>
    private async Task AwaitGameExitAsync(
        Process process,
        string instanceId,
        InstanceListItem instance,
        LaunchLogSession logSession,
        LaunchProgress progress)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            progress.Tick();
            if (progress.WindowSeen || progress.StopRequested)
            {
                timer.Stop();
                if (CurrentLaunch == progress)
                {
                    Status = $"{instance.Name} · {progress.Headline}";
                    if (IsLogTab) _ = RefreshLogAsync();
                }
            }
        };
        try
        {
            if (!progress.WindowSeen) timer.Start();
            await process.WaitForExitAsync();
            EndProgress();

            if (progress.StopRequested || process.ExitCode == 0)
            {
                if (SelectedInstance?.Id == instanceId) ClearLaunchDiagnosis();
                var reason = progress.StopRequested ? "用户手动结束" : "正常退出";
                Status = $"{instance.Name} · {reason}（退出码 {process.ExitCode}）";
                logSession.Capture(instance.GameDirectory, process.ExitCode, reason, stoppedByUser: progress.StopRequested);
                RememberLaunchLog(logSession);
            }
            else
            {
                Status = $"{instance.Name} 已退出（退出码 {process.ExitCode}），正在检查日志…";
                logSession.Capture(instance.GameDirectory, process.ExitCode, null);

                // 诊断要能区分“缺前置”和“模组自己加载失败”，就必须知道 mods 里到底有什么。
                // 建索引要读几百个 jar 的元数据，放在线程池里做，别卡住 UI；结果有磁盘缓存。
                var modIndex = await Task.Run(() => ModMetadataIndex.Build(
                    instance.ModsDirectory,
                    Path.Combine(_launcher.Root, "cache", "mod-index.json"),
                    Path.Combine(_launcher.Root, "cache", "class-index.json")));

                var report = LaunchDiagnostics.AnalyzeSession(
                    instance.Name,
                    process.ExitCode,
                    logSession,
                    modIndex);
                if (!report.Unexplained)
                    report = report with { CrashReportPath = logSession.WriteCrashLog(report) };
                Status = $"{instance.Name} · {report.Title}（退出码 {process.ExitCode}）";
                var diagnosisText =
                    $"{report.Title}\n{report.Summary}\n" +
                    (report.HasSymptoms ? $"\n次生症状：\n{report.SymptomsText}\n" : string.Empty) +
                    (report.InvolvedMods.Count > 0 ? $"\n{report.InvolvedModsText}\n" : string.Empty) +
                    $"\n证据：\n{report.Evidence}\n\n建议：\n{report.Suggestion}";
                logSession.SetDiagnosis(diagnosisText, confirmedFailure: !report.Unexplained);
                if (SelectedInstance?.Id == instanceId) ShowLaunchDiagnosis(report);
                RememberLaunchLog(logSession);
                LauncherLog.Write(_launcher.Root,
                    $"进程退出（实例 {instance.Name}，退出码 {process.ExitCode}）：{report.Title}");
            }

            if (IsLogTab) await RefreshLogAsync();
        }
        catch (Exception ex)
        {
            Status = $"等待游戏退出失败：{ex.GetBaseException().Message}";
            try
            {
                logSession.Capture(instance.GameDirectory, -1, Status);
                RememberLaunchLog(logSession);
            }
            catch
            {
            }
        }
        finally
        {
            EndProgress();
            _running.Remove(instanceId);
            process.Dispose();
            SyncRunningState();
        }

        void EndProgress()
        {
            if (!_launches.Remove(instanceId)) return;
            timer.Stop();
            progress.End();
            OnPropertyChanged(nameof(CurrentLaunch));
        }
    }

    private async Task<LauncherSettings> LoadLauncherSettingsAsync()
    {
        try
        {
            return await new JsonSettingsStore(_launcher).LoadAsync();
        }
        catch
        {
            return new LauncherSettings();
        }
    }
}
