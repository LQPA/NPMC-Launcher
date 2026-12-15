using System.Text.Json;
using NPMC.Launcher.App.Diagnostics;
using NPMC.Launcher.App.ViewModels;
using NPMC.Launcher.Core.Launch;
using NPMC.Launcher.Infrastructure.Launch;
using Xunit;

namespace NPMC.Launcher.App.Tests;

public sealed class LaunchProgressTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("npmc-progress-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Clock : TimeProvider
    {
        private long _time;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _time;
        public void Advance(int seconds) => _time += TimeSpan.FromSeconds(seconds).Ticks;
    }

    private readonly Clock _clock = new();
    private readonly LaunchOutput _output = new();
    private bool _window;
    private bool _selected = true;
    private int _stops;
    private int _logs;
    private LaunchProgress Start() => new(123, _output, () => _window, () => _selected,
        () => _stops++, () => _logs++, _clock);

    [Fact]
    public void KeepsLastConfirmedStageUntilWindowAndFreezesElapsedTime()
    {
        var progress = Start();
        Assert.Contains("Java 进程已启动", progress.Headline);
        _output.Receive("<log4j:Message><![CDATA[Loading 143 mods:]]></log4j:Message>");
        _output.Receive("</log4j:Event>");
        _clock.Advance(12);
        progress.Tick();
        Assert.Contains("正在加载模组", progress.Headline);
        Assert.Equal("Loading 143 mods:", progress.Summary);
        _output.Receive("Some unrelated message");
        progress.Tick();
        Assert.Contains("正在加载模组", progress.Headline);
        _window = true;
        progress.Tick();
        Assert.Contains("游戏窗口已出现", progress.Headline);
        _window = false;
        _clock.Advance(100);
        progress.Tick();
        Assert.Contains("00:12", progress.Headline);
        Assert.False(progress.ShowPrompt);
    }

    [Fact]
    public void WaitingForLanguagePackShowsNetworkHintAndWindowCancelsPendingStop()
    {
        var progress = Start();
        _output.Receive("[INFO]: Downloading: https://example.invalid/Minecraft-Mod-Language-Modpack.zip?key=secret");
        _clock.Advance(62);
        progress.Tick();
        Assert.True(progress.ShowPrompt);
        Assert.Contains("等待网络", progress.Hint);
        Assert.DoesNotContain("secret", progress.Summary);
        progress.ViewLogCommand.Execute(null);
        Assert.Equal(1, _logs);
        progress.StopCommand.Execute(null);
        Assert.Equal("确认结束", progress.StopText);
        _window = true;
        progress.StopCommand.Execute(null);
        Assert.Equal(0, _stops);
        Assert.False(progress.ShowPrompt);
        Assert.Empty(progress.Hint);
        Assert.Empty(progress.Summary);
    }

    [Fact]
    public void SynchronizationClearsDownloadHint()
    {
        var progress = Start();
        _output.Receive("正在下载汉化资源包");
        progress.Tick();
        Assert.Contains("汉化", progress.Summary);
        _output.Receive("Synchronized: Minecraft-Mod-Language-Modpack.zip");
        progress.Tick();
        Assert.Empty(progress.Hint);
        Assert.Contains("已同步", progress.Summary);
    }

    [Fact]
    public void SilenceDoesNotKillAndContinueDefersTheReminder()
    {
        var progress = Start();
        _clock.Advance(59);
        progress.Tick();
        Assert.False(progress.ShowPrompt);
        _clock.Advance(1);
        progress.Tick();
        Assert.True(progress.ShowPrompt);
        Assert.Contains("尚无", progress.Summary);
        progress.StopCommand.Execute(null);
        progress.ContinueCommand.Execute(null);
        Assert.False(progress.ShowPrompt);
        Assert.Equal("结束进程", progress.StopText);
        _clock.Advance(59);
        progress.Tick();
        Assert.False(progress.ShowPrompt);
        _clock.Advance(3600);
        progress.Tick();
        Assert.True(progress.ShowPrompt);
        Assert.Contains("61:59", progress.Headline);
        Assert.Equal(0, _stops);
    }

    [Fact]
    public void OnlyCurrentlySelectedSessionCanConfirmOnce()
    {
        var a = Start();
        var otherStops = 0;
        var b = new LaunchProgress(456, new LaunchOutput(), () => false, () => !_selected,
            () => otherStops++, () => { }, _clock);
        _clock.Advance(60);
        a.Tick();
        b.Tick();
        a.StopCommand.Execute(null);
        _clock.Advance(11);
        a.StopCommand.Execute(null);
        Assert.Equal(0, _stops);
        _selected = false;
        a.StopCommand.Execute(null);
        Assert.Equal(0, _stops);
        a.End();
        b.StopCommand.Execute(null);
        b.StopCommand.Execute(null);
        b.StopCommand.Execute(null);
        Assert.Equal(1, otherStops);
        Assert.True(b.StopRequested);
        Assert.False(b.ShowPrompt);
        _selected = true;
        a.StopCommand.Execute(null);
        Assert.Equal(0, _stops);
    }

    [Fact]
    public void FailedStopDoesNotClaimManualExitOrAutomaticallyRetry()
    {
        var progress = new LaunchProgress(123, _output, () => false, () => true, () =>
        {
            _stops++;
            throw new InvalidOperationException();
        }, () => {}, _clock);
        _clock.Advance(60);
        progress.Tick();
        progress.StopCommand.Execute(null);
        progress.StopCommand.Execute(null);
        _clock.Advance(1);
        progress.Tick();
        Assert.Contains("未能结束", progress.Hint);
        Assert.False(progress.StopRequested);
        Assert.Equal(1, _stops);
        progress.End();
        Assert.False(progress.ShowPrompt);
    }

    [Fact]
    public void InformationalGraphicsLogAndDownloadAreNotCrashEvidence()
    {
        var report = LaunchDiagnostics.Analyze("test", 1, "",
            "[INFO] OpenGL version 4.6\n[INFO] Downloading: Minecraft-Mod-Language-Modpack.zip", "");
        Assert.True(report.Unexplained);
    }

    [Fact]
    public void RecentOutputIsBoundedAndIgnoresLateLines()
    {
        for (var i = 0; i < 200; i++) _output.Receive($"line {i}");
        Assert.Equal(80, _output.ReadLog().Split(Environment.NewLine).Length);
        Assert.StartsWith("line 120", _output.ReadLog());
        _output.Receive("Authorization: Basic confidential");
        Assert.DoesNotContain("confidential", _output.ReadLog());
        _output.Finish();
        _output.Receive("late");
        Assert.DoesNotContain("late", _output.ReadLog());
    }

    [Fact]
    public async Task RealProcessPipeRedactsBeforeDisplayingOrTruncating()
    {
        if (!OperatingSystem.IsWindows()) return;
        var plan = new LaunchPlan(Path.Combine(Environment.SystemDirectory, "cmd.exe"), _root,
            "echo", ["/d", "/c"], ["sample", "secret-value", "refresh_token=secret-refresh", "x-api-key=secret-key"])
            { Redactor = new LogRedactor("secret-value") };
        using var process = GameLauncher.Start(new PreparedLaunch { Plan = plan, Problems = [] }, onOutput: _output.Receive);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, process.ExitCode);
        using var stdout = File.Open(GameLauncher.StdoutLogPath(_root), FileMode.Open, FileAccess.Read, FileShare.None);
        using var stderr = File.Open(GameLauncher.StderrLogPath(_root), FileMode.Open, FileAccess.Read, FileShare.None);
        using var reader = new StreamReader(stdout);
        var saved = await reader.ReadToEndAsync();
        Assert.Contains("sample", saved);
        Assert.DoesNotContain("secret-", saved);
        Assert.Contains("sample", _output.ReadLog());
        Assert.DoesNotContain("secret-", _output.ReadLog());
        Assert.DoesNotContain("secret-", Start().Summary);
    }

    [Theory]
    [InlineData(0, false, "normal")]
    [InlineData(1, true, "manual")]
    [InlineData(1, false, "unknown")]
    public void ArchiveDistinguishesExitReasonsAndSkipsPreviousLog(int code, bool manual, string expected)
    {
        var logs = Directory.CreateDirectory(Path.Combine(_root, "logs"));
        var old = Path.Combine(logs.FullName, "latest.log");
        File.WriteAllText(old, "OutOfMemoryError");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-1));
        var session = LaunchLogSession.Create(_root, "test", "1", _root, "java", DateTimeOffset.UtcNow);
        session.Capture(_root, code, null, stoppedByUser: manual);
        Assert.False(File.Exists(session.LatestLogPath));
        Assert.Equal(expected, Outcome(session));
        Assert.False(File.Exists(session.CrashLogPath));
        if (code == 1 && !manual)
        {
            var report = LaunchDiagnostics.AnalyzeSession("test", code, session);
            Assert.True(report.Unexplained);
            Assert.Contains("原因未明", report.Title);
        }
    }

    [Fact]
    public void EvidenceBasedFailureStillGetsDiagnosisAndCrashReport()
    {
        var session = LaunchLogSession.Create(_root, "test", "1", _root, "java", DateTimeOffset.UtcNow);
        Directory.CreateDirectory(Path.Combine(_root, "logs"));
        File.WriteAllText(GameLauncher.StderrLogPath(_root), "java.lang.OutOfMemoryError: Java heap space");
        session.Capture(_root, 1, null);
        var report = LaunchDiagnostics.AnalyzeSession("test", 1, session);
        Assert.False(report.Unexplained);
        Assert.Contains("内存", report.Title);
        session.SetDiagnosis(report.Summary, confirmedFailure: true);
        Assert.Equal("crash", Outcome(session));
        Assert.True(File.Exists(session.WriteCrashLog(report)));
    }

    private static string? Outcome(LaunchLogSession session)
    {
        using var result = JsonDocument.Parse(File.ReadAllText(Path.Combine(session.DirectoryPath, "result.json")));
        return result.RootElement.GetProperty("outcome").GetString();
    }
}
