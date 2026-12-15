using NPMC.Launcher.Core.Accounts;
using NPMC.Launcher.Infrastructure.Accounts;
using NPMC.Launcher.Infrastructure.CurseForge;
using Xunit;

namespace NPMC.Launcher.Core.Tests;

public sealed class ReleasePolicyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData(OfflineNoticeChoice.Cancel, false)]
    [InlineData(OfflineNoticeChoice.ContinueOnce, true)]
    public void OnlyExplicitOptOutSuppressesFutureNotices(OfflineNoticeChoice choice, bool proceed)
    {
        File.WriteAllText(Path.Combine(_root, "offline-notice-v1.seen"), "1");
        var notice = new OfflineNotice(_root);
        Assert.True(notice.ShouldShow(null, new AccountCatalog()));
        Assert.Equal(proceed, notice.ApplyChoice(choice));
        Assert.True(new OfflineNotice(_root).ShouldShow(null, new AccountCatalog()));
    }

    [Fact]
    public void OfflineReminderIsSharedByGuestAndOfflineProfilesAfterOptOut()
    {
        var notice = new OfflineNotice(_root);
        var accounts = new AccountCatalog();
        var offline = accounts.AddOffline("Alex");
        Assert.True(notice.ShouldShow(null, accounts));
        Assert.True(notice.ShouldShow(offline, accounts));
        Assert.True(notice.ApplyChoice(OfflineNoticeChoice.ContinueAndSuppress));
        Assert.False(new OfflineNotice(_root).ShouldShow(offline, accounts));
        Assert.False(notice.ShouldShow(null, accounts));
    }

    [Fact]
    public void LocalMicrosoftProfileSuppressesReminderWithoutAcknowledgingIt()
    {
        var notice = new OfflineNotice(_root);
        var accounts = new AccountCatalog();
        var offline = accounts.AddOffline("Alex");
        var online = accounts.UpsertMicrosoft("Steve", Guid.NewGuid().ToString("N"));
        Assert.False(notice.ShouldShow(offline, accounts));
        Assert.False(notice.ShouldShow(online, accounts));
        accounts.Remove(online.Id);
        Assert.True(notice.ShouldShow(offline, accounts));
    }

    [Fact]
    public void MigratesLegacyKeyAndRejectsDamagedCiphertext()
    {
        if (!OperatingSystem.IsWindows()) return;
        var store = new CurseForgeKeyStore(_root);
        var path = Path.Combine(_root, "curseforge.key");
        File.WriteAllText(path, "example-key");
        Assert.Equal("example-key", store.Load());
        Assert.DoesNotContain("example-key", File.ReadAllText(path));
        Assert.Equal("example-key", store.Load());
        store.Save("replacement");
        Assert.Equal("replacement", store.Load());
        File.WriteAllText(path, "dpapi:v1:!");
        Assert.Throws<FormatException>(() => store.Load());
        Assert.Equal("dpapi:v1:!", File.ReadAllText(path));
    }
}
