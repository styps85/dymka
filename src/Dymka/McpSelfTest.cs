using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;

namespace Dymka;

static class McpSelfTest
{
    // Транспорт проверяется на отдельном loopback-порту без реальных сайтов и пользовательских данных.
    public static async Task RunAsync(Action<bool, string> check)
    {
        TestTunnelSettings(check);
        check(await McpTunnelProcess.TestKillOnCloseAsync(), "Туннель: Job Object останавливает дочерний процесс при закрытии");
        int port;
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        int calls = 0;
        await using var server = await McpHttpServer.StartAsync(port, (name, args, ct) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(McpResult.Ok(new { test = name }));
        });
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        async Task<(HttpStatusCode status, string body)> Post(string json, bool auth = true, string? origin = null,
            string? host = null, string? bearer = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, server.Endpoint);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            if (auth) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer ?? server.Token);
            if (origin != null) request.Headers.TryAddWithoutValidation("Origin", origin);
            if (host != null) request.Headers.Host = host;
            using var response = await http.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        const string list = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";
        check((await Post(list, auth:false)).status == HttpStatusCode.Unauthorized, "MCP без ключа отклонён");
        check((await Post(list, bearer:Convert.ToHexString(RandomNumberGenerator.GetBytes(32)))).status == HttpStatusCode.Unauthorized,
            "MCP с чужим ключом отклонён");
        check((await Post(list, origin:"https://example.com")).status == HttpStatusCode.Forbidden, "MCP запрос из веб-страницы отклонён");
        check((await Post(list, host:"example.com")).status == HttpStatusCode.Forbidden, "MCP перепривязанный Host отклонён");
        var init = await Post("""{"jsonrpc":"2.0","id":2,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"selftest","version":"1"}}}""");
        using (var d = JsonDocument.Parse(init.body))
            check(init.status == HttpStatusCode.OK && d.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString() == "2025-11-25",
                "MCP initialize вернул согласованную версию");
        check((await Post("""{"jsonrpc":"2.0","method":"notifications/initialized"}""")).status == HttpStatusCode.Accepted,
            "MCP notification принята без тела");
        var listing = await Post(list);
        using (var d = JsonDocument.Parse(listing.body))
            check(listing.status == HttpStatusCode.OK && d.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength() == McpTools.Names.Length,
                "MCP tools/list вернул полный список инструментов");
        var tool = await Post("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"list_tabs","arguments":{}}}""");
        using (var d = JsonDocument.Parse(tool.body))
            check(tool.status == HttpStatusCode.OK && !d.RootElement.GetProperty("result").GetProperty("isError").GetBoolean() && calls == 1,
                "MCP tools/call передал допустимый вызов исполнителю");
        var bad = await Post("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"execute_javascript","arguments":{}}}""");
        using (var d = JsonDocument.Parse(bad.body))
            check(d.RootElement.TryGetProperty("error", out _) && calls == 1, "MCP произвольный инструмент отклонён");
    }

    static void TestTunnelSettings(Action<bool, string> check)
    {
        string dir = Path.Combine(Path.GetTempPath(), "Dymka-tunnel-selftest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string exe = Path.Combine(dir, "tunnel-client.exe");
        // Фиктивные значения: бинарник не запускается, обращения к OpenAI нет.
        const string api = "sk-test-Dymka-not-a-real-key";
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string nextToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        try
        {
            File.WriteAllBytes(exe, Array.Empty<byte>());
            var settings = new McpTunnelSettings
            {
                Executable = exe,
                TunnelId = "tunnel_0123456789abcdef0123456789abcdef",
                ApiKey = api
            };
            var store = new McpTunnelStore(dir);
            store.Save(settings);
            var saved = store.Load();
            check(saved?.ApiKey == api && saved?.Executable == exe && saved?.TunnelId == settings.TunnelId,
                "DPAPI: параметры и ключ восстановлены");
            check(!Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(dir, "mcp-tunnel.dpapi"))).Contains(api),
                "DPAPI: ключ отсутствует в файле открытым текстом");

            var launch = McpTunnelProcess.BuildStartInfo(settings, "http://127.0.0.1:31779/mcp", token, dir);
            var next = McpTunnelProcess.BuildStartInfo(settings, "http://127.0.0.1:31780/mcp", nextToken, dir);
            check(!launch.UseShellExecute && launch.CreateNoWindow &&
                !launch.ArgumentList.Any(a => a.Contains(api) || a.Contains(token)) &&
                launch.Environment["CONTROL_PLANE_API_KEY"] == api &&
                !launch.Environment.ContainsKey("OPENAI_ADMIN_KEY"),
                "Туннель: ключ OpenAI только в окружении дочернего процесса");
            check(launch.Environment["DYMKA_MCP_AUTH"] == "Bearer " + token &&
                launch.Environment["MCP_EXTRA_HEADERS"] == "Authorization: env:DYMKA_MCP_AUTH" &&
                launch.Environment["MCP_DISCOVERY_EXTRA_HEADERS"] == "Authorization: env:DYMKA_MCP_AUTH" &&
                next.Environment["DYMKA_MCP_AUTH"] == "Bearer " + nextToken &&
                next.Environment["MCP_SERVER_URL"] == "http://127.0.0.1:31780/mcp",
                "Туннель: автоматически передаётся новый ключ и актуальный локальный порт");
            check(McpTunnelProcess.ReadyUri("http://127.0.0.1:48921")?.AbsoluteUri ==
                "http://127.0.0.1:48921/readyz" &&
                McpTunnelProcess.ReadyUri("https://example.com/") == null &&
                McpTunnelProcess.ReadyUri("http://127.0.0.1:48921/?secret=x") == null,
                "Туннель: проверка готовности только на loopback");
            bool rejected = false;
            try { McpTunnelProcess.BuildStartInfo(settings, "https://example.com/mcp", token, dir); }
            catch (ArgumentException) { rejected = true; }
            check(rejected, "Туннель: посторонний MCP endpoint отклонён");
            store.Forget();
            check(store.Load() == null, "DPAPI: удаление сохранённых параметров");
        }
        finally
        {
            File.Delete(Path.Combine(dir, "mcp-tunnel.dpapi"));
            File.Delete(exe);
            Directory.Delete(dir);
        }
    }
}
