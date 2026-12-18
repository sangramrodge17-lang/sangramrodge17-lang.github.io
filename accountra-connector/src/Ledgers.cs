using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TallyClaudeLink;

public sealed record LedgerChange(string Action, string Name, string? NewName, string? Group, long? OpeningPaise, string? OpeningSide,
    bool? BillWise, string? MailingName, List<string>? Address, string? State, string? Pincode, string? Gstin, string? Phone, string? Email,
    Ledger? Existing);

/// <summary>Validation and XML for creating or altering ledger masters. No delete.</summary>
public static class Ledgers
{
    static string Norm(string? s) => string.Join(' ', (s ?? "").Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    static string? S(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim() != "" ? s.Trim() : null;

    public static (bool Ok, List<string> Errors, List<string> Warnings, LedgerChange Change) Validate(JsonObject a, List<Ledger> ledgers, List<string> groups)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var action = (S(a, "action") ?? "").ToLowerInvariant() switch { "create" => "Create", "alter" => "Alter", _ => "" };
        if (action == "") errors.Add("action must be \"create\" or \"alter\".");
        var name = S(a, "name") ?? "";
        if (name == "") errors.Add("name is required.");
        var existing = ledgers.FirstOrDefault(l => Norm(l.Name) == Norm(name));
        if (action == "Create" && existing is not null) errors.Add($"A ledger named \"{existing.Name}\" already exists. Use action \"alter\" to change it.");
        if (action == "Alter" && existing is null)
        {
            var stem = Norm(name).Length >= 4 ? Norm(name)[..4] : Norm(name);
            var close = ledgers.Where(x => stem != "" && Norm(x.Name).Contains(stem)).Take(5).Select(x => x.Name).ToList();
            errors.Add($"Ledger \"{name}\" not found." + (close.Count > 0 ? $" Did you mean: {string.Join(", ", close)}?" : ""));
        }

        var groupIn = S(a, "group");
        string? group = null;
        if (groupIn is not null)
        {
            group = groups.FirstOrDefault(g => Norm(g) == Norm(groupIn));
            if (group is null)
            {
                var close = groups.Where(g => Norm(g).Contains(Norm(groupIn).Split(' ')[0])).Take(6).ToList();
                errors.Add($"Group \"{groupIn}\" not found." + (close.Count > 0 ? $" Did you mean: {string.Join(", ", close)}?" : ""));
            }
        }
        else if (action == "Create") errors.Add("group is required when creating a ledger (e.g. Sundry Debtors, Indirect Expenses, Bank Accounts).");

        var newName = S(a, "new_name");
        if (newName is not null && ledgers.Any(l => Norm(l.Name) == Norm(newName) && !ReferenceEquals(l, existing)))
            errors.Add($"Cannot rename: a ledger named \"{newName}\" already exists.");

        long? opening = null; string? side = null;
        if (a["opening_balance"] is JsonObject ob)
        {
            decimal amt = 0;
            try { amt = ob["amount"]?.GetValue<decimal>() ?? 0; } catch { errors.Add("opening_balance.amount must be a number."); }
            side = S(ob, "side");
            if (amt < 0) errors.Add("opening_balance.amount must be zero or positive; use side Dr or Cr.");
            if (amt != 0 && side is not ("Dr" or "Cr")) errors.Add("opening_balance.side must be \"Dr\" or \"Cr\".");
            opening = (long)Math.Round(amt * 100m, MidpointRounding.AwayFromZero);
            if (action == "Alter") warnings.Add("Changing an opening balance changes the books from the start of the year. Make sure this is intended.");
        }

        var gstin = S(a, "gstin")?.ToUpperInvariant();
        if (gstin is not null && !Regex.IsMatch(gstin, "^[0-9]{2}[A-Z0-9]{10}[0-9A-Z]Z[0-9A-Z]$")) errors.Add($"GSTIN \"{gstin}\" doesn't look valid (15 characters, e.g. 27ABCDE1234F1Z5).");
        var pin = S(a, "pincode");
        if (pin is not null && !Regex.IsMatch(pin, "^[1-9][0-9]{5}$")) errors.Add($"PIN code \"{pin}\" must be 6 digits.");
        var email = S(a, "email");
        if (email is not null && !Regex.IsMatch(email, @"^[^@\s]+@[^@\s]+\.[^@\s]+$")) errors.Add($"Email \"{email}\" doesn't look valid.");
        bool? billWise = a["bill_wise"] is JsonValue bw && bw.TryGetValue<bool>(out var b) ? b : null;
        var address = S(a, "address")?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(5).ToList();

        var change = new LedgerChange(action, existing?.Name ?? name, newName, group, opening, side, billWise, S(a, "mailing_name"), address, S(a, "state"), pin, gstin, S(a, "phone"), email, existing);
        if (action == "Alter" && newName is null && group is null && opening is null && billWise is null && change.MailingName is null && address is null && change.State is null && pin is null && gstin is null && change.Phone is null && email is null)
            errors.Add("Nothing to change. Give at least one field to alter.");
        return (errors.Count == 0, errors, warnings, change);
    }

    public static string BuildXml(LedgerChange c)
    {
        string E(string s) => TallyClient.Esc(s);
        var sb = new StringBuilder($"<LEDGER NAME=\"{E(c.Name)}\" ACTION=\"{c.Action}\">");
        var finalName = c.NewName ?? (c.Action == "Create" ? c.Name : null);
        if (finalName is not null) sb.Append($"<NAME.LIST TYPE=\"String\"><NAME>{E(finalName)}</NAME></NAME.LIST>");
        if (c.Group is not null) sb.Append($"<PARENT>{E(c.Group)}</PARENT>");
        if (c.BillWise is not null) sb.Append($"<ISBILLWISEON>{(c.BillWise.Value ? "Yes" : "No")}</ISBILLWISEON>");
        if (c.OpeningPaise is not null)
        {
            var signed = c.OpeningSide == "Dr" ? -c.OpeningPaise.Value : c.OpeningPaise.Value; // Tally: negative = Dr
            sb.Append($"<OPENINGBALANCE>{(signed / 100m).ToString("0.00", CultureInfo.InvariantCulture)}</OPENINGBALANCE>");
        }
        if (c.MailingName is not null) sb.Append($"<MAILINGNAME.LIST TYPE=\"String\"><MAILINGNAME>{E(c.MailingName)}</MAILINGNAME></MAILINGNAME.LIST>");
        if (c.Address is not null) sb.Append("<ADDRESS.LIST TYPE=\"String\">" + string.Concat(c.Address.Select(l => $"<ADDRESS>{E(l)}</ADDRESS>")) + "</ADDRESS.LIST>");
        if (c.State is not null) sb.Append($"<LEDSTATENAME>{E(c.State)}</LEDSTATENAME>");
        if (c.Pincode is not null) sb.Append($"<PINCODE>{E(c.Pincode)}</PINCODE>");
        if (c.Gstin is not null) sb.Append($"<PARTYGSTIN>{E(c.Gstin)}</PARTYGSTIN><GSTREGISTRATIONTYPE>Regular</GSTREGISTRATIONTYPE>");
        if (c.Phone is not null) sb.Append($"<LEDGERPHONE>{E(c.Phone)}</LEDGERPHONE>");
        if (c.Email is not null) sb.Append($"<EMAIL>{E(c.Email)}</EMAIL>");
        sb.Append("</LEDGER>");
        return sb.ToString();
    }

    public static string Summary(LedgerChange c, string company)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Company: {(company == "" ? "(active company in Tally)" : company)}");
        sb.AppendLine(c.Action == "Create" ? $"CREATE ledger \"{c.Name}\"" : $"ALTER ledger \"{c.Name}\" (currently group {c.Existing?.Group})");
        void F(string label, object? v) { if (v is not null) sb.AppendLine($"  {label,-16} {v}"); }
        F("New name:", c.NewName);
        F("Group:", c.Group);
        if (c.OpeningPaise is not null) F("Opening balance:", Vouchers.Rupees(c.OpeningPaise.Value) + (c.OpeningPaise == 0 ? "" : " " + c.OpeningSide));
        F("Bill-wise:", c.BillWise is null ? null : (c.BillWise.Value ? "Yes" : "No"));
        F("Mailing name:", c.MailingName);
        F("Address:", c.Address is null ? null : string.Join(", ", c.Address));
        F("State:", c.State);
        F("PIN code:", c.Pincode);
        F("GSTIN:", c.Gstin);
        F("Phone:", c.Phone);
        F("Email:", c.Email);
        return sb.ToString().TrimEnd();
    }
}
