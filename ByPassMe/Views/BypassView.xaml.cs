using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ByPassMe.Helpers;
using ByPassMe.Models;
using ByPassMe.Services;

namespace ByPassMe.Views;

public partial class BypassView : UserControl
{
    private readonly ObservableCollection<ServerRow> _serverRows = [];
    private readonly DispatcherTimer _dotsTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private int _dotFrame;
    private bool _initialized;
    private int _selectedServer;

    public BypassView()
    {
        _dotsTimer.Tick += (_, _) => { _dotFrame++; UpdateButton(); };

        InitializeComponent();

        ServerCardContent.SizeChanged += (_, _) => UpdateServerCardClip();
        ServerList.ItemsSource = _serverRows;

        ThemeManager.Instance.Changed += () => Dispatcher.Invoke(UpdateUi);
        Loaded += OnLoaded;
        Unloaded += (_, _) => FlushPendingSave();

        SubscriptionChecker.Instance.Changed += OnSubscriptionChanged;
        BypassServerManager.Instance.Changed += OnServersChanged;
        BypassManager.Instance.Changed += OnBypassChanged;
        SettingsStore.Instance.Changed += OnSettingsChanged;
        VkLoginStore.Instance.Changed += () => Dispatcher.Invoke(UpdateUi);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        BypassServerManager.Instance.LoadCached();

        var store = SettingsStore.Instance;
        VkLoginStore.Instance.Refresh();

        WorkersSlider.Value = VkUrlHelper.RoundToGroup(store.WorkersPerHash);
        WorkersLabel.Text = ((int)WorkersSlider.Value).ToString();
        _selectedServer = store.BypassServerIndex;

        if (!_initialized)
        {
            _initialized = true;

            if (store.HasBypassAccess
                && !string.IsNullOrEmpty(store.VpnUuid)
                && BypassServerManager.Instance.Servers.Count == 0)
                await RefreshServersAsync();
            else if (store.HasBypassAccess
                     && store.HasOfflineBypassCache
                     && BypassServerManager.Instance.Servers.Count == 0)
                BypassServerManager.Instance.LoadCached();
        }

        if (store.HasBypassAccess)
            RefreshServers();
        StatusBanner.Status = SubscriptionChecker.Instance.Status;
        StatusBanner.DaysLeft = SubscriptionChecker.Instance.DaysLeft;
        UpdateUi();
    }

    private void OnSubscriptionChanged() => Dispatcher.Invoke(() =>
    {
        StatusBanner.Status = SubscriptionChecker.Instance.Status;
        StatusBanner.DaysLeft = SubscriptionChecker.Instance.DaysLeft;
        UpdateUi();
    });

    private void OnServersChanged() => Dispatcher.Invoke(() =>
    {
        RefreshServers();
        UpdateUi();
    });
    private void OnBypassChanged() => Dispatcher.Invoke(UpdateUi);
    private void OnSettingsChanged() => Dispatcher.Invoke(UpdateUi);

    private void RefreshServers()
    {
        var servers = BypassServerManager.Instance.Servers;
        _serverRows.Clear();

        if (servers.Count == 0)
        {
            ServersEmptyText.Visibility = Visibility.Visible;
            ServerList.Visibility = Visibility.Collapsed;
            ServersEmptyText.Text = SettingsStore.Instance.HasActiveSession
                ? "Список пуст · нажмите ↻ для загрузки"
                : "Сначала введите ссылку подписки (🔑)";
            return;
        }

        ServersEmptyText.Visibility = Visibility.Collapsed;
        ServerList.Visibility = Visibility.Visible;

        if (_selectedServer >= servers.Count)
            _selectedServer = BypassServerManager.Instance.DefaultServerIndex(servers.ToList());

        for (var i = 0; i < servers.Count; i++)
        {
            var s = servers[i];
            _serverRows.Add(new ServerRow
            {
                FlagImage = CountryFlagHelper.ResolveFlagImage(s.Id, s.Name),
                Country = CountryFlagHelper.ResolveCountryName(s.Name)
            });
        }

        ServerList.SelectedIndex = _selectedServer;
        if (ServerList.SelectedIndex >= 0)
            ServerList.ScrollIntoView(ServerList.SelectedItem);
    }

