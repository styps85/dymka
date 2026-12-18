using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace Dymka;

/// <summary>Явный локальный переключатель MCP. Закрытие панели отзывает доступ и останавливает принадлежащий ей туннель.</summary>
sealed class McpControlWindow : Window
{
    static McpControlWindow? _current;
    readonly MainWindow _browser;
    McpHttpServer? _server;
    McpSession? _session;
    McpTunnelProcess? _tunnel;
    readonly string _profileDir;
    readonly McpTunnelStore _tunnelStore;
    readonly DispatcherTimer _healthTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    bool _checkingHealth, _stopping;
    DateTime _tunnelStarted;
    readonly CheckBox _cloud = new() { Content = "Подключить к ChatGPT через Secure MCP Tunnel", IsChecked = false };
    readonly TextBox _exe = new() { IsReadOnly = true };
    readonly Button _browseExe = new() { Content = "Выбрать tunnel-client.exe…" };
    readonly TextBox _tunnelId = new() { MaxLength = 140 };
    readonly PasswordBox _apiKey = new() { MaxLength = 2048 };
    readonly TextBlock _savedKey = new() { Text = "Ключ не сохранён", TextWrapping = TextWrapping.Wrap };
    readonly Button _saveTunnel = new() { Content = "Сохранить параметры и ключ" };
    readonly Button _forgetTunnel = new() { Content = "Удалить сохранённый ключ" };
    readonly TextBlock _tunnelStatus = new() { Text = "Туннель отключён", TextWrapping = TextWrapping.Wrap };
    readonly StackPanel _cloudFields = new();
    readonly TextBox _hosts = new() { Text = "kad.arbitr.ru\nbankrot.fedresurs.ru\nfedresurs.ru", AcceptsReturn = true,
        Height = 96, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    readonly TextBox _folder = new() { IsReadOnly = true };
    readonly TextBox _port = new() { Text = "31779", MaxLength = 5, Width = 90, HorizontalAlignment = HorizontalAlignment.Left };
    readonly TextBox _journal = new() { IsReadOnly = true, AcceptsReturn = true, Height = 155,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock _status = new() { Text = "Отключено", FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    readonly Button _start = new() { Content = "Включить MCP", MinWidth = 140 };
    readonly Button _stop = new() { Content = "Отключить", MinWidth = 110, IsEnabled = false };
    readonly Button _copy = new() { Content = "Копировать ключ", MinWidth = 130, IsEnabled = false };
    readonly Button _share = new() { Content = "Выделить текущую вкладку", MinWidth = 180, IsEnabled = false };
    readonly Button _pick = new() { Content = "Выбрать папку…" };

    public static void Open(MainWindow owner, string profileDir)
    {
        if (owner.Incognito)
        {
            MessageBox.Show(owner, "MCP недоступен в режиме инкогнито.", "Дымка");
            return;
        }
        if (_current != null) { _current.Activate(); return; }
        _current = new McpControlWindow(owner, profileDir);
        _current.Show();
    }

    McpControlWindow(MainWindow browser, string profileDir)
    {
        _browser = browser;
        _profileDir = profileDir;
        _tunnelStore = new McpTunnelStore(profileDir);
        Owner = browser;
        Title = "ChatGPT / MCP — экспериментальный доступ";
        Width = 620; Height = 830; MinWidth = 500; MinHeight = 500;
        MaxHeight = Math.Max(500, SystemParameters.WorkArea.Height - 32);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var body = new StackPanel { Margin = new Thickness(18) };
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        void Heading(string s) => body.Children.Add(new TextBlock { Text = s, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0,12,0,4) });
        void Note(string s) => body.Children.Add(new TextBlock { Text = s, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,2,0,5) });
        void Row(params UIElement[] elements)
        {
            var row = new WrapPanel { Margin = new Thickness(0,8,0,2) };
            foreach (var e in elements)
            {
                if (e is FrameworkElement f) f.Margin = new Thickness(0,0,7,5);
                row.Children.Add(e);
            }
            body.Children.Add(row);
        }
        Note("Доступ только к выделенным вкладкам контейнера «Работа». Банк, личные вкладки, инкогнито и хранилище паролей недоступны. Клики, заполнение полей и скачивания требуют подтверждения на этом компьютере.");
        Heading("Разрешённые HTTPS-хосты (точные имена)");
        body.Children.Add(_hosts);
        Heading("Папка для скачивания");
        Note("Разрешаются только существующие подпапки внутри выбранной папки. Ничего не перезаписывается.");
        body.Children.Add(_folder);
        Row(_pick);
        Heading("Локальный порт");
        body.Children.Add(_port);
        if (App.McpPreview)
        {
            Heading("Подключение к облачному ChatGPT");
            body.Children.Add(_cloud);
            body.Children.Add(_cloudFields);
            void CloudLabel(string value) => _cloudFields.Children.Add(new TextBlock
                { Text = value, Margin = new Thickness(0,8,0,3), TextWrapping = TextWrapping.Wrap });
            CloudLabel("Официальный клиент OpenAI (скачанный с github.com/openai/tunnel-client/releases)");
            _cloudFields.Children.Add(_exe);
            _cloudFields.Children.Add(_browseExe);
            CloudLabel("ID существующего туннеля");
            _cloudFields.Children.Add(_tunnelId);
            CloudLabel("Runtime API key OpenAI — не административный ключ");
            _cloudFields.Children.Add(_apiKey);
            _cloudFields.Children.Add(_savedKey);
            var buttons = new WrapPanel { Margin = new Thickness(0,6,0,4) };
            _saveTunnel.Margin = new Thickness(0,0,7,5);
            _forgetTunnel.Margin = new Thickness(0,0,7,5);
            buttons.Children.Add(_saveTunnel);
            buttons.Children.Add(_forgetTunnel);
            _cloudFields.Children.Add(buttons);
            CloudLabel("Ключ сохраняется только по вашей кнопке, через Windows DPAPI в отдельном локальном тестовом профиле. Если ключ уже сохранён, поле можно оставить пустым. Ключ текущего сеанса MCP передаётся автоматически.");
            body.Children.Add(_tunnelStatus);
            _cloud.Checked += (_, _) => UpdateControls();
            _cloud.Unchecked += (_, _) => UpdateControls();
            _browseExe.Click += (_, _) => PickTunnelClient();
            _saveTunnel.Click += (_, _) => SaveTunnel();
            _forgetTunnel.Click += (_, _) => ForgetTunnel();
            LoadTunnel();
        }
        Row(_start, _stop);
        body.Children.Add(_status);
        Row(_copy, _share);
        Note("Локальный ключ можно копировать при ручном подключении. Для встроенного туннеля копирование не требуется. Сервер слушает только 127.0.0.1. Закрытие панели отключает доступ.");
        Heading("Журнал текущего сеанса");
        body.Children.Add(_journal);
        _pick.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Папка для файлов, скачанных через MCP" };
            if (dialog.ShowDialog(this) == true) _folder.Text = dialog.FolderName;
        };
        _start.Click += async (_, _) => await StartAsync();
        _stop.Click += async (_, _) => await StopAsync();
        _copy.Click += (_, _) =>
        {
            if (_server != null)
            {
                try { Clipboard.SetText(_server.Token); Log("Ключ скопирован по запросу пользователя."); }
                catch { Log("Не удалось скопировать ключ."); }
            }
        };
        _share.Click += (_, _) =>
        {
            try { var id = _session?.ShareActive(); if (id != null) Log("Вкладка выделена для MCP."); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Дымка"); }
        };
        _healthTimer.Tick += async (_, _) => await CheckTunnelAsync();
        UpdateControls();
        Closed += (_, _) =>
        {
            _closed = true;
            _current = null;
            _apiKey.Clear();
            // Отзыв разрешений синхронно, до остановки HTTP.
            _session?.Stop();
            _ = StopAsync();
        };
    }

    void Log(string message)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(() => Log(message))); return; }
        _journal.AppendText($"{DateTime.Now:HH:mm:ss} {message}\n");
        if (_journal.Text.Length > 24000) _journal.Text = _journal.Text[^18000..];
        _journal.ScrollToEnd();
    }

    void PickTunnelClient()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выберите официальный tunnel-client.exe",
            Filter = "Secure MCP Tunnel (tunnel-client.exe)|tunnel-client.exe",
            CheckFileExists = true, Multiselect = false
        };
        if (dialog.ShowDialog(this) == true) _exe.Text = dialog.FileName;
    }

    void LoadTunnel()
    {
        try
        {
            var saved = _tunnelStore.Load();
            if (saved == null)
            {
                string bundled = Path.Combine(AppContext.BaseDirectory, "tunnel-client.exe");
                if (File.Exists(bundled)) _exe.Text = bundled;
                return;
            }
            _exe.Text = saved.Executable;
            _tunnelId.Text = saved.TunnelId;
            _savedKey.Text = "Ключ сохранён (Windows DPAPI)";
            _cloud.IsChecked = true;
        }
        catch { _savedKey.Text = "Не удалось открыть сохранённые параметры. Введите ключ заново."; }
    }

    McpTunnelSettings ReadTunnel()
    {
        string key = _apiKey.Password.Trim();
        if (key.Length == 0)
        {
            try { key = _tunnelStore.Load()?.ApiKey ?? ""; }
            catch { throw new ArgumentException("Сохранённый ключ недоступен. Введите новый Runtime API key."); }
        }
        var settings = new McpTunnelSettings
        {
            Executable = _exe.Text,
            TunnelId = _tunnelId.Text.Trim(),
            ApiKey = key
        };
        settings.Validate();
        return settings;
    }

    void SaveTunnel()
    {
        try
        {
            _tunnelStore.Save(ReadTunnel());
            _apiKey.Clear();
            _savedKey.Text = "Ключ сохранён (Windows DPAPI)";
            Log("Параметры туннеля сохранены локально в зашифрованном виде.");
        }
        catch (ArgumentException ex) { MessageBox.Show(this, ex.Message, "Дымка"); }
        catch { MessageBox.Show(this, "Не удалось сохранить параметры в защищённом хранилище Windows.", "Дымка"); }
    }

    void ForgetTunnel()
    {
        try
        {
            _tunnelStore.Forget();
            _apiKey.Clear();
            _savedKey.Text = "Ключ не сохранён";
            Log("Сохранённые параметры туннеля удалены.");
        }
        catch { MessageBox.Show(this, "Не удалось удалить сохранённые параметры.", "Дымка"); }
    }

    bool _starting, _closed;
    void UpdateControls()
    {
        bool idle = !_starting && !_stopping && _server == null && !_closed;
        _start.IsEnabled = _hosts.IsEnabled = _port.IsEnabled = _pick.IsEnabled = idle;
        _cloud.IsEnabled = idle;
        _cloudFields.Visibility = _cloud.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        _cloudFields.IsEnabled = idle;
        bool active = !_starting && !_stopping && _server != null && !_closed;
        _stop.IsEnabled = _copy.IsEnabled = _share.IsEnabled = active;
    }

    async Task StartAsync()
    {
        if (_server != null || _starting || _stopping || _closed) return;
        _starting = true;
        UpdateControls();
        try
        {
            if (!int.TryParse(_port.Text, out int port) || port is < 1024 or > 65535)
                throw new ArgumentException("Введите порт от 1024 до 65535.");
            var tunnelSettings = App.McpPreview && _cloud.IsChecked == true ? ReadTunnel() : null;
            _status.Text = "Запуск локального MCP…";
            _session = new McpSession(_browser, this, _hosts.Text, _folder.Text, Log);
            var activeSession = _session;
            var server = await McpHttpServer.StartAsync(port, activeSession.CallAsync);
            if (_closed || !activeSession.Running || _session != activeSession)
            { await server.DisposeAsync(); return; }
            _server = server;
            _status.Text = "Локальный MCP включён: " + server.Endpoint;
            Log("Запущен локальный MCP. Секрет создан на текущий сеанс.");
            if (tunnelSettings != null)
            {
                try { _tunnel = McpTunnelProcess.Start(tunnelSettings, server, _profileDir); }
                catch { throw new InvalidOperationException("Не удалось запустить tunnel-client."); }
                _apiKey.Clear();
                _tunnelStarted = DateTime.UtcNow;
                _tunnelStatus.Text = "Туннель запущен. Проверяем готовность…";
                Log("Запущен Secure MCP Tunnel. Локальный ключ передан автоматически.");
                _healthTimer.Start();
            }
        }
        catch (ArgumentException ex)
        {
            await StopAsync();
            _status.Text = "Отключено: " + ex.Message;
        }
        catch
        {
            bool tunnelFailed = _server != null;
            await StopAsync();
            _status.Text = "Отключено: " + (tunnelFailed ?
                "не удалось запустить tunnel-client. Проверьте путь и версию клиента." :
                "не удалось открыть локальный порт. Проверьте, не запущена ли другая копия.");
        }
        finally { _starting = false; UpdateControls(); }
    }

    async Task CheckTunnelAsync()
    {
        var tunnel = _tunnel;
        if (tunnel == null || _checkingHealth || _closed) return;
        _checkingHealth = true;
        try
        {
            if (tunnel.HasExited)
            {
                int code = tunnel.ExitCode;
                await StopAsync();
                if (!_closed)
                {
                    _tunnelStatus.Text = $"Туннель завершился (код {code}). MCP отключён.";
                    Log("Процесс туннеля завершился. Разрешения отозваны.");
                }
                return;
            }
            bool ready = await tunnel.IsReadyAsync();
            if (_closed || _tunnel != tunnel) return;
            _tunnelStatus.Text = ready ? "Туннель готов (локальная проверка /readyz)." :
                DateTime.UtcNow - _tunnelStarted > TimeSpan.FromSeconds(25) ?
                    "Процесс туннеля работает, но готовность не подтверждена. Проверьте сеть, ID, ключ и версию клиента." :
                    "Туннель запущен. Проверяем готовность…";
        }
        catch { if (!_closed && _tunnel == tunnel) _tunnelStatus.Text = "Готовность туннеля не подтверждена."; }
        finally { _checkingHealth = false; }
    }

    async Task StopAsync()
    {
        if (!IsLoaded) _closed = true;
        if (_stopping) return;
        _stopping = true;
        _healthTimer.Stop();
        // Сначала отзываем разрешения и останавливаем процесс, затем закрываем HTTP.
        _session?.Stop();
        _session = null;
        var tunnel = _tunnel;
        _tunnel = null;
        tunnel?.Dispose();
        if (tunnel != null) Log("Secure MCP Tunnel остановлен.");
        var server = _server;
        _server = null;
        _status.Text = "Отключено";
        _tunnelStatus.Text = "Туннель отключён";
        UpdateControls();
        try { if (server != null) await server.DisposeAsync(); }
        catch { }
        finally { _stopping = false; UpdateControls(); }
    }

    public static bool TryRoutePdfSave(BrowserTab tab, CoreWebView2SaveAsUIShowingEventArgs e) =>
        _current?._session?.TryRoutePdfSave(tab, e) == true;

    public static bool TryRouteDownload(BrowserTab tab, CoreWebView2DownloadStartingEventArgs e, Action onCancel) =>
        _current?._session?.TryRouteDownload(tab, e, onCancel) == true;

    public static void StopAll()
    {
        if (_current == null) return;
        _current._session?.Stop();
        _current.Close();
    }
}

public partial class MainWindow
{
    void McpPanel_Click(object sender, RoutedEventArgs e)
    {
        ClosePopups();
        McpControlWindow.Open(this, _dataDir);
    }
}
