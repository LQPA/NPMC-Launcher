using System.Security.Cryptography;
using static NPMC.Launcher.App.Tests.CommandTestHelper;
using NPMC.Launcher.App.ViewModels;
using NPMC.Launcher.Core.Instances;
using NPMC.Launcher.Core.Paths;
using NPMC.Launcher.Infrastructure.Storage;
using Xunit;

namespace NPMC.Launcher.App.Tests;

public sealed class IsolationMigrationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("npmc-isolation-").FullName;
    private readonly LauncherInstance _a = LauncherInstance.Create("A", "甲", "26.4", IsolationLevel.None);
    private readonly LauncherInstance _b = LauncherInstance.Create("B", "乙", "26.4", IsolationLevel.None);

    public void Dispose() => Directory.Delete(_root, true);

    private static void Write(string root, string relative, string value)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value);
    }

    private async Task<LauncherPaths> PrepareAsync(bool portable = true)
    {
        var paths = portable ? LauncherPaths.Portable(_root) : new LauncherPaths(_root);
        await new JsonInstanceStore(paths).SaveAsync([_a, _b]);
        foreach (var file in new[] { "mods/a.jar", "config/test.cfg", "resourcepacks/资源.zip",
                     "shaderpacks/light.zip", "saves/世界/level.dat", "saves/世界/region/r.0.0.mca",
                     "scripts/init.js", "defaultconfigs/a.toml", "options.txt", "optionsof.txt",
                     "optionsshaders.txt", "options-extra.txt", "servers.dat" })
            Write(paths.GameRoot, file, "shared " + file);
        Write(paths.GameRoot, "versions/26.4/keep.jar", "version");
        return paths;
    }

    private static string[] Manifest(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(file => (Name: Path.GetRelativePath(root, file).Replace('\\', '/'), File: file))
            .Where(f => !f.Name.StartsWith("instances/") && f.Name != "instances.json"
                        && f.Name != InstanceReconciler.MarkerFileName)
            .Select(f => f.Name + "=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f.File))))
            .Order(StringComparer.Ordinal).ToArray();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Conflict_stops_then_retry_restart_and_delete_preserve_peer(bool portable)
    {
        var paths = await PrepareAsync(portable);
        var before = Manifest(paths.GameRoot);
        var target = Path.Combine(paths.Instances, _a.Id);
        Write(target, "options.txt", "different");
        Write(target, "mods/a.jar", "shared mods/a.jar");
        var original = Manifest(target);
        var storage = new InstanceStorage(paths);
        Assert.Equal(13, storage.Preview().Files);
        var conflict = await Assert.ThrowsAsync<IOException>(() => storage.MigrateAsync(_a));
        Assert.Contains("options.txt", conflict.Message);
        Assert.Equal(original, Manifest(target));
        Assert.Equal(before, Manifest(paths.GameRoot));
        Assert.All(await new JsonInstanceStore(paths).LoadAsync(), i => Assert.Equal(IsolationLevel.None, i.Isolation));

        File.Move(Path.Combine(target, "options.txt"), Path.Combine(_root, "backup.txt"));
        Assert.Equal((12, 1), await storage.MigrateAsync(_a));
        Assert.Equal("different", File.ReadAllText(Path.Combine(_root, "backup.txt")));
        var restarted = LauncherPaths.Portable(_root);
        var catalog = new InstanceCatalog(await new JsonInstanceStore(restarted).LoadAsync());
        InstanceReconciler.Reconcile(restarted, catalog);
        var a = new InstanceListItem(restarted, catalog.Find("A")!);
        var b = new InstanceListItem(restarted, catalog.Find("B")!);
        Assert.Equal(IsolationLevel.Version, a.Model.Isolation);
        Assert.Equal(target, a.GameDirectory);
        Assert.Equal(paths.GameRoot, b.GameDirectory);
        Assert.Equal(before.Where(line => !line.StartsWith("versions/")), Manifest(a.GameDirectory));
        Write(a.GameDirectory, "saves/世界/level.dat", "A only");
        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.MigrateAsync(_a));
        Assert.Equal("A only", File.ReadAllText(Path.Combine(a.GameDirectory, "saves/世界/level.dat")));
        await storage.RemoveAsync(a.Model);
        Assert.False(Directory.Exists(target));
        Assert.Equal("B", Assert.Single(await new JsonInstanceStore(restarted).LoadAsync()).Id);
        Assert.Equal(before, Manifest(b.GameDirectory).Where(line => !line.StartsWith("backup.txt=")));
    }

    [Fact]
    public async Task Exclusive_lock_leaves_no_partial_files_and_retry_succeeds()
    {
        var paths = await PrepareAsync();
        var storage = new InstanceStorage(paths);
        var before = Manifest(paths.GameRoot);
        using (File.Open(Path.Combine(paths.GameRoot, "saves/世界/level.dat"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAsync<IOException>(() => storage.MigrateAsync(_a));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(paths.Instances, "A")));
        Assert.All(await new JsonInstanceStore(paths).LoadAsync(), i => Assert.Equal(IsolationLevel.None, i.Isolation));
        Assert.Equal((13, 0), await new InstanceStorage(paths).MigrateAsync(_a));
        Assert.Equal(before, Manifest(paths.GameRoot));
        Assert.Equal(before.Where(line => !line.StartsWith("versions/")), Manifest(Path.Combine(paths.Instances, "A")));
    }

    [Fact]
    public async Task Legacy_record_without_creation_date_can_migrate()
    {
        var paths = new LauncherPaths(_root);
        var store = new JsonInstanceStore(paths);
        File.WriteAllText(store.FilePath, """
            {"instances":[{"id":"old","name":"旧实例","versionId":"1.12.2","isolation":"None"}]}
            """);
        var instance = Assert.Single(await store.LoadAsync());
        Assert.Equal("未知", new InstanceListItem(paths, instance).CreatedText);
        Assert.Equal((0, 0), await new InstanceStorage(paths).MigrateAsync(instance));
        Assert.Equal(IsolationLevel.Version, Assert.Single(await store.LoadAsync()).Isolation);
    }

    [Fact]
    public async Task Failed_catalog_write_keeps_shared_mode_and_retry_reuses_verified_files()
    {
        var paths = await PrepareAsync();
        var store = new JsonInstanceStore(paths);
        var before = Manifest(paths.GameRoot);
        var original = File.ReadAllBytes(store.FilePath);
        var blocker = store.FilePath + ".tmp";
        using (File.Open(blocker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await Assert.ThrowsAnyAsync<IOException>(() => new InstanceStorage(paths).MigrateAsync(_a));
        Assert.Equal(original, File.ReadAllBytes(store.FilePath));
        Assert.Equal(before, Manifest(paths.GameRoot));
        Assert.Equal((0, 13), await new InstanceStorage(paths).MigrateAsync(_a));
        Assert.Equal(IsolationLevel.Version, (await store.LoadAsync()).Single(i => i.Id == "A").Isolation);
    }

    [Fact]
    public async Task Confirming_migration_in_window_persists_across_new_view_model()
    {
        var paths = await PrepareAsync();
        var vm = new MainWindowViewModel(paths, initialCurseForgeKey: null);
        await vm.LoadAsync();
        vm.SelectedInstance = vm.Instances.Single(i => i.Id == "A");
        await ClickAsync(vm.MigrateIsolationCommand);
        Assert.False(Directory.Exists(Path.Combine(paths.Instances, "A")));
        await ClickAsync(vm.MigrateIsolationCommand, vm.DeleteInstanceCommand);
        Assert.False(vm.MigrateIsolationCommand.CanExecute(null), vm.Status);
        var restarted = new MainWindowViewModel(LauncherPaths.Portable(_root), initialCurseForgeKey: null);
        await restarted.LoadAsync();
        var a = restarted.Instances.Single(i => i.Id == "A");
        var b = restarted.Instances.Single(i => i.Id == "B");
        Assert.Equal(IsolationLevel.Version, a.Model.Isolation);
        Assert.Equal(IsolationLevel.None, b.Model.Isolation);
        Write(b.GameDirectory, "config/test.cfg", "B only");
        Assert.Equal("shared config/test.cfg", File.ReadAllText(Path.Combine(a.GameDirectory, "config/test.cfg")));
        Assert.Equal("B only", File.ReadAllText(Path.Combine(b.GameDirectory, "config/test.cfg")));
    }

    [Fact]
    public async Task Switching_selection_cancels_confirmation_and_shared_delete_only_removes_record()
    {
        var paths = await PrepareAsync();
        var before = Manifest(paths.GameRoot);
        var vm = new MainWindowViewModel(paths, initialCurseForgeKey: null);
        await vm.LoadAsync();
        vm.SelectedInstance = vm.Instances.Single(i => i.Id == "A");
        await ClickAsync(vm.MigrateIsolationCommand);
        Assert.Equal("再点一次确认迁移", vm.MigrateIsolationText);
        vm.SelectedInstance = vm.Instances.Single(i => i.Id == "B");
        Assert.Equal("改为版本隔离", vm.MigrateIsolationText);
        await ClickAsync(vm.MigrateIsolationCommand);
        Assert.False(Directory.Exists(Path.Combine(paths.Instances, "B")));
        await ClickAsync(vm.DeleteInstanceCommand);
        Assert.Contains("保留共享", vm.Status);
        await ClickAsync(vm.DeleteInstanceCommand);
        Assert.Equal("A", Assert.Single(await new JsonInstanceStore(paths).LoadAsync()).Id);
        Assert.Equal(before, Manifest(paths.GameRoot));
    }
}
