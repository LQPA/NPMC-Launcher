using System.Globalization;
using System.Text.RegularExpressions;

namespace NPMC.Launcher.Infrastructure.Mods;

/// <summary>Forge 下载表只用于补充时间。可安装版本仍以 Maven 元数据为准。</summary>
public static class ForgeReleaseDates
{
    public static async Task<IReadOnlyDictionary<string, DateTimeOffset>> FetchAsync(
        HttpClient http, string minecraft, CancellationToken cancellationToken)
    {
        var url = $"https://files.minecraftforge.net/net/minecraftforge/forge/index_{Uri.EscapeDataString(minecraft)}.html";
        var html = await http.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
        return Parse(html);
    }

    public static IReadOnlyDictionary<string, DateTimeOffset> Parse(string html)
    {
        var dates = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var row in html.Split("</tr>"))
        {
            if (!row.Contains("download-time", StringComparison.Ordinal)) continue;

            // 同行下载链接包含完整 Maven 坐标，避免旧版分支或重定向到其他游戏版本时错配。
            var coordinate = Regex.Match(row, @"/net/minecraftforge/forge/([\w.+-]+)/forge-", RegexOptions.NonBacktracking);
            var timestamp = Regex.Match(row, @"class=""download-time""\s+title=""([^""]+)""", RegexOptions.NonBacktracking);
            if (coordinate.Success && timestamp.Success &&
                DateTimeOffset.TryParseExact(timestamp.Groups[1].Value, "yyyy-MM-dd HH:mm:ss",
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var utc))
                dates[coordinate.Groups[1].Value] = utc;
        }
        return dates;
    }
}
