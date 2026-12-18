using System.Globalization;
using System.Security;
using System.Text;
using System.Xml.Linq;

namespace TallyClaudeLink;

public sealed record Ledger(string Name, string Group, bool BillWise, decimal ClosingDrPositive);
public sealed record VoucherType(string Name, string BaseType);
public sealed record Company(string Name, string StartingFrom);
public sealed record ImportResult(int Created, int Altered, int Errors, int Exceptions, string LastVchId, List<string> LineErrors, string Raw);

/// <summary>Talks to TallyPrime's XML/HTTP port. Reads masters and vouchers, and creates vouchers.
/// There is deliberately no alter or delete.</summary>
public sealed class TallyClient(string url, string defaultCompany, HttpClient http)
{
    public string Url => url;
    public string DefaultCompany => defaultCompany;

    public static string Esc(string? s) => SecurityElement.Escape(s ?? "") ?? "";

    public async Task<string> SendAsync(string xml, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(xml, Encoding.UTF8, "text/xml") };
        req.Headers.ConnectionClose = true;
        req.Headers.ExpectContinue = false;
        HttpResponseMessage res;
        try { res = await http.SendAsync(req, ct); }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"Cannot reach TallyPrime at {url}. Open TallyPrime and check F1 > Settings > Connectivity (port 9000). ({ex.Message})");
        }
        catch (TaskCanceledException)
        {
            throw new InvalidOperationException($"TallyPrime did not answer in time at {url}.");
        }
        using (res)
        {
            var body = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode) throw new InvalidOperationException($"Tally returned HTTP {(int)res.StatusCode}");
            return TallyXml.Sanitize(body);
        }
    }

    string CompanyVar(string? company)
    {
        var c = string.IsNullOrWhiteSpace(company) ? defaultCompany : company;
        return string.IsNullOrWhiteSpace(c) ? "" : $"<SVCURRENTCOMPANY>{Esc(c)}</SVCURRENTCOMPANY>";
    }

    async Task<List<XElement>> CollectionAsync(string id, string type, string[] fetch, string? company, string extraVars = "")
    {
        var xml = $"""
<ENVELOPE><HEADER><VERSION>1</VERSION><TALLYREQUEST>Export</TALLYREQUEST><TYPE>Collection</TYPE><ID>{id}</ID></HEADER>
<BODY><DESC><STATICVARIABLES><SVEXPORTFORMAT>$$SysName:XML</SVEXPORTFORMAT>{CompanyVar(company)}{extraVars}</STATICVARIABLES>
<TDL><TDLMESSAGE><COLLECTION NAME="{id}" ISMODIFY="No"><TYPE>{type}</TYPE>{string.Concat(fetch.Select(f => $"<FETCH>{f}</FETCH>"))}</COLLECTION></TDLMESSAGE></TDL></DESC></BODY></ENVELOPE>
""";
        var doc = XDocument.Parse(await SendAsync(xml));
        var tag = type.ToUpperInvariant();
        return doc.Descendants().Where(e => e.Name.LocalName == tag).ToList();
    }

    static string Name(XElement e) => (string?)e.Attribute("NAME") ?? Child(e, "NAME");
    static string Child(XElement e, string name) => e.Elements().FirstOrDefault(x => x.Name.LocalName == name)?.Value.Trim() ?? "";

    public static decimal Amount(string s) =>
        decimal.TryParse(s.Replace(",", "").Replace("Dr", "").Replace("Cr", "").Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : 0m;

    public async Task<List<Company>> ListCompaniesAsync()
    {
        var rows = await CollectionAsync("ClaudeLinkCompanies", "Company", ["Name", "StartingFrom"], "");
        return rows.Select(r => new Company(Name(r), Child(r, "STARTINGFROM"))).Where(c => c.Name != "").ToList();
    }

    public async Task<List<Ledger>> ListLedgersAsync(string? company)
    {
        var rows = await CollectionAsync("ClaudeLinkLedgers", "Ledger", ["Name", "Parent", "IsBillWiseOn", "ClosingBalance"], company);
        // Tally AMOUNT sign: negative = Dr. Convert to DrPositive.
        return rows.Select(r => new Ledger(Name(r), Child(r, "PARENT"), Child(r, "ISBILLWISEON").Equals("Yes", StringComparison.OrdinalIgnoreCase), -Amount(Child(r, "CLOSINGBALANCE"))))
                   .Where(l => l.Name != "").ToList();
    }

    public async Task<List<VoucherType>> ListVoucherTypesAsync(string? company)
    {
        var rows = await CollectionAsync("ClaudeLinkVchTypes", "VoucherType", ["Name", "Parent"], company);
        return rows.Select(r => { var n = Name(r); var p = Child(r, "PARENT"); return new VoucherType(n, p == "" ? n : p); }).Where(v => v.Name != "").ToList();
    }

    public async Task<List<XElement>> VouchersAsync(string from, string to, string? company)
    {
        var vars = $"<SVFROMDATE TYPE=\"Date\">{from}</SVFROMDATE><SVTODATE TYPE=\"Date\">{to}</SVTODATE>";
        var rows = await CollectionAsync("ClaudeLinkVouchers", "Voucher",
            ["DATE", "VOUCHERTYPENAME", "VOUCHERNUMBER", "NARRATION", "PARTYLEDGERNAME", "ALLLEDGERENTRIES.LIST", "ALLLEDGERENTRIES.LIST.LEDGERNAME", "ALLLEDGERENTRIES.LIST.AMOUNT"],
            company, vars);
        // Some TallyPrime releases ignore SVFROMDATE/SVTODATE for collections and return every voucher,
        // so apply the period here as well. DATE comes back as yyyyMMdd.
        return rows.Where(v => { var d = Child(v, "DATE"); return d.Length == 8 && string.CompareOrdinal(d, from) >= 0 && string.CompareOrdinal(d, to) <= 0; })
                   .OrderBy(v => Child(v, "DATE")).ToList();
    }

    public async Task<List<string>> ListGroupsAsync(string? company)
    {
        var rows = await CollectionAsync("ClaudeLinkGroups", "Group", ["Name"], company);
        return rows.Select(Name).Where(n => n != "").ToList();
    }

    /// <summary>Exports a built-in Tally report and flattens it into text rows (one per repeating record).</summary>
    public async Task<List<string>> ReportAsync(string report, string from, string to, string? company, int maxRows = 400)
    {
        var xml = $"<ENVELOPE><HEADER><VERSION>1</VERSION><TALLYREQUEST>Export</TALLYREQUEST><TYPE>Data</TYPE><ID>{Esc(report)}</ID></HEADER><BODY><DESC><STATICVARIABLES><SVFROMDATE TYPE=\"Date\">{from}</SVFROMDATE><SVTODATE TYPE=\"Date\">{to}</SVTODATE><SVEXPORTFORMAT>$$SysName:XML</SVEXPORTFORMAT>{CompanyVar(company)}<EXPLODEFLAG>No</EXPLODEFLAG></STATICVARIABLES></DESC></BODY></ENVELOPE>";
        var raw = await SendAsync(xml);
        var doc = XDocument.Parse(raw);
        var root = doc.Root!;
        // Some exports wrap rows in BODY/DATA; use the deepest element that has many element children.
        var container = root.DescendantsAndSelf().Where(e => e.HasElements).OrderByDescending(e => e.Elements().Count()).First();
        var rows = new List<string>();
        string? first = null;
        var cur = new List<string>();
        foreach (var el in container.Elements())
        {
            first ??= el.Name.LocalName;
            if (el.Name.LocalName == first && cur.Count > 0) { rows.Add(string.Join(" | ", cur)); cur.Clear(); if (rows.Count >= maxRows) break; }
            cur.AddRange(el.DescendantsAndSelf().Where(x => !x.HasElements && x.Value.Trim() != "").Select(x => x.Value.Trim()));
        }
        if (cur.Count > 0 && rows.Count < maxRows) rows.Add(string.Join(" | ", cur));
        return rows;
    }

    public Task<ImportResult> ImportVoucherAsync(string voucherXml, string? company) => ImportAsync("Vouchers", voucherXml, company);

    public async Task<ImportResult> ImportAsync(string reportName, string messageXml, string? company)
    {
        // TallyPrime's documented import request: HEADER VERSION 1 + TALLYREQUEST Import + TYPE Data + ID <report>.
        // (Mixing VERSION 1 with the older "Import Data" request makes TallyPrime answer "Unknown Request".)
        var modern = $"<ENVELOPE><HEADER><VERSION>1</VERSION><TALLYREQUEST>Import</TALLYREQUEST><TYPE>Data</TYPE><ID>{reportName}</ID></HEADER><BODY><DESC><STATICVARIABLES>{CompanyVar(company)}</STATICVARIABLES></DESC><DATA><TALLYMESSAGE xmlns:UDF=\"TallyUDF\">{messageXml}</TALLYMESSAGE></DATA></BODY></ENVELOPE>";
        var raw = await SendAsync(modern);
        if (raw.Contains("Unknown Request", StringComparison.OrdinalIgnoreCase))
        {
            // Older Tally releases only understand the classic envelope (without VERSION). Nothing was imported, so retrying is safe.
            var classic = $"<ENVELOPE><HEADER><TALLYREQUEST>Import Data</TALLYREQUEST></HEADER><BODY><IMPORTDATA><REQUESTDESC><REPORTNAME>{reportName}</REPORTNAME><STATICVARIABLES>{CompanyVar(company)}</STATICVARIABLES></REQUESTDESC><REQUESTDATA><TALLYMESSAGE xmlns:UDF=\"TallyUDF\">{messageXml}</TALLYMESSAGE></REQUESTDATA></IMPORTDATA></BODY></ENVELOPE>";
            raw = await SendAsync(classic);
        }
        int Num(string tag) => int.TryParse(System.Text.RegularExpressions.Regex.Match(raw, $"<{tag}>(\\d+)</{tag}>").Groups[1].Value, out var n) ? n : 0;
        var lastId = System.Text.RegularExpressions.Regex.Match(raw, "<LASTVCHID>([^<]*)</LASTVCHID>").Groups[1].Value;
        var lineErrors = System.Text.RegularExpressions.Regex.Matches(raw, "<LINEERROR>([\\s\\S]*?)</LINEERROR>").Select(m => m.Groups[1].Value.Trim()).ToList();
        if (raw.Contains("Unknown Request", StringComparison.OrdinalIgnoreCase)) lineErrors.Add("TallyPrime did not accept the import request (Unknown Request).");
        return new ImportResult(Num("CREATED"), Num("ALTERED"), Num("ERRORS"), Num("EXCEPTIONS"), lastId, lineErrors, raw);
    }
}
