using System.Text.Json;
using NPMC.Launcher.Core.Mirrors;
using NPMC.Launcher.Core.Models;
using NPMC.Launcher.Core.Paths;
using NPMC.Launcher.Infrastructure.Http;
using NPMC.Launcher.Infrastructure.Storage;

namespace NPMC.Launcher.Infrastructure.Minecraft;

internal static class LoaderProfileInstaller
{
    private sealed record Artifact(string Url, string? Hash, long Size);

    internal static async Task<FabricInstallResult> InstallAsync(LauncherPaths paths, string profileId,
        string version, string json, JsonElement root, HttpFileDownloader downloader, int concurrency, CancellationToken ct)
    {
        var files = new Dictionary<string, Artifact>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("libraries", out var libraries) && libraries.ValueKind == JsonValueKind.Array)
        {
            foreach (var library in libraries.EnumerateArray())
            {
                static string? Text(JsonElement element, string key) =>
                    element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                        ? value.GetString() : null;
                var coordinate = Text(library, "name");
                var repository = Text(library, "url");
                if (string.IsNullOrWhiteSpace(coordinate) || string.IsNullOrWhiteSpace(repository)) continue;
                var maven = MavenPath.FromCoordinate(coordinate);
                var path = Path.GetFullPath(paths.LibraryFile(maven));
                var relative = Path.GetRelativePath(paths.Libraries, path);
                if (Path.IsPathRooted(relative) || relative.StartsWith(".." + Path.DirectorySeparatorChar))
                    throw new InvalidDataException($"依赖库路径无效：{coordinate}");
                var hash = Text(library, "sha1")?.Trim();
                var size = library.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number
                    && s.TryGetInt64(out var bytes) ? bytes : 0;
                var item = new Artifact(repository.TrimEnd('/') + "/" + maven, string.IsNullOrEmpty(hash) ? null : hash, size);
                if (files.TryGetValue(path, out var previous))
                {
                    if (previous.Hash is null) files[path] = item;
                    else if (item.Hash is not null && !previous.Hash.Equals(item.Hash, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"依赖库校验值冲突：{coordinate}");
                }
                else files.Add(path, item);
            }
        }

        using var session = new GameDownloadSession(paths, concurrency, DownloadSource.Official, null);
        var scoped = downloader.ForGame(session);
        var downloaded = 0;
        await Parallel.ForEachAsync(files,
            new ParallelOptions { MaxDegreeOfParallelism = session.Slots.Limit, CancellationToken = ct },
            async (pair, token) =>
            {
                var file = pair.Value;
                var outcome = await scoped.EnsureFromAsync([file.Url], pair.Key, file.Hash, token, file.Size)
                    .ConfigureAwait(false);
                if (outcome.Downloaded) Interlocked.Increment(ref downloaded);
            }).ConfigureAwait(false);

        // Keep incomplete installations out of the installed versions list.
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(paths.VersionDir(profileId));
        await AtomicFile.WriteAllTextAsync(paths.VersionJson(profileId), json, ct).ConfigureAwait(false);
        return new FabricInstallResult(profileId, version, downloaded, files.Count - downloaded);
    }
}
