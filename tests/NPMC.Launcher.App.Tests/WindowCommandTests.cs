using NPMC.Launcher.App.ViewModels;
using NPMC.Launcher.Core.Content;
using NPMC.Launcher.Core.Instances;
using NPMC.Launcher.Core.Paths;
using NPMC.Launcher.Infrastructure.Storage;
using Xunit;
using static NPMC.Launcher.App.Tests.CommandTestHelper;

namespace NPMC.Launcher.App.Tests;

public sealed class WindowCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("npmc-window-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void Account_commands_can_start_and_cancel_a_draft_before_loading_instances()
    {
        var vm = new MainWindowViewModel(new LauncherPaths(_root), initialCurseForgeKey: null);
        vm.CreateAccountCommand.Execute(null);
        Assert.True(vm.IsChoosingAccountType);
        vm.ChooseOfflineAccountCommand.Execute(null);
        Assert.True(vm.IsOfflineAccountForm);
        vm.CancelCreateAccountCommand.Execute(null);
        Assert.False(vm.IsCreatingAccount);
        Assert.False(vm.IsOfflineAccountForm);
    }

    [Fact]
    public async Task Data_pack_folder_requires_a_managed_world_and_deletion_requires_confirmation()
    {
        var paths = new LauncherPaths(_root);
        var vm = new MainWindowViewModel(paths, initialCurseForgeKey: null);
        var instance = new InstanceListItem(paths, LauncherInstance.Create("test", "Test", "1.21.1"));
        var save = Directory.CreateDirectory(Path.Combine(instance.SavesDirectory, "A")).FullName;
        File.WriteAllText(Path.Combine(save, "level.dat"), "test");

        var open = vm.OpenContentFolderCommand;
        Assert.False(open.CanExecute(null));
        vm.SelectedInstance = instance;
        vm.SelectedTab = vm.ContentTabs.Single(tab => tab.ContentKind == ContentKind.DataPack);
        var world = Assert.Single(vm.Worlds);
        vm.SelectedWorld = world;
        Assert.False(open.CanExecute(null));
        await ClickAsync(vm.ManageDataPacksCommand);
        Assert.True(open.CanExecute(null));
        vm.BackToWorldsCommand.Execute(null);
        Assert.False(open.CanExecute(null));

        world.DeleteCommand.Execute(null);
        Assert.True(Directory.Exists(save));
        world.DeleteCommand.Execute(null);
        Assert.False(Directory.Exists(save));
        Assert.Empty(vm.Worlds);
    }

    [Fact]
    public async Task Rename_conflict_keeps_editing_and_cancel_preserves_selection_and_catalog()
    {
        var paths = new LauncherPaths(_root);
        var store = new JsonInstanceStore(paths);
        await store.SaveAsync([LauncherInstance.Create("A", "A", "26.4")]);
        var vm = new MainWindowViewModel(paths, null);
        Assert.False(vm.BeginRenameCommand.CanExecute(null));
        Assert.False(vm.CopyInstanceCommand.CanExecute(null));
        Assert.False(vm.DeleteInstanceCommand.CanExecute(null));
        await vm.LoadAsync();
        var selected = Assert.Single(vm.Instances);
        Assert.True(vm.BeginRenameCommand.CanExecute(null));
        Assert.True(vm.CopyInstanceCommand.CanExecute(null));
        Assert.True(vm.DeleteInstanceCommand.CanExecute(null));
        var changes = new List<bool>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsRenaming)) changes.Add(vm.IsRenaming);
        };
        vm.BeginRenameCommand.Execute(null);
        Assert.Equal("A", vm.RenameText);
        Directory.CreateDirectory(Path.Combine(paths.Instances, "Taken"));
        vm.RenameText = "Taken";
        await ClickAsync(vm.ConfirmRenameCommand);
        Assert.Contains("目录已存在", vm.Status);
        Assert.True(vm.IsRenaming);
        vm.CancelRenameCommand.Execute(null);
        Assert.Equal(new[] { true, false }, changes);
        Assert.Equal("已取消重命名", vm.Status);
        Assert.Same(selected, vm.SelectedInstance);
        Assert.Equal("A", Assert.Single(await store.LoadAsync()).Id);
    }

    [Fact]
    public async Task Copy_selects_new_instance_and_excludes_only_diagnostic_paths()
    {
        var paths = new LauncherPaths(_root);
        await new JsonInstanceStore(paths).SaveAsync([LauncherInstance.Create("A", "A", "26.4")]);
        var vm = new MainWindowViewModel(paths, null);
        await vm.LoadAsync();
        var source = Assert.Single(vm.Instances);
        foreach (var relative in new[] { "logs", "sub/crash-reports", "sub/logs-backup" })
        {
            var folder = Directory.CreateDirectory(Path.Combine(source.GameDirectory, relative));
            File.WriteAllText(Path.Combine(folder.FullName, "a.txt"), "data");
        }
        await ClickAsync(vm.CopyInstanceCommand);
        Assert.Equal(2, vm.Instances.Count);
        var clone = Assert.IsType<InstanceListItem>(vm.SelectedInstance);
        Assert.NotEqual(source.Id, clone.Id);
        Assert.False(Directory.Exists(Path.Combine(clone.GameDirectory, "logs")));
        Assert.False(Directory.Exists(Path.Combine(clone.GameDirectory, "sub/crash-reports")));
        Assert.Equal("data", File.ReadAllText(Path.Combine(clone.GameDirectory, "sub/logs-backup/a.txt")));
        Assert.True(File.Exists(Path.Combine(source.GameDirectory, "logs/a.txt")));
    }
}
