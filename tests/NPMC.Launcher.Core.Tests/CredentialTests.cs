using System.Net;
using NPMC.Launcher.Core.Accounts;
using NPMC.Launcher.Core.Paths;
using NPMC.Launcher.Infrastructure.Auth;
using NPMC.Launcher.Infrastructure.CurseForge;
using NPMC.Launcher.Infrastructure.Storage;
using Xunit;

namespace NPMC.Launcher.Core.Tests;

public sealed class CredentialTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("npmc-credentials-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void Environment_override_does_not_touch_legacy_key()
    {
        var path = Path.Combine(_root, "curseforge.key");
        File.WriteAllText(path, "legacy-test-key");
        var store = new CurseForgeKeyStore(_root);
        Assert.True(CurseForgeClient.TryResolveApiKey("  env-test-key ", store, out var key, out _));
        Assert.Equal("env-test-key", key);
        Assert.Equal("legacy-test-key", File.ReadAllText(path));
        Assert.False(CurseForgeClient.TryResolveApiKey("bad键", store, out _, out _));
        Assert.Equal("legacy-test-key", File.ReadAllText(path));
    }

    [Fact]
    public void Failed_replacement_preserves_plaintext_and_can_retry()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_root, "curseforge.key");
        File.WriteAllText(path, "legacy-test-key");
        var store = new CurseForgeKeyStore(_root);
        using (File.OpenRead(path))
        {
            Assert.False(CurseForgeClient.TryResolveApiKey(null, store, out var key, out var problem));
            Assert.Null(key);
            Assert.DoesNotContain("legacy-test-key", problem);
            Assert.Equal("legacy-test-key", File.ReadAllText(path));
            Assert.Single(Directory.GetFiles(_root));
        }
        Assert.Equal("legacy-test-key", store.Load());
        Assert.StartsWith("dpapi:v1:", File.ReadAllText(path));
    }

    [Fact]
    public async Task Damaged_ciphertexts_are_preserved_without_fallback()
    {
        if (!OperatingSystem.IsWindows()) return;
        var keyPath = Path.Combine(_root, "curseforge.key");
        const string damaged = "dpapi:v1:AQIDBA==";
        File.WriteAllText(keyPath, damaged);
        Assert.False(CurseForgeClient.TryResolveApiKey(null, new CurseForgeKeyStore(_root), out var key, out _));
        Assert.Null(key);
        Assert.Equal(damaged, File.ReadAllText(keyPath));
        var service = Service(new FakeMicrosoft());
        var account = new AccountCatalog().UpsertMicrosoft("Alex", Uuid);
        var path = service.Tokens.FilePath(account.Id);
        File.WriteAllBytes(path, [1, 2, 3]);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetMinecraftAsync(account));
        Assert.Contains("重新登录", error.Message);
        Assert.Equal(new byte[] {1, 2, 3}, File.ReadAllBytes(path));
    }

    private const string Uuid = "1234567890abcdef1234567890abcdef";
    private MicrosoftAccountService Service(FakeMicrosoft handler) =>
        new(new LauncherPaths(_root), "test-client", "consumers")
        {
            CreateHttp = () => new HttpClient(handler, disposeHandler: false)
        };

    [Fact]
    public async Task Login_rotate_refresh_and_sign_out_locally()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var handler = new FakeMicrosoft();
        var service = Service(handler);
        var login = await service.LoginAsync(code => Assert.Equal("TESTCODE", code.UserCode));
        Assert.Equal(1, login.Minecraft.EntitlementCount);
        var catalog = new AccountCatalog();
        var account = catalog.UpsertMicrosoft(login.Minecraft.MinecraftName, login.Minecraft.MinecraftUuid);
        var store = new JsonAccountStore(new LauncherPaths(_root));
        await store.SaveAsync(catalog.Accounts);
        service.SaveLogin(account.Id, login.Microsoft);
        Assert.DoesNotContain("secret-", File.ReadAllText(store.FilePath));
        var path = service.Tokens.FilePath(account.Id);
        Assert.DoesNotContain("secret-", File.ReadAllText(path));
        var restarted = Service(handler);
        var result = await restarted.GetMinecraftAsync(Assert.Single(await store.LoadAsync()));
        Assert.Equal("secret-minecraft", result.MinecraftAccessToken);
        Assert.Equal("secret-rotated", restarted.Tokens.Load(account.Id));
        using (File.OpenRead(path))
            Assert.True(Record.Exception(() => restarted.Tokens.Save(account.Id, "secret-blocked"))
                is IOException or UnauthorizedAccessException);
        Assert.Equal("secret-rotated", restarted.Tokens.Load(account.Id));
        restarted.DeleteTokens(account.Id);
        Assert.False(File.Exists(path));
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.GetMinecraftAsync(account));
        Assert.Single(await store.LoadAsync());
    }

    [Fact]
    public async Task Missing_entitlements_and_profile_returns_actionable_error_without_echo()
    {
        using var http = new HttpClient(new FakeMicrosoft { Owned = false, MissingProfile = true });
        var error = await Assert.ThrowsAsync<MicrosoftDeviceCodeAuth.AuthException>(() =>
            MicrosoftDeviceCodeAuth.CompleteAsync(http, "secret-ms"));
        Assert.Contains("购买或订阅", error.Message);
        Assert.DoesNotContain("secret-", error.ToString() + error.Body);
    }

    [Fact]
    public async Task Existing_profile_with_empty_entitlements_keeps_warning_signal()
    {
        using var http = new HttpClient(new FakeMicrosoft { Owned = false });
        var result = await MicrosoftDeviceCodeAuth.CompleteAsync(http, "secret-ms");
        Assert.Equal(0, result.EntitlementCount);
        Assert.Equal(Uuid, result.MinecraftUuid);
    }

    [Fact]
    public async Task Refresh_error_does_not_echo_response_body()
    {
        using var http = new HttpClient(new FakeMicrosoft { RejectRefresh = true });
        var error = await Assert.ThrowsAsync<MicrosoftDeviceCodeAuth.AuthException>(() =>
            MicrosoftDeviceCodeAuth.RefreshAsync(http, "test-client", "consumers", "secret-refresh"));
        Assert.Equal(HttpStatusCode.BadRequest, error.Status);
        Assert.DoesNotContain("secret-", error.ToString() + error.Body);
    }

    private sealed class FakeMicrosoft : HttpMessageHandler
    {
        public bool Owned { get; init; } = true;
        public bool MissingProfile { get; init; }
        public bool RejectRefresh { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var path = request.RequestUri!.AbsolutePath;
            if (path is "/entitlements/mcstore" or "/minecraft/profile")
                Assert.Equal("Bearer secret-minecraft", request.Headers.Authorization?.ToString());
            if (path == "/minecraft/profile" && MissingProfile)
                return Reply("secret-profile-error", HttpStatusCode.NotFound);
            if (path.EndsWith("/token") && body.Contains("grant_type=refresh_token"))
            {
                Assert.Contains("refresh_token=secret-refresh", body);
                if (RejectRefresh) return Reply("secret-refresh-error", HttpStatusCode.BadRequest);
                return Reply("""{"access_token":"secret-ms","refresh_token":"secret-rotated"}""");
            }
            return Reply(path switch
            {
                "/consumers/oauth2/v2.0/devicecode" => """{"user_code":"TESTCODE","device_code":"secret-device","verification_uri":"https://example.invalid","interval":1}""",
                "/consumers/oauth2/v2.0/token" when body.Contains("device_code=secret-device") =>
                    """{"access_token":"secret-ms","refresh_token":"secret-refresh"}""",
                "/user/authenticate" when body.Contains("d=secret-ms") =>
                    """{"Token":"secret-xbl","DisplayClaims":{"xui":[{"uhs":"123"}]}}""",
                "/xsts/authorize" when body.Contains("secret-xbl") => """{"Token":"secret-xsts"}""",
                "/authentication/login_with_xbox" when body.Contains("secret-xsts") => """{"access_token":"secret-minecraft"}""",
                "/entitlements/mcstore" => Owned ? """{"items":[{"name":"game_minecraft"}]}""" : """{"items":[]}""",
                "/minecraft/profile" => """{"name":"Alex","id":"1234567890abcdef1234567890abcdef"}""",
                _ => throw new InvalidOperationException(path)
            });
        }

        private static HttpResponseMessage Reply(string body, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = new StringContent(body) };
    }
}
