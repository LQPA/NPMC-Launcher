using System.Globalization;
using NPMC.Launcher.Infrastructure.Mods;

namespace NPMC.Launcher.App.ViewModels;

public sealed class ForgeVersionChoice(ForgeLoaderVersion version) : ObservableObject
{
    public ForgeLoaderVersion Version { get; } = version;
    public string Loader => Version.Loader;
    private string _releaseTime = "";
    public string ReleaseTime
    {
        get => _releaseTime;
        private set => SetProperty(ref _releaseTime, value);
    }

    internal void ApplyDates(IReadOnlyDictionary<string, DateTimeOffset> dates)
    {
        if (dates.TryGetValue(Version.MavenVersion, out var published))
            ReleaseTime = published.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }
}

public sealed partial class MainWindowViewModel
{
    private readonly Dictionary<string, Task<IReadOnlyDictionary<string, DateTimeOffset>>> _forgeDates = new();

    private async Task ShowForgeDatesAsync()
    {
        if (!ShowForgeVersions) return;
        var choices = ForgeLoaderVersions.ToArray();
        var minecraft = choices[0].Version.Minecraft;
        if (!_forgeDates.TryGetValue(minecraft, out var request))
        {
            request = FetchForgeDatesAsync(minecraft);
            _forgeDates[minecraft] = request;
        }

        var dates = await request;
        if (dates.Count == 0 && _forgeDates.GetValueOrDefault(minecraft) == request)
            _forgeDates.Remove(minecraft);

        // 仅更新发起查询时的行，切换游戏版本或刷新后不改动新列表和选中项。
        foreach (var choice in choices) choice.ApplyDates(dates);
    }

    private async Task<IReadOnlyDictionary<string, DateTimeOffset>> FetchForgeDatesAsync(string minecraft)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            return await ForgeReleaseDates.FetchAsync(_http, minecraft, timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            // 发布页不可用时保留 Maven 列表，下一次选择 Forge 可重试。
            return new Dictionary<string, DateTimeOffset>();
        }
    }
}
