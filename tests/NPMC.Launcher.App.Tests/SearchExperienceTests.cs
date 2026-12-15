using System.Net;
using System.Security.Cryptography;
using NPMC.Launcher.App.ViewModels;
using NPMC.Launcher.Core.Instances;
using NPMC.Launcher.Core.Mods;
using NPMC.Launcher.Core.Paths;
using Xunit;

namespace NPMC.Launcher.App.Tests;

public sealed class SearchExperienceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("npmc-search-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private sealed class Handler : HttpMessageHandler
    {
        public int Translations { get; private set; }
        public TaskCompletionSource FirstHashRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? HashRequest { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/version_files"))
            {
                HashRequest = await request.Content!.ReadAsStringAsync(token);
                FirstHashRequest.TrySetResult();
                return new(HttpStatusCode.OK) { Content = new StringContent("{}") };
            }
            if (request.RequestUri.Host == "api.modrinth.com")
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"id":"demo","body":"A useful mod."}""") };
            Translations++;
            return new(HttpStatusCode.TooManyRequests);
        }
    }

    private static ModSearchResultItem Project(string id) =>
        new(UpdateSource.Modrinth, id, id, id, 0, _ => Task.CompletedTask);

    [Fact]
    public async Task RateLimitKeepsOriginalAndHintDoesNotFollowSelection()
    {
        var handler = new Handler();
        using var http = new HttpClient(handler);
        var vm = new MainWindowViewModel(new LauncherPaths(_root), null, http);
        vm.SelectedSearchResult = Project("one");
        Assert.Equal("A useful mod.", vm.DetailBody);
        Assert.Equal(0, handler.Translations);
        await CommandTestHelper.ClickAsync(vm.TranslateDetailCommand);
        Assert.Equal("A useful mod.", vm.DetailBody);
        Assert.Contains("限流", vm.TranslationHint);
        Assert.True(vm.CanTranslateDetail);
        Assert.False(vm.HasDetailTranslation);
        await CommandTestHelper.ClickAsync(vm.TranslateDetailCommand);
        Assert.Equal(4, handler.Translations);
        vm.SelectedSearchResult = Project("two");
        Assert.Empty(vm.TranslationHint);
    }

    [Fact]
    public void ClearRemovesAllSelectedCategories()
    {
        var vm = new MainWindowViewModel(new LauncherPaths(_root), null);
        var technology = vm.SearchCategoryChips.Single(chip => chip.Slug == "technology");
        technology.IsSelected = true;
        vm.SearchCategoryChips.First(chip => chip != technology).IsSelected = true;
        Assert.Equal(2, vm.SelectedModrinthCategories.Count);
        vm.ClearSearchCategoriesCommand.Execute(null);
        Assert.Empty(vm.SelectedModrinthCategories);
        Assert.Equal("分类（可多选）", vm.SearchCategoryButtonText);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManualModAlwaysReachesModrinthEvenInCurseForgePack(bool hidePack)
    {
        var handler = new Handler();
        using var http = new HttpClient(handler);
        var paths = new LauncherPaths(_root);
        var vm = new MainWindowViewModel(paths, null, http);
        var model = LauncherInstance.Create("A", "A", "1.20.1");
        var layout = new InstanceLayout(paths, model);
        Directory.CreateDirectory(layout.Mods);
        File.WriteAllText(Path.Combine(layout.Mods, "pack.jar"), "bundled");
        File.WriteAllText(Path.Combine(layout.Mods, "manual.jar"), "manual");
        InstanceModpackStore.Save(layout.GameDirectory, new("curseforge", "id", "pack", "1", [])
        {
            PackFiles = [new PackFileEntry("pack.jar")]
        });
        Directory.CreateDirectory(paths.VersionDir(model.VersionId));
        File.WriteAllText(paths.VersionJson(model.VersionId), """
            {"id":"1.20.1","mainClass":"Test","libraries":[{"name":"net.fabricmc:fabric-loader:0.16.0"}]}
            """);
        vm.HidePackMods = hidePack;
        vm.SelectedInstance = new InstanceListItem(paths, model);
        await vm.RefreshCapabilitiesAsync(vm.SelectedInstance);
        vm.SelectedTab = vm.ContentTabs.Single(tab => tab.ContentKind == NPMC.Launcher.Core.Content.ContentKind.Mod);
        // 首次打开模组页也会查哈希以识别图标，须与点击更新后的请求分开。
        await handler.FirstHashRequest.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await vm.WaitForContentMetadataAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(hidePack ? 1 : 2, vm.Content.Count);
        handler.HashRequest = null;
        await CommandTestHelper.ClickAsync(vm.CheckUpdatesCommand);
        Assert.StartsWith($"更新检查：{vm.Content.Count} 个文件", vm.Status);
        Assert.Contains(Convert.ToHexString(SHA1.HashData("manual"u8)), handler.HashRequest, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToHexString(SHA1.HashData("bundled"u8)), handler.HashRequest, StringComparison.OrdinalIgnoreCase);
    }
}
