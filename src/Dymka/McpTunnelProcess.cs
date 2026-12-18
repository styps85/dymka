using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Dymka;

/// <summary>Один принадлежащий панели процесс официального Secure MCP Tunnel. Не использует shell.</summary>
sealed class McpTunnelProcess : IDisposable
{
    readonly Process _process;
    readonly SafeFileHandle _job;
    readonly string _runDir;
    readonly string _healthFile;
    static readonly HttpClient Health = new(new HttpClientHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(2) };
    bool _disposed;

    McpTunnelProcess(Process process, SafeFileHandle job, string runDir)
    {
        _process = process; _job = job; _runDir = runDir;
        _healthFile = Path.Combine(runDir, "health.url");
    }

    // Не наследуем профили tunnel-client, настройки прокси, дополнительные заголовки,
    // admin keys, сброс TLS-проверок и другие параметры из окружающего окружения.
    internal static ProcessStartInfo BuildStartInfo(McpTunnelSettings settings, string endpoint, string token, string runDir)
    {
        settings.Validate();
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var u) || u.Scheme != "http" ||
            u.Host != "127.0.0.1" || u.Port is < 1024 or > 65535 ||
            u.PathAndQuery != "/mcp" || u.UserInfo.Length != 0 || u.Fragment.Length != 0)
            throw new ArgumentException("MCP endpoint должен быть локальным.");
        if (token.Length != 64 || !token.All(Uri.IsHexDigit))
            throw new ArgumentException("Некорректный ключ сеанса MCP.");

        var info = new ProcessStartInfo
        {
            FileName = settings.Executable,
            WorkingDirectory = runDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add("run");
        info.ArgumentList.Add("--config");
        info.ArgumentList.Add(Path.Combine(runDir, "tunnel.yaml"));
        info.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "windir", "SystemDrive", "ComSpec", "PATH",
            "PATHEXT", "TEMP", "TMP", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "HOMEDRIVE", "HOMEPATH",
            "ProgramFiles", "ProgramFiles(x86)", "ProgramData", "NUMBER_OF_PROCESSORS" })
        {
            if (Environment.GetEnvironmentVariable(name) is { } value) info.Environment[name] = value;
        }
        info.Environment["CONTROL_PLANE_API_KEY"] = settings.ApiKey;
        info.Environment["CONTROL_PLANE_TUNNEL_ID"] = settings.TunnelId;
        info.Environment["CONTROL_PLANE_BASE_URL"] = "https://api.openai.com";
        info.Environment["MCP_SERVER_URL"] = endpoint;
        // Текущий случайный локальный Bearer передаётся только в окружении дочернего процесса.
        info.Environment["DYMKA_MCP_AUTH"] = "Bearer " + token;
        info.Environment["MCP_EXTRA_HEADERS"] = "Authorization: env:DYMKA_MCP_AUTH";
        info.Environment["MCP_DISCOVERY_EXTRA_HEADERS"] = "Authorization: env:DYMKA_MCP_AUTH";
        info.Environment["MCP_OAUTH_DISCOVERY"] = "disabled";
        info.Environment["HEALTH_LISTEN_ADDR"] = "127.0.0.1:0";
        info.Environment["HEALTH_URL_FILE"] = Path.Combine(runDir, "health.url");
        info.Environment["ADMIN_UI_ENABLED"] = "false";
        info.Environment["LOG_LEVEL"] = "warn";
        info.Environment["LOG_HTTP_RAW_UNSAFE"] = "false";
        return info;
    }

    public static McpTunnelProcess Start(McpTunnelSettings settings, McpHttpServer server, string profileDir)
    {
        // Отдельный каталог на каждый запуск. Файлы не содержат секретов.
        string runDir = Path.Combine(profileDir, "mcp-tunnel-run", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runDir);
        Process? process = null;
        SafeFileHandle? job = null;
        try
        {
            File.WriteAllText(Path.Combine(runDir, "tunnel.yaml"), "config_version: 1\n");
            job = CreateKillJob();
            var info = BuildStartInfo(settings, server.Endpoint, server.Token, runDir);
            process = new Process { StartInfo = info };
            // Не выводим stdout/stderr клиента ни в журнал, ни в файл: они могут содержать секреты.
            process.OutputDataReceived += (_, _) => { };
            process.ErrorDataReceived += (_, _) => { };
            try
            {
                if (!process.Start()) throw new InvalidOperationException();
            }
            finally
            {
                info.Environment.Remove("CONTROL_PLANE_API_KEY");
                info.Environment.Remove("DYMKA_MCP_AUTH");
            }
            if (!AssignProcessToJobObject(job, process.Handle))
                throw new InvalidOperationException("Не удалось обеспечить автоматическую остановку туннеля.");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return new McpTunnelProcess(process, job, runDir);
        }
        catch
        {
            job?.Dispose();
            if (process != null)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                process.Dispose();
            }
            Clean(runDir);
            throw;
        }
    }

    public bool HasExited => _disposed || _process.HasExited;
    public int ExitCode => _process.ExitCode;

    internal static Uri? ReadyUri(string value)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var u) ||
            u.Scheme != "http" || u.Host != "127.0.0.1" || u.Port is < 1024 or > 65535 ||
            u.UserInfo.Length != 0 || u.PathAndQuery != "/" || u.Fragment.Length != 0)
            return null;
        return new Uri(u, "/readyz");
    }

    public async Task<bool> IsReadyAsync()
    {
        try
        {
            if (HasExited || !File.Exists(_healthFile) || new FileInfo(_healthFile).Length > 1024) return false;
            var url = ReadyUri(File.ReadAllText(_healthFile));
            if (url == null) return false;
            using var response = await Health.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            return response.IsSuccessStatusCode && !HasExited;
        }
        catch { return false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // KILL_ON_JOB_CLOSE отзывает процесс и потомков и при аварийном завершении Дымки.
        _job.Dispose();
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { }
        _process.Dispose();
        Clean(_runDir);
    }

    static void Clean(string dir)
    {
        // Удаляем только собственные известные файлы сеанса, без рекурсивных операций.
        try { File.Delete(Path.Combine(dir, "health.url")); } catch { }
        try { File.Delete(Path.Combine(dir, "tunnel.yaml")); } catch { }
        try { Directory.Delete(dir); } catch { }
    }

    // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE. Отдельный Job для одного процесса; не наследуется клиентом.
    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount,
            ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimits
    {
        public BasicLimits BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimits limits, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

    internal static async Task<bool> TestKillOnCloseAsync()
    {
        // Без реального подключения и ключей: длительный процесс с ping только на loopback.
        using var job = CreateKillJob();
        using var process = new Process { StartInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "ping.exe"),
            UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "-t", "127.0.0.1" }
        }};
        try
        {
            if (!process.Start() || !AssignProcessToJobObject(job, process.Handle)) return false;
            job.Dispose();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(timeout.Token);
            return process.HasExited;
        }
        catch { return false; }
        finally { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { } }
    }

    static SafeFileHandle CreateKillJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        var limits = new ExtendedLimits { BasicLimitInformation = new BasicLimits { LimitFlags = 0x2000 } };
        if (job.IsInvalid || !SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()))
        {
            job.Dispose();
            throw new InvalidOperationException("Windows не удалось создать защищённый процесс туннеля.");
        }
        return job;
    }
}
