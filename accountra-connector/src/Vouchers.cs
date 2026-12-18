using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TallyClaudeLink;

public sealed record Line(string Ledger, string Group, string Side, long Paise, string? BillName, string? BillType);

public sealed record Voucher(string VoucherType, string Date, string VoucherNumber, string Reference, string Narration, string PartyLedger, List<Line> Lines, long TotalPaise);

public sealed record Validation(bool Ok, List<string> Errors, List<string> Warnings, Voucher Voucher);

public static class Vouchers
{
    static readonly CultureInfo IN = CultureInfo.GetCultureInfo("en-IN");
    public static string Rupees(long paise) => "₹" + (paise / 100m).ToString("N2", IN);
    static string Norm(string? s) => string.Join(' ', (s ?? "").Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    static string? Str(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static Validation Validate(JsonObject input, List<Ledger> ledgers, List<VoucherType> types, long maxPaise)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var byName = ledgers.GroupBy(l => Norm(l.Name)).ToDictionary(g => g.Key, g => g.First());
        var typeByName = types.GroupBy(t => Norm(t.Name)).ToDictionary(g => g.Key, g => g.First());

        var vtName = Str(input, "voucher_type") ?? "";
        typeByName.TryGetValue(Norm(vtName), out var vt);
        if (vt is null) errors.Add($"Voucher type \"{vtName}\" does not exist in this company.");
        else if (System.Text.RegularExpressions.Regex.IsMatch(vt.BaseType, "sales|purchase|stock|delivery|receipt note|rejection|physical|manufactur", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            warnings.Add($"\"{vt.Name}\" is a {vt.BaseType}-type voucher. This link posts accounting-only entries (no stock items, no automatic GST lines). Check the preview carefully.");

        var date = Str(input, "date") ?? "";
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) errors.Add($"Date \"{date}\" must be YYYY-MM-DD.");
        else if (d > DateTime.Today.AddDays(1)) warnings.Add($"Date {date} is in the future.");

        var lines = new List<Line>();
        long dr = 0, cr = 0;
        var entries = input["entries"] as JsonArray ?? [];
        if (entries.Count < 2) errors.Add("A voucher needs at least two ledger lines (one debit, one credit).");
        var i = 0;
        foreach (var node in entries)
        {
            i++;
            if (node is not JsonObject e) { errors.Add($"Line {i}: invalid."); continue; }
            var name = Str(e, "ledger") ?? "";
            var side = Str(e, "side") ?? "";
            decimal amt = 0;
            try { amt = e["amount"]?.GetValue<decimal>() ?? 0; } catch { }
            var paise = (long)Math.Round(amt * 100m, MidpointRounding.AwayFromZero);
            byName.TryGetValue(Norm(name), out var l);
            if (l is null)
            {
                var stem = Norm(name).Length >= 4 ? Norm(name)[..4] : Norm(name);
                var close = ledgers.Where(x => stem != "" && Norm(x.Name).Contains(stem)).Take(5).Select(x => x.Name).ToList();
                errors.Add($"Line {i}: ledger \"{name}\" not found." + (close.Count > 0 ? $" Did you mean: {string.Join(", ", close)}?" : ""));
            }
            if (paise <= 0) errors.Add($"Line {i}: amount must be a positive number.");
            if (side != "Dr" && side != "Cr") errors.Add($"Line {i}: side must be \"Dr\" or \"Cr\".");
            if (side == "Dr") dr += paise;
            if (side == "Cr") cr += paise;
            var bill = e["bill"] as JsonObject;
            if (l is { BillWise: true } && bill is null) warnings.Add($"\"{l.Name}\" is bill-wise. No bill reference given, so Tally will post it On Account.");
            lines.Add(new Line(l?.Name ?? name, l?.Group ?? "?", side, paise, bill is null ? null : Str(bill, "name"), bill is null ? null : Str(bill, "type")));
        }
        if (dr != cr) errors.Add($"Debits ({Rupees(dr)}) and credits ({Rupees(cr)}) do not balance. Difference {Rupees(Math.Abs(dr - cr))}.");
        if (dr > maxPaise) errors.Add($"Total {Rupees(dr)} is over the safety limit of {Rupees(maxPaise)} set in the link settings.");

        var partyIn = Str(input, "party_ledger");
        string party = "";
        if (!string.IsNullOrWhiteSpace(partyIn))
        {
            if (byName.TryGetValue(Norm(partyIn), out var p)) party = p.Name;
            else errors.Add($"Party ledger \"{partyIn}\" not found.");
        }
        var v = new Voucher(vt?.Name ?? vtName, date, Str(input, "voucher_number") ?? "", Str(input, "reference") ?? "", Str(input, "narration") ?? "", party, lines, dr);
        return new Validation(errors.Count == 0, errors, warnings, v);
    }

    // Tally convention: debit = ISDEEMEDPOSITIVE Yes with a negative AMOUNT; credit = No with a positive AMOUNT.
    public static string BuildXml(Voucher v)
    {
        static string Fmt(long p) => (p / 100m).ToString("0.00", CultureInfo.InvariantCulture);
        string E(string s) => TallyClient.Esc(s);
        var date = v.Date.Replace("-", "");
        var sb = new StringBuilder();
        sb.Append($"<VOUCHER VCHTYPE=\"{E(v.VoucherType)}\" ACTION=\"Create\" OBJVIEW=\"Accounting Voucher View\"><DATE>{date}</DATE><EFFECTIVEDATE>{date}</EFFECTIVEDATE><VOUCHERTYPENAME>{E(v.VoucherType)}</VOUCHERTYPENAME>");
        if (v.VoucherNumber != "") sb.Append($"<VOUCHERNUMBER>{E(v.VoucherNumber)}</VOUCHERNUMBER>");
        if (v.Reference != "") sb.Append($"<REFERENCE>{E(v.Reference)}</REFERENCE>");
        sb.Append($"<NARRATION>{E(v.Narration)}</NARRATION>");
        if (v.PartyLedger != "") sb.Append($"<PARTYLEDGERNAME>{E(v.PartyLedger)}</PARTYLEDGERNAME>");
        foreach (var l in v.Lines)
        {
            var isDr = l.Side == "Dr";
            var signed = isDr ? -l.Paise : l.Paise;
            sb.Append($"<ALLLEDGERENTRIES.LIST><LEDGERNAME>{E(l.Ledger)}</LEDGERNAME><ISDEEMEDPOSITIVE>{(isDr ? "Yes" : "No")}</ISDEEMEDPOSITIVE><ISPARTYLEDGER>{(l.Ledger == v.PartyLedger ? "Yes" : "No")}</ISPARTYLEDGER><AMOUNT>{Fmt(signed)}</AMOUNT>");
            if (l.BillName is not null)
                sb.Append($"<BILLALLOCATIONS.LIST><NAME>{E(l.BillName)}</NAME><BILLTYPE>{E(l.BillType ?? "New Ref")}</BILLTYPE><AMOUNT>{Fmt(signed)}</AMOUNT></BILLALLOCATIONS.LIST>");
            sb.Append("</ALLLEDGERENTRIES.LIST>");
        }
        sb.Append("</VOUCHER>");
        return sb.ToString();
    }

    public static string Summary(Voucher v, string company)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Company:      {(company == "" ? "(active company in Tally)" : company)}");
        sb.AppendLine($"Voucher type: {v.VoucherType}");
        sb.AppendLine($"Date:         {v.Date}");
        if (v.VoucherNumber != "") sb.AppendLine($"Number:       {v.VoucherNumber}");
        if (v.Reference != "") sb.AppendLine($"Reference:    {v.Reference}");
        sb.AppendLine($"Narration:    {(v.Narration == "" ? "(none)" : v.Narration)}");
        sb.AppendLine();
        foreach (var l in v.Lines)
            sb.AppendLine($"  {l.Side}  {l.Ledger,-34} {Rupees(l.Paise),16}{(l.BillName is null ? "" : $"   [{l.BillType}: {l.BillName}]")}");
        sb.AppendLine($"  {"",-37} {new string('-', 16)}");
        sb.Append($"  {"Total",-37} {Rupees(v.TotalPaise),16}");
        return sb.ToString();
    }

    public static string Fingerprint(Voucher v, string company)
    {
        var key = JsonSerializer.Serialize(new object[] { Norm(company), v.VoucherType, v.Date, v.TotalPaise, Norm(v.Reference), v.Lines.Select(l => new object[] { Norm(l.Ledger), l.Side, l.Paise }) });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
    }
}

/// <summary>Append-only JSONL log of previews and posts, plus pending previews, kept on the Tally PC.</summary>
public sealed class AuditLog
{
    readonly string dir;
    public string File => Path.Combine(dir, "tally-claude-link-audit.jsonl");
    static readonly object gate = new();
    public AuditLog(string dir) { this.dir = dir; }

