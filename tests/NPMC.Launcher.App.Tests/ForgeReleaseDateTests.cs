using NPMC.Launcher.App.ViewModels;
using NPMC.Launcher.Infrastructure.Mods;
using Xunit;

namespace NPMC.Launcher.App.Tests;

public class ForgeReleaseDateTests
{
    [Fact]
    public void MatchesFullCoordinateAndConvertsUtcToLocalTime()
    {
        var dates = ForgeReleaseDates.Parse("""
            <tr><td class="download-version">67.0.5 <i class="promo-latest"></i></td>
            <td class="download-time" title="2026-12-14 10:27:20">2026-12-14</td>
            <td><a href="https://maven.minecraftforge.net/net/minecraftforge/forge/26.4-67.0.5/forge-26.4-67.0.5-changelog.txt"></a></td></tr>
            <tr><td class="download-time" title="2026-12-10 17:12:01">2026-12-10</td>
            <td><a href="/net/minecraftforge/forge/26.4-67.0.2/forge-26.4-67.0.2-installer.jar"></a></td></tr>
            """);
        Assert.Equal(2, dates.Count);
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 10, 27, 20, TimeSpan.Zero), dates["26.4-67.0.5"]);
        var choice = new ForgeVersionChoice(new("67.0.2", "26.4", "26.4-67.0.2"));
        Assert.PropertyChanged(choice, nameof(choice.ReleaseTime), () => choice.ApplyDates(dates));
        Assert.Equal(new DateTime(2026, 12, 10, 17, 12, 1, DateTimeKind.Utc).ToLocalTime()
            .ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture), choice.ReleaseTime);
        var other = new ForgeVersionChoice(new("67.0.2", "26.3", "26.3-67.0.2"));
        other.ApplyDates(dates);
        Assert.Empty(other.ReleaseTime);
    }

    [Fact]
    public void DoesNotBorrowDatesFromAdjacentRows()
    {
        Assert.Empty(ForgeReleaseDates.Parse("""
            <tr><td class="download-time" title="2026-12-14 10:27:20"></td></tr>
            <tr><td class="download-time" title="unknown"></td>
            <td><a href="/net/minecraftforge/forge/26.4-67.0.4/forge-26.4-67.0.4-changelog.txt"></a></td></tr>
            """));
    }
}
