using System.IO;
using System.Windows;
using System.Windows.Threading;
using ByPassMe.Services;
using Microsoft.Web.WebView2.Core;

namespace ByPassMe.Views;

/// <summary>
/// Вход в VK для Обхода — как VkLoginActivity (Android) и VKLoginView (iOS).
/// Пользователь входит на обычной странице vk.ru (работает и 2FA). Как только
/// появились куки remixsid (.vk.ru / .vk.com) и p (login.vk.ru / login.vk.com),
/// они сохраняются зашифрованными (VkLoginStore), куки WebView стираются,
/// окно закрывается с DialogResult = true.
/// </summary>
public partial class VkLoginWindow : Window
{
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromMilliseconds(1200) };
    private bool _done;
    private bool _harvesting;

    public VkLoginWindow()
    {
        InitializeComponent();
        _poll.Tick += async (_, _) => await TryHarvestAsync();
        Loaded += OnLoaded;
        Closed += (_, _) =>
        {
            _poll.Stop();
            ClearSession();
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            // Отдельный профиль WebView2 — не смешивается с окном капчи.
            var dataDir = Path.Combine(
                Path.GetDirectoryName(SettingsStore.Instance.SettingsFilePath) ?? Path.GetTempPath(),
                "VkLoginWebView");
            var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
            await WebView.EnsureCoreWebView2Async(env);
            var core = WebView.CoreWebView2!;
            core.CookieManager.DeleteAllCookies(); // чистый лист: без прошлой сессии
            core.NavigationCompleted += async (_, _) => await TryHarvestAsync();
            core.Navigate("https://vk.ru/");
            _poll.Start();
        }
        catch (Exception ex)
        {
            AppLogger.Instance.BypassErr($"[VK] Окно входа: {ex.Message}");
            StatusText.Text = "Не удалось открыть страницу входа (нужен Microsoft Edge WebView2).";
        }
    }

    private async Task<string?> CookieValueAsync(string url, string name)
    {
        var core = WebView.CoreWebView2;
        if (core == null) return null;
        var list = await core.CookieManager.GetCookiesAsync(url);
        return list.FirstOrDefault(c => c.Name == name && !string.IsNullOrEmpty(c.Value))?.Value;
    }

    /// <summary>Куки появляются после полного входа (и 2FA) — проверяем раз в 1,2 с.</summary>
    private async Task TryHarvestAsync()
    {
        if (_done || _harvesting) return;
        _harvesting = true;
        try
        {
            var remixsid = await CookieValueAsync("https://vk.ru/", "remixsid")
                           ?? await CookieValueAsync("https://vk.com/", "remixsid");
            var p = await CookieValueAsync("https://login.vk.ru/", "p")
                    ?? await CookieValueAsync("https://login.vk.com/", "p");
            if (remixsid == null || p == null)
            {
                StatusText.Text = "Войдите в аккаунт VK — окно закроется само.";
                return;
            }

            _done = true;
            _poll.Stop();
            StatusText.Text = "Вход выполнен ✓";
            var saved = VkLoginStore.Instance.Save($"remixsid={remixsid}; p={p}");
            if (saved) AppLogger.Instance.Bypass("[VK] Вход в аккаунт VK сохранён");
            DialogResult = saved; // закрывает окно
        }
        catch (Exception ex)
        {
            AppLogger.Instance.BypassDbg($"[VK] Проверка входа: {ex.Message}");
        }
        finally
        {
            _harvesting = false;
        }
    }

    /// <summary>Сессию VK в WebView не держим: куки уже сохранены зашифрованными.</summary>
    private void ClearSession()
    {
        try { WebView.CoreWebView2?.CookieManager.DeleteAllCookies(); }
        catch { /* ignore */ }
    }
}