    private void OnServerSelected(object sender, SelectionChangedEventArgs e)
    {
        if (ServerList.SelectedIndex < 0 || BypassManager.Instance.IsRunning) return;
        _selectedServer = ServerList.SelectedIndex;
        SettingsStore.Instance.SaveBypassServerIndex(_selectedServer);
        ScheduleSave();
        UpdateUi();
    }

    /// <summary>«Войти в VK» / «Выйти» в строке «VK звонок».</summary>
    private void OnVkLoginClick(object sender, RoutedEventArgs e)
    {
        if (BypassManager.Instance.IsRunning) return;
        if (VkLoginStore.Instance.IsOk)
            VkLoginStore.Instance.Logout();
        else
            ShowVkLogin();
    }

    /// <summary>Окно входа в VK; true — вход сохранён.</summary>
    private bool ShowVkLogin()
    {
        var win = new VkLoginWindow { Owner = Window.GetWindow(this) };
        var ok = win.ShowDialog() == true;
        VkLoginStore.Instance.Refresh();
        UpdateUi();
        return ok;
    }

    /// <summary>Сервер под кругом: флаг и имя (как на телефонах).</summary>
    private void ShowCurrentServer(bool visible)
    {
        var servers = BypassServerManager.Instance.Servers;
        if (!visible || _selectedServer < 0 || _selectedServer >= servers.Count)
        {
            OrbServerPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var s = servers[_selectedServer];
        OrbServerName.Text = CountryFlagHelper.ResolveCountryName(s.Name);
        OrbServerFlag.Source = CountryFlagHelper.ResolveFlagImage(s.Id, s.Name);
        OrbServerPanel.Visibility = Visibility.Visible;
    }

    private void OnWorkersChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (WorkersSlider == null || WorkersLabel == null)
            return;

        var snapped = VkUrlHelper.RoundToGroup((int)Math.Round(e.NewValue));
        if (Math.Abs(WorkersSlider.Value - snapped) > 0.01)
        {
            WorkersSlider.Value = snapped;
            return;
        }

        WorkersLabel.Text = snapped.ToString();
        if (!IsLoaded)
            return;
        ScheduleSave();
        UpdateUi();
    }

