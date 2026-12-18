// Accountra Tally Connector: connects TallyPrime on this PC directly to Claude Desktop.
//
// Modes:
//   AccountraTallyConnector.exe                      (double-click) opens the control panel in the browser
//   AccountraTallyConnector.exe --mcp                MCP server over stdio; this is how Claude Desktop starts it
//   AccountraTallyConnector.exe --call <tool> [json] run one tool and print the result
//
// Settings: environment variables (TALLY_URL, TALLY_COMPANY, TALLY_ALLOW_POSTING, TALLY_MAX_AMOUNT, TALLY_AUDIT_DIR)
// override %APPDATA%\TallyClaudeLink\settings.json, which the control panel edits. Settings are re-read on
// every tool call, so a change in the control panel applies immediately.
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TallyClaudeLink;

Console.OutputEncoding = new UTF8Encoding(false);
Console.InputEncoding = new UTF8Encoding(false);

using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(5) }) { Timeout = TimeSpan.FromSeconds(120) };
var tools = new Tools(Settings.Load, http);

if (args.Length >= 2 && args[0] == "--call")
{
    var a = args.Length >= 3 ? JsonNode.Parse(args[2])!.AsObject() : new JsonObject();
    var (text, isError) = await tools.CallAsync(args[1], a);
    Console.WriteLine(text);
    return isError ? 1 : 0;
}
if (args.Length >= 1 && args[0] is "--version" or "-v") { Console.WriteLine($"Accountra Tally Connector {AppInfo.Version}"); return 0; }

// Claude Desktop always pipes stdin. A double-click (or --panel) opens the control panel instead.
if (args.Contains("--link")) { Console.WriteLine($"Accountra Tally Connector {AppInfo.Version}: online link running. Keep this window open."); await Link.RunAsync(tools); return 0; }
var mcpMode = args.Contains("--mcp") || (args.Length == 0 && Console.IsInputRedirected);
if (!mcpMode)
{
    _ = Task.Run(() => Link.RunAsync(tools));
    await Panel.RunAsync(tools, http);
    return 0;
}

// MCP stdio: newline-delimited JSON-RPC on stdin/stdout. Logs go to stderr only.
var start = Settings.Load();
Console.Error.WriteLine($"Accountra Tally Connector {AppInfo.Version} | Tally {start.TallyUrl} | posting {(start.AllowPosting ? "ENABLED" : "disabled")}");
var stdout = Console.Out;
var writeLock = new SemaphoreSlim(1, 1);
async Task Send(JsonNode msg)
{
    await writeLock.WaitAsync();
    try { await stdout.WriteLineAsync(msg.ToJsonString()); await stdout.FlushAsync(); }
    finally { writeLock.Release(); }
}

string? line;
var pending = new List<Task>();
while ((line = await Console.In.ReadLineAsync()) is not null)
{
    if (string.IsNullOrWhiteSpace(line)) continue;
    JsonNode? msg;
    try { msg = JsonNode.Parse(line); }
    catch { await Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = null, ["error"] = new JsonObject { ["code"] = -32700, ["message"] = "Parse error" } }); continue; }
    if (msg is JsonObject o) pending.Add(Task.Run(async () => { var r = await Mcp.HandleAsync(o, tools, AppInfo.Version); if (r is not null) await Send(r); }));
    pending.RemoveAll(t => t.IsCompleted);
}
await Task.WhenAll(pending);
return 0;

static class AppInfo { public const string Version = "2.4.0"; }

sealed record Settings(string TallyUrl, string Company, bool AllowPosting, long MaxPaise, string AuditDir)
{
    public static string AppDataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AccountraTallyConnector");
    public static string FilePath => Path.Combine(AppDataDir, "settings.json");

    static JsonObject ReadFile(string path)
    {
        try { return File.Exists(path) ? (JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? []) : []; } catch { return []; }
    }

