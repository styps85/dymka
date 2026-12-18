using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;

namespace Dymka;

/// <summary>Явный локальный переключатель MCP. Закрытие панели отзывает доступ, настройки и ключ не сохраняются.</summary>
sealed class McpControlWindow : Window
{
    static McpControlWindow? _current;
    readonly MainWindow _browser;
    McpHttpServer? _server;
    McpSession? _session;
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

    public static void Open(MainWindow owner)
    {
        if (owner.Incognito)
        {
            MessageBox.Show(owner, "MCP недоступен в режиме инкогнито.", "Дымка");
            return;
        }
        if (_current != null) { _current.Activate(); return; }
        _current = new McpControlWindow(owner);
        _current.Show();
    }

    McpControlWindow(MainWindow browser)
    {
        _browser = browser;
        Owner = browser;
        Title = "ChatGPT / MCP — экспериментальный доступ";
        Width = 560; Height = 690; MinWidth = 500; MinHeight = 500;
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
        Row(_start, _stop);
        body.Children.Add(_status);
        Row(_copy, _share);
        Note("Ключ необходим для подключения клиента. Не публикуйте его. Сервер слушает только 127.0.0.1. Закрытие этой панели отключает доступ.");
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
        Closed += (_, _) =>
        {
            _closed = true;
            _current = null;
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

    bool _starting, _closed;
    async Task StartAsync()
    {
        if (_server != null || _starting) return;
        _starting = true;
        _start.IsEnabled = false;
        try
        {
            if (!int.TryParse(_port.Text, out int port) || port is < 1024 or > 65535)
                throw new ArgumentException("Введите порт от 1024 до 65535.");
            _session = new McpSession(_browser, this, _hosts.Text, _folder.Text, Log);
            var activeSession = _session;
            var server = await McpHttpServer.StartAsync(port, activeSession.CallAsync);
            if (_closed || !activeSession.Running || _session != activeSession)
            { await server.DisposeAsync(); return; }
            _server = server;
            _status.Text = "Включено: " + server.Endpoint;
            _stop.IsEnabled = _copy.IsEnabled = _share.IsEnabled = true;
            _hosts.IsEnabled = _port.IsEnabled = _pick.IsEnabled = false;
            Log("Запущен локальный MCP. Секрет создан на текущий сеанс.");
        }
        catch (Exception ex)
        {
            _session?.Stop(); _session = null;
            _status.Text = "Отключено: " + (ex is ArgumentException ? ex.Message : "не удалось открыть локальный порт.");
            _start.IsEnabled = true;
        }
        finally { _starting = false; }
    }

    async Task StopAsync()
    {
        if (!IsLoaded) _closed = true;
        _session?.Stop();
        _session = null;
        var server = _server;
        _server = null;
        _stop.IsEnabled = _copy.IsEnabled = _share.IsEnabled = false;
        _status.Text = "Отключено";
        _hosts.IsEnabled = _port.IsEnabled = _pick.IsEnabled = true;
        if (server != null) try { await server.DisposeAsync(); } catch { }
        _start.IsEnabled = !_starting;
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
        McpControlWindow.Open(this);
    }
}