    private DispatcherTimer? _saveTimer;
    private void ScheduleSave()
    {
        _saveTimer?.Stop();
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            FlushPendingSave();
        };
        _saveTimer.Start();
    }

    public void FlushPendingSave()
    {
        _saveTimer?.Stop();

        if (WorkersSlider == null)
            return;

        // Ссылку звонка пользователь не вводит — её создаёт клиент (VkLoginStore.AutoLink).
        var servers = BypassServerManager.Instance.Servers;
        var peer = _selectedServer < servers.Count ? servers[_selectedServer].Host : SettingsStore.Instance.Peer;
        SettingsStore.Instance.SaveBypass(peer, "", (int)WorkersSlider.Value);
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await RefreshServersAsync();

    private async void OnUpgradeRefresh(object sender, RoutedEventArgs e)
    {
        UpgradeRefreshBtn.IsEnabled = false;
        try
        {
            await SubscriptionChecker.Instance.RefreshAsync();
        }
        finally
        {
            UpgradeRefreshBtn.IsEnabled = true;
            UpdateUi();
        }
    }

    private void OnOpenBot(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "https://t.me/ByPassMeVPN_bot",
                UseShellExecute = true,
            });
        }
        catch
        {
            MessageBox.Show("Не удалось открыть Telegram.", "ByPassMe",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task RefreshServersAsync()
    {
        RefreshBtn.IsEnabled = false;
        var result = await BypassServerManager.Instance.FetchServersAsync();
        RefreshBtn.IsEnabled = true;
        UpdateUi();
        MessageBox.Show(MessageForFetch(result), "ByPassMe", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static string MessageForFetch(FetchResult result) => result switch
    {
        FetchResult.Success => "Список серверов обновлён",
        FetchResult.MissingHubToken => "Нет токена серверов — пересоберите установщик",
        FetchResult.NoAccess => "Нет доступа к обходу · проверьте подписку",
        FetchResult.NotFound => "Подписка не найдена",
        FetchResult.NoSubscription => "Сначала введите ссылку подписки",
        _ => "Не удалось загрузить · используется кэш"
    };

    private void OnShowSubscription(object sender, RoutedEventArgs e)
    {
        var dlg = new SubscriptionDialog { Owner = Window.GetWindow(this) };
        dlg.ShowDialog();
    }

    /// <summary>
    /// «Подключаться автоматически» (Настройки): как кнопка «Подключить», но
    /// без окон с ошибками и с ожиданием списка серверов (до 30 с).
    /// </summary>
    public async Task AutoConnectAsync()
    {
        var bypass = BypassManager.Instance;
        if (bypass.IsRunning || !SettingsStore.Instance.HasBypassAccess) return;
        for (var i = 0; i < 60 && BypassServerManager.Instance.Servers.Count == 0; i++)
            await Task.Delay(500);
        var servers = BypassServerManager.Instance.Servers;
        if (servers.Count == 0)
        {
            AppLogger.Instance.BypassErr("Автоподключение: список серверов пуст");
            return;
        }
        if (!VkLoginStore.Instance.IsOk)
        {
            AppLogger.Instance.BypassErr("Автоподключение: нет входа в VK");
            return;
        }
        var server = servers[Math.Clamp(_selectedServer, 0, servers.Count - 1)];
        AppLogger.Instance.Bypass($"Автоподключение: {server.Name}");
        await bypass.StartAsync(server.RawPeerList, "", (int)WorkersSlider.Value);
    }

    private async void OnToggleConnect(object sender, RoutedEventArgs e)
    {
        var bypass = BypassManager.Instance;
        if (bypass.IsRunning)
        {
            bypass.Stop();
            return;
        }

        var servers = BypassServerManager.Instance.Servers;
        if (servers.Count == 0)
        {
            MessageBox.Show("Список серверов пуст. Нажмите ↻ для загрузки.", "ByPassMe",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_selectedServer >= servers.Count) return;

        // Без входа в VK звонки не пускают — сначала вход, затем сразу подключение.
        VkLoginStore.Instance.Refresh();
        if (!VkLoginStore.Instance.IsOk && !ShowVkLogin())
            return;

        var server = servers[_selectedServer];
        var password = string.IsNullOrEmpty(SettingsStore.Instance.ConnectionPassword)
            ? "ByPassMe" : SettingsStore.Instance.ConnectionPassword;

        SettingsStore.Instance.SaveBypass(server.Host, "", (int)WorkersSlider.Value);
        SettingsStore.Instance.SaveConnectionPassword(password);

        // Ссылки нет: звонок создаёт (и запоминает) клиент от аккаунта VK.
        await bypass.StartAsync(server.RawPeerList, "", (int)WorkersSlider.Value);
    }

    private void UpdateUi()
    {
        if (!IsLoaded || ConnectBtn == null)
            return;

        var hasBypass = SettingsStore.Instance.HasBypassAccess;
        if (UpgradePanel != null && BypassMainContent != null)
        {
            UpgradePanel.Visibility = hasBypass ? Visibility.Collapsed : Visibility.Visible;
            BypassMainContent.Visibility = hasBypass ? Visibility.Visible : Visibility.Collapsed;
        }

        if (!hasBypass)
        {
            if (BypassManager.Instance.IsRunning)
                BypassManager.Instance.Stop();
            return;
        }

        var bypass = BypassManager.Instance;
        var isConnected = bypass.IsRunning && bypass.IsReady;

        if (isConnected)
        {
            OrbOuter.Fill = (Brush)FindResource("OrbOuterBrush")!;
            OrbMiddle.Fill = (Brush)FindResource("OrbMiddleBrush")!;
            OrbInner.Fill = (Brush)FindResource("PrimaryBrush")!;
            OrbText.Text = "ON";
            ShowCurrentServer(true);
            OrbText.Foreground = (Brush)FindResource("OnPrimaryBrush")!;
            ConnectBtn.Background = (Brush)FindResource("ErrorBrush")!;
            if (!ConnectionStatsService.Bypass.IsActive)
                ConnectionStatsService.Bypass.Start();
        }
        else if (bypass.IsRunning)
        {
            OrbOuter.Fill = (Brush)FindResource("OrbOuterBrush")!;
            OrbMiddle.Fill = (Brush)FindResource("OrbMiddleBrush")!;
            OrbInner.Fill = (Brush)FindResource("PrimaryBrush")!;
            OrbText.Text = "…";
            ShowCurrentServer(true);
            OrbText.Foreground = (Brush)FindResource("OnPrimaryBrush")!;
            _dotsTimer.Start();
        }
        else
        {
            _dotsTimer.Stop();
            OrbOuter.Fill = (Brush)FindResource("OrbOuterBrush")!;
            OrbMiddle.Fill = (Brush)FindResource("OrbMiddleBrush")!;
            OrbInner.Fill = (Brush)FindResource("OrbOffBrush")!;
            OrbText.Text = "OFF";
            ShowCurrentServer(false);
            OrbText.Foreground = (Brush)FindResource("TextSecondaryBrush")!;
            ConnectBtn.Background = (Brush)FindResource("PrimaryBrush")!;
        }

        UpdateButton();
        UpdateKeyButton();

        var canConnect = BypassServerManager.Instance.Servers.Count > 0
            && bypass.CooldownSeconds == 0;
        ConnectBtn.IsEnabled = bypass.IsRunning || canConnect;

        UpdateVkLoginRow();
        WorkersSlider.IsEnabled = !bypass.IsRunning;
        ServerList.IsEnabled = !bypass.IsRunning;
    }

    /// <summary>Строка «VK звонок»: состояние входа и кнопка.</summary>
    private void UpdateVkLoginRow()
    {
        var vk = VkLoginStore.Instance;
        VkLoginIcon.Text = vk.IsOk ? "✓" : "!";
        VkLoginIcon.Foreground = (Brush)FindResource(vk.IsOk ? "SuccessBrush" : "WarningBrush")!;
        VkLoginText.Text = vk.IsRejected ? "VK не принял вход — войдите заново"
            : vk.IsLoggedIn ? "Вход выполнен · подключается автоматически"
            : "Войдите в аккаунт VK";
        VkLoginBtn.Content = vk.IsOk ? "Выйти" : "Войти в VK";
        VkLoginBtn.Style = (Style)FindResource(vk.IsOk ? "VkLogoutButton" : "PrimaryButton")!;
        VkLoginBtn.IsEnabled = !BypassManager.Instance.IsRunning;
    }

    private void UpdateButton()
    {
        if (ConnectBtn == null)
            return;

        var bypass = BypassManager.Instance;
        var dots = new[] { "", ".", "..", "..." }[_dotFrame % 4];

        ConnectBtn.Content = bypass.IsRunning && bypass.IsReady ? "Остановить"
            : bypass.IsRunning ? $"Подключение{dots}"
            : bypass.CooldownSeconds > 0 ? $"Подождите ({bypass.CooldownSeconds})"
            : "Подключить";
    }

    private void UpdateKeyButton()
    {
        KeyBtn.Foreground = SettingsStore.Instance.HasActiveSession
            ? (Brush)FindResource("PrimaryBrush")!
            : (Brush)FindResource("ErrorBrush")!;
    }

    private void UpdateServerCardClip()
    {
        if (ServerCardContent == null)
            return;
        if (ServerCardContent.ActualWidth <= 0 || ServerCardContent.ActualHeight <= 0)
            return;

        ServerCardContent.Clip = new RectangleGeometry(
            new Rect(0, 0, ServerCardContent.ActualWidth, ServerCardContent.ActualHeight), 28, 28);
    }

    private sealed class ServerRow
    {
        public ImageSource FlagImage { get; init; } = null!;
        public string Country { get; init; } = "";
    }
}
