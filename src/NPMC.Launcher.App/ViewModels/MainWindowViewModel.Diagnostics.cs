using System.Diagnostics;
using System.Text;
using System.Windows.Input;
using Avalonia.Threading;
using NPMC.Launcher.App.Diagnostics;

namespace NPMC.Launcher.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly DispatcherTimer _logTimer;
    private LaunchDiagnosisReport? _launchDiagnosis;
    private LaunchLogSession? _lastLaunchLog;

    public ICommand DismissLaunchDiagnosisCommand { get; }
    public ICommand OpenLaunchDiagnosisLogCommand { get; }
    public ICommand OpenLaunchDiagnosisModsCommand { get; }
    public ICommand OpenLaunchLogCommand { get; }
    public ICommand ExportLaunchLogCommand { get; }
    public ICommand DetailedDiagnosisCommand { get; }

    public bool HasLaunchDiagnosis => _launchDiagnosis is not null;

    public bool HasLaunchLog => _lastLaunchLog is not null;

    public string LaunchLogPath => _lastLaunchLog?.DirectoryPath ?? string.Empty;

    public bool HasLaunchDiagnosisEvidence => _launchDiagnosis?.HasEvidence == true;

    public bool HasLaunchDiagnosisSymptoms => _launchDiagnosis?.HasSymptoms == true;

    /// <summary>次生症状（Mixin 警告之类），界面折叠显示，避免被当成病因。</summary>
    public string LaunchDiagnosisSymptoms => _launchDiagnosis?.SymptomsText ?? string.Empty;

    /// <summary>本次涉及的模组：显示名 + jar 文件名，可直接对照 mods 目录禁用。</summary>
    public string LaunchDiagnosisInvolvedMods => _launchDiagnosis?.InvolvedModsText ?? string.Empty;

    public bool HasLaunchDiagnosisInvolvedMods => _launchDiagnosis?.InvolvedMods.Count > 0;

    public bool HasLaunchDiagnosisLog =>
        !string.IsNullOrWhiteSpace(_launchDiagnosis?.CrashReportPath) ||
        !string.IsNullOrWhiteSpace(_launchDiagnosis?.LogPath);

    public bool HasLaunchDiagnosisMods =>
        _launchDiagnosis is { } diagnosis &&
        (diagnosis.Title.Contains("模组", StringComparison.Ordinal) ||
         diagnosis.Title.Contains("Mixin", StringComparison.OrdinalIgnoreCase)) &&
        SelectedInstance is { } item &&
        Directory.Exists(item.ModsDirectory);

    public string LaunchDiagnosisTitle => _launchDiagnosis?.Title ?? string.Empty;

    public string LaunchDiagnosisSummary => _launchDiagnosis?.Summary ?? string.Empty;

    public string LaunchDiagnosisSuggestion => _launchDiagnosis?.Suggestion ?? string.Empty;

    public string LaunchDiagnosisEvidence => _launchDiagnosis?.Evidence ?? string.Empty;

    public string LaunchDiagnosisAccent =>
        _launchDiagnosis?.Severity == LaunchDiagnosisSeverity.Error ? "#E06C75" : "#E0A94A";

    private void ShowLaunchDiagnosis(LaunchDiagnosisReport report)
    {
        _launchDiagnosis = report;
        RaiseLaunchDiagnosisChanged();
    }

    private void ClearLaunchDiagnosis()
    {
        if (_launchDiagnosis is null) return;
        _launchDiagnosis = null;
        RaiseLaunchDiagnosisChanged();
    }

    private void RaiseLaunchDiagnosisChanged()
    {
        OnPropertyChanged(nameof(HasLaunchDiagnosis));
        OnPropertyChanged(nameof(HasLaunchDiagnosisEvidence));
        OnPropertyChanged(nameof(HasLaunchDiagnosisLog));
        OnPropertyChanged(nameof(HasLaunchDiagnosisMods));
        OnPropertyChanged(nameof(LaunchDiagnosisTitle));
        OnPropertyChanged(nameof(LaunchDiagnosisSummary));
        OnPropertyChanged(nameof(LaunchDiagnosisSuggestion));
        OnPropertyChanged(nameof(LaunchDiagnosisEvidence));
        OnPropertyChanged(nameof(LaunchDiagnosisAccent));
        OnPropertyChanged(nameof(HasLaunchDiagnosisSymptoms));
        OnPropertyChanged(nameof(LaunchDiagnosisSymptoms));
        OnPropertyChanged(nameof(LaunchDiagnosisInvolvedMods));
        OnPropertyChanged(nameof(HasLaunchDiagnosisInvolvedMods));
    }

    private void OpenLaunchDiagnosisLog()
    {
        var path = _launchDiagnosis?.CrashReportPath
                   ?? _launchDiagnosis?.LogPath
                   ?? SelectedInstance?.GameDirectory;
        OpenDiagnosisPath(path);
    }

    private void OpenLaunchDiagnosisMods()
    {
        OpenDiagnosisPath(SelectedInstance?.ModsDirectory);
    }

    private void RememberLaunchLog(LaunchLogSession session)
    {
        _lastLaunchLog = session;
        OnPropertyChanged(nameof(HasLaunchLog));
        OnPropertyChanged(nameof(LaunchLogPath));
    }

    private void OpenLaunchLog()
    {
        OpenDiagnosisPath(_lastLaunchLog?.DirectoryPath);
    }

    private void ExportLaunchLog()
    {
        if (_lastLaunchLog is null)
        {
            return;
        }

        try
        {
            var zip = _lastLaunchLog.ExportZip();
            Status = $"本次日志已导出：{zip}";
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{zip}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Status = $"导出本次日志失败：{ex.GetBaseException().Message}";
        }
    }

    private void OpenDiagnosisPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            Status = $"打开路径失败：{ex.GetBaseException().Message}";
        }
    }

    // ---- 日志 ----

    private string _logText = "";
    private string _logPathText = "尚未读取日志";

    public string LogText
    {
        get => _logText;
        private set => SetProperty(ref _logText, value);
    }

    public string LogPathText
    {
        get => _logPathText;
        private set => SetProperty(ref _logPathText, value);
    }

    public ICommand RefreshLogCommand { get; }

    /// <summary>
    /// 读取 logs/latest.log 的尾部。
    ///
    /// 为什么不读进程 stdout：客户端配置的 log4j（client-1.12.xml）会把日志按 XML 写到 stdout。
    /// 人读不了；而 latest.log 是纯文本，且游戏运行中会持续追加。
    /// 打开时必须带 FileShare.ReadWrite —— 游戏正在写这个文件。
    /// </summary>
    public async Task RefreshLogAsync()
    {
        var instance = SelectedInstance;
        if (instance is null)
        {
            LogPathText = "尚未选中实例";
            LogText = "";
            return;
        }

        if (CurrentLaunch is { WindowSeen: false, StopRequested: false } progress)
        {
            LogPathText = "本次启动 · 控制台摘要（最近 80 行，已脱敏）";
            LogText = progress.Output.ReadLog();
            return;
        }

        var path = Path.Combine(instance.GameDirectory, "logs", "latest.log");
        LogPathText = path;

        try
        {
            if (!File.Exists(path))
            {
                LogText = $"还没有日志文件。启动一次游戏后这里会出现内容。{Environment.NewLine}{Environment.NewLine}预期位置：{path}";
                return;
            }

            var text = await Task.Run(() => ReadTail(path, 128 * 1024));
            if (SelectedInstance != instance || CurrentLaunch is { WindowSeen: false }) return;
            if (text != LogText) LogText = text;
        }
        catch (Exception ex)
        {
            LogText = $"读取日志失败：{ex.GetBaseException().Message}";
            LauncherLog.Write(_launcher.Root, $"读取日志失败 {path} → {ex.GetBaseException().Message}");
        }
    }

    private static string ReadTail(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

        var start = Math.Max(0, stream.Length - maxBytes);
        stream.Seek(start, SeekOrigin.Begin);

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = reader.ReadToEnd();

        // 从中间开始读时首行可能是半截，丢掉
        if (start > 0)
        {
            var index = text.IndexOf('\n');
            if (index >= 0) text = text[(index + 1)..];
        }

        return text;
    }

    private void UpdateLogTimer()
    {
        if (IsLogTab && SelectedInstance is not null) _logTimer.Start();
        else _logTimer.Stop();
    }
}
