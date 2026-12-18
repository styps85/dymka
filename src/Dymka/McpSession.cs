using System.IO;
using System.Text.Json;
using System.Windows;
using Dymka.Core;
using Microsoft.Web.WebView2.Core;

namespace Dymka;

/// <summary>Сеанс доступа к явно выделенным рабочим вкладкам. Всё обращение к WebView2 — на WPF Dispatcher.</summary>
sealed class McpSession
{
    readonly MainWindow _owner;
    readonly Window _panel;
    readonly HashSet<string> _hosts;
    readonly string? _root;
    readonly Action<string> _log;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly CancellationTokenSource _stop = new();
    readonly Dictionary<string, BrowserTab> _tabs = new();
    readonly Dictionary<string, Snapshot> _snapshots = new();
    readonly Dictionary<string, DownloadJob> _downloads = new();

    sealed record Snapshot(string Url, string Token, JsonElement[] Elements);
    sealed class DownloadJob
    {
        public string Id = Guid.NewGuid().ToString("N");
        public required BrowserTab Tab;
        public required string Folder;
        public DateTime Deadline = DateTime.UtcNow.AddSeconds(35);
        public string State = "waiting";
        public string? Path, Stage, FileName, Error;
        // Только для явно подтверждённого сохранения уже открытого PDF.
        public string? PdfSource;
        public long? Bytes;
        public CoreWebView2DownloadOperation? Operation;
    }

