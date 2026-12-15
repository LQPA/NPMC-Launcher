namespace NPMC.Launcher.App.Diagnostics;

/// <summary>只接收本次 Java 管道已脱敏的输出，不读取上次运行遗留的 latest.log。</summary>
internal sealed class LaunchOutput
{
    private readonly Queue<string> _tail = new();
    private bool _loadingMods;
    private bool _languageDownload;
    private string _last = "";
    private volatile bool _finished;

    // stdout / stderr 分别从后台线程到达。只保留有限的摘要，不逐行调度 UI。
    internal void Receive(string line)
    {
        if (_finished || string.IsNullOrWhiteSpace(line)) return;
        line = line.Trim();
        // 原版 log4j 的 XML 事件只显示消息正文。
        const string start = "<![CDATA[";
        int index = line.IndexOf(start, StringComparison.Ordinal);
        if (index >= 0)
        {
            line = line[(index + start.Length)..];
            int end = line.IndexOf("]]>", StringComparison.Ordinal);
            if (end >= 0) line = line[..end];
        }
        else if (line.StartsWith("<log4j:") || line.StartsWith("</log4j:") || line.StartsWith("]]>")) return;
        if (string.IsNullOrWhiteSpace(line)) return;

        bool Has(string word) => line.Contains(word, StringComparison.OrdinalIgnoreCase);
        bool languagePack = Has("Minecraft-Mod-Language-Modpack") || Has("汉化") || Has("i18nupdate");
        bool downloading = languagePack && (Has("Downloading") || Has("正在下载") || Has("开始下载"));
        bool synced = languagePack && (Has("Synchronized:") || Has("下载完成") || Has("Download complete"));
        bool mods = Has("Loading mods") || Has("Loading mod ") || Has("Loading tweaker")
            || Has("Loading tweak class") || Has("Calling tweak class") || Has("Mod loading")
            || (Has("Loading ") && Has(" mods:")) || Has("加载模组");

        // 不将整条命令、认证头或带查询参数的临时下载链接展示在窗口上。
        var summary = downloading ? "正在下载汉化资源包"
            : synced ? "汉化资源包已同步"
            : Has("Authorization") || Has("Cookie:") || Has("--accessToken") || Has("access_token")
              || Has("password") || Has("client_secret") || Has("https://") || Has("http://")
              || Has("Bearer ") || Has("--userProperties") || Has("clientSecret")
                ? "已隐藏含链接或认证参数的日志行"
                : line.Length > 240 ? line[..240] + "…" : line;

        lock (_tail)
        {
            if (_finished) return;
            _loadingMods |= mods || downloading || synced;
            if (downloading) _languageDownload = true;
            else if (synced || mods) _languageDownload = false;
            _last = summary;
            if (_tail.Count == 80) _tail.Dequeue();
            _tail.Enqueue(summary);
        }
    }

    internal (bool Mods, bool Download, string Last) Snapshot()
    {
        lock (_tail) return (_loadingMods, _languageDownload, _last);
    }

    internal string ReadLog()
    {
        lock (_tail) return _tail.Count == 0 ? "本次启动尚无控制台输出。" : string.Join(Environment.NewLine, _tail);
    }

    internal void Finish()
    {
        lock (_tail)
        {
            _finished = true;
            _tail.Clear();
        }
    }
}
