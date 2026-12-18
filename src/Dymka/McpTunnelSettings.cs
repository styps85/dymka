using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Dymka;

// Отдельно от settings.json, синхронизации, хранилища паролей и журнала.
sealed class McpTunnelSettings
{
    public McpTunnelSettings() { }
    public string Executable { get; set; } = "";
    public string TunnelId { get; set; } = "";
    public string ApiKey { get; set; } = "";

    public void Validate()
    {
        if (!Path.IsPathFullyQualified(Executable) ||
            !string.Equals(Path.GetFileName(Executable), "tunnel-client.exe", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Executable))
            throw new ArgumentException("Выберите официальный tunnel-client.exe.");
        if (!Regex.IsMatch(TunnelId, @"\Atunnel_[A-Za-z0-9_-]{8,128}\z"))
            throw new ArgumentException("Укажите ID существующего туннеля (tunnel_…).");
        if (ApiKey.Length is < 12 or > 2048 || !ApiKey.StartsWith("sk-", StringComparison.Ordinal) ||
            ApiKey.StartsWith("sk-admin-", StringComparison.OrdinalIgnoreCase) ||
            ApiKey.Any(c => c < 33 || c > 126 || c == ','))
            throw new ArgumentException("Введите Runtime API key OpenAI, не административный ключ.");
    }
}

sealed class McpTunnelStore
{
    readonly string _path;
    readonly Dpapi _protector = new();

    public McpTunnelStore(string profileDir) =>
        _path = Path.Combine(profileDir, "mcp-tunnel.dpapi");

    public McpTunnelSettings? Load()
    {
        if (!File.Exists(_path)) return null;
        byte[] encrypted = File.ReadAllBytes(_path);
        byte[] plain = _protector.Unprotect(encrypted);
        try { return JsonSerializer.Deserialize<McpTunnelSettings>(plain) ?? throw new InvalidDataException(); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public void Save(McpTunnelSettings settings)
    {
        settings.Validate();
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(settings);
        string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            byte[] encrypted = _protector.Protect(plain);
            File.WriteAllBytes(temp, encrypted);
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public void Forget() => File.Delete(_path);
}