    public McpSession(MainWindow owner, Window panel, string hosts, string? root, Action<string> log)
    {
        _owner = owner; _panel = panel; _log = log;
        _hosts = hosts.Split(new[] { '\r', '\n', ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(h => h.Trim().ToLowerInvariant()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_hosts.Count is < 1 or > 40 || _hosts.Any(h => Uri.CheckHostName(h) != UriHostNameType.Dns ||
            h.Contains('*') || !h.Contains('.') || h.EndsWith('.')))
            throw new ArgumentException("Укажите 1–40 точных имён HTTPS-хостов без схемы, порта или подстановочных знаков.");
        if (!string.IsNullOrWhiteSpace(root))
        {
            _root = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(root));
            CheckDirectory(_root);
        }
    }

    public bool Running => !_stop.IsCancellationRequested;
    public void Stop()
    {
        if (!Running) return;
        _stop.Cancel();
        foreach (var job in _downloads.Values.Where(j => j.State is "waiting" or "downloading"))
        {
            job.State = "cancelled";
            try { job.Operation?.Cancel(); } catch { }
            CleanStage(job);
        }
        _tabs.Clear();
        _snapshots.Clear();
        _log("Сеанс остановлен. Все ссылки на вкладки отозваны.");
    }

    bool Allowed(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) &&
        u.Scheme == "https" && u.IsDefaultPort && string.IsNullOrEmpty(u.UserInfo) &&
        _hosts.Contains(u.IdnHost);
    bool DownloadAllowed(string? url) => Allowed(url) ||
        (url?.StartsWith("blob:https://", StringComparison.OrdinalIgnoreCase) == true && Allowed(url[5..]));

    bool IsWorkTab(BrowserTab t) => t.Container == "work" && !t.LocalFiles &&
        Shared.Windows.Any(w => !w.Incognito && w.Tabs.Contains(t));

    string Register(BrowserTab t)
    {
        if (!IsWorkTab(t)) throw new InvalidOperationException("Доступна только вкладка контейнера «Работа».");
        var existing = _tabs.FirstOrDefault(kv => kv.Value == t);
        if (existing.Key != null) return existing.Key;
        if (_tabs.Count >= 30) throw new InvalidOperationException("Достигнут лимит вкладок сеанса.");
        string id = Guid.NewGuid().ToString("N");
        _tabs.Add(id, t);
        return id;
    }

    public string ShareActive()
    {
        if (!Running || _owner.ActiveTab is not { } tab || !IsWorkTab(tab) || !Allowed(tab.Core?.Source))
            throw new InvalidOperationException("Откройте в контейнере «Работа» вкладку одного из разрешённых HTTPS-хостов.");
        var id = Register(tab);
        _log("Пользователь выделил рабочую вкладку: " + Host(tab.Core?.Source));
        return id;
    }

    static string Host(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.IdnHost : "";
    BrowserTab GetTab(string id)
    {
        if (!_tabs.TryGetValue(id, out var t) || !IsWorkTab(t))
            throw new InvalidOperationException("Вкладка не выделена для MCP или закрыта.");
        return t;
    }

    MainWindow WindowFor(BrowserTab t) => Shared.Windows.First(w => !w.Incognito && w.Tabs.Contains(t));

    async Task<CoreWebView2> Ready(BrowserTab t, CancellationToken ct, bool allowBlank = false)
    {
        if (!Running || !IsWorkTab(t)) throw new InvalidOperationException("Вкладка недоступна.");
        WindowFor(t).Activate(t);
        var until = DateTime.UtcNow.AddSeconds(15);
        while ((t.Core == null || t.IsLoading) && DateTime.UtcNow < until)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(200, ct);
        }
        var core = t.Core ?? throw new InvalidOperationException("Движок вкладки недоступен.");
        if (!Running || !IsWorkTab(t) || (!allowBlank && !Allowed(core.Source)))
            throw new InvalidOperationException("Текущая страница за пределами разрешённых HTTPS-хостов.");
        return core;
    }

    public async Task<McpResult> CallAsync(string name, JsonElement args, CancellationToken requestCt)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestCt, _stop.Token);
        var ct = cts.Token;
        await _gate.WaitAsync(ct);
        try
        {
            return await _owner.Dispatcher.InvokeAsync(async () =>
            {
                ct.ThrowIfCancellationRequested();
                if (!Running) return McpResult.Fail("Сеанс остановлен.");
                _log("Вызов: " + name);
                try { return await Execute(name, args, ct); }
                catch (ArgumentException ex) { return McpResult.Fail(ex.Message); }
                catch (InvalidOperationException ex) { return McpResult.Fail(ex.Message); }
                catch (OperationCanceledException) { return McpResult.Fail("Операция отменена."); }
                catch { return McpResult.Fail("Не удалось выполнить операцию. Проверьте вкладку и сеть."); }
            }).Task.Unwrap();
        }
        finally { _gate.Release(); }
    }

    static string GetString(JsonElement args, string name, int maximum = 4096, bool optional = false)
    {
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var x) &&
            x.ValueKind == JsonValueKind.String && x.GetString() is { } s && s.Length <= maximum &&
            (optional || s.Length > 0)) return s;
        if (optional && (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out _))) return "";
        throw new ArgumentException("Некорректный параметр " + name);
    }

    async Task<McpResult> Execute(string name, JsonElement args, CancellationToken ct)
    {
        if (name == "list_tabs")
        {
            foreach (var id in _tabs.Where(kv => !IsWorkTab(kv.Value)).Select(kv => kv.Key).ToArray())
            { _tabs.Remove(id); _snapshots.Remove(id); }
            return McpResult.Ok(_tabs.Select(kv =>
            {
                var t = kv.Value;
                bool allowed = Allowed(t.Core?.Source ?? t.Url);
                return new { tab_id = kv.Key, title = allowed ? t.Title : "", url = allowed ? t.Url : "",
                    allowed, loading = t.IsLoading, sleeping = t.IsSleeping };
            }).ToArray());
        }
        if (name == "open_tab")
        {
            string url = GetString(args, "url");
            if (!Allowed(url)) return McpResult.Fail("URL не входит в список разрешённых HTTPS-хостов.");
            if (_tabs.Count >= 30) return McpResult.Fail("Достигнут лимит вкладок сеанса.");
            var t = await _owner.NewTabAsync(url, activate: true, container: "work");
            ct.ThrowIfCancellationRequested();
            return McpResult.Ok(new { tab_id = Register(t), requested_url = url, state = "navigation_started" });
        }
        if (name == "get_download_status")
        {
            var id = GetString(args, "download_id");
            if (!_downloads.TryGetValue(id, out var j)) return McpResult.Fail("Неизвестный ID скачивания.");
            Expire(j);
            return McpResult.Ok(new { download_id = id, state = j.State, path = j.Path,
                bytes = j.Bytes, error = j.Error });
        }
        string tabId = GetString(args, "tab_id");
        var tab = GetTab(tabId);
        if (name == "navigate")
        {
            string url = GetString(args, "url");
            if (!Allowed(url)) return McpResult.Fail("URL не входит в список разрешённых HTTPS-хостов.");
            _snapshots.Remove(tabId);
            WindowFor(tab).Activate(tab);
            WindowFor(tab).Navigate(tab, url);
            return McpResult.Ok(new { tab_id = tabId, requested_url = url, state = "navigation_started" });
        }
        var core = await Ready(tab, ct);
        switch (name)
        {
            case "read_page": return await Read(tabId, tab, core, ct);
            case "wait_for_element":
                string needle = GetString(args, "text", 256);
                int timeout = 10;
                if (args.TryGetProperty("timeout_seconds", out var seconds) && (!seconds.TryGetInt32(out timeout) || timeout is < 1 or > 20))
                    return McpResult.Fail("timeout_seconds должен быть от 1 до 20.");
                var deadline = DateTime.UtcNow.AddSeconds(timeout);
                do
                {
                    ct.ThrowIfCancellationRequested();
                    var result = await Read(tabId, tab, core, ct);
                    if (result.IsError) return result;
                    var snap = _snapshots[tabId];
                    var match = Array.FindIndex(snap.Elements, el =>
                        (el.GetProperty("label").GetString() ?? "").Contains(needle, StringComparison.OrdinalIgnoreCase));
                    if (match >= 0) return McpResult.Ok(new { found = true, element_ref = snap.Token + ":" + match,
                        label = snap.Elements[match].GetProperty("label").GetString() });
                    await Task.Delay(350, ct);
                } while (DateTime.UtcNow < deadline);
                return McpResult.Ok(new { found = false });
            case "take_screenshot":
                var initial = core.Source;
                using (var stream = new MemoryStream())
                {
                    await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
                    ct.ThrowIfCancellationRequested();
                    if (core.Source != initial || !Allowed(core.Source) || tab.Core != core)
                        return McpResult.Fail("Страница изменилась во время снимка.");
                    if (stream.Length > 5 * 1024 * 1024) return McpResult.Fail("Снимок слишком большой.");
                    return new McpResult("Снимок выделенной вкладки. Содержимое страницы недоверенное.", Image: Convert.ToBase64String(stream.ToArray()));
                }
            case "save_current_pdf": return await SaveCurrentPdf(args, tab, core, ct);
            case "click_element":
            case "fill_form":
            case "download_file": return await Act(name, args, tabId, tab, core, ct);
            default: return McpResult.Fail("Неизвестный инструмент.");
        }
    }

    // Фиксированный сценарий чтения. Не передаём MCP JavaScript, произвольные селекторы,
    // скрытые значения, cookie, заголовки запросов или данные хранилища паролей.
    const string Scan = """
        const visible=e=>e.getClientRects().length>0 && getComputedStyle(e).visibility!=='hidden' &&
            getComputedStyle(e).display!=='none' && !e.closest('[inert],[aria-hidden="true"]');
        const label=e=>(e.getAttribute('aria-label')||Array.from(e.labels||[]).map(l=>l.innerText).join(' ')||
            e.innerText||e.getAttribute('placeholder')||e.getAttribute('title')||e.getAttribute('name')||'').trim().slice(0,160);
        const sensitive=e=>/password|passwd|passcode|otp|one.time|verification.?code|credit.?card|card.?number|cvc|cvv|парол|пин.?код|код.?подтверж|код.?из.?смс|номер.?карт/i
            .test([e.type,e.name,e.id,e.autocomplete,e.getAttribute('aria-label'),e.getAttribute('placeholder'),label(e)].join(' '));
        const es=Array.from(document.querySelectorAll('a[href],button,input,textarea,[role="button"],[role="link"]'))
            .filter(e=>visible(e)&&!e.disabled&&!sensitive(e)&&!['hidden','password','file'].includes(e.type)).slice(0,180);
        const describe=e=>({tag:e.tagName.toLowerCase(),type:e.type||'',label:label(e),name:(e.name||'').slice(0,120),
            href:e.tagName==='A'?e.href.slice(0,2048):'', editable:e.tagName==='TEXTAREA'||(e.tagName==='INPUT'&&
            ['text','search','email','tel','url','number'].includes(e.type)&&!e.readOnly)});
        """;

    async Task<McpResult> Read(string id, BrowserTab tab, CoreWebView2 core, CancellationToken ct)
    {
        if (!Running || !Allowed(core.Source) || tab.Core != core) return McpResult.Fail("Страница недоступна.");
        string raw = await core.ExecuteScriptAsync("(()=>{" + Scan +
            "return {url:location.href,title:document.title.slice(0,240),text:(document.body?.innerText||'').slice(0,24000),elements:es.map(describe)}})()");
        ct.ThrowIfCancellationRequested();
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return McpResult.Fail("Страница ещё не готова.");
        var data = doc.RootElement;
        string url = data.GetProperty("url").GetString() ?? "";
        if (!Allowed(url) || url != core.Source || tab.Core != core) return McpResult.Fail("Страница изменилась. Повторите read_page.");
        var list = data.GetProperty("elements").EnumerateArray().Select(e => e.Clone()).ToArray();
        string token = Guid.NewGuid().ToString("N");
        _snapshots[id] = new Snapshot(url, token, list);
        return McpResult.Ok(new { tab_id = id, url, title = data.GetProperty("title").GetString(),
            untrusted_page_text = data.GetProperty("text").GetString(),
            elements = list.Select((el, i) => new { element_ref = token + ":" + i,
                label = el.GetProperty("label").GetString(), tag = el.GetProperty("tag").GetString(),
                type = el.GetProperty("type").GetString(), href = el.GetProperty("href").GetString(),
                editable = el.GetProperty("editable").GetBoolean() }).ToArray() });
    }

    async Task<McpResult> Act(string name, JsonElement args, string id, BrowserTab tab, CoreWebView2 core, CancellationToken ct)
    {
        string reference = GetString(args, "element_ref", 100);
        string[] parts = reference.Split(':');
        if (!_snapshots.TryGetValue(id, out var snap) || parts.Length != 2 || parts[0] != snap.Token ||
            !int.TryParse(parts[1], out int index) || index < 0 || index >= snap.Elements.Length || core.Source != snap.Url)
            return McpResult.Fail("Ссылка на элемент устарела. Сначала получите новый read_page.");
        var expected = snap.Elements[index];
        string label = expected.GetProperty("label").GetString() ?? "";
        string? value = null;
        DownloadJob? job = null;
        if (name == "fill_form")
        {
            if (!expected.GetProperty("editable").GetBoolean()) return McpResult.Fail("Поле недоступно для заполнения.");
            value = GetString(args, "value", 4000, optional: true);
        }
        if (name == "download_file")
        {
            if (_root == null) return McpResult.Fail("Выберите разрешённую папку скачиваний в панели «ChatGPT / MCP».");
            foreach (var j in _downloads.Values) Expire(j);
            if (_downloads.Values.Any(j => j.State == "waiting")) return McpResult.Fail("Уже ожидается начало скачивания.");
            if (_downloads.Count >= 200) return McpResult.Fail("Достигнут лимит операций за один сеанс.");
            string folder = ResolveFolder(_root, GetString(args, "relative_folder", 512, optional: true));
            job = new DownloadJob { Tab = tab, Folder = folder };
        }
        string verb = name == "fill_form" ? "Заполнить поле" : name == "download_file" ? "Начать скачивание" : "Нажать элемент";
        string destination = job != null ? "\nПапка: " + job.Folder : "";
        string preview = value != null ? "\nТекст: " + value[..Math.Min(value.Length, 240)] : "";
        string href = expected.GetProperty("href").GetString() ?? "";
        if (href.Length > 0 && !Allowed(href))
            return McpResult.Fail("Ссылка ведёт за пределы разрешённых HTTPS-хостов.");
        if (MessageBox.Show(_panel, $"{verb} на сайте {Host(snap.Url)}?\nЭлемент: {label}{preview}{destination}",
                "Подтверждение действия ChatGPT", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return McpResult.Fail("Пользователь не подтвердил действие.");
        ct.ThrowIfCancellationRequested();
        if (!Running || !Allowed(core.Source) || core.Source != snap.Url || tab.Core != core)
            return McpResult.Fail("Страница изменилась после подтверждения.");
        if (job != null) { job.Deadline = DateTime.UtcNow.AddSeconds(35); _downloads.Add(job.Id, job); }
        // Для PDF на том же origin явно просим браузер скачать файл, а не открыть PDF viewer.
        // Остальные ссылки/кнопки работают как обычно; ограничение источника сохраняется в TryRouteDownload.
        string click = name == "download_file"
            ? "e.scrollIntoView({block:'center'});" +
              "if(e.tagName==='A'&&new URL(e.href).origin===location.origin&&/\\.pdf$/i.test(new URL(e.href).pathname)){" +
              "const prev=e.getAttribute('download');try{if(prev===null)e.setAttribute('download','');e.click();}" +
              "finally{if(prev===null)e.removeAttribute('download');else e.setAttribute('download',prev);}}" +
              "else e.click();"
            : "e.scrollIntoView({block:'center'});e.click();";
        string action = value == null
            ? click
            : "if(!describe(e).editable||sensitive(e))return {ok:false};" +
                "e.scrollIntoView({block:'center'});e.focus();" +
                "if(!e.isConnected||!describe(e).editable||sensitive(e)||document.activeElement!==e)return {ok:false};" +
                "const proto=e.tagName==='TEXTAREA'?HTMLTextAreaElement.prototype:HTMLInputElement.prototype;" +
                "const val=" + JsonSerializer.Serialize(value) + ";" +
                "Object.getOwnPropertyDescriptor(proto,'value').set.call(e,val);" +
                "e.dispatchEvent(new InputEvent('input',{bubbles:true,inputType:'insertText',data:val}));" +
                "e.dispatchEvent(new KeyboardEvent('keyup',{bubbles:true,key:val.slice(-1)}));" +
                "e.dispatchEvent(new Event('change',{bubbles:true}));e.blur();";
        // WebView2 может вернуть свойства объекта в другом порядке. Сравниваем все поля,
        // а не их сериализованное представление; при любом расхождении действие запрещено.
        string script = "(()=>{" + Scan + "const e=es[" + index + "];if(location.href!==" +
            JsonSerializer.Serialize(snap.Url) + "||!e)return {ok:false};" +
            "const actual=describe(e),expected=JSON.parse(" + JsonSerializer.Serialize(expected.GetRawText()) + ");" +
            "if(Object.keys(actual).length!==Object.keys(expected).length||" +
            "!Object.keys(actual).every(k=>Object.prototype.hasOwnProperty.call(expected,k)&&actual[k]===expected[k]))" +
            "return {ok:false};" + action + "return {ok:true}})()";
        _snapshots.Remove(id);
        try
        {
            string raw = await core.ExecuteScriptAsync(script);
            ct.ThrowIfCancellationRequested();
            using var result = JsonDocument.Parse(raw);
            if (result.RootElement.ValueKind != JsonValueKind.Object ||
                !result.RootElement.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
            {
                if (job != null && job.State == "waiting") { job.State = "failed"; job.Error = "Элемент изменился или недоступен."; }
                return McpResult.Fail("Элемент изменился или недоступен. Получите новый снимок страницы.");
            }
            if (job != null) return McpResult.Ok(new { download_id = job.Id, state = job.State,
                note = "Завершение подтверждается только инструментом get_download_status." });
            return McpResult.Ok(new { state = "performed",
                note = "Проверьте новую страницу через read_page. Результат отправки формы не подтверждён." });
        }
        catch
        {
            if (job != null && job.State == "waiting") { job.State = "failed"; job.Error = "Не удалось нажать элемент."; }
            throw;
        }
    }

    async Task<McpResult> SaveCurrentPdf(JsonElement args, BrowserTab tab, CoreWebView2 core, CancellationToken ct)
    {
        if (_root == null) return McpResult.Fail("Выберите разрешённую папку скачиваний в панели «ChatGPT / MCP».");
        foreach (var existing in _downloads.Values) Expire(existing);
        if (_downloads.Values.Any(j => j.State == "waiting")) return McpResult.Fail("Уже ожидается начало скачивания.");
        if (_downloads.Count >= 200) return McpResult.Fail("Достигнут лимит операций за один сеанс.");
        string source = core.Source;
        if (!Allowed(source)) return McpResult.Fail("Источник не разрешён.");
        string folder = ResolveFolder(_root, GetString(args, "relative_folder", 512, optional: true));
        string name = DownloadPaths.Safe(System.IO.Path.GetFileName(new Uri(source).AbsolutePath));
        if (!name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) name = "document.pdf";
        if (MessageBox.Show(_panel, $"Сохранить открытый PDF с сайта {Host(source)}?\nФайл: {name}\nПапка: {folder}",
                "Подтверждение действия ChatGPT", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return McpResult.Fail("Пользователь не подтвердил действие.");
        ct.ThrowIfCancellationRequested();
        if (!Running || !IsWorkTab(tab) || !Allowed(core.Source) || core.Source != source || tab.Core != core)
            return McpResult.Fail("Страница изменилась после подтверждения.");
        var job = new DownloadJob { Tab = tab, Folder = folder, PdfSource = source, FileName = name };
        _downloads.Add(job.Id, job);
        try
        {
            var result = await core.ShowSaveAsUIAsync();
            if (result != CoreWebView2SaveAsUIResult.Success && job.State == "waiting")
            {
                job.State = "failed"; job.Error = "Сохранение PDF не началось: " + result;
                CleanStage(job);
            }
            return McpResult.Ok(new { download_id = job.Id, state = job.State,
                note = "Завершение подтверждается только инструментом get_download_status." });
        }
        catch
        {
            if (job.State == "waiting") { job.State = "failed"; job.Error = "Не удалось вызвать сохранение PDF."; CleanStage(job); }
            throw;
        }
    }

    static bool IsPdf(string? mime) => string.Equals(mime?.Split(';')[0].Trim(), "application/pdf", StringComparison.OrdinalIgnoreCase);

    // Обрабатываем только Save As, явно запрошенный и подтверждённый инструментом save_current_pdf.
    public bool TryRoutePdfSave(BrowserTab tab, CoreWebView2SaveAsUIShowingEventArgs e)
    {
        var job = _downloads.Values.FirstOrDefault(j => j.State == "waiting" && j.PdfSource != null && j.Tab == tab);
        if (job == null) return false;
        try
        {
            if (!Running || !IsWorkTab(tab) || !Allowed(tab.Core?.Source) || job.PdfSource != tab.Core?.Source ||
                job.Deadline <= DateTime.UtcNow || !IsPdf(e.ContentMimeType))
                throw new ArgumentException("Открытый документ не является разрешённым PDF или изменился.");
            CheckDirectory(job.Folder);
            string stage = System.IO.Path.Combine(job.Folder, ".dymka-" + job.Id + ".pdf");
            if (File.Exists(stage)) throw new IOException("Промежуточный файл уже существует.");
            job.Stage = stage;
            e.SaveAsFilePath = stage;
            e.AllowReplace = false;
            e.Kind = CoreWebView2SaveAsKind.Default;
            e.SuppressDefaultDialog = true;
            return true;
        }
        catch
        {
            e.Cancel = true;
            job.State = "failed";
            job.Error = "Не удалось подтвердить тип PDF, источник или выбранную папку.";
            _log(job.Error);
            return true;
        }
    }

    static void CheckDirectory(string folder)
    {
        if (!Directory.Exists(folder)) throw new ArgumentException("Папка не существует.");
        for (DirectoryInfo? d = new DirectoryInfo(folder); d != null; d = d.Parent)
            if ((d.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("Путь через символическую ссылку или точку повторной обработки не разрешён.");
    }

    static string ResolveFolder(string root, string relative)
    {
        if (System.IO.Path.IsPathRooted(relative) || relative.Split(new[]{'/', '\\'}).Any(p => p == "..") ||
            relative.Contains(':')) throw new ArgumentException("Подпапка должна быть относительной, внутри выбранной папки.");
        string full = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(System.IO.Path.Combine(root, relative)));
        string prefix = System.IO.Path.EndsInDirectorySeparator(root) ? root : root + System.IO.Path.DirectorySeparatorChar;
        if (!full.Equals(root, StringComparison.OrdinalIgnoreCase) && !full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Папка находится за пределами разрешённой.");
        CheckDirectory(full);
        return full;
    }

    static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    { ".pdf", ".zip", ".7z", ".rar", ".doc", ".docx", ".xls", ".xlsx", ".csv", ".txt",
      ".jpg", ".jpeg", ".png", ".xml", ".sig", ".p7s" };

    static void Expire(DownloadJob j)
    {
        if (j.State == "waiting" && j.Deadline <= DateTime.UtcNow)
        { j.State = "timeout"; j.Error = "Браузер не сообщил о начале скачивания."; }
    }

    static void CleanStage(DownloadJob job)
    {
        try { if (job.Stage != null && File.Exists(job.Stage)) File.Delete(job.Stage); } catch { }
    }

    /// <summary>Перехват только заранее запрошенного и подтверждённого скачивания из выделенной вкладки.</summary>
    public bool TryRouteDownload(BrowserTab tab, CoreWebView2DownloadStartingEventArgs e, Action onCancel)
    {
        if (!Running || _root == null || tab.Container != "work") return false;
        foreach (var j in _downloads.Values) Expire(j);
        var job = _downloads.Values.FirstOrDefault(j => j.State == "waiting" && (j.Tab == tab || j.Tab == tab.Opener));
        if (job == null) return false;
        try
        {
            var op = e.DownloadOperation;
            string name = DownloadPaths.Safe(System.IO.Path.GetFileName(e.ResultFilePath ?? ""));
            if (!IsWorkTab(tab) || !Allowed(job.Tab.Core?.Source) || !DownloadAllowed(op.Uri))
                throw new ArgumentException("Источник скачивания не разрешён.");
            CheckDirectory(job.Folder);
            if (job.PdfSource != null)
            {
                if (job.Tab != tab || job.PdfSource != tab.Core?.Source || job.Stage == null ||
                    !IsPdf(op.MimeType) || !string.Equals(e.ResultFilePath, job.Stage, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Событие сохранения не соответствует подтверждённому PDF.");
            }
            else
            {
                if (!Extensions.Contains(System.IO.Path.GetExtension(name)))
                    throw new ArgumentException("Тип файла не разрешён. Если сайт открыл HTML-страницу вместо PDF, откройте ссылку и используйте save_current_pdf.");
                job.FileName = name;
                // Уникальное промежуточное имя; исходный файл никогда не перезаписывается.
                job.Stage = System.IO.Path.Combine(job.Folder, ".dymka-" + job.Id + System.IO.Path.GetExtension(name));
            }
            if (job.Stage == null || File.Exists(job.Stage)) throw new IOException("Промежуточный файл уже существует.");
            e.ResultFilePath = job.Stage;
            e.Handled = true;
            job.Operation = op;
            job.State = "downloading";
            op.StateChanged += (_, _) => FinishDownload(job, op);
            _log("Скачивание начато (" + Host(op.Uri) + ").");
            return true;
        }
        catch (Exception ex)
        {
            job.State = "failed";
            job.Error = ex is ArgumentException ? ex.Message : "Не удалось безопасно сохранить файл в выбранной папке.";
            _log(job.Error);
            e.Cancel = true;
            onCancel();
            return true;
        }
    }

    void FinishDownload(DownloadJob job, CoreWebView2DownloadOperation op)
    {
        if (op.State == CoreWebView2DownloadState.InProgress || job.State != "downloading") return;
        if (op.State != CoreWebView2DownloadState.Completed)
        {
            job.State = "interrupted"; job.Error = op.InterruptReason.ToString(); CleanStage(job);
            _log("Скачивание прервано.");
            return;
        }
        try
        {
            if (!Running || job.Stage == null || job.FileName == null) throw new IOException();
            CheckDirectory(job.Folder);
            if ((File.GetAttributes(job.Stage) & FileAttributes.ReparsePoint) != 0) throw new IOException();
            if (job.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                bool pdf;
                using (var stream = File.OpenRead(job.Stage))
                {
                    byte[] signature = new byte[5];
                    pdf = stream.Read(signature, 0, signature.Length) == signature.Length &&
                        signature.AsSpan().SequenceEqual("%PDF-"u8);
                }
                if (!pdf)
                {
                    job.State = "failed"; job.Error = "Скачанные данные не имеют сигнатуры PDF.";
                    CleanStage(job);
                    _log(job.Error);
                    return;
                }
            }
            string path = DownloadPaths.Unique(job.Folder, job.FileName, File.Exists);
            File.Move(job.Stage, path, overwrite: false);
            job.Path = path; job.Bytes = new FileInfo(path).Length; job.State = "completed";
            _log("Скачивание завершено; файл сохранён.");
        }
        catch
        {
            job.State = "failed"; job.Error = "Не удалось безопасно сохранить файл под окончательным именем.";
            // Не удаляем фактически скачанный файл при ошибке переименования.
            job.Path = job.Stage;
            _log("Скачивание завершилось ошибкой сохранения.");
        }
    }
}
