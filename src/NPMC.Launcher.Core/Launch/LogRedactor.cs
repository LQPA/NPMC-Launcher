using System.Text.RegularExpressions;

namespace NPMC.Launcher.Core.Launch;

/// <summary>只处理展示和诊断副本。实际启动参数保持原样。</summary>
public sealed class LogRedactor(string? accessToken = null)
{
    public static LogRedactor Default { get; } = new();

    // 覆盖命令行、Forge 参数列表、JSON、HTTP 头和表单。超时时丢弃整行。
    private static readonly Regex Credential = new(
        """(?<key>\b(?:access[_-]?token|refresh[_-]?token|identityToken|RpsTicket|device_code|user_code|token|session|(?:x[-_]|curseforge_)?api[-_ ]?key|Bearer)\b["']?(?:[ \t]*[:=,][ \t]*|[ \t]+)["']?)(?:[^\s"'\],}&]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));

    public string Clean(string text)
    {
        if (!string.IsNullOrEmpty(accessToken) && accessToken != "0")
            text = text.Replace(accessToken, "***", StringComparison.Ordinal);
        try { return Credential.Replace(text, "${key}***"); }
        catch (RegexMatchTimeoutException) { return "[已隐藏过长的诊断内容]"; }
    }
}
