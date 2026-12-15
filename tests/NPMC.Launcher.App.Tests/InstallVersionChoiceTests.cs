using NPMC.Launcher.App.ViewModels;
using NPMC.Launcher.Core.Mods;
using Xunit;

namespace NPMC.Launcher.App.Tests;

public class InstallVersionChoiceTests
{
    [Fact]
    public void ReleaseDateUsesLocalCalendarDayAndKeepsVariant()
    {
        var local = new DateTime(2026, 3, 4, 0, 15, 0, DateTimeKind.Local);
        var choice = new InstallVersionChoice("id", "1.2", ReleaseChannel.Beta, "Lite",
            new DateTimeOffset(local).ToUniversalTime());

        Assert.Equal("2026-03-04", choice.ReleaseDate);
        Assert.Equal("1.2 · Lite", choice.Display);
    }

    [Fact]
    public void MissingDateStaysBlank()
    {
        var choice = new InstallVersionChoice("id", "1.2", ReleaseChannel.Release);
        Assert.Empty(choice.ReleaseDate);
    }
}
