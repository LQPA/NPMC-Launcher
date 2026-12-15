using System.Security.Cryptography;
using NPMC.Launcher.Core.Instances;
using NPMC.Launcher.Core.Paths;

namespace NPMC.Launcher.Infrastructure.Storage;

/// <summary>隔离迁移和删除都以磁盘上仍匹配的实例及其目录所有权为准。</summary>
public sealed class InstanceStorage(LauncherPaths paths)
{
    private readonly JsonInstanceStore _store = new(paths);

    private async Task<InstanceCatalog> LoadCurrentAsync(LauncherInstance expected)
    {
        var catalog = new InstanceCatalog(await _store.LoadAsync());
        var current = catalog.Instances.SingleOrDefault(i =>
            string.Equals(i.Id, expected.Id, StringComparison.OrdinalIgnoreCase));
        if (!InstanceId.IsValid(expected.Id) || current is null || current.Id != expected.Id ||
            current.Isolation != expected.Isolation || current.CreatedAt != expected.CreatedAt)
            throw new InvalidOperationException("实例已变更或目录名无效，请刷新后重试。");
        return catalog;
    }

    public static void CopyInstanceDirectory(string source, string destination)
    {
        static bool IsDiagnosticPath(string relative) =>
            relative.Split(Path.DirectorySeparatorChar).Any(part => part is "logs" or "crash-reports");

        if (!Directory.Exists(source)) return;

        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, directory);
            if (IsDiagnosticPath(relative))
                continue;

            Directory.CreateDirectory(Path.Combine(destination, relative));
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            if (IsDiagnosticPath(relative))
                continue;

            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    public async Task RemoveAsync(LauncherInstance instance)
    {
        var catalog = await LoadCurrentAsync(instance);
        var layout = new InstanceLayout(paths, instance);
        if (layout.OwnsGameDirectory)
        {
            CheckPath(paths.Instances);
            CheckPath(layout.GameDirectory);
        }
        catalog.Remove(instance.Id);
        await _store.SaveAsync(catalog.Instances);
        if (layout.OwnsGameDirectory && Directory.Exists(layout.GameDirectory))
        {
            try { Directory.Delete(layout.GameDirectory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"实例已移除，但目录未删除：{ex.Message}");
            }
        }
    }

    private static readonly string[] Directories =
        ["mods", "config", "resourcepacks", "shaderpacks", "saves", "defaultconfigs", "scripts"];

    // 缺失的可选路径可跳过，访问被拒绝或链接则中止，避免漏拷或越过实例边界。
    private static FileAttributes? CheckPath(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"请先处理链接目录或文件：{path}");
        return attributes;
    }

    private static IEnumerable<string> Walk(string directory)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            if (CheckPath(entry) is not { } attributes)
                throw new IOException($"迁移期间文件已变更：{entry}");
            if (attributes.HasFlag(FileAttributes.Directory))
            {
                foreach (var file in Walk(entry)) yield return file;
            }
            else yield return entry;
        }
    }

    private IEnumerable<string> SourceFiles()
    {
        foreach (var name in Directories)
        {
            var directory = Path.Combine(paths.GameRoot, name);
            if (CheckPath(directory) is null) continue;
            foreach (var file in Walk(directory)) yield return file;
        }
        foreach (var file in Directory.EnumerateFiles(paths.GameRoot))
        {
            var name = Path.GetFileName(file);
            if (name.Equals("servers.dat", StringComparison.OrdinalIgnoreCase) ||
                (name.StartsWith("options", StringComparison.OrdinalIgnoreCase) &&
                 name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)))
            {
                CheckPath(file);
                yield return file;
            }
        }
    }

    public (int Files, long Bytes) Preview()
    {
        int count = 0;
        long bytes = 0;
        foreach (var file in SourceFiles())
        {
            bytes += new FileInfo(file).Length;
            count++;
        }
        return (count, bytes);
    }

    public async Task<(int Copied, int Reused)> MigrateAsync(LauncherInstance instance)
    {
        if (instance.Isolation != IsolationLevel.None)
            throw new InvalidOperationException("只能迁移未隔离的实例。");
        await LoadCurrentAsync(instance);
        var target = Path.Combine(paths.Instances, instance.Id);
        CheckPath(paths.Instances);
        CheckPath(target);
        Directory.CreateDirectory(target);
        var stage = Path.Combine(target, $".migration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        var pending = new List<(string Temp, string Destination)>();
        int reused = 0;
        try
        {
            foreach (var source in SourceFiles())
            {
                var relative = Path.GetRelativePath(paths.GameRoot, source);
                var destination = Path.Combine(target, relative);
                var parent = target;
                foreach (var part in relative.Split(Path.DirectorySeparatorChar).SkipLast(1))
                {
                    parent = Path.Combine(parent, part);
                    CheckPath(parent);
                }

                using var input = File.OpenRead(source);
                if (CheckPath(destination) is not null)
                {
                    using var existing = File.OpenRead(destination);
                    if (existing.Length != input.Length || !SHA256.HashData(input).SequenceEqual(SHA256.HashData(existing)))
                        throw new IOException($"目标文件内容不同，请先备份并移走冲突文件后重试：{destination}");
                    reused++;
                    continue;
                }

                var temp = Path.Combine(stage, Path.GetRandomFileName());
                using (var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write))
                    input.CopyTo(output);
                pending.Add((temp, destination));
            }

            // 全部读取成功才发布。中途退出后，重试会校验并复用已发布的完整文件。
            await LoadCurrentAsync(instance);
            foreach (var (temp, destination) in pending)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(temp, destination);
            }
        }
        finally
        {
            Directory.Delete(stage, recursive: true);
        }
        var catalog = await LoadCurrentAsync(instance);
        catalog.SetIsolation(instance.Id, IsolationLevel.Version);
        await _store.SaveAsync(catalog.Instances);
        return (pending.Count, reused);
    }
}
