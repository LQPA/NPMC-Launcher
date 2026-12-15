using System.IO.Compression;
using System.Text.Json;
using NPMC.Launcher.App.Diagnostics;
using NPMC.Launcher.App.ViewModels;
using NPMC.Launcher.Core.Accounts;
using NPMC.Launcher.Core.Instances;
using NPMC.Launcher.Core.Launch;
using NPMC.Launcher.Core.Models;
using NPMC.Launcher.Core.Paths;
using NPMC.Launcher.Core.Settings;
using NPMC.Launcher.Infrastructure.Accounts;
using NPMC.Launcher.Infrastructure.Launch;
using NPMC.Launcher.Infrastructure.Storage;
using Xunit;

namespace NPMC.Launcher.App.Tests;

public sealed class AccountLaunchTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("npmc-account-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private static VersionJson Version() => new()
    {
        Id = "test", MainClass = "Test", AssetIndex = new AssetIndexRef { Id = "test" },
        Libraries = [],
        Arguments = new VersionArguments
        {
            Jvm = [],
            Game = [new(null, ["--username", "${auth_player_name}", "--userType", "${user_type}",
                "--accessToken", "${auth_access_token}"])]
        }
    };

    [Theory]
    [InlineData(false, false, "Player")]
    [InlineData(true, false, "Alex")]
    [InlineData(true, true, "Alex")]
    public async Task Offline_profiles_and_reminder_survive_reload(bool offline, bool savedProfile, string expected)
    {
        var paths = new LauncherPaths(_root);
        var store = new JsonAccountStore(paths);
        var accounts = new AccountCatalog();
        var selected = offline ? accounts.AddOffline("Alex") : null;
        if (savedProfile) accounts.UpsertMicrosoft("Steve", Guid.NewGuid().ToString("N"));
        await store.SaveAsync(accounts.Accounts);
        var instance = LauncherInstance.Create("test", "test", "test", settings: new InstanceSettings { AccountId = selected?.Id });
        var vm = new MainWindowViewModel(paths, initialCurseForgeKey: null);
        var account = await vm.ResolveLaunchAccountAsync(instance);
        Assert.Equal(selected?.Id, account?.Id);
        var notice = new OfflineNotice(_root);
        var loaded = new AccountCatalog(await store.LoadAsync());
        Assert.Equal(!savedProfile, notice.ShouldShow(account, loaded));
        if (!savedProfile)
        {
            Assert.False(notice.ApplyChoice(default));
            Assert.True(notice.ApplyChoice(OfflineNoticeChoice.ContinueOnce));
            Assert.True(new OfflineNotice(_root).ShouldShow(account, loaded));
            Assert.True(notice.ApplyChoice(OfflineNoticeChoice.ContinueAndSuppress));
        }
        Assert.False(new OfflineNotice(_root).ShouldShow(account, new AccountCatalog(await store.LoadAsync())));
        var plan = GameLauncher.Prepare(paths, instance, Version(), new LauncherSettings(), account).Plan;
        Assert.Contains(expected, plan.GameArguments);
        Assert.Contains("legacy", plan.GameArguments);
        Assert.Contains("0", plan.GameArguments);
    }

    [Fact]
    public void Process_arguments_keep_token_but_display_and_diagnostics_do_not()
    {
        const string token = "secret-game";
        var account = new AccountCatalog().UpsertMicrosoft("Steve", Guid.NewGuid().ToString("N"));
        var paths = new LauncherPaths(_root);
        var instance = LauncherInstance.Create("test", "test", "test");
        var plan = GameLauncher.Prepare(paths, instance, Version(), new LauncherSettings(), account, token).Plan;
        Assert.Contains(token, plan.ToProcessArguments());
        Assert.DoesNotContain(token, plan.ToDisplayString());
        var game = plan.WorkingDirectory;
        var sample = """
            --accessToken secret-arg --session=secret-session
            [--accessToken, secret-forge, --version, test]
            Authorization: Bearer secret-header
            {"access_token":"secret-access","refresh_token":"secret-refresh","device_code":"secret-code"}
            x-api-key: secret-key
            API key = secret-key
            --accessToken "secret-quoted"
            ?refresh_token=secret-form&test=ok
            CURSEFORGE_API_KEY=secret-env
            keep-this-line
            """;
        LauncherLog.Write(_root, sample);
        Assert.DoesNotContain("secret-", File.ReadAllText(Path.Combine(_root, "logs", "launcher.log")));
        var session = LaunchLogSession.Create(_root, "test", "test", game, plan.JavaPath,
            DateTimeOffset.UtcNow, true, plan.Redactor);
        Directory.CreateDirectory(Path.Combine(game, "logs"));
        Directory.CreateDirectory(Path.Combine(game, "crash-reports"));
        foreach (var relative in new[] { "logs/latest.log", "logs/nmpc-command.txt", "logs/debug.log",
                     "logs/nmpc-stderr.log", "logs/nmpc-stdout.log", "crash-reports/crash-test.txt", "hs_err_pid1.log" })
            File.WriteAllText(Path.Combine(game, relative), sample + "\n" + token);
        session.Capture(game, 1, sample);
        session.SetDiagnosis(sample);
        session.WriteCrashLog(new LaunchDiagnosisReport("test", sample, "help", token,
            LaunchDiagnosisSeverity.Error, null, null));
        Assert.Contains(token, File.ReadAllText(Path.Combine(game, "logs", "latest.log")));
        Assert.Contains("keep-this-line", File.ReadAllText(session.LatestLogPath));
        foreach (var file in Directory.EnumerateFiles(session.DirectoryPath, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain("secret-", File.ReadAllText(file));
        File.AppendAllText(session.LatestLogPath, sample);
        using var zip = ZipFile.OpenRead(session.ExportZip());
        Assert.Contains(zip.Entries, e => e.Name == "crash.log");
        Assert.Contains(zip.Entries, e => e.Name == "crash-test.txt");
        Assert.Contains(zip.Entries, e => e.Name == "hs_err_pid1.log");
        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            var text = reader.ReadToEnd();
            Assert.DoesNotContain("secret-", text);
            if (entry.Name.EndsWith(".json")) using (JsonDocument.Parse(text)) { }
        }
    }
}
