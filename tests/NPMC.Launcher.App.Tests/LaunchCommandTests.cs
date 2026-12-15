using NPMC.Launcher.App.ViewModels;
using NPMC.Launcher.Core.Instances;
using NPMC.Launcher.Core.Paths;
using NPMC.Launcher.Infrastructure.Accounts;
using Xunit;
using static NPMC.Launcher.App.Tests.CommandTestHelper;

namespace NPMC.Launcher.App.Tests;

public sealed class LaunchCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("npmc-launch-command-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private async Task<MainWindowViewModel> CreateWindowAsync(bool installed, OfflineNoticeChoice choice = OfflineNoticeChoice.Cancel)
    {
        var paths = new LauncherPaths(_root);
        if (installed)
        {
            Directory.CreateDirectory(paths.VersionDir("test"));
            File.WriteAllText(paths.VersionJson("test"), """
                {"id":"test","mainClass":"Test","assetIndex":{"id":"test"},"libraries":[],
                 "javaVersion":{"component":"test-java","majorVersion":21},"arguments":{"game":[],"jvm":[]}}
                """);
            File.WriteAllText(paths.ClientJar("test"), "");
            var java = paths.JavaExe("test-java");
            Directory.CreateDirectory(Path.GetDirectoryName(java)!);
            File.WriteAllText(java, "");
        }
        var vm = new MainWindowViewModel(paths, null) { ConfirmOffline = () => Task.FromResult(choice) };
        Assert.False(vm.LaunchGameCommand.CanExecute(null));
        Assert.False(vm.DetailedDiagnosisCommand.CanExecute(null));
        vm.SelectedInstance = new InstanceListItem(paths, LauncherInstance.Create("A", "A", "test"));
        await vm.SelectionRefresh.WaitAsync(TimeSpan.FromSeconds(5));
        return vm;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_version_shows_and_dismisses_the_same_diagnosis_properties(bool detailed)
    {
        var vm = await CreateWindowAsync(false);
        var changed = new List<string>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is { } name && name.Contains("LaunchDiagnosis")) changed.Add(name);
        };
        await ClickAsync(detailed ? vm.DetailedDiagnosisCommand : vm.LaunchGameCommand);
        Assert.Equal("游戏版本未安装", vm.LaunchDiagnosisTitle);
        Assert.True(vm.HasLaunchDiagnosis);
        var shown = changed.ToArray();
        Assert.Equal(13, shown.Distinct().Count());
        changed.Clear();
        vm.DismissLaunchDiagnosisCommand.Execute(null);
        Assert.False(vm.HasLaunchDiagnosis);
        Assert.Empty(vm.LaunchDiagnosisTitle);
        Assert.Equal(shown, changed);
        changed.Clear();
        vm.DismissLaunchDiagnosisCommand.Execute(null);
        Assert.Empty(changed);
    }

    [Fact]
    public async Task Offline_cancel_returns_before_starting_or_creating_an_archive()
    {
        var vm = await CreateWindowAsync(true);
        await ClickAsync(vm.LaunchGameCommand);
        Assert.Equal("已取消离线启动", vm.Status);
        Assert.False(vm.IsGameRunning);
        Assert.False(vm.HasLaunchDiagnosis);
        Assert.False(Directory.Exists(Path.Combine(_root, "logs", "launches")));
    }

    [Fact]
    public async Task Archive_creation_failure_releases_the_instance_for_retry()
    {
        var vm = await CreateWindowAsync(true, OfflineNoticeChoice.ContinueOnce);
        Directory.CreateDirectory(Path.Combine(_root, "logs"));
        File.WriteAllText(Path.Combine(_root, "logs", "launches"), "blocked");
        var states = new List<bool>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsGameRunning)) states.Add(vm.IsGameRunning);
        };
        await ClickAsync(vm.DetailedDiagnosisCommand);
        Assert.Equal(new[] { true, false }, states);
        Assert.False(vm.IsGameRunning);
        Assert.Equal("启动失败", vm.LaunchDiagnosisTitle);
        Assert.Contains("launches", vm.LaunchDiagnosisSummary);
        Assert.True(vm.LaunchGameCommand.CanExecute(null));
    }
}
