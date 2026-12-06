using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ByPassMe.Services;

/// <summary>
/// Вход в VK для Обхода (с 02.12.2026 VK не пускает в звонки анонимно) —
/// как Android VkLoginStore / iOS VKLoginStore.
///
/// Куки сессии «remixsid=…; p=…» шифруются DPAPI (текущий пользователь Windows)
/// и лежат рядом с settings.json. Клиенту передаются через переменную
/// окружения BPM_VK_COOKIE (не в командной строке). Там же — метка «VK не
/// принял вход» и хеш звонка, который клиент создал сам (VK_CALL_LINK).
/// </summary>
public sealed class VkLoginStore
{
    public static VkLoginStore Instance { get; } = new();

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ByPassMe.VkLogin.v1");

    private readonly string _dir;
    private readonly object _lock = new();

    private VkLoginStore()
    {
        _dir = Path.GetDirectoryName(SettingsStore.Instance.SettingsFilePath)
               ?? AppContext.BaseDirectory;
        Refresh();
    }

    private string LoginPath => Path.Combine(_dir, "vk_login.bin");
    private string RejectedPath => Path.Combine(_dir, "vk_login_rejected");
    private string AutoLinkPath => Path.Combine(_dir, "vk_auto_link");

    public bool IsLoggedIn { get; private set; }
    public bool IsRejected { get; private set; }
    public bool IsOk => IsLoggedIn && !IsRejected;

    public event Action? Changed;

    public void Refresh()
    {
        lock (_lock)
        {
            IsLoggedIn = LoadCookie() != null;
            IsRejected = IsLoggedIn && File.Exists(RejectedPath);
        }
        Changed?.Invoke();
    }

    public bool Save(string cookieHeader)
    {
        try
        {
            var json = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["cookie"] = cookieHeader,
                ["saved_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            });
            var enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(json), Entropy, DataProtectionScope.CurrentUser);
            lock (_lock)
            {
                Directory.CreateDirectory(_dir);
                var tmp = LoginPath + ".tmp";
                File.WriteAllBytes(tmp, enc);
                File.Move(tmp, LoginPath, overwrite: true);
                TryDelete(RejectedPath);
            }
            Refresh();
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Instance.BypassErr($"[VK] Не удалось сохранить вход: {ex.Message}");
            return false;
        }
    }

    /// <summary>«remixsid=…; p=…» или null, если входа нет.</summary>
    public string? LoadCookie()
    {
        try
        {
            if (!File.Exists(LoginPath)) return null;
            var raw = ProtectedData.Unprotect(File.ReadAllBytes(LoginPath), Entropy, DataProtectionScope.CurrentUser);
            using var doc = JsonDocument.Parse(raw);
            var cookie = doc.RootElement.TryGetProperty("cookie", out var c) ? c.GetString() : null;
            return !string.IsNullOrEmpty(cookie) && cookie.Contains("remixsid=") ? cookie : null;
        }
        catch
        {
            return null;
        }
    }

    public void Logout()
    {
        lock (_lock)
        {
            TryDelete(LoginPath);
            TryDelete(RejectedPath);
            TryDelete(AutoLinkPath);
        }
        AppLogger.Instance.Bypass("[VK] Выход из аккаунта VK");
        Refresh();
    }

    /// <summary>Клиент напечатал VK_COOKIE_REJECTED — просим войти заново.</summary>
    public void MarkRejected()
    {
        try { File.WriteAllText(RejectedPath, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString()); }
        catch { /* ignore */ }
        Refresh();
    }

    /// <summary>Хеш звонка, созданного клиентом (пусто — ещё не создавал).</summary>
    public string AutoLink
    {
        get
        {
            try { return File.Exists(AutoLinkPath) ? File.ReadAllText(AutoLinkPath).Trim() : ""; }
            catch { return ""; }
        }
    }

    public void SaveAutoLink(string hash)
    {
        hash = hash.Trim();
        if (hash.Length == 0 || hash.Any(ch => char.IsWhiteSpace(ch) || ch == '|')) return;
        try { File.WriteAllText(AutoLinkPath, hash); }
        catch { /* ignore */ }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* ignore */ }
    }
}
