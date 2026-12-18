using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TallyClaudeLink;

/// <summary>Registers this app as a connector in Claude Desktop's config file.</summary>
public static class ClaudeDesktop
{
    public const string ServerKey = "accountra-tally";
    static readonly string[] OldKeys = ["tally"];
    static string Roaming => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    static string Local => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } l
        ? l : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local");
    public static string InstallDir => Path.Combine(Local, "AccountraTallyConnector");
    public static string InstalledExe => Path.Combine(InstallDir, OperatingSystem.IsWindows() ? "AccountraTallyConnector.exe" : "AccountraTallyConnector");

    /// <summary>Config folders of the regular installer and of the Microsoft Store (MSIX) build.</summary>
    public static List<string> ConfigDirs()
    {
        var dirs = new List<string>();
        var regular = Path.Combine(Roaming, "Claude");
        if (Directory.Exists(regular)) dirs.Add(regular);
        var packages = Path.Combine(Local, "Packages");
        if (Directory.Exists(packages))
            foreach (var p in Directory.GetDirectories(packages, "Claude_*"))
            {
                var d = Path.Combine(p, "LocalCache", "Roaming", "Claude");
                if (Directory.Exists(d)) dirs.Add(d);
            }
        return dirs;
    }

    public static bool Installed() => ConfigDirs().Count > 0 || Directory.Exists(Path.Combine(Local, "AnthropicClaude")) || FindRunningClaude() is not null;

    public static bool Connected() => ConfigDirs().Any(d => Read(Path.Combine(d, "claude_desktop_config.json"))?["mcpServers"]?[ServerKey] is not null);

    static JsonObject? Read(string file)
    {
        try { return File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file)) as JsonObject : null; } catch { return null; }
    }

    public static (bool Ok, string Message) Connect()
    {
        string? restartAfter = null;
        try
        {
            var current = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot find this app's path.");
            Directory.CreateDirectory(InstallDir);
            if (!string.Equals(Path.GetFullPath(current), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase))
            {
                var (replaced, error) = ReplaceInstalled(current);
                if (error is not null) return (false, error);
                // A new connector only loads when Claude starts again, so restart it if it is open.
                if (replaced && Process.GetProcessesByName("claude").Length > 0) restartAfter = StopClaude() ?? "";
            }
            var dirs = ConfigDirs();
            if (dirs.Count == 0) { var d = Path.Combine(Roaming, "Claude"); Directory.CreateDirectory(d); dirs.Add(d); }
            foreach (var dir in dirs)
            {
                var file = Path.Combine(dir, "claude_desktop_config.json");
                var json = Read(file);
                if (File.Exists(file) && json is null) return (false, $"Claude's settings file isn't valid JSON, so I didn't touch it: {file}");
                json ??= [];
                if (File.Exists(file)) File.Copy(file, file + ".before-tally.bak", overwrite: true);
                var servers = json["mcpServers"] as JsonObject ?? [];
                foreach (var k in OldKeys) servers.Remove(k); // earlier test builds
                servers[ServerKey] = new JsonObject { ["command"] = InstalledExe, ["args"] = new JsonArray("--mcp") };
                json["mcpServers"] = servers;
                File.WriteAllText(file, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            if (restartAfter is not null)
            {
                var path = restartAfter != "" ? restartAfter : FindClaudeExe();
                if (path is not null) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                return (true, $"Connector {AppInfo.Version} installed and Claude reopened. Start a new chat in Claude.");
            }
            return (true, "Connected to Claude. Click Restart Claude to load Accountra Tally Connector.");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    static string Hash(string file)
    {
        using var f = File.OpenRead(file);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(f));
    }

    /// <summary>Puts this exe in the install folder. Returns whether the file changed, or an error.</summary>
    static (bool Replaced, string? Error) ReplaceInstalled(string current)
    {
        var want = Hash(current);
        if (File.Exists(InstalledExe) && Hash(InstalledExe) == want) return (false, null);
        foreach (var old in Directory.GetFiles(InstallDir, "*.old-*")) { try { File.Delete(old); } catch { } }
        try { File.Copy(current, InstalledExe, overwrite: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Claude is running the old copy. Windows lets a running exe be renamed, so move it aside first.
            try { File.Move(InstalledExe, InstalledExe + ".old-" + DateTime.Now.Ticks); }
            catch { StopClaude(); try { File.Move(InstalledExe, InstalledExe + ".old-" + DateTime.Now.Ticks); } catch { } }
            var copied = false;
            for (var i = 0; i < 10 && !copied; i++) { try { File.Copy(current, InstalledExe, overwrite: true); copied = true; } catch (Exception) { Thread.Sleep(1000); } }
            if (!copied) return (false, "Couldn't replace the connector because Claude is still running it. Close Claude from Task Manager and click Connect again.");
        }
        if (!File.Exists(InstalledExe) || Hash(InstalledExe) != want)
            return (false, $"The connector file didn't update (still an older version at {InstalledExe}). Close Claude from Task Manager and click Connect again.");
        return (true, null);
    }

    public static (bool Ok, string Message) Disconnect()
    {
        try
        {
            foreach (var dir in ConfigDirs())
            {
                var file = Path.Combine(dir, "claude_desktop_config.json");
                var json = Read(file);
                if (json?["mcpServers"] is JsonObject s && (s.Remove(ServerKey) | OldKeys.Select(s.Remove).ToList().Contains(true)))
                    File.WriteAllText(file, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            return (true, "Disconnected. Restart Claude Desktop to remove the Tally connector.");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    static Process? FindRunningClaude()
    {
        try { return Process.GetProcessesByName("claude").FirstOrDefault(p => { try { return p.MainModule?.FileName is not null; } catch { return false; } }); }
        catch { return null; }
    }

    static string? FindClaudeExe() =>
        new[] { Path.Combine(Local, "AnthropicClaude", "claude.exe"), Path.Combine(Local, "Programs", "Claude", "Claude.exe") }.FirstOrDefault(File.Exists);

    /// <summary>Closes every Claude process; returns the path of claude.exe if known.</summary>
    static string? StopClaude()
    {
        var procs = Process.GetProcessesByName("claude");
        string? path = null;
        foreach (var p in procs) { try { path ??= p.MainModule?.FileName; } catch { } }
        foreach (var p in procs) { try { p.Kill(entireProcessTree: true); } catch { } }
        if (procs.Length > 0) Thread.Sleep(2500);
        return path ?? FindClaudeExe();
    }

    public static (bool Ok, string Message) Restart()
    {
        try
        {
            var procs = Process.GetProcessesByName("claude");
            string? path = null;
            foreach (var p in procs) { try { path ??= p.MainModule?.FileName; } catch { } }
            path ??= new[] { Path.Combine(Local, "AnthropicClaude", "claude.exe"), Path.Combine(Local, "Programs", "Claude", "Claude.exe") }.FirstOrDefault(File.Exists);
            foreach (var p in procs) { try { p.Kill(entireProcessTree: true); } catch { } }
            if (procs.Length > 0) Thread.Sleep(2000);
            if (path is null) return (false, "Couldn't find Claude Desktop. Open it from the Start menu.");
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return (true, "Claude Desktop is restarting. Start a new chat and ask: \"Check my Tally connection\".");
        }
        catch (Exception ex) { return (false, ex.Message); }
    }
}

/// <summary>Local control panel served on 127.0.0.1 and opened in the default browser.</summary>
static class Panel
{
    public static async Task RunAsync(Tools tools, HttpClient http)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        HttpListener? listener = null;
        var port = 0;
        for (var p = 17892; p < 17900 && listener is null; p++)
        {
            var l = new HttpListener();
            l.Prefixes.Add($"http://127.0.0.1:{p}/");
            try { l.Start(); listener = l; port = p; } catch { l.Close(); }
        }
        if (listener is null) { Console.WriteLine("Could not open the control panel (ports 17892-17899 busy)."); return; }
        var url = $"http://127.0.0.1:{port}/{token}/";
        try { Console.Title = "Accountra Tally Connector"; } catch { }
        Console.WriteLine($"Accountra Tally Connector {AppInfo.Version}");
        Console.WriteLine($"Control panel: {url}");
        Console.WriteLine("Close this window to close the control panel. Claude Desktop does not need it to stay open.");
        if (Environment.GetEnvironmentVariable("TCL_NO_BROWSER") != "1")
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }

        while (true)
        {
            var ctx = await listener.GetContextAsync();
            _ = Task.Run(async () =>
            {
                try { await Handle(ctx, token, tools); }
                catch (Exception ex) { try { await Json(ctx, 500, new { error = ex.Message }); } catch { } }
            });
        }
    }

    static async Task Handle(HttpListenerContext ctx, string token, Tools tools)
    {
        var path = ctx.Request.Url!.AbsolutePath;
        if (!path.StartsWith($"/{token}/")) { ctx.Response.StatusCode = 404; ctx.Response.Close(); return; }
        var route = path[(token.Length + 1)..];
        if (route == "/" && ctx.Request.HttpMethod == "GET")
        {
            var bytes = Encoding.UTF8.GetBytes(Html);
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers["Cache-Control"] = "no-store";
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
            return;
        }
        // Same-origin only: block other websites from driving the API.
        var origin = ctx.Request.Headers["Origin"];
        if (ctx.Request.HttpMethod == "POST" && origin is not null && origin != $"http://127.0.0.1:{ctx.Request.Url.Port}") { await Json(ctx, 403, new { error = "forbidden" }); return; }

        switch (route)
        {
            case "/api/state":
                await Json(ctx, 200, await State(tools));
                return;
            case "/api/settings" when ctx.Request.HttpMethod == "POST":
            {
                var body = JsonNode.Parse(await new StreamReader(ctx.Request.InputStream).ReadToEndAsync()) as JsonObject ?? [];
                var cur = Settings.Load();
                decimal max = cur.MaxPaise / 100m;
                try { max = body["maxAmount"]?.GetValue<decimal>() ?? max; } catch { }
                var next = cur with
                {
                    TallyUrl = (string?)body["tallyUrl"] is { Length: > 0 } u ? u.Trim() : cur.TallyUrl,
                    Company = ((string?)body["company"] ?? cur.Company).Trim(),
                    AllowPosting = body["allowPosting"]?.GetValue<bool>() ?? cur.AllowPosting,
                    MaxPaise = (long)(Math.Max(1, max) * 100),
                };
                next.Save();
                await Json(ctx, 200, new { ok = true, message = "Settings saved. They apply to Claude right away." });
                return;
            }
            case "/api/link" when ctx.Request.HttpMethod == "POST":
            {
                var body = JsonNode.Parse(await new StreamReader(ctx.Request.InputStream).ReadToEndAsync()) as JsonObject ?? [];
                var code = (string?)body["code"];
                if (!string.IsNullOrWhiteSpace(code) && Link.Code.Parse(code) is null) { await Json(ctx, 200, new { ok = false, message = "That link code isn't valid. Copy it again exactly as given." }); return; }
                Settings.SaveLinkCode(code);
                await Json(ctx, 200, new { ok = true, message = string.IsNullOrWhiteSpace(code) ? "Online link turned off." : "Online link saved. Connecting…" });
                return;
            }
            case "/api/connect" when ctx.Request.HttpMethod == "POST":
            { var (ok, msg) = ClaudeDesktop.Connect(); await Json(ctx, 200, new { ok, message = msg }); return; }
            case "/api/disconnect" when ctx.Request.HttpMethod == "POST":
            { var (ok, msg) = ClaudeDesktop.Disconnect(); await Json(ctx, 200, new { ok, message = msg }); return; }
            case "/api/restart-claude" when ctx.Request.HttpMethod == "POST":
            { var (ok, msg) = ClaudeDesktop.Restart(); await Json(ctx, 200, new { ok, message = msg }); return; }
            default:
                await Json(ctx, 404, new { error = "not found" });
                return;
        }
    }

    static async Task<object> State(Tools tools)
    {
        var s = Settings.Load();
        var (statusText, statusErr) = await tools.CallAsync("tally_status", []);
        var companies = statusErr ? [] : statusText.Split('\n').FirstOrDefault(l => l.StartsWith("Open companies:"))?["Open companies:".Length..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Where(c => c != "(none)").ToArray() ?? [];
        var ledgerCount = 0;
        if (!statusErr)
        {
            var (lt, le) = await tools.CallAsync("tally_find_ledgers", new JsonObject { ["query"] = "" });
            if (!le) ledgerCount = lt.Split('\n').Count(l => l.Contains("(group:"));
        }
        var activity = tools.Audit.All().Where(e => (string?)e["event"] is "previewed" or "posted" or "post_failed").TakeLast(15).Reverse().Select(e => new
        {
            at = (string?)e["at"],
            @event = (string?)e["event"],
            kind = (string?)e["kind"] ?? "voucher",
            what = (string?)e["kind"] == "ledger"
                ? ((string?)e["summary"] ?? "").Split('\n').ElementAtOrDefault(1) ?? ""
                : $"{e["voucher"]?["VoucherType"]} {e["voucher"]?["Date"]}",
            amount = (string?)e["kind"] == "ledger" ? "" : Vouchers.Rupees((long?)e["voucher"]?["TotalPaise"] ?? 0),
            vch = (string?)e["tallyVchId"] ?? "",
        }).ToList();
        return new
        {
            version = AppInfo.Version,
            tally = new { ok = !statusErr, url = s.TallyUrl, companies, ledgerCount, error = statusErr ? statusText : null },
            claude = new { installed = ClaudeDesktop.Installed(), connected = ClaudeDesktop.Connected() },
            link = new { status = Link.Status, connectorUrl = Link.Code.Parse(Settings.LoadLinkCode())?.ConnectorUrl, lastContact = Link.LastContact?.ToString("o"), jobs = Link.JobsDone },
            settings = new { tallyUrl = s.TallyUrl, company = s.Company, allowPosting = s.AllowPosting, maxAmount = s.MaxPaise / 100m },
            activity,
        };
    }

    static async Task Json(HttpListenerContext ctx, int status, object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        ctx.Response.Headers["Cache-Control"] = "no-store";
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }

    const string Html = """
<!DOCTYPE html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Accountra Tally Connector</title>
<style>
:root{--bg:#f4f6f9;--panel:#fff;--line:#e3e7ee;--text:#1b2433;--muted:#667085;--ok:#12b76a;--okbg:#ecfdf3;--warn:#b54708;--warnbg:#fffaeb;--bad:#d92d20;--badbg:#fef3f2;--offbg:#f2f4f7;--brand:#1f4fd8;--navy:#0e2a5c}
*{box-sizing:border-box}body{margin:0;font:14px/1.5 "Segoe UI",-apple-system,system-ui,sans-serif;background:var(--bg);color:var(--text)}
header{display:flex;align-items:center;gap:12px;padding:14px 32px;background:var(--navy);color:#fff}
.mark{width:32px;height:32px;border-radius:7px;background:#fff;color:var(--navy);display:flex;align-items:center;justify-content:center;font-weight:700;font-size:17px;font-family:Georgia,serif}
.brand{font-size:17px;font-weight:600;letter-spacing:.2px}.brand span{font-weight:400;opacity:.75;margin-left:6px}
header .ver{margin-left:auto;font-size:12px;opacity:.7}
main{max-width:1120px;margin:0 auto;padding:24px 32px 56px}
.card{background:var(--panel);border:1px solid var(--line);border-radius:10px;padding:20px 22px}
h2{font-size:15px;font-weight:600;margin:0}.sub{color:var(--muted);font-size:13px;margin-top:2px}
.status{display:grid;grid-template-columns:repeat(3,1fr);gap:0;padding:0}
.status>div{padding:18px 22px;border-right:1px solid var(--line)}.status>div:last-child{border-right:0}
.k{color:var(--muted);font-size:12px;font-weight:600;text-transform:uppercase;letter-spacing:.06em}
.big{font-size:17px;font-weight:600;margin:6px 0 8px}
.badge{display:inline-flex;align-items:center;gap:6px;font-size:12px;font-weight:600;padding:2px 9px;border-radius:99px}
.badge:before{content:"";width:6px;height:6px;border-radius:50%;background:currentColor}
.ok{color:#067647;background:var(--okbg)}.warn{color:var(--warn);background:var(--warnbg)}.bad{color:var(--bad);background:var(--badbg)}.off{color:#475467;background:var(--offbg)}
.muted{color:var(--muted);font-size:13px}
button{font:inherit;font-weight:600;border:1px solid var(--brand);border-radius:7px;padding:8px 16px;cursor:pointer;background:var(--brand);color:#fff}
button.secondary{background:#fff;color:var(--text);border-color:#d0d5dd}button:disabled{opacity:.45;cursor:default}
a.link{color:var(--muted);font-size:13px}
.row{display:flex;gap:10px;flex-wrap:wrap;margin-top:14px;align-items:center}
.models{display:grid;grid-template-columns:repeat(4,1fr);gap:12px;margin-top:16px}
.model{border:1px solid var(--line);border-radius:9px;padding:16px;cursor:pointer;background:#fff;transition:border-color .12s}
.model:hover{border-color:#b9c3d4}.model.sel{border-color:var(--brand);box-shadow:0 0 0 3px rgba(31,79,216,.12)}
.model .top{display:flex;align-items:center;justify-content:space-between;margin-bottom:12px}
.tile{width:40px;height:40px;border-radius:9px;border:1px solid var(--line);display:flex;align-items:center;justify-content:center;background:#fff}
.tile .logo{width:24px;height:24px}.tile.acc{background:var(--navy);border-color:var(--navy);color:#fff;font-weight:700;font-family:Georgia,serif;font-size:19px}
.model .nm{font-weight:600}.model .ds{color:var(--muted);font-size:12px}
.detail{margin-top:18px;padding-top:18px;border-top:1px solid var(--line);display:flex;gap:14px;align-items:flex-start}
.detail .tile{flex:none}
.grid{display:grid;grid-template-columns:1fr 1fr;gap:16px;margin-top:16px}
label{display:block;font-size:13px;font-weight:600;color:#344054;margin:14px 0 6px}
input,select{width:100%;font:inherit;background:#fff;color:var(--text);border:1px solid #d0d5dd;border-radius:7px;padding:8px 10px}
.switch{display:flex;align-items:flex-start;gap:10px;margin-top:16px}.switch input{width:auto;margin-top:3px}
ul.ex{margin:12px 0 0;padding:0;list-style:none}ul.ex li{padding:9px 0;border-bottom:1px solid var(--line);font-size:13.5px}ul.ex li:last-child{border-bottom:0}
table{width:100%;border-collapse:collapse;font-size:13.5px;margin-top:12px}td,th{padding:9px 8px;border-bottom:1px solid var(--line);text-align:left}th{color:var(--muted);font-weight:600;font-size:12px;background:#f9fafb}
#soon{position:fixed;inset:0;background:rgba(15,23,42,.45);display:none;align-items:center;justify-content:center;z-index:50}
#soon .box{background:#fff;border-radius:12px;padding:28px 28px 22px;max-width:380px;text-align:center;box-shadow:0 20px 50px rgba(0,0,0,.25)}
#soon .box .tile{margin:0 auto 12px}
#soon h3{margin:0 0 8px;font-size:18px}
#soon p{margin:0 0 18px;color:#5b6575;font-size:14px;line-height:1.5}
#toast{position:fixed;bottom:24px;left:50%;transform:translateX(-50%);background:#1b2433;color:#fff;padding:11px 16px;border-radius:8px;display:none;max-width:640px;font-size:13.5px}
footer{color:var(--muted);font-size:12px;text-align:center;margin-top:28px}
@media(max-width:900px){.status,.grid{grid-template-columns:1fr}.status>div{border-right:0;border-bottom:1px solid var(--line)}.models{grid-template-columns:1fr 1fr}}
</style></head><body>
<header><div class="mark">A</div><div class="brand">Accountra<span>Tally Connector</span></div><div class="ver" id="ver"></div></header>
<main>
 <div class="card status">
  <div><div class="k">TallyPrime</div><div class="big" id="tallyBig">Checking…</div><div id="tallyPill"></div><div class="muted" id="tallyInfo" style="margin-top:8px"></div></div>
  <div><div class="k">Connector</div><div class="big">Accountra Tally Connector</div><div id="postPill"></div><div class="muted" id="postInfo" style="margin-top:8px"></div></div>
  <div><div class="k">AI model</div><div class="big" id="aiBig">Not connected</div><div id="aiPill"></div><div class="muted" id="aiInfo" style="margin-top:8px"></div></div>
 </div>

 <div class="card" style="margin-top:16px"><h2>AI model</h2><div class="sub">Choose the model that can work with your Tally data. Data is read from Tally on this computer only when the model requests it.</div>
  <div class="models" id="models"></div>
  <div class="detail" id="detail"></div>
 </div>

 <div class="grid">
  <div class="card"><h2>Settings</h2><div class="sub">Changes apply immediately.</div>
   <label>Company</label><select id="company"></select>
   <label>TallyPrime address</label><input id="tallyUrl">
   <label>Limit per voucher (₹)</label><input id="maxAmount" type="number" min="1">
   <div class="switch"><input type="checkbox" id="allowPosting"><div><b>Allow posting and ledger changes</b><div class="muted">Each voucher or ledger change is previewed first and saved only after your approval. Deleting is not supported.</div></div></div>
   <div class="row"><button id="saveBtn">Save</button></div>
  </div>
  <div class="card"><h2>Example requests</h2><div class="sub">Type these in your AI model's chat.</div>
   <ul class="ex"><li>What is the closing balance of HDFC Bank?</li><li>Show the trial balance for this financial year.</li><li>List outstanding receivables by party.</li>
   <li>Record a payment of ₹25,000 for office rent from HDFC Bank on 5 June, cheque 1234.</li><li>Create a ledger Mehta Traders under Sundry Debtors.</li><li>Export all vouchers from April to December to Excel.</li></ul>
  </div>
 </div>
 <div class="card" style="margin-top:16px"><h2>Activity log</h2><div class="sub">Previews and changes made through the connector.</div>
  <table><thead><tr><th>Date &amp; time</th><th>Status</th><th>Description</th><th>Amount</th><th>Tally voucher ID</th></tr></thead><tbody id="act"><tr><td colspan="5" class="muted">No activity yet.</td></tr></tbody></table>
 </div>
 <footer>Accountra Tally Connector · runs locally on this computer</footer>
</main>
<div id="toast"></div>
<div id="soon" onclick="if(event.target===this)this.style.display='none'"><div class="box"><div id="soonTile"></div><h3><span id="soonName"></span> is coming soon</h3><p>We're finishing this integration. It will be available in an upcoming release of Accountra Tally Connector.</p><button onclick="document.getElementById('soon').style.display='none'">OK</button></div></div>
<script>
const base = location.pathname;
const $ = id => document.getElementById(id);
const LOGOS = {
  claude: `<svg class="logo" viewBox="0 0 24 24" xmlns="http://www.w3.org/2000/svg"><path d="M4.709 15.955l4.72-2.647.08-.23-.08-.128H9.2l-.79-.048-2.698-.073-2.339-.097-2.266-.122-.571-.121L0 11.784l.055-.352.48-.321.686.06 1.52.103 2.278.158 1.652.097 2.449.255h.389l.055-.157-.134-.098-.103-.097-2.358-1.596-2.552-1.688-1.336-.972-.724-.491-.364-.462-.158-1.008.656-.722.881.06.225.061.893.686 1.908 1.476 2.491 1.833.365.304.145-.103.019-.073-.164-.274-1.355-2.446-1.446-2.49-.644-1.032-.17-.619a2.97 2.97 0 01-.104-.729L6.283.134 6.696 0l.996.134.42.364.62 1.414 1.002 2.229 1.555 3.03.456.898.243.832.091.255h.158V9.01l.128-1.706.237-2.095.23-2.695.08-.76.376-.91.747-.492.584.28.48.685-.067.444-.286 1.851-.559 2.903-.364 1.942h.212l.243-.242.985-1.306 1.652-2.064.73-.82.85-.904.547-.431h1.033l.76 1.129-.34 1.166-1.064 1.347-.881 1.142-1.264 1.7-.79 1.36.073.11.188-.02 2.856-.606 1.543-.28 1.841-.315.833.388.091.395-.328.807-1.969.486-2.309.462-3.439.813-.042.03.049.061 1.549.146.662.036h1.622l3.02.225.79.522.474.638-.079.485-1.215.62-1.64-.389-3.829-.91-1.312-.329h-.182v.11l1.093 1.068 2.006 1.81 2.509 2.33.127.578-.322.455-.34-.049-2.205-1.657-.851-.747-1.926-1.62h-.128v.17l.444.649 2.345 3.521.122 1.08-.17.353-.608.213-.668-.122-1.374-1.925-1.415-2.167-1.143-1.943-.14.08-.674 7.254-.316.37-.729.28-.607-.461-.322-.747.322-1.476.389-1.924.315-1.53.286-1.9.17-.632-.012-.042-.14.018-1.434 1.967-2.18 2.945-1.726 1.845-.414.164-.717-.37.067-.662.401-.589 2.388-3.036 1.44-1.882.93-1.086-.006-.158h-.055L4.132 18.56l-1.13.146-.487-.456.061-.746.231-.243 1.908-1.312-.006.006z" fill="#D97757" fill-rule="nonzero"></path></svg>`,
  openai: `<svg class="logo" fill="#000000" fill-rule="evenodd" viewBox="0 0 24 24" xmlns="http://www.w3.org/2000/svg"><path d="M9.205 8.658v-2.26c0-.19.072-.333.238-.428l4.543-2.616c.619-.357 1.356-.523 2.117-.523 2.854 0 4.662 2.212 4.662 4.566 0 .167 0 .357-.024.547l-4.71-2.759a.797.797 0 00-.856 0l-5.97 3.473zm10.609 8.8V12.06c0-.333-.143-.57-.429-.737l-5.97-3.473 1.95-1.118a.433.433 0 01.476 0l4.543 2.617c1.309.76 2.189 2.378 2.189 3.948 0 1.808-1.07 3.473-2.76 4.163zM7.802 12.703l-1.95-1.142c-.167-.095-.239-.238-.239-.428V5.899c0-2.545 1.95-4.472 4.591-4.472 1 0 1.927.333 2.712.928L8.23 5.067c-.285.166-.428.404-.428.737v6.898zM12 15.128l-2.795-1.57v-3.33L12 8.658l2.795 1.57v3.33L12 15.128zm1.796 7.23c-1 0-1.927-.332-2.712-.927l4.686-2.712c.285-.166.428-.404.428-.737v-6.898l1.974 1.142c.167.095.238.238.238.428v5.233c0 2.545-1.974 4.472-4.614 4.472zm-5.637-5.303l-4.544-2.617c-1.308-.761-2.188-2.378-2.188-3.948A4.482 4.482 0 014.21 6.327v5.423c0 .333.143.571.428.738l5.947 3.449-1.95 1.118a.432.432 0 01-.476 0zm-.262 3.9c-2.688 0-4.662-2.021-4.662-4.519 0-.19.024-.38.047-.57l4.686 2.71c.286.167.571.167.856 0l5.97-3.448v2.26c0 .19-.07.333-.237.428l-4.543 2.616c-.619.357-1.356.523-2.117.523zm5.899 2.83a5.947 5.947 0 005.827-4.756C22.287 18.339 24 15.84 24 13.296c0-1.665-.713-3.282-1.998-4.448.119-.5.19-.999.19-1.498 0-3.401-2.759-5.947-5.946-5.947-.642 0-1.26.095-1.88.31A5.962 5.962 0 0010.205 0a5.947 5.947 0 00-5.827 4.757C1.713 5.447 0 7.945 0 10.49c0 1.666.713 3.283 1.998 4.448-.119.5-.19 1-.19 1.499 0 3.401 2.759 5.946 5.946 5.946.642 0 1.26-.095 1.88-.309a5.96 5.96 0 004.162 1.713z"></path></svg>`,
  perplexity: `<svg class="logo" viewBox="0 0 24 24" xmlns="http://www.w3.org/2000/svg"><path d="M19.785 0v7.272H22.5V17.62h-2.935V24l-7.037-6.194v6.145h-1.091v-6.152L4.392 24v-6.465H1.5V7.188h2.884V0l7.053 6.494V.19h1.09v6.49L19.786 0zm-7.257 9.044v7.319l5.946 5.234V14.44l-5.946-5.397zm-1.099-.08l-5.946 5.398v7.235l5.946-5.234V8.965zm8.136 7.58h1.844V8.349H13.46l6.105 5.54v2.655zm-8.982-8.28H2.59v8.195h1.8v-2.576l6.192-5.62zM5.475 2.476v4.71h5.115l-5.115-4.71zm13.219 0l-5.115 4.71h5.115v-4.71z" fill="#22B8CD" fill-rule="nonzero"></path></svg>`,
};
const MODELS = [
  { id:'accountra', name:'Accountra', ds:'Locally hosted', ready:false },
  { id:'claude', name:'Claude', ds:'Anthropic · Claude Desktop', ready:true },
  { id:'openai', name:'ChatGPT', ds:'OpenAI', ready:false },
  { id:'perplexity', name:'Perplexity', ds:'Perplexity AI', ready:false },
];
let sel = localStorage.getItem('acc_model') || 'claude', state = null, loaded = false;
const tile = m => m.id==='accountra' ? '<div class="tile acc">A</div>' : `<div class="tile">${LOGOS[m.id]}</div>`;
function soon(m){ $('soonTile').innerHTML = tile(m); $('soonName').textContent = m.name; $('soon').style.display='flex'; }
function badge(cls, text){ return `<span class="badge ${cls}">${text}</span>`; }
function toast(t){ const el=$('toast'); el.textContent=t; el.style.display='block'; clearTimeout(window._t); window._t=setTimeout(()=>el.style.display='none',6000); }
async function post(path, body){ const r = await fetch(base+path,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(body||{})}); const j = await r.json(); toast(j.message||j.error||'Done'); refresh(); return j; }
function esc(s){ return String(s??'').replace(/[&<>"]/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c])); }
function modelStatus(m){ if (!m.ready) return ''; if (m.id==='claude' && state) return (state.claude.connected || state.link.status==='online') ? badge('ok','Connected') : badge('warn','Not connected'); return ''; }
function renderModels(){
  $('models').innerHTML = MODELS.map(m=>`<div class="model ${m.id===sel?'sel':''}" data-id="${m.id}"><div class="top">${tile(m)}${modelStatus(m)}</div><div class="nm">${m.name}</div><div class="ds">${m.ds}</div></div>`).join('');
  document.querySelectorAll('.model').forEach(el=>el.onclick=()=>{ const c = MODELS.find(x=>x.id===el.dataset.id); if (!c.ready) return soon(c); sel=c.id; localStorage.setItem('acc_model',sel); renderModels(); });
  const m = MODELS.find(x=>x.id===sel && x.ready) || MODELS.find(x=>x.id==='claude');
  if (m.id==='claude'){
    const c = state?.claude || {}, l = state?.link || {};
    const lb = l.status==='online' ? badge('ok','Online') : l.status==='off' ? badge('off','Not set up') : l.status==='bad-code' ? badge('bad','Link code rejected') : badge('warn','Reconnecting');
    $('detail').innerHTML = `${tile(m)}<div style="flex:1">
      <div style="display:flex;gap:10px;align-items:center"><div style="font-weight:600">Claude Desktop</div>${c.connected?badge('ok','Installed'):badge('off','Not installed')}</div>
      <div class="muted">${c.connected ? 'Accountra Tally Connector is installed in Claude Desktop on this computer.' : c.installed ? 'Install Accountra Tally Connector in Claude Desktop on this computer.' : 'Claude Desktop was not found on this computer.'}</div>
      <div class="row"><button id="connectBtn">${c.connected?'Reconnect':'Connect'}</button><button class="secondary" id="restartBtn">Restart Claude</button>${c.connected?'<a href="#" id="disconnectBtn" class="link">Disconnect</a>':''}</div>
      <div style="height:1px;background:var(--line);margin:18px 0"></div>
      <div style="display:flex;gap:10px;align-items:center"><div style="font-weight:600">Claude on the web and mobile</div>${lb}</div>
      <div class="muted">Adds Accountra as a custom connector in Claude (Settings → Connectors → Add custom connector). Keep this window open on the Tally PC.</div>
      ${l.connectorUrl ? `<label>Connector URL</label><div class="row" style="margin-top:0"><input id="curl" readonly value="${esc(l.connectorUrl)}" style="flex:1"><button class="secondary" id="copyBtn">Copy</button></div>
        <div class="muted" style="margin-top:6px">${l.lastContact ? 'Last contact ' + new Date(l.lastContact).toLocaleTimeString('en-IN') + ' · ' + l.jobs + ' requests served' : ''}</div>
        <div class="row"><a href="#" id="unlinkBtn" class="link">Turn off online link</a></div>`
      : `<label>Link code</label><div class="row" style="margin-top:0"><input id="lcode" placeholder="Paste your Accountra link code" style="flex:1"><button id="linkBtn">Save</button></div>`}
    </div>`;
    $('connectBtn').onclick = () => post('api/connect');
    $('restartBtn').onclick = () => post('api/restart-claude');
    if ($('disconnectBtn')) $('disconnectBtn').onclick = e => { e.preventDefault(); if (confirm('Remove Accountra Tally Connector from Claude Desktop?')) post('api/disconnect'); };
    if ($('linkBtn')) $('linkBtn').onclick = () => post('api/link', { code: $('lcode').value });
    if ($('unlinkBtn')) $('unlinkBtn').onclick = e => { e.preventDefault(); if (confirm('Turn off the online link? Claude on the web will stop reaching Tally.')) post('api/link', { code: '' }); };
    if ($('copyBtn')) $('copyBtn').onclick = () => { navigator.clipboard.writeText($('curl').value); toast('Connector URL copied'); };
  } else {
    $('detail').innerHTML = `${tile(m)}<div style="flex:1"><div style="font-weight:600">${m.name} <span class="muted">· ${m.ds}</span></div><div class="muted">This integration will be available in a future release.</div><div class="row"><button disabled>Connect</button></div></div>`;
  }
}
async function refresh(){
  try { state = await (await fetch(base+'api/state')).json(); } catch { $('tallyBig').textContent='Connector closed'; return; }
  const s = state;
  $('ver').textContent = 'Version '+s.version;
  if (s.tally.ok){ $('tallyBig').textContent = s.settings.company || s.tally.companies[0] || 'Connected'; $('tallyPill').innerHTML = badge('ok','Connected');
    $('tallyInfo').textContent = `${s.tally.ledgerCount} ledgers · ${s.tally.companies.length} compan${s.tally.companies.length==1?'y':'ies'} open · ${s.tally.url}`; }
  else { $('tallyBig').textContent='Not reachable'; $('tallyPill').innerHTML = badge('bad','Open TallyPrime'); $('tallyInfo').textContent = s.tally.error||''; }
  $('postPill').innerHTML = s.settings.allowPosting ? badge('warn','Posting enabled') : badge('ok','Read only');
  $('postInfo').textContent = `Limit ₹${Number(s.settings.maxAmount).toLocaleString('en-IN')} per voucher · all actions logged`;
  if (s.claude.connected || s.link.status==='online'){ $('aiBig').textContent='Claude'; $('aiPill').innerHTML=badge('ok','Connected'); $('aiInfo').textContent=[s.claude.connected?'Claude Desktop':null, s.link.status==='online'?'Claude web & mobile':null].filter(Boolean).join(' · '); }
  else { $('aiBig').textContent='Not connected'; $('aiPill').innerHTML=badge('off','No model'); $('aiInfo').textContent='Select a model below'; }
  renderModels();
  if (!loaded){ loaded = true;
    const opts = new Set([...s.tally.companies, s.settings.company].filter(Boolean));
    $('company').innerHTML = '<option value="">Active company in Tally</option>' + [...opts].map(c=>`<option ${c===s.settings.company?'selected':''}>${esc(c)}</option>`).join('');
    $('tallyUrl').value = s.settings.tallyUrl; $('maxAmount').value = s.settings.maxAmount; $('allowPosting').checked = s.settings.allowPosting; }
  $('act').innerHTML = s.activity.length ? s.activity.map(a=>`<tr><td>${esc(new Date(a.at).toLocaleString('en-IN'))}</td><td>${a.event==='posted'?badge('ok','Saved'):a.event==='post_failed'?badge('bad','Failed'):badge('off','Previewed')}</td><td>${esc(a.what)}</td><td>${esc(a.amount)}</td><td>${esc(a.vch)}</td></tr>`).join('') : '<tr><td colspan="5" class="muted">No activity yet.</td></tr>';
}
$('saveBtn').onclick = () => { if ($('allowPosting').checked && !confirm('Allow the AI model to post vouchers and change ledgers after your approval? We recommend taking a Tally backup first.')) return;
  post('api/settings',{company:$('company').value,tallyUrl:$('tallyUrl').value,maxAmount:Number($('maxAmount').value),allowPosting:$('allowPosting').checked}); };
renderModels(); refresh(); setInterval(refresh, 5000);
</script></body></html>
""";
}
