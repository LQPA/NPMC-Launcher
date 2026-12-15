using NPMC.Launcher.Core.Accounts;
using NPMC.Launcher.Infrastructure.Skins;
using Xunit;

namespace NPMC.Launcher.Core.Tests;

public sealed class SkinPortProvisionerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("npmc-skinport-").FullName;
    private string Config => Path.Combine(_root, "config", "skinport.cfg");
    private string Skins => Path.Combine(_root, "cachedImages", "skins");

    public SkinPortProvisionerTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        File.WriteAllText(Config, "B:useCustomServer2=true\nS:hostCustomServer2Skin=old\n");
    }

    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData(null)]
    [InlineData("missing.png")]
    public void Missing_skin_disables_old_server_without_creating_cache(string? file)
    {
        var account = PlayerAccount.CreateOffline("Test") with
        {
            Skin = AccountSkin.Custom, SkinPath = file is null ? null : Path.Combine(_root, file)
        };
        SkinPortProvisioner.Provision(_root, account, 12345);
        Assert.Contains("B:useCustomServer2=false", File.ReadAllText(Config));
        Assert.False(Directory.Exists(Skins));
    }

    [Theory]
    [InlineData(AccountSkin.Custom, 12345)]
    [InlineData(AccountSkin.MojangName, null)]
    public void Local_cache_is_not_recreated_when_switching_to_Microsoft(AccountSkin type, int? port)
    {
        var path = Path.Combine(_root, "local.png");
        File.WriteAllText(path, "skin");
        var account = PlayerAccount.CreateOffline("Test") with { Skin = type, SkinPath = path };
        var name = Path.Combine(Skins, "Test.png");
        var uuid = Path.Combine(Skins, "uuid", account.Uuid + ".png");

        SkinPortProvisioner.Provision(_root, account, port);
        Assert.Equal("skin", File.ReadAllText(name));
        Assert.Equal("skin", File.ReadAllText(uuid));
        Assert.Contains(port is null ? "B:useCustomServer2=false" : "http://127.0.0.1:12345/skins/%auto%",
            File.ReadAllText(Config));

        SkinPortProvisioner.Provision(_root, account with { Kind = AccountKind.Microsoft }, null);
        Assert.False(File.Exists(name));
        Assert.False(File.Exists(uuid));
        Assert.Contains("B:useCustomServer2=false", File.ReadAllText(Config));
    }
}
