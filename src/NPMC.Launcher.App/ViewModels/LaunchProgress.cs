using NPMC.Launcher.App.Diagnostics;

namespace NPMC.Launcher.App.ViewModels;

/// <summary>每次启动独立持有自己的窗口探测和结束操作。只在 UI 线程更新。</summary>
public sealed class LaunchProgress : ObservableObject
{
    private static readonly TimeSpan Reminder = TimeSpan.FromMinutes(1);
    private readonly TimeProvider _clock;
    private readonly long _started;
    private readonly Func<bool> _hasWindow;
    private readonly Func<bool> _isCurrent;
    private readonly Action _stop;
    private readonly int _pid;
    private TimeSpan _nextPrompt = Reminder;
    private TimeSpan? _confirmUntil;
    private TimeSpan? _stopFailedUntil;
    private bool _ended;
    private string _headline = "";
    private string _summary = "";
    private string _hint = "";
    private bool _prompt;
    private string _stopText = "结束进程";

    internal LaunchProgress(int pid, LaunchOutput output, Func<bool> hasWindow, Func<bool> isCurrent,
        Action stop, Action viewLog, TimeProvider? clock = null)
    {
        _pid = pid;
        Output = output;
        _hasWindow = hasWindow;
        _isCurrent = isCurrent;
        _stop = stop;
        _clock = clock ?? TimeProvider.System;
        _started = _clock.GetTimestamp();
        ContinueCommand = new RelayCommand(() =>
        {
            if (!ShowPrompt || !_isCurrent()) return;
            _nextPrompt = Elapsed + Reminder;
            CancelConfirmation();
            Tick();
        });
        ViewLogCommand = new RelayCommand(() =>
        {
            if (!ShowPrompt || !_isCurrent()) return;
            CancelConfirmation();
            viewLog();
        });
        StopCommand = new RelayCommand(RequestStop);
        Tick();
    }

    public RelayCommand ContinueCommand { get; }
    public RelayCommand ViewLogCommand { get; }
    public RelayCommand StopCommand { get; }
    public string Headline { get => _headline; private set => SetProperty(ref _headline, value); }
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }
    public string Hint { get => _hint; private set => SetProperty(ref _hint, value); }
    public string StopText { get => _stopText; private set => SetProperty(ref _stopText, value); }
    public bool ShowPrompt { get => _prompt; private set => SetProperty(ref _prompt, value); }
    internal LaunchOutput Output { get; }
    internal bool WindowSeen { get; private set; }
    internal bool StopRequested { get; private set; }
    private TimeSpan Elapsed => _clock.GetElapsedTime(_started);

    internal void Tick()
    {
        if (_ended || WindowSeen || StopRequested) return;
        var elapsed = Elapsed;
        var time = $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
        bool observed;
        try { observed = _hasWindow(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // 无法读取窗口状态也不能据此认定进程已退出。
            observed = false;
        }
        if (observed)
        {
            WindowSeen = true;
            Headline = $"游戏窗口已出现 · 用时 {time} · PID {_pid}";
            HideWaiting();
            return;
        }

        if (elapsed >= _confirmUntil) CancelConfirmation();
        var (mods, download, last) = Output.Snapshot();
        var stage = mods ? "正在加载模组" : "Java 进程已启动";
        Headline = $"{stage} · 已等待 {time} · PID {_pid}";
        Summary = last.Length == 0 ? "等待游戏窗口，尚无控制台输出。" : last;
        ShowPrompt = elapsed >= _nextPrompt;
        Hint = _confirmUntil.HasValue ? "强制结束可能丢失未保存的数据。请在 10 秒内再次点击确认。"
            : elapsed < _stopFailedUntil ? "未能结束进程，请查看进程状态或稍后重试。"
            : download ? "模组可能正在等待网络，请检查连接或继续等待。"
            : ShowPrompt ? "暂未检测到游戏窗口。大型整合包首次加载可能需要更长时间。" : "";
    }

    internal void CancelConfirmation()
    {
        _confirmUntil = null;
        _stopFailedUntil = null;
        StopText = "结束进程";
        Hint = "";
    }

    private void RequestStop()
    {
        if (!ShowPrompt || !_isCurrent()) return;
        Tick();
        if (!ShowPrompt) return;
        if (!_confirmUntil.HasValue)
        {
            _confirmUntil = Elapsed + TimeSpan.FromSeconds(10);
            StopText = "确认结束";
            Tick();
            return;
        }

        try
        {
            _stop();
            StopRequested = true;
            Headline = $"已请求结束 Java 进程 · PID {_pid}";
            HideWaiting();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            CancelConfirmation();
            _stopFailedUntil = Elapsed + TimeSpan.FromSeconds(10);
            Tick();
        }
    }

    private void HideWaiting()
    {
        ShowPrompt = false;
        CancelConfirmation();
        Summary = "";
        Output.Finish();
    }

    internal void End()
    {
        _ended = true;
        HideWaiting();
    }
}