    public static Settings Load()
    {
        var j = ReadFile(Path.Combine(AppContext.BaseDirectory, "accountra-tally-connector.json"));
        foreach (var kv in ReadFile(FilePath).ToList()) j[kv.Key] = kv.Value?.DeepClone();
        string Get(string env, string key, string def)
        {
            var e = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrWhiteSpace(e) && !e.StartsWith("${")) return e.Trim();
            return j[key]?.ToString() is { Length: > 0 } v ? v : def;
        }
        var allow = Get("TALLY_ALLOW_POSTING", "allowPosting", "false");
        var max = decimal.TryParse(Get("TALLY_MAX_AMOUNT", "maxAmount", "1000000"), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var m) ? m : 1000000m;
        return new Settings(
            Get("TALLY_URL", "tallyUrl", "http://127.0.0.1:9000"),
            Get("TALLY_COMPANY", "company", ""),
            allow.Equals("true", StringComparison.OrdinalIgnoreCase) || allow == "1" || allow.Equals("yes", StringComparison.OrdinalIgnoreCase),
            (long)(max * 100),
            Get("TALLY_AUDIT_DIR", "auditDir", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "TallyClaudeAudit")));
    }

    public static string? LoadLinkCode() => Environment.GetEnvironmentVariable("ACCOUNTRA_LINK_CODE") is { Length: > 0 } e ? e : (string?)ReadFile(FilePath)["linkCode"];

    public static void SaveLinkCode(string? code)
    {
        Directory.CreateDirectory(AppDataDir);
        var j = ReadFile(FilePath);
        if (string.IsNullOrWhiteSpace(code)) j.Remove("linkCode"); else j["linkCode"] = code.Trim();
        File.WriteAllText(FilePath, j.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    public void Save()
    {
        Directory.CreateDirectory(AppDataDir);
        var j = ReadFile(FilePath); // keep linkCode
        j["tallyUrl"] = TallyUrl; j["company"] = Company; j["allowPosting"] = AllowPosting; j["maxAmount"] = MaxPaise / 100m;
        File.WriteAllText(FilePath, j.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}

static class Mcp
{
    static readonly string[] Versions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    public static async Task<JsonNode?> HandleAsync(JsonObject m, Tools tools, string version)
    {
        var id = m["id"]?.DeepClone();
        if (id is null) return null; // notification
        var method = (string?)m["method"];
        JsonObject Ok(JsonNode result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
        switch (method)
        {
            case "initialize":
                var requested = (string?)m["params"]?["protocolVersion"];
                return Ok(new JsonObject
                {
                    ["protocolVersion"] = Versions.Contains(requested) ? requested : Versions[1],
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = "accountra-tally-connector", ["title"] = "Accountra Tally Connector", ["version"] = version },
                    ["instructions"] = "This is the user's own Accountra Tally Connector connector, running on their PC next to TallyPrime. It is the ONLY source for Tally data and the ONLY way to write to Tally. " +
                        "For anything about Tally (company info, ledgers, groups, balances, trial balance, P&L, balance sheet, outstandings, stock, registers, day book, vouchers, posting entries, creating or altering ledgers, exporting data) use ONLY these tally_* tools. " +
                        "Do NOT use Supabase or any other connector, saved memories about older connectors, computer use / screen control of the TallyPrime window, a browser, or raw XML to Tally's port for Tally work. If a tally_* tool fails, report the error and ask the user; do not switch to another method. " +
                        "Use tally_export when the user wants full data or a file (CSV opens in Excel). Present results in the format the user asks for (tables, summaries, Excel layout). " +
                        "Look up exact ledger names before previewing. Never post without showing the preview and getting an explicit yes. Amounts are Indian rupees. Mention that the data came from Accountra Tally Connector.",
                });
            case "ping": return Ok(new JsonObject());
            case "tools/list": return Ok(new JsonObject { ["tools"] = JsonNode.Parse(Tools.Schema) });
            case "resources/list": return Ok(new JsonObject { ["resources"] = new JsonArray() });
            case "prompts/list": return Ok(new JsonObject { ["prompts"] = new JsonArray() });
            case "tools/call":
                var name = (string?)m["params"]?["name"] ?? "";
                var a = m["params"]?["arguments"] as JsonObject ?? [];
                var (text, isError) = await tools.CallAsync(name, (JsonObject)a.DeepClone());
                var res = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) };
                if (isError) res["isError"] = true;
                return Ok(res);
            default:
                return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" } };
        }
    }
}

sealed class Tools(Func<Settings> load, HttpClient http)
{
    Settings cfg = load();
    TallyClient tally => new(cfg.TallyUrl, cfg.Company, http);
    AuditLog audit => new(cfg.AuditDir);
    public AuditLog Audit => new(load().AuditDir);

    static readonly TimeSpan PreviewTtl = TimeSpan.FromMinutes(15);

    public async Task<(string Text, bool IsError)> CallAsync(string name, JsonObject a)
    {
        cfg = load();
        try
        {
            return name switch
            {
                "tally_status" => await Status(),
                "tally_find_ledgers" => await FindLedgers(a),
                "tally_list_voucher_types" => await VoucherTypes(a),
                "tally_day_book" => await DayBook(a),
                "tally_preview_voucher" => await Preview(a),
                "tally_report" => await Report(a),
                "tally_preview_ledger" => await PreviewLedger(a),
                "tally_preview_ledgers_bulk" => await PreviewLedgersBulk(a),
                "tally_preview_vouchers_bulk" => await PreviewVouchersBulk(a),
                "tally_post" or "tally_post_voucher" => await Post(a),
                "tally_activity_log" => Activity(a),
                "tally_export" => await Export(a),
                _ => ($"Unknown tool {name}", true),
            };
        }
        catch (Exception ex)
        {
            return (ex.Message, true);
        }
    }

    static string? S(JsonObject a, string k) => a[k] is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim() != "" ? s.Trim() : null;
    string Co(JsonObject a) => S(a, "company") ?? cfg.Company;
    static string Bal(decimal drPositive) => drPositive == 0 ? "0" : Vouchers.Rupees((long)Math.Round(Math.Abs(drPositive) * 100)) + (drPositive > 0 ? " Dr" : " Cr");

    async Task<(string, bool)> Status()
    {
        var companies = await tally.ListCompaniesAsync();
        return (string.Join("\n",
            $"Accountra Tally Connector {AppInfo.Version}: connected to TallyPrime at {cfg.TallyUrl}.",
            $"Open companies: {(companies.Count == 0 ? "(none)" : string.Join(", ", companies.Select(c => c.Name)))}",
            $"Default company: {(cfg.Company == "" ? "(whichever is active in Tally)" : cfg.Company)}",
            $"Posting: {(cfg.AllowPosting ? "ENABLED" : "DISABLED (preview only). Turn on 'Allow posting' in the Accountra Tally Connector control panel to post.")}",
            $"Safety limit per voucher: {Vouchers.Rupees(cfg.MaxPaise)}",
            $"Activity log: {audit.File}"), false);
    }

    async Task<(string, bool)> FindLedgers(JsonObject a)
    {
        var q = (S(a, "query") ?? "").ToLowerInvariant();
        var ledgers = await tally.ListLedgersAsync(Co(a));
        var hits = ledgers.Where(l => q == "" || l.Name.ToLowerInvariant().Contains(q) || l.Group.ToLowerInvariant().Contains(q)).Take(200).ToList();
        if (hits.Count == 0) return ($"No ledgers match \"{q}\".", false);
        return (string.Join("\n", hits.Select(l => $"{l.Name}  (group: {l.Group}{(l.BillWise ? ", bill-wise" : "")}; closing: {Bal(l.ClosingDrPositive)})")), false);
    }

    async Task<(string, bool)> VoucherTypes(JsonObject a)
    {
        var types = await tally.ListVoucherTypesAsync(Co(a));
        return (string.Join("\n", types.Select(t => $"{t.Name}  (base: {t.BaseType})")), false);
    }

    async Task<(string, bool)> DayBook(JsonObject a)
    {
        if (!DateTime.TryParse(S(a, "from"), out var from) || !DateTime.TryParse(S(a, "to"), out var to)) return ("from and to must be YYYY-MM-DD dates.", true);
        if (to < from || (to - from).TotalDays > 31) return ("Use a range of at most 31 days, with from before to.", true);
        var ledger = S(a, "ledger");
        var rows = await tally.VouchersAsync(from.ToString("yyyyMMdd"), to.ToString("yyyyMMdd"), Co(a));
        string C(System.Xml.Linq.XElement e, string n) => e.Elements().FirstOrDefault(x => x.Name.LocalName == n)?.Value.Trim() ?? "";
        var sb = new StringBuilder();
        var count = 0;
        foreach (var v in rows)
        {
            var lines = v.Elements().Where(x => x.Name.LocalName is "ALLLEDGERENTRIES.LIST" or "LEDGERENTRIES.LIST")
                .Select(x => (Ledger: C(x, "LEDGERNAME"), Amt: TallyClient.Amount(C(x, "AMOUNT")))).Where(x => x.Ledger != "").ToList();
            if (ledger is not null && !lines.Any(l => l.Ledger.Equals(ledger, StringComparison.OrdinalIgnoreCase))) continue;
            var d = C(v, "DATE");
            if (d.Length == 8) d = $"{d[..4]}-{d[4..6]}-{d[6..]}";
            sb.AppendLine($"{d}  {C(v, "VOUCHERTYPENAME")} #{C(v, "VOUCHERNUMBER")}  {C(v, "PARTYLEDGERNAME")}  {C(v, "NARRATION")}");
            foreach (var l in lines) sb.AppendLine($"    {(l.Amt < 0 ? "Dr" : "Cr")}  {l.Ledger,-34} {Vouchers.Rupees((long)Math.Round(Math.Abs(l.Amt) * 100)),16}");
            if (++count >= 300) { sb.AppendLine("(stopped at 300 vouchers; use a shorter range)"); break; }
        }
        return (count == 0 ? "No vouchers in that range." : sb.ToString().TrimEnd(), false);
    }

    async Task<(string, bool)> Preview(JsonObject a)
    {
        var company = Co(a);
        var ledgersTask = tally.ListLedgersAsync(company);
        var typesTask = tally.ListVoucherTypesAsync(company);
        var v = Vouchers.Validate(a, await ledgersTask, await typesTask, cfg.MaxPaise);
        var warn = v.Warnings.Count > 0 ? "\nWarnings:\n- " + string.Join("\n- ", v.Warnings) : "";
        if (!v.Ok) return ("Cannot post this voucher:\n- " + string.Join("\n- ", v.Errors) + warn, true);
        var fp = Vouchers.Fingerprint(v.Voucher, company);
        var allowDup = a["allow_duplicate"] is JsonValue dv && dv.TryGetValue<bool>(out var b) && b;
        if (!allowDup && audit.FindPosted(fp) is { } dup)
            return ($"An identical voucher was already posted on {dup["at"]} (Tally voucher id {dup["tallyVchId"]}). If the user really wants a second copy, preview again with allow_duplicate: true.", true);
        var id = "pv_" + Guid.NewGuid().ToString("N")[..8];
        audit.Write(new { @event = "previewed", kind = "voucher", previewId = id, company, fingerprint = fp, voucher = v.Voucher, xml = Vouchers.BuildXml(v.Voucher) });
        return (string.Join("\n",
            "PREVIEW ONLY. Nothing has been posted.", "",
            Vouchers.Summary(v.Voucher, company), warn, "",
            $"preview_id: {id} (valid 15 minutes, single use)",
            cfg.AllowPosting
                ? "Show this to the user. Post only after they clearly say yes, by calling tally_post with this preview_id."
                : "Posting is disabled in the Accountra Tally Connector control panel, so this can't be posted yet."), false);
    }

    static readonly string[] Reports = ["Trial Balance", "Balance Sheet", "Profit and Loss", "Bills Receivable", "Bills Payable", "Stock Summary", "Day Book", "Sales Register", "Purchase Register", "Cash Flow", "Funds Flow", "Ledger Outstandings", "Group Summary", "Cash/Bank Book(s)"];

    async Task<(string, bool)> Report(JsonObject a)
    {
        var name = S(a, "report") ?? "";
        var match = Reports.FirstOrDefault(r => r.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name;
        if (match == "") return ("report is required, e.g. " + string.Join(", ", Reports), true);
        var today = DateTime.Today;
        var fyStart = new DateTime(today.Month >= 4 ? today.Year : today.Year - 1, 4, 1);
        var from = DateTime.TryParse(S(a, "from"), out var f) ? f : fyStart;
        var to = DateTime.TryParse(S(a, "to"), out var t) ? t : today;
        var rows = await tally.ReportAsync(match, from.ToString("yyyyMMdd"), to.ToString("yyyyMMdd"), Co(a));
        if (rows.Count == 0) return ($"Tally returned no rows for \"{match}\" ({from:yyyy-MM-dd} to {to:yyyy-MM-dd}).", false);
        return ($"{match}, {from:yyyy-MM-dd} to {to:yyyy-MM-dd} (raw Tally rows; amounts: negative = Dr, positive = Cr):\n" + string.Join("\n", rows), false);
    }

    const int MaxBulk = 5000;

    async Task<(string, bool)> PreviewLedgersBulk(JsonObject a)
    {
        var company = Co(a);
        if (a["ledgers"] is not JsonArray items || items.Count == 0) return ("ledgers must be a non-empty list.", true);
        if (items.Count > MaxBulk) return ($"At most {MaxBulk} ledgers per batch. Split the list.", true);
        var lt = tally.ListLedgersAsync(company); var gt = tally.ListGroupsAsync(company);
        var ledgers = await lt; var groups = await gt;
        var defaultAction = S(a, "action") ?? "create";
        var ok = new List<LedgerChange>(); var bad = new List<string>(); var warnCount = 0;
        var i = 0;
        foreach (var node in items)
        {
            i++;
            if (node is not JsonObject o) { bad.Add($"#{i}: not an object"); continue; }
            if (o["action"] is null) o["action"] = defaultAction;
            var (vok, errors, warnings, change) = Ledgers.Validate(o, ledgers, groups);
            warnCount += warnings.Count;
            if (!vok) { bad.Add($"#{i} {(string?)o["name"]}: {string.Join(" ", errors)}"); continue; }
            ok.Add(change);
            if (change.Action == "Create") ledgers.Add(new Ledger(change.Name, change.Group ?? "", change.BillWise ?? false, 0)); // catch duplicates inside the batch
        }
        var badText = bad.Count == 0 ? "" : $"\n{bad.Count} row(s) have problems and will be skipped:\n- " + string.Join("\n- ", bad.Take(50)) + (bad.Count > 50 ? $"\n- …and {bad.Count - 50} more" : "");
        if (ok.Count == 0) return ("No valid ledgers to save." + badText, true);
        var chunks = ok.Chunk(200).Select(c => string.Concat(c.Select(Ledgers.BuildXml))).ToList();
        var byGroup = ok.GroupBy(c => c.Group ?? "(unchanged group)").OrderByDescending(g => g.Count()).Select(g => $"  {g.Key}: {g.Count()}");
        var summary = $"BULK ledgers: {ok.Count(c => c.Action == "Create")} to create, {ok.Count(c => c.Action == "Alter")} to alter\nBy group:\n{string.Join("\n", byGroup.Take(20))}\nFirst rows:\n" + string.Join("\n", ok.Take(15).Select(c => $"  {c.Action} {c.Name}{(c.Group is null ? "" : " → " + c.Group)}{(c.Gstin is null ? "" : " · GSTIN " + c.Gstin)}"));
        var id = "pv_" + Guid.NewGuid().ToString("N")[..8];
        audit.Write(new { @event = "previewed", kind = "ledger_bulk", previewId = id, company, summary, count = ok.Count, chunks });
        return (string.Join("\n", "PREVIEW ONLY. Nothing has been saved.", "", $"Company: {(company == "" ? "(active company in Tally)" : company)}", summary, badText, "",
            $"preview_id: {id} (valid 15 minutes, single use)",
            cfg.AllowPosting ? $"Show this to the user. Save all {ok.Count} only after they clearly say yes, by calling tally_post with this preview_id." : "Posting is disabled in the connector, so this can't be saved yet."), false);
    }

    async Task<(string, bool)> PreviewVouchersBulk(JsonObject a)
    {
        var company = Co(a);
        if (a["vouchers"] is not JsonArray items || items.Count == 0) return ("vouchers must be a non-empty list.", true);
        if (items.Count > 2000) return ("At most 2000 vouchers per batch. Split the list.", true);
        var lt = tally.ListLedgersAsync(company); var tt = tally.ListVoucherTypesAsync(company);
        var ledgers = await lt; var types = await tt;
        var ok = new List<Voucher>(); var fps = new HashSet<string>(); var bad = new List<string>();
        var i = 0; long total = 0;
        foreach (var node in items)
        {
            i++;
            if (node is not JsonObject o) { bad.Add($"#{i}: not an object"); continue; }
            var v = Vouchers.Validate(o, ledgers, types, cfg.MaxPaise);
            if (!v.Ok) { bad.Add($"#{i} ({(string?)o["voucher_type"]} {(string?)o["date"]}): {string.Join(" ", v.Errors)}"); continue; }
            var fp = Vouchers.Fingerprint(v.Voucher, company);
            if (!fps.Add(fp)) { bad.Add($"#{i}: identical to an earlier row in this batch"); continue; }
            if (audit.FindPosted(fp) is not null) { bad.Add($"#{i}: already posted earlier"); continue; }
            ok.Add(v.Voucher); total += v.Voucher.TotalPaise;
        }
        var badText = bad.Count == 0 ? "" : $"\n{bad.Count} row(s) have problems and will be skipped:\n- " + string.Join("\n- ", bad.Take(50)) + (bad.Count > 50 ? $"\n- …and {bad.Count - 50} more" : "");
        if (ok.Count == 0) return ("No valid vouchers to post." + badText, true);
        var chunks = ok.Chunk(100).Select(c => string.Concat(c.Select(Vouchers.BuildXml))).ToList();
        var byType = ok.GroupBy(v => v.VoucherType).Select(g => $"  {g.Key}: {g.Count()} · {Vouchers.Rupees(g.Sum(v => v.TotalPaise))}");
        var summary = $"BULK vouchers: {ok.Count} to post, total {Vouchers.Rupees(total)}\nBy type:\n{string.Join("\n", byType)}\nFirst rows:\n" + string.Join("\n", ok.Take(10).Select(v => $"  {v.Date} {v.VoucherType} {Vouchers.Rupees(v.TotalPaise)}  {string.Join(" / ", v.Lines.Select(l => l.Side + " " + l.Ledger))}"));
        var id = "pv_" + Guid.NewGuid().ToString("N")[..8];
        audit.Write(new { @event = "previewed", kind = "voucher_bulk", previewId = id, company, summary, count = ok.Count, totalPaise = total, chunks, fingerprints = ok.Select(v => Vouchers.Fingerprint(v, company)).ToList() });
        return (string.Join("\n", "PREVIEW ONLY. Nothing has been posted.", "", $"Company: {(company == "" ? "(active company in Tally)" : company)}", summary, badText, "",
            $"preview_id: {id} (valid 15 minutes, single use)",
            cfg.AllowPosting ? $"Show this to the user. Post all {ok.Count} only after they clearly say yes, by calling tally_post with this preview_id." : "Posting is disabled in the connector, so this can't be posted yet."), false);
    }

    async Task<(string, bool)> PostBulk(JsonObject pv, string id, string company, string kind)
    {
        var chunks = (pv["chunks"] as JsonArray ?? []).Select(n => (string)n!).ToList();
        audit.Write(new { @event = "post_started", previewId = id, company });
        int created = 0, altered = 0, errors = 0; var lineErrors = new List<string>(); string lastId = "";
        for (var c = 0; c < chunks.Count; c++)
        {
            try
            {
                var r = await tally.ImportAsync(kind == "ledger_bulk" ? "All Masters" : "Vouchers", chunks[c], company);
                created += r.Created; altered += r.Altered; errors += r.Errors + r.Exceptions; lineErrors.AddRange(r.LineErrors); if (r.LastVchId != "") lastId = r.LastVchId;
            }
            catch (Exception ex) { errors++; lineErrors.Add($"Batch {c + 1}: {ex.Message}"); }
        }
        var count = (int?)pv["count"] ?? 0;
        var evt = errors == 0 ? "posted" : "post_failed";
        audit.Write(new { @event = evt, kind, previewId = id, company, summary = $"{kind.Replace("_", " ")}: {created} created, {altered} altered, {errors} errors", created, altered, errors, lineErrors = lineErrors.Take(200), tallyVchId = lastId });
        if (kind == "voucher_bulk" && created > 0)
            foreach (var fp in (pv["fingerprints"] as JsonArray ?? []).Select(n => (string)n!)) audit.Write(new { @event = "posted", kind = "voucher_bulk_item", previewId = id, company, fingerprint = fp });
        var head = $"Saved to Tally: {created} created, {altered} altered out of {count}" + (errors > 0 ? $", {errors} error(s)." : ".");
        return (head + (lineErrors.Count > 0 ? "\nTally reported:\n- " + string.Join("\n- ", lineErrors.Take(30)) : ""), errors > 0 && created + altered == 0);
    }

    async Task<(string, bool)> PreviewLedger(JsonObject a)
    {
        var company = Co(a);
        var lt = tally.ListLedgersAsync(company);
        var gt = tally.ListGroupsAsync(company);
        var (ok, errors, warnings, change) = Ledgers.Validate(a, await lt, await gt);
        var warn = warnings.Count > 0 ? "\nWarnings:\n- " + string.Join("\n- ", warnings) : "";
        if (!ok) return ("Cannot save this ledger:\n- " + string.Join("\n- ", errors) + warn, true);
        var id = "pv_" + Guid.NewGuid().ToString("N")[..8];
        var summary = Ledgers.Summary(change, company);
        audit.Write(new { @event = "previewed", kind = "ledger", previewId = id, company, summary, xml = Ledgers.BuildXml(change) });
        return (string.Join("\n", "PREVIEW ONLY. Nothing has been saved.", "", summary, warn, "",
            $"preview_id: {id} (valid 15 minutes, single use)",
            cfg.AllowPosting ? "Show this to the user. Save only after they clearly say yes, by calling tally_post with this preview_id."
                             : "Posting is disabled in the Accountra Tally Connector control panel, so this can't be saved yet."), false);
    }

    async Task<(string, bool)> Post(JsonObject a)
    {
        if (!cfg.AllowPosting) return ("Posting is disabled. The user can turn on 'Allow posting' in the Accountra Tally Connector control panel.", true);
        if (!(a["user_confirmed"] is JsonValue cv && cv.TryGetValue<bool>(out var c) && c)) return ("user_confirmed must be true, after the user approves the preview.", true);
        var id = S(a, "preview_id") ?? "";
        var (pv, err) = audit.TakePreview(id, PreviewTtl);
        if (pv is null) return (err!, true);
        var company = (string?)pv["company"] ?? "";
        var kind = (string?)pv["kind"] ?? "voucher";
        if (kind is "ledger_bulk" or "voucher_bulk") return await PostBulk(pv, id, company, kind);
        if (kind == "ledger")
        {
            audit.Write(new { @event = "post_started", previewId = id, company });
            var lr = await tally.ImportAsync("All Masters", (string)pv["xml"]!, company);
            var lok = lr.Created + lr.Altered == 1 && lr.Errors == 0 && lr.Exceptions == 0;
            audit.Write(new { @event = lok ? "posted" : "post_failed", kind, previewId = id, company, summary = (string?)pv["summary"], created = lr.Created, altered = lr.Altered, errors = lr.Errors, lineErrors = lr.LineErrors });
            if (!lok) return ($"Tally did not save the ledger (created {lr.Created}, altered {lr.Altered}, errors {lr.Errors}).\n" + (lr.LineErrors.Count > 0 ? string.Join("\n", lr.LineErrors) : lr.Raw[..Math.Min(1500, lr.Raw.Length)]), true);
            return ($"Saved in Tally ({(lr.Created == 1 ? "created" : "altered")}).\n\n{pv["summary"]}", false);
        }
        var fp = (string)pv["fingerprint"]!;
        if (audit.FindPosted(fp) is { } dup) return ($"This voucher was already posted on {dup["at"]}. Not posting again.", true);
        var voucher = pv["voucher"]!.Deserialize<Voucher>()!;
        if (voucher.TotalPaise > cfg.MaxPaise) return ($"Total is over the safety limit of {Vouchers.Rupees(cfg.MaxPaise)}.", true);
        audit.Write(new { @event = "post_started", previewId = id, company, fingerprint = fp });
        var r = await tally.ImportVoucherAsync((string)pv["xml"]!, company);
        var ok = r.Created == 1 && r.Errors == 0 && r.Exceptions == 0;
        audit.Write(new { @event = ok ? "posted" : "post_failed", kind, previewId = id, company, fingerprint = fp, tallyVchId = r.LastVchId, created = r.Created, errors = r.Errors, exceptions = r.Exceptions, lineErrors = r.LineErrors, voucher });
        if (!ok) return ($"Tally did not create the voucher (created {r.Created}, errors {r.Errors}, exceptions {r.Exceptions}).\n" + (r.LineErrors.Count > 0 ? string.Join("\n", r.LineErrors) : r.Raw[..Math.Min(1500, r.Raw.Length)]), true);
        return ($"Posted to Tally. Voucher id {(r.LastVchId == "" ? "(not returned)" : r.LastVchId)}.\n\n{Vouchers.Summary(voucher, company)}", false);
    }

    static string Csv(IEnumerable<IEnumerable<string>> rows) =>
        string.Join("\r\n", rows.Select(r => string.Join(",", r.Select(c => c.Contains(',') || c.Contains('"') || c.Contains('\n') ? "\"" + c.Replace("\"", "\"\"") + "\"" : c))));
    static string Num(decimal d) => d.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);

    async Task<(string, bool)> Export(JsonObject a)
    {
        var dataset = (S(a, "dataset") ?? "").ToLowerInvariant();
        var today = DateTime.Today;
        var fyStart = new DateTime(today.Month >= 4 ? today.Year : today.Year - 1, 4, 1);
        var from = DateTime.TryParse(S(a, "from"), out var f) ? f : fyStart;
        var to = DateTime.TryParse(S(a, "to"), out var t) ? t : today;
        if (to < from) return ("to must be after from.", true);
        var rows = new List<List<string>>();
        string title;
        switch (dataset)
        {
            case "ledgers":
            {
                title = "Ledgers";
                rows.Add(["Ledger", "Group", "Bill-wise", "Closing Dr", "Closing Cr"]);
                foreach (var l in await tally.ListLedgersAsync(Co(a)))
                    rows.Add([l.Name, l.Group, l.BillWise ? "Yes" : "No", l.ClosingDrPositive > 0 ? Num(l.ClosingDrPositive) : "", l.ClosingDrPositive < 0 ? Num(-l.ClosingDrPositive) : ""]);
                break;
            }
            case "vouchers":
            {
                if ((to - from).TotalDays > 366) return ("Use a range of at most one year for vouchers.", true);
                title = $"Vouchers {from:yyyy-MM-dd} to {to:yyyy-MM-dd}";
                var ledgerFilter = S(a, "ledger");
                rows.Add(["Date", "Voucher Type", "Voucher No", "Party", "Narration", "Ledger", "Dr", "Cr"]);
                string C(System.Xml.Linq.XElement e, string n) => e.Elements().FirstOrDefault(x => x.Name.LocalName == n)?.Value.Trim() ?? "";
                // One month at a time keeps each Tally request small.
                for (var start = from; start <= to; start = start.AddMonths(1))
                {
                    var end = start.AddMonths(1).AddDays(-1) < to ? start.AddMonths(1).AddDays(-1) : to;
                    foreach (var v in await tally.VouchersAsync(start.ToString("yyyyMMdd"), end.ToString("yyyyMMdd"), Co(a)))
                    {
                        var lines = v.Elements().Where(x => x.Name.LocalName is "ALLLEDGERENTRIES.LIST" or "LEDGERENTRIES.LIST")
                            .Select(x => (Ledger: C(x, "LEDGERNAME"), Amt: TallyClient.Amount(C(x, "AMOUNT")))).Where(x => x.Ledger != "").ToList();
                        if (ledgerFilter is not null && !lines.Any(l => l.Ledger.Equals(ledgerFilter, StringComparison.OrdinalIgnoreCase))) continue;
                        var d = C(v, "DATE"); if (d.Length == 8) d = $"{d[..4]}-{d[4..6]}-{d[6..]}";
                        foreach (var l in lines)
                            rows.Add([d, C(v, "VOUCHERTYPENAME"), C(v, "VOUCHERNUMBER"), C(v, "PARTYLEDGERNAME"), C(v, "NARRATION"), l.Ledger, l.Amt < 0 ? Num(-l.Amt) : "", l.Amt > 0 ? Num(l.Amt) : ""]);
                    }
                }
                break;
            }
            case "report":
            {
                var report = S(a, "report") ?? "";
                if (report == "") return ("report is required for dataset report.", true);
                title = $"{report} {from:yyyy-MM-dd} to {to:yyyy-MM-dd}";
                var r = await tally.ReportAsync(report, from.ToString("yyyyMMdd"), to.ToString("yyyyMMdd"), Co(a), 100000);
                rows.AddRange(r.Select(x => x.Split(" | ").ToList()));
                break;
            }
            default:
                return ("dataset must be ledgers, vouchers or report.", true);
        }
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) is { Length: > 0 } docs ? docs : cfg.AuditDir, "Accountra Exports");
        Directory.CreateDirectory(dir);
        var safe = string.Concat(title.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) || ch == '/' ? '-' : ch));
        var file = Path.Combine(dir, $"{safe} ({DateTime.Now:yyyyMMdd-HHmmss}).csv");
        var csv = Csv(rows);
        await File.WriteAllTextAsync(file, csv, new UTF8Encoding(true)); // BOM so Excel shows ₹ and Hindi text correctly
        var dataRows = Math.Max(0, rows.Count - (dataset == "report" ? 0 : 1));
        var preview = Csv(rows.Take(301));
        return ($"{title}: {dataRows} rows exported from Accountra Tally Connector.\nSaved to: {file}\n" + (rows.Count > 301 ? "First 300 rows below (the file has everything):\n" : "") + preview, false);
    }

    (string, bool) Activity(JsonObject a)
    {
        var limit = a["limit"] is JsonValue lv && lv.TryGetValue<int>(out var n) ? Math.Clamp(n, 1, 100) : 20;
        var rows = audit.All().Where(e => (string?)e["event"] is "previewed" or "posted" or "post_failed" && (string?)e["kind"] != "voucher_bulk_item").TakeLast(limit).Reverse().ToList();
        if (rows.Count == 0) return ("No activity yet.", false);
        return (string.Join("\n", rows.Select(e =>
        {
            if ((string?)e["kind"] is "ledger_bulk" or "voucher_bulk") return $"{e["at"]}  {(string?)e["event"],-11} {((string?)e["summary"] ?? "").Split('\n')[0]}";
            if ((string?)e["kind"] == "ledger") return $"{e["at"]}  {(string?)e["event"],-11} ledger: {((string?)e["summary"] ?? "").Split('\n').ElementAtOrDefault(1)}";
            var v = e["voucher"];
            var total = (long?)v?["TotalPaise"] ?? 0;
            return $"{e["at"]}  {(string?)e["event"],-11} {v?["VoucherType"]} {v?["Date"]} {Vouchers.Rupees(total)}  {((string?)e["tallyVchId"] is { Length: > 0 } t ? "vch " + t : "")}";
        })), false);
    }

    public const string Schema = """
[
 {"name":"tally_status","title":"Check Tally connection","description":"Accountra Tally Connector (the user's own connector): check that TallyPrime is reachable, list open companies, and show whether posting is enabled. Use the tally_* tools for ALL Tally work; never use a browser to reach Tally.","inputSchema":{"type":"object","properties":{}},"annotations":{"readOnlyHint":true}},
 {"name":"tally_find_ledgers","title":"Find ledgers and balances","description":"Search ledgers by name or group. Returns exact ledger names, group and closing balance. Use exact names from here when previewing a voucher.","inputSchema":{"type":"object","properties":{"query":{"type":"string","description":"Part of a ledger or group name. Empty lists the first 200."},"company":{"type":"string","description":"Tally company. Empty = default company."}}},"annotations":{"readOnlyHint":true}},
 {"name":"tally_list_voucher_types","title":"List voucher types","description":"List voucher types in the company with their base type (Payment, Receipt, Journal, Contra, Sales, Purchase...).","inputSchema":{"type":"object","properties":{"company":{"type":"string"}}},"annotations":{"readOnlyHint":true}},
 {"name":"tally_day_book","title":"Show vouchers for a period","description":"List vouchers (date, type, number, party, narration, ledger lines) between two dates, optionally only those touching one ledger. Max 31 days per call.","inputSchema":{"type":"object","properties":{"from":{"type":"string","description":"YYYY-MM-DD"},"to":{"type":"string","description":"YYYY-MM-DD"},"ledger":{"type":"string","description":"Optional exact ledger name"},"company":{"type":"string"}},"required":["from","to"]},"annotations":{"readOnlyHint":true}},
 {"name":"tally_preview_voucher","title":"Preview a voucher (no posting)","description":"Validate an accounting voucher against the live Tally company and return a readable preview and a preview_id. Nothing is written. Always show the preview to the user and get an explicit yes before calling tally_post.","inputSchema":{"type":"object","properties":{"company":{"type":"string"},"voucher_type":{"type":"string","description":"Exact voucher type, e.g. Payment, Receipt, Journal, Contra"},"date":{"type":"string","description":"YYYY-MM-DD"},"narration":{"type":"string"},"reference":{"type":"string","description":"Bill / cheque / UTR reference. Used for duplicate detection."},"voucher_number":{"type":"string","description":"Leave empty to let Tally auto-number."},"party_ledger":{"type":"string","description":"Party ledger for Payment/Receipt/Sales/Purchase, if any."},"entries":{"type":"array","minItems":2,"items":{"type":"object","properties":{"ledger":{"type":"string"},"side":{"type":"string","enum":["Dr","Cr"]},"amount":{"type":"number","exclusiveMinimum":0,"description":"Rupees, positive"},"bill":{"type":"object","properties":{"name":{"type":"string"},"type":{"type":"string","enum":["New Ref","Agst Ref","Advance","On Account"]}},"required":["name","type"]}},"required":["ledger","side","amount"]}},"allow_duplicate":{"type":"boolean","description":"Only true if the user confirmed an identical entry should be posted again."}},"required":["voucher_type","date","entries"]},"annotations":{"readOnlyHint":true}},
 {"name":"tally_report","title":"Tally report","description":"Export a built-in Tally report for a period: Trial Balance, Balance Sheet, Profit and Loss, Bills Receivable, Bills Payable, Stock Summary, Day Book, Sales Register, Purchase Register, Cash Flow, Funds Flow, Ledger Outstandings, Group Summary, Cash/Bank Book(s). Defaults to the current financial year to date.","inputSchema":{"type":"object","properties":{"report":{"type":"string"},"from":{"type":"string","description":"YYYY-MM-DD"},"to":{"type":"string","description":"YYYY-MM-DD"},"company":{"type":"string"}},"required":["report"]},"annotations":{"readOnlyHint":true}},
 {"name":"tally_preview_ledger","title":"Preview creating or altering a ledger","description":"Validate a new ledger or a change to an existing one (rename, group, opening balance, bill-wise, mailing name, address, state, PIN, GSTIN, phone, email) and return a preview and preview_id. Nothing is saved. Only the fields you give are changed. Show the preview and get an explicit yes before calling tally_post.","inputSchema":{"type":"object","properties":{"action":{"type":"string","enum":["create","alter"]},"name":{"type":"string","description":"Ledger name (existing name when altering)"},"new_name":{"type":"string","description":"Rename to this (alter only)"},"group":{"type":"string","description":"Parent group, e.g. Sundry Debtors"},"opening_balance":{"type":"object","properties":{"amount":{"type":"number","minimum":0},"side":{"type":"string","enum":["Dr","Cr"]}},"required":["amount"]},"bill_wise":{"type":"boolean"},"mailing_name":{"type":"string"},"address":{"type":"string","description":"Up to 5 lines separated by newlines"},"state":{"type":"string"},"pincode":{"type":"string"},"gstin":{"type":"string"},"phone":{"type":"string"},"email":{"type":"string"},"company":{"type":"string"}},"required":["action","name"]},"annotations":{"readOnlyHint":true}},
 {"name":"tally_preview_ledgers_bulk","title":"Preview creating or altering many ledgers","description":"Validate up to 5000 ledgers in one batch (same fields as tally_preview_ledger per item) and return one summary preview and preview_id. Invalid rows are listed and skipped. Nothing is saved until tally_post.","inputSchema":{"type":"object","properties":{"action":{"type":"string","enum":["create","alter"],"description":"Default action for items without one"},"ledgers":{"type":"array","items":{"type":"object","properties":{"action":{"type":"string","enum":["create","alter"]},"name":{"type":"string"},"new_name":{"type":"string"},"group":{"type":"string"},"opening_balance":{"type":"object","properties":{"amount":{"type":"number","minimum":0},"side":{"type":"string","enum":["Dr","Cr"]}}},"bill_wise":{"type":"boolean"},"mailing_name":{"type":"string"},"address":{"type":"string"},"state":{"type":"string"},"pincode":{"type":"string"},"gstin":{"type":"string"},"phone":{"type":"string"},"email":{"type":"string"}},"required":["name"]}},"company":{"type":"string"}},"required":["ledgers"]},"annotations":{"readOnlyHint":true}},
 {"name":"tally_preview_vouchers_bulk","title":"Preview posting many vouchers","description":"Validate up to 2000 accounting vouchers in one batch (each item has the same fields as tally_preview_voucher) and return one summary preview and preview_id. Invalid or duplicate rows are listed and skipped. Nothing is posted until tally_post.","inputSchema":{"type":"object","properties":{"vouchers":{"type":"array","items":{"type":"object"}},"company":{"type":"string"}},"required":["vouchers"]},"annotations":{"readOnlyHint":true}},
 {"name":"tally_post","title":"Save a previewed voucher or ledger to Tally","description":"Write to Tally exactly what an earlier preview (single or bulk voucher/ledger) showed. This WRITES to the books. Only call after the user saw the preview and clearly said yes.","inputSchema":{"type":"object","properties":{"preview_id":{"type":"string"},"user_confirmed":{"type":"boolean","description":"Must be true: the user explicitly approved this exact preview."}},"required":["preview_id","user_confirmed"]},"annotations":{"readOnlyHint":false,"destructiveHint":false,"idempotentHint":false,"openWorldHint":false}},
 {"name":"tally_export","title":"Export Tally data","description":"Extract full data from Tally and save it as a CSV file (opens in Excel) in Documents\\Accountra Exports, and return the rows. dataset: ledgers (all ledgers with group and closing balance), vouchers (every voucher line for a period, up to one year, optionally for one ledger), or report (any built-in report such as Trial Balance, Balance Sheet, Profit and Loss, Bills Receivable, Bills Payable, Stock Summary). Dates default to the current financial year to date.","inputSchema":{"type":"object","properties":{"dataset":{"type":"string","enum":["ledgers","vouchers","report"]},"report":{"type":"string"},"from":{"type":"string","description":"YYYY-MM-DD"},"to":{"type":"string","description":"YYYY-MM-DD"},"ledger":{"type":"string","description":"vouchers only: exact ledger name"},"company":{"type":"string"}},"required":["dataset"]},"annotations":{"readOnlyHint":true}},
 {"name":"tally_activity_log","title":"Show recent activity","description":"Show recent previews and posts made through this link.","inputSchema":{"type":"object","properties":{"limit":{"type":"integer","minimum":1,"maximum":100}}},"annotations":{"readOnlyHint":true}}
]
""";
}
