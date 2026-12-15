using System.Text;
using NPMC.Launcher.Infrastructure.Accounts;

namespace NPMC.Launcher.Infrastructure.CurseForge;

public sealed class CurseForgeKeyStore(string directory)
{
    private const string Prefix = "dpapi:v1:";
    private readonly string _path = Path.Combine(directory, "curseforge.key");
    public static CurseForgeKeyStore Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NPMC-Launcher"));

    public void Save(string key)
    {
        var encrypted = WindowsDpapi.Protect(Encoding.UTF8.GetBytes(key));
        Directory.CreateDirectory(directory);
        var temp = _path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, Prefix + Convert.ToBase64String(encrypted));
            File.Move(temp, _path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public string? Load()
    {
        if (!File.Exists(_path)) return null;
        var stored = File.ReadAllText(_path);
        if (stored.StartsWith(Prefix, StringComparison.Ordinal))
            return Encoding.UTF8.GetString(WindowsDpapi.Unprotect(
                Convert.FromBase64String(stored[Prefix.Length..])));
        if (stored.StartsWith("dpapi:", StringComparison.Ordinal))
            throw new InvalidDataException("不支持的密钥格式");
        if (!CurseForgeClient.TryNormalizeApiKey(stored, out var key, out var error) || key is null)
            throw new InvalidDataException(error);
        Save(key);
        return key;
    }
}
