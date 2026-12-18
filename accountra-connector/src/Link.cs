using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TallyClaudeLink;

/// <summary>Online link: lets Claude on the web and phone use this connector through the Accountra
/// online service. This PC only makes outgoing HTTPS requests; TallyPrime is never exposed.</summary>
static class Link
{
    public sealed record Code(string Url, string AgentKey, string McpSecret)
    {
        public string ConnectorUrl => $"{Url.TrimEnd('/')}/mcp/{McpSecret}";
        public static Code? Parse(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            try
            {
                var b64 = s.Trim().Replace('-', '+').Replace('_', '/');
                b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
                var j = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(b64)))!.AsObject();
                var url = (string?)j["u"]; var a = (string?)j["a"]; var m = (string?)j["m"];
                if (url is null || a is null || m is null || !(url.StartsWith("https://") || url.StartsWith("http://127.0.0.1"))) return null;
                return new Code(url, a, m);
            }
            catch { return null; }
        }
    }

    public static volatile string Status = "off";
    public static DateTimeOffset? LastContact;
    public static int JobsDone;

    public static async Task RunAsync(Tools tools, CancellationToken ct = default)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = true, ConnectTimeout = TimeSpan.FromSeconds(15) }) { Timeout = TimeSpan.FromSeconds(45) };
        var schema = JsonNode.Parse(Tools.Schema);
        var backoff = 2;
        while (!ct.IsCancellationRequested)
        {
            var code = Code.Parse(Settings.LoadLinkCode());
            if (code is null) { Status = "off"; await Task.Delay(3000, ct); continue; }
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, code.Url.TrimEnd('/') + "/agent/poll")
                { Content = new StringContent(new JsonObject { ["version"] = AppInfo.Version, ["tools"] = schema!.DeepClone() }.ToJsonString(), Encoding.UTF8, "application/json") };
                req.Headers.Add("x-agent-key", code.AgentKey);
                using var res = await http.SendAsync(req, ct);
                if ((int)res.StatusCode == 401) { Status = "bad-code"; await Task.Delay(15000, ct); continue; }
                res.EnsureSuccessStatusCode();
                Status = "online"; LastContact = DateTimeOffset.Now; backoff = 2;
                var body = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct));
                if (body?["job"] is JsonObject job)
                {
                    var id = (long)job["id"]!;
                    var (text, isError) = await tools.CallAsync((string)job["tool"]!, job["args"] as JsonObject ?? []);
                    var result = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) };
                    if (isError) result["isError"] = true;
                    using var r2 = new HttpRequestMessage(HttpMethod.Post, code.Url.TrimEnd('/') + "/agent/result")
                    { Content = new StringContent(new JsonObject { ["id"] = id, ["result"] = result }.ToJsonString(), Encoding.UTF8, "application/json") };
                    r2.Headers.Add("x-agent-key", code.AgentKey);
                    using var res2 = await http.SendAsync(r2, ct);
                    JobsDone++;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch
            {
                Status = "offline";
                await Task.Delay(TimeSpan.FromSeconds(backoff), ct);
                backoff = Math.Min(backoff * 2, 30);
            }
        }
    }
}
