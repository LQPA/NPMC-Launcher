using NPMC.Launcher.Core.Accounts;

namespace NPMC.Launcher.Infrastructure.Accounts;

public enum OfflineNoticeChoice
{
    Cancel = 0,
    ContinueOnce,
    ContinueAndSuppress
}

/// <summary>Local reminder only. A saved profile is not proof of current ownership.</summary>
public sealed class OfflineNotice(string root)
{
    public const string StoreUrl = "https://www.minecraft.net/zh-hans/store/minecraft-java-bedrock-edition-pc";
    public const string Message = "未检测到微软 Minecraft 档案。已购买正版？请在账号页登录微软账号。尚未购买？建议前往官网购买正版，支持游戏开发。";
    public const string Detail = "离线账号无法加入开启正版验证的服务器。请确保你拥有游戏授权。";

    // The old .seen marker was automatic and did not record user consent.
    private readonly string _marker = Path.Combine(root, "offline-notice.dismissed");

    public bool ShouldShow(PlayerAccount? selected, AccountCatalog catalog) =>
        (selected is null || selected.Kind == AccountKind.Offline)
        && !catalog.Accounts.Any(a => a.Kind == AccountKind.Microsoft
            && Guid.TryParse(a.Uuid, out var uuid) && uuid != Guid.Empty)
        && !File.Exists(_marker);

    public bool ApplyChoice(OfflineNoticeChoice choice)
    {
        if (choice != OfflineNoticeChoice.ContinueAndSuppress)
            return choice == OfflineNoticeChoice.ContinueOnce;

        try { File.WriteAllText(_marker, "1"); }
        catch (IOException) { } // Read-only launcher directory: show again next time.
        catch (UnauthorizedAccessException) { }
        return true;
    }
}
