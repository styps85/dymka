using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using Dymka.Core;

namespace Dymka;

public partial class App : Application
{
    static string _logPath = "";
    public static bool McpPreview { get; private set; }

    public static string VersionText
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v == null ? "1.0" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    public static void Log(string message)
    {
        try
        {
            if (_logPath.Length == 0) return;
            var fi = new FileInfo(_logPath);
            if (fi.Exists && fi.Length > 512 * 1024) fi.Delete();
            File.AppendAllText(_logPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch (Exception ex)
        {
            // папка данных недоступна для записи - пишем во временную папку Windows, чтобы было что разбирать
            LastWriteError = ex.Message;
            try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "Dymka-log.txt"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}"); }
            catch { }
        }
    }

    /// <summary>Старые версии писали в журнал адреса сайтов из окна инкогнито - такие строки удаляем.</summary>
    static void ScrubIncognitoLines(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var lines = File.ReadAllLines(path);
            var keep = lines.Where(l => !l.Contains("[incognito]") && !l.Contains("[" + Dymka.MainWindow.IncognitoId + "]")).ToArray();
            if (keep.Length != lines.Length) File.WriteAllLines(path, keep);
        }
        catch { }
    }

    /// <summary>Последняя ошибка записи в папку данных (пусто - запись работает).</summary>
    public static string LastWriteError { get; private set; } = "";

    /// <summary>Проверяет, что в папку данных можно писать; возвращает текст ошибки или пусто.</summary>
    public static string CheckDataFolderWritable(string dataDir)
    {
        try
        {
            var probe = Path.Combine(dataDir, "write-test.tmp");
            File.WriteAllText(probe, DateTime.Now.ToString("O"));
            File.Delete(probe);
            return "";
        }
        catch (Exception ex)
        {
            LastWriteError = ex.Message;
            return ex.Message;
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        string? selfTest = null, dataDir = null, url = null, memTest = null;
        var args = e.Args;
        if (args.Length == 2 && args[0] == "--mcp-selftest")
        {
            _ = RunMcpSelfTestAsync(args[1]);
            return;
        }
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--selftest" && i + 1 < args.Length) selfTest = args[++i];
            else if (args[i] == "--data" && i + 1 < args.Length) dataDir = args[++i];
            else if (args[i] == "--memtest" && i + 1 < args.Length) memTest = args[++i];
            else if (!args[i].StartsWith("--")) url = args[i];
        }

        // Тестовая сборка не касается рабочего профиля и установленной версии.
        McpPreview = args.Contains("--mcp-preview");
        if (McpPreview) dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dymka-McpPreview");
        dataDir ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dymka");
        Directory.CreateDirectory(dataDir);
        _logPath = Path.Combine(dataDir, "log.txt");
        ScrubIncognitoLines(_logPath);

        if (!McpPreview && args.Contains("--uninstall"))
        {
            var (i, wipe) = Dialogs.Show(null, "Удалить «Дымку»?",
                "Будут удалены программа, ярлыки и запись в списке приложений Windows. Настройки, пароли, карточки и плитки " +
                "останутся в папке данных, если не отметить пункт ниже:\n" + dataDir,
                new[] { "Удалить", "Отмена" }, defaultIndex: 1, checkbox: "Удалить и данные браузера (пароли, карточки, настройки)");
            if (i == 0) AppInstall.Uninstall(dataDir, wipe);
            Shutdown();
            return;
        }
        // запущена старая копия (из «Загрузок», Program Files), а установлена такая же или новее - открываем установленную
        if (!McpPreview && selfTest == null && memTest == null && AppInstall.ShouldForward(out var installedVersion))
        {
            Log($"Запущена копия {VersionText} из {Environment.ProcessPath}; установлена версия {installedVersion} - открываю её");
            try
            {
                AppInstall.Forward(args.ToArray());
                Shutdown();
                return;
            }
            catch (Exception ex) { Log("Не удалось открыть установленную копию: " + ex.Message); }
        }

        DispatcherUnhandledException += OnUnhandled;
        // ошибки вне окна (фоновые потоки, обратные вызовы движка) - иначе браузер закрывается молча
        AppDomain.CurrentDomain.UnhandledException += (_, ev) =>
            Log("Аварийное завершение: " + ev.ExceptionObject);
        if (selfTest == null && memTest == null)
            CrashDiagnostics.Start(Path.Combine(dataDir, "running.flag"));
        Log($"Запуск Дымки {VersionText}, движок {EngineVersionSafe()}, папка данных {dataDir}, процесс {Environment.ProcessId}, файл {Environment.ProcessPath}");
        DataWriteError = CheckDataFolderWritable(dataDir);
        if (DataWriteError.Length > 0) Log("Папка данных недоступна для записи: " + DataWriteError);
        TaskScheduler.UnobservedTaskException += (_, ev) => { Log("Фоновая ошибка: " + ev.Exception); ev.SetObserved(); };

        var settings = AppSettings.Load(Path.Combine(dataDir, "settings.json"));
        ThemeManager.Apply(settings.Theme);
        Shared.Vault = new Vault(Path.Combine(dataDir, "vault.dat"), new Dpapi());
        // заблокировали Windows - закрываем хранилище с главным паролем
        Microsoft.Win32.SystemEvents.SessionSwitch += (_, ev) =>
        {
            if (ev.Reason is Microsoft.Win32.SessionSwitchReason.SessionLock or Microsoft.Win32.SessionSwitchReason.ConsoleDisconnect)
                Dispatcher.BeginInvoke(new Action(() => Shared.Vault.Lock()));
        };
        if (url != null && File.Exists(url)) url = new Uri(Path.GetFullPath(url)).AbsoluteUri;

        var w = new MainWindow(settings, dataDir, selfTest, url) { MemTestFile = memTest };
        MainWindow = w;
        w.Show();
    }

    async Task RunMcpSelfTestAsync(string report)
    {
        var lines = new List<string>();
        int failures = 0;
        try
        {
            await McpSelfTest.RunAsync((ok, what) =>
            {
                lines.Add((ok ? "OK " : "FAIL ") + what);
                if (!ok) failures++;
            });
        }
        catch (Exception ex) { failures++; lines.Add(ex.ToString()); }
        lines.Add(failures == 0 ? "MCP SELFTEST OK" : "MCP SELFTEST FAILED");
        try { File.WriteAllLines(report, lines); } catch { failures++; }
        Shutdown(failures == 0 ? 0 : 1);
    }

    /// <summary>Ошибка записи в папку данных при запуске (пусто - всё в порядке).</summary>
    public static string DataWriteError { get; private set; } = "";

    static string EngineVersionSafe()
    {
        try { return Microsoft.Web.WebView2.Core.CoreWebView2Environment.GetAvailableBrowserVersionString(); }
        catch { return "?"; }
    }

    /// <summary>Windows завершает работу или пользователь выходит из системы - окна закрываются без вопросов.</summary>
    public static bool SessionEnding { get; private set; }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        SessionEnding = true;
        Log("Выход из Windows - браузер закрывается");
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log("Выход из браузера");
        CrashDiagnostics.Stop();
        base.OnExit(e);
    }

    void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log("Ошибка: " + e.Exception);
        e.Handled = true;
        if (Environment.GetCommandLineArgs().Contains("--selftest"))
        {
            SelfTest.Fail(e.Exception);
            return;
        }
        try
        {
            Dialogs.Show(MainWindow, "Что-то пошло не так",
                "Браузер продолжит работу. Подробности записаны в журнал log.txt в папке данных браузера.\n\n" + e.Exception.Message,
                new[] { "Понятно" });
        }
        catch { }
    }
}
