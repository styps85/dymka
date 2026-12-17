using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Dymka;

static class McpSelfTest
{
    // Транспорт проверяется на отдельном loopback-порту без реальных сайтов и пользовательских данных.
    public static async Task RunAsync(Action<bool, string> check)
    {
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
            string? host = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, server.Endpoint);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            if (auth) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", server.Token);
            if (origin != null) request.Headers.TryAddWithoutValidation("Origin", origin);
            if (host != null) request.Headers.Host = host;
            using var response = await http.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        const string list = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";
        check((await Post(list, auth:false)).status == HttpStatusCode.Unauthorized, "MCP без ключа отклонён");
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
}