    public void Write(object entry)
    {
        lock (gate)
        {
            Directory.CreateDirectory(dir);
            var node = new JsonObject { ["at"] = DateTimeOffset.Now.ToString("o") };
            foreach (var kv in JsonSerializer.SerializeToNode(entry)!.AsObject().ToList()) node[kv.Key] = kv.Value?.DeepClone();
            System.IO.File.AppendAllText(File, node.ToJsonString() + "\n");
        }
    }

    public List<JsonObject> All()
    {
        lock (gate)
        {
            if (!System.IO.File.Exists(File)) return [];
            return System.IO.File.ReadAllLines(File).Where(l => l.Trim() != "").Select(l => JsonNode.Parse(l)!.AsObject()).ToList();
        }
    }

    public JsonObject? FindPosted(string fingerprint) =>
        All().FirstOrDefault(e => (string?)e["event"] == "posted" && (string?)e["fingerprint"] == fingerprint);

    /// <summary>The preview record for an id, if it exists, is unexpired and has not been posted.</summary>
    public (JsonObject? Preview, string? Error) TakePreview(string id, TimeSpan ttl)
    {
        var all = All();
        var pv = all.LastOrDefault(e => (string?)e["event"] == "previewed" && (string?)e["previewId"] == id);
        if (pv is null) return (null, $"Preview {id} not found. Run tally_preview_voucher first.");
        if (all.Any(e => (string?)e["previewId"] == id && ((string?)e["event"] is "posted" or "post_failed" or "post_started")))
            return (null, $"Preview {id} was already used. Make a new preview to post again.");
        if (DateTimeOffset.Now - DateTimeOffset.Parse((string)pv["at"]!) > ttl) return (null, $"Preview {id} expired. Make a new preview.");
        return (pv, null);
    }
}
