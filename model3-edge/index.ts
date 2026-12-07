import "jsr:@supabase/functions-js/edge-runtime.d.ts";

const corsHeaders = {
  "Access-Control-Allow-Origin": "*",
  "Access-Control-Allow-Methods": "GET, POST, OPTIONS",
  "Access-Control-Allow-Headers": "authorization, apikey, x-client-info, content-type",
  "Access-Control-Max-Age": "86400",
};
const jsonHeaders = { ...corsHeaders, "Content-Type": "application/json; charset=utf-8" };
const reports = new Set([
  "bank_summary", "ledger_statement", "ledger_balance", "trial_balance", "sales_summary", "purchase_summary",
  "balance_sheet", "ledger_search", "company_overview", "billwise_outstanding", "debtors_ageing", "creditors_ageing",
  "financial_ratio", "investment_summary", "reconciliation", "external_reconciliation", "snapshot_exploration", "conversation", "clarify",
]);

type Row = Record<string, unknown>;
type Context = { supabaseUrl: string; headers: Record<string, string>; userId: string; company: Row };

function jsonResponse(body: unknown, status = 200) { return new Response(JSON.stringify(body), { status, headers: jsonHeaders }); }
function errorResult(message: string, status: number) { return jsonResponse({ ok: false, answer: message, title: "Unable to complete analysis", insights: [], warning: message, mode: "insufficient_data" }, status); }
function dateOrDefault(value: unknown, fallback: string) { return typeof value === "string" && /^\d{8}$/.test(value) ? value : fallback; }
function normalize(value: unknown) { return String(value ?? "").trim().toUpperCase().replace(/\s+/g, " "); }
function text(value: unknown, fallback = "—") { return value === null || value === undefined || String(value).trim() === "" ? fallback : String(value); }
function num(value: unknown) { const n = typeof value === "number" ? value : Number(String(value ?? "").replace(/,/g, "")); return Number.isFinite(n) ? n : 0; }
function requestedFormat(question: string) {
  const q = question.toLowerCase();
  if (/\b(csv|comma[- ]separated)\b/.test(q)) return "CSV";
  if (/\b(json|api payload|machine[- ]readable)\b/.test(q)) return "JSON";
  if (/\b(excel|xlsx|spreadsheet|workbook)\b/.test(q)) return "Excel-ready workbook";
  if (/\b(pdf|printable|print[- ]ready|pdf[- ]ready)\b/.test(q)) return "print-ready report";
  if (/\b(html|web page|web[- ]ready)\b/.test(q)) return "HTML table";
  if (/\b(markdown|md|markdown table)\b/.test(q)) return "Markdown table";
  if (/\b(auditor|audit|structured|tabular|table|columns|format|formatted|report)\b/.test(q)) return "auditor-friendly verified table";
  if (/\b(list|bullet|bullets|points)\b/.test(q)) return "bullet list";
  return "conversational answer with verified table when rows apply";
}
function requestedColumns(question: string) {
  const lower = question.toLowerCase();
  const columns: string[] = [];
  const candidates: Array<[RegExp, string]> = [
    [/\bdate\b/, "Date"], [/voucher\s*(?:no|number|#)\b/, "VoucherNumber"], [/\btype\b|voucher type/, "VoucherType"],
    [/particular|party|customer|vendor|supplier/, "Particulars"], [/narration|remarks?|description/, "Narration"],
    [/\bdebit\b|dr\b/, "Debit"], [/\bcredit\b|cr\b/, "Credit"], [/running\s*balance|closing\s*balance|balance/, "RunningBalance"],
    [/reference|ref\.?\s*no/, "Reference"], [/due\s*date/, "DueDate"], [/amount|value|total/, "Amount"],
  ];
  for (const [pattern, column] of candidates) if (pattern.test(lower) && !columns.includes(column)) columns.push(column);
  return columns.slice(0, 12);
}
function money(value: unknown) { return new Intl.NumberFormat("en-IN", { minimumFractionDigits: 2, maximumFractionDigits: 2 }).format(num(value)); }
function isoDate(value: unknown) { const s = String(value ?? ""); return /^\d{4}-\d{2}-\d{2}$/.test(s) ? s : ""; }
function daysBetween(from: string, to: string) { const a = Date.parse(`${from}T00:00:00Z`); const b = Date.parse(`${to}T00:00:00Z`); return Number.isFinite(a) && Number.isFinite(b) ? Math.floor((b - a) / 86400000) : null; }
function exactLedger(name: unknown, known: string[]) { const wanted = normalize(name); return known.find((ledger) => normalize(ledger) === wanted) || ""; }
function editDistance(a: string, b: string) {
  const left = a.replace(/[^A-Z0-9]/g, ""); const right = b.replace(/[^A-Z0-9]/g, "");
  if (!left || !right) return Math.max(left.length, right.length);
  const previous = Array.from({ length: right.length + 1 }, (_, i) => i);
  for (let i = 1; i <= left.length; i++) { const current = [i]; for (let j = 1; j <= right.length; j++) current[j] = Math.min(current[j - 1] + 1, previous[j] + 1, previous[j - 1] + (left[i - 1] === right[j - 1] ? 0 : 1)); for (let j = 0; j <= right.length; j++) previous[j] = current[j]; }
  return previous[right.length];
}
function resolveLedger(name: unknown, known: string[]) {
  const wanted = normalize(name); if (!wanted) return { ledger: "", confidence: 0, fuzzy: false };
  const exact = exactLedger(wanted, known); if (exact) return { ledger: exact, confidence: 1, fuzzy: false };
  const compact = wanted.replace(/[^A-Z0-9]/g, "");
  const ranked = known.map((candidate) => { const normalized = normalize(candidate); const candidateCompact = normalized.replace(/[^A-Z0-9]/g, ""); const contains = normalized.includes(wanted) || wanted.includes(normalized) || (compact.length > 3 && (candidateCompact.includes(compact) || compact.includes(candidateCompact))); const distance = editDistance(wanted, normalized); const scale = Math.max(wanted.length, normalized.length, 1); return { candidate, score: contains ? 0.94 : 1 - distance / scale }; }).sort((a, b) => b.score - a.score);
  const best = ranked[0]; return best && best.score >= (wanted.length <= 4 ? 0.9 : 0.72) ? { ledger: best.candidate, confidence: Math.max(0, Math.min(1, best.score)), fuzzy: true } : { ledger: "", confidence: 0, fuzzy: false };
}
function field(row: Row, ...names: string[]) { for (const name of names) if (row[name] !== undefined && row[name] !== null && String(row[name]).trim() !== "") return row[name]; return ""; }
function externalValue(row: Row, names: string[]) { const entries = Object.entries(row); for (const name of names) { const wanted = normalize(name).replace(/[^A-Z0-9]/g, ""); const found = entries.find(([key, value]) => normalize(key).replace(/[^A-Z0-9]/g, "") === wanted || (wanted.length > 3 && normalize(key).replace(/[^A-Z0-9]/g, "").includes(wanted))); if (found && String(found[1] ?? "").trim()) return found[1]; } return ""; }
function externalDate(value: unknown) { const raw = String(value ?? "").trim(); if (/^\d{4}-\d{2}-\d{2}/.test(raw)) return raw.slice(0, 10); const m = raw.match(/^(\d{1,2})[\/-](\d{1,2})[\/-](\d{2,4})$/); return m ? `${m[3].length === 2 ? `20${m[3]}` : m[3]}-${m[2].padStart(2, "0")}-${m[1].padStart(2, "0")}` : ""; }
function externalAmount(row: Row) { const value = externalValue(row, ["amount", "total", "net amount", "debit", "credit", "value", "transaction amount"]); return Math.abs(num(value)); }

async function restRows(url: string, headers: Record<string, string>) {
  const response = await fetch(url, { headers });
  if (!response.ok) throw new Error(`Backend snapshot query failed (${response.status})`);
  const rows = await response.json().catch(() => []);
  return Array.isArray(rows) ? rows as Row[] : [];
}
async function upsertRest(url: string, payload: unknown[], headers: Record<string, string>) {
  for (let i = 0; i < payload.length; i += 1000) {
    const response = await fetch(url, { method: "POST", headers: { ...headers, Prefer: "resolution=merge-duplicates,return=minimal" }, body: JSON.stringify(payload.slice(i, i + 1000)) });
    if (!response.ok) throw new Error(`Snapshot row upsert failed (${response.status}): ${await response.text()}`);
  }
}

async function backendContext(req: Request, companyName: string): Promise<Context | null> { const authorization = req.headers.get("authorization"); const supabaseUrl = Deno.env.get("SUPABASE_URL"); const anonKey = Deno.env.get("SUPABASE_ANON_KEY"); if (!authorization || !supabaseUrl || !anonKey) return null; const headers = { apikey: anonKey, Authorization: authorization, "Content-Type": "application/json" }; const userResponse = await fetch(`${supabaseUrl}/auth/v1/user`, { headers }); if (!userResponse.ok) return null; const user = await userResponse.json() as { id?: string }; if (!user.id) return null; const rows = await restRows(`${supabaseUrl}/rest/v1/model3_companies?owner_id=eq.${encodeURIComponent(user.id)}&select=id,name,tally_guid,sync_mode,synced_from,synced_to,synced_at&order=synced_at.desc&limit=100`, headers); const requested = normalize(companyName); const exact = requested ? rows.find((row) => normalize(row.name) === requested) : undefined; const compatible = requested ? rows.find((row) => { const stored = normalize(row.name); return stored.includes(requested) || requested.includes(stored); }) : undefined; const company = exact || compatible || rows[0]; return company?.id ? { supabaseUrl, headers, userId: user.id, company } : null; }
function tableUrl(context: Context, table: string, filters: string, select: string, order = "") { return `${context.supabaseUrl}/rest/v1/${table}?company_id=eq.${encodeURIComponent(String(context.company.id))}${filters}${select ? `&select=${encodeURIComponent(select)}` : ""}${order ? `&order=${order}` : ""}`; }

async function loadBackendPlanContext(req: Request, body: Row) {
  const context = await backendContext(req, typeof body.company === "string" ? body.company : ""); if (!context) return [];
  return (await restRows(tableUrl(context, "model3_ledgers", "", "name", "name.asc") + "&limit=10000", context.headers)).map((row) => String(row.name ?? "").trim()).filter(Boolean);
}

function sourceMeta(context: Context, tool: string, counts: Row, warnings: string[] = []) {
  return { tool, source: `Supabase synchronized snapshot (${text(context.company.name)})`, companyId: context.company.id, syncedAt: context.company.synced_at ?? null, syncPeriod: { from: context.company.synced_from ?? null, to: context.company.synced_to ?? null }, counts, warnings, trace: { verified: warnings.length === 0, sourceTables: Object.keys(counts), generatedAt: new Date().toISOString() } };
}

async function loadTool(req: Request, body: Row, plan: Row) {
  const context = await backendContext(req, typeof body.company === "string" ? body.company : ""); if (!context) return null;
  const cid = encodeURIComponent(String(context.company.id)); const from = plan.fromDate as string; const to = plan.toDate as string; const warnings: string[] = [];
  if (plan.fuzzyLedger) warnings.push(`Ledger name was resolved using a close match: “${text(plan.ledgerName)}”. Verify the source ledger before relying on a filing or posting decision.`);
  const ledgers = await restRows(`${context.supabaseUrl}/rest/v1/model3_ledgers?company_id=eq.${cid}&select=name,parent,opening,closing,gstin,pan,group_path,credit_days&order=name.asc&limit=10000`, context.headers);
  const report = String(plan.report ?? "");

  if (report === "external_reconciliation") {
    const attachment = body.externalFile && typeof body.externalFile === "object" ? body.externalFile as Row : {};
    const uploaded = Array.isArray(attachment.rows) ? attachment.rows.slice(0, 1500) as Row[] : [];
    if (!uploaded.length) return { rows: [], totals: { uploaded: 0, matched: 0, missingInTally: 0, missingInUpload: 0, amountDifferences: 0, ambiguous: 0 }, formula: "A match requires a unique reference/date/party candidate and an amount within ₹0.01.", ...sourceMeta(context, "external_reconciliation", { uploaded: 0 }, ["The attachment contained no normalized data rows."]) };
    const vouchers = await restRows(`${context.supabaseUrl}/rest/v1/model3_vouchers?company_id=eq.${cid}&select=id,voucher_date,voucher_type,voucher_number,party,narration,is_cancelled,is_optional&order=voucher_date.asc&limit=100000`, context.headers);
    const entries = await restRows(`${context.supabaseUrl}/rest/v1/model3_entries?company_id=eq.${cid}&select=voucher_id,amount&limit=200000`, context.headers);
    const totals = new Map<string, number>(); for (const entry of entries) totals.set(String(entry.voucher_id ?? ""), (totals.get(String(entry.voucher_id ?? "")) || 0) + Math.abs(num(entry.amount)));
    const active = vouchers.filter((v) => !Boolean(v.is_cancelled));
    const used = new Set<string>(); const output: Row[] = []; let matched = 0; let missingInTally = 0; let differences = 0; let ambiguous = 0;
    for (let index = 0; index < uploaded.length; index += 1) {
      const row = uploaded[index]; const ref = String(externalValue(row, ["reference", "ref", "voucher number", "voucher no", "invoice number", "document number", "transaction id"])).trim(); const party = String(externalValue(row, ["party", "customer", "vendor", "supplier", "description", "particulars", "narration"])).trim(); const date = externalDate(externalValue(row, ["date", "transaction date", "invoice date", "voucher date"])); const amount = externalAmount(row);
      const candidates = active.filter((v) => { const vRef = String(v.voucher_number ?? "").trim(); const vParty = String(v.party ?? "").trim(); const sameRef = ref && vRef && normalize(ref) === normalize(vRef); const sameDate = !date || String(v.voucher_date ?? "").slice(0, 10) === date; const sameParty = !party || !vParty || normalize(party).includes(normalize(vParty)) || normalize(vParty).includes(normalize(party)); const closeAmount = amount <= 0 || Math.abs((totals.get(String(v.id)) || 0) - amount) <= 0.01; return (sameRef || (!ref && sameDate && sameParty && closeAmount)) && sameDate && sameParty; });
      const available = candidates.filter((v) => !used.has(String(v.id))); const chosen = available[0]; const status = available.length > 1 ? "Ambiguous" : !chosen ? "Missing in Tally" : Math.abs((totals.get(String(chosen.id)) || 0) - amount) > 0.01 && amount > 0 ? "Amount difference" : "Matched";
      if (status === "Matched") { matched++; used.add(String(chosen.id)); } else if (status === "Missing in Tally") missingInTally++; else if (status === "Amount difference") { differences++; used.add(String(chosen.id)); } else ambiguous++;
      output.push({ SourceRow: index + 1, ExternalReference: ref, ExternalDate: date, ExternalParty: party, ExternalAmount: amount, TallyDate: chosen?.voucher_date ?? "", TallyVoucherNumber: chosen?.voucher_number ?? "", TallyParty: chosen?.party ?? "", TallyAmount: chosen ? totals.get(String(chosen.id)) || 0 : "", Difference: chosen ? (totals.get(String(chosen.id)) || 0) - amount : "", Status: status });
    }
    const missingInUpload = active.filter((v) => !used.has(String(v.id))).length;
    const warnings: string[] = [`Uploaded file: ${text(attachment.fileName, "external statement")}; rows considered: ${uploaded.length}.`, "Amount matching uses absolute synchronized entry totals; review sign conventions and duplicated references before relying on the result."];
    if (missingInUpload) warnings.push(`${missingInUpload} active Tally voucher(s) were not represented by a matched external row.`);
    return { rows: output, totals: { uploaded: uploaded.length, matched, missingInTally, missingInUpload, amountDifferences: differences, ambiguous }, formula: "Matched = unique reference/date/party candidate with absolute Tally entry total within ₹0.01 of the external amount. Cancelled vouchers are excluded.", ...sourceMeta(context, "external_reconciliation", { uploaded: uploaded.length, activeVouchers: active.length, entryLines: entries.length, matched, missingInTally, missingInUpload }, warnings) };
  }

  if (report === "conversation") return { rows: [], ...sourceMeta(context, "conversation", { companies: 1 }) };
  if (report === "company_overview") {
    const [vouchers, entries, bills, inventory] = await Promise.all([
      restRows(`${context.supabaseUrl}/rest/v1/model3_vouchers?company_id=eq.${cid}&select=id&limit=100000`, context.headers),
      restRows(`${context.supabaseUrl}/rest/v1/model3_entries?company_id=eq.${cid}&select=id&limit=100000`, context.headers),
      restRows(`${context.supabaseUrl}/rest/v1/model3_bills?company_id=eq.${cid}&select=id&limit=100000`, context.headers),
      restRows(`${context.supabaseUrl}/rest/v1/model3_inventory?company_id=eq.${cid}&select=id&limit=100000`, context.headers),
    ]);
    if (!bills.length) warnings.push("No bill-allocation rows are stored for this snapshot; bill-wise ageing cannot be treated as complete.");
    return { rows: [{ Dataset: "Companies", Count: 1 }, { Dataset: "Ledgers", Count: ledgers.length }, { Dataset: "Vouchers", Count: vouchers.length }, { Dataset: "Entries", Count: entries.length }, { Dataset: "Bill allocations", Count: bills.length }, { Dataset: "Inventory lines", Count: inventory.length }], company: context.company.name, ...sourceMeta(context, "company_overview", { companies: 1, ledgers: ledgers.length, vouchers: vouchers.length, entries: entries.length, bills: bills.length, inventory: inventory.length }, warnings) };
  }
  if (report === "snapshot_exploration") {
    const [vouchers, entries, bills] = await Promise.all([
      restRows(`${context.supabaseUrl}/rest/v1/model3_vouchers?company_id=eq.${cid}&select=voucher_date,voucher_type,voucher_number,party,narration,is_cancelled,is_optional&order=voucher_date.asc&limit=10000`, context.headers),
      restRows(`${context.supabaseUrl}/rest/v1/model3_entries?company_id=eq.${cid}&select=voucher_id,line_no,ledger_name,amount,is_party&order=line_no.asc&limit=20000`, context.headers),
      restRows(`${context.supabaseUrl}/rest/v1/model3_bills?company_id=eq.${cid}&select=voucher_guid,voucher_date,ledger_name,bill_name,bill_type,bill_date,due_date,amount&order=voucher_date.asc&limit=10000`, context.headers),
    ]);
    return { rows: [...ledgers.slice(0, 1000).map((r) => ({ Dataset: "ledger", ...r })), ...vouchers.slice(0, 5000).map((r) => ({ Dataset: "voucher", ...r })), ...entries.slice(0, 10000).map((r) => ({ Dataset: "entry", ...r })), ...bills.slice(0, 5000).map((r) => ({ Dataset: "bill", ...r }))], ...sourceMeta(context, "snapshot_exploration", { ledgers: ledgers.length, vouchers: vouchers.length, entries: entries.length, bills: bills.length }, ["Exploration rows are capped for response safety; counts are authoritative within the stored snapshot."]) };
  }
  if (report === "ledger_search") {
    const search = normalize(plan.search || plan.ledgerName); const matches = ledgers.filter((r) => normalize(r.name).includes(search) || normalize(r.parent).includes(search)).slice(0, 50);
    return { rows: matches.map((r) => ({ Ledger: r.name, Parent: r.parent ?? "", Opening: r.opening ?? "", Closing: r.closing ?? "", GSTIN: r.gstin ?? "" })), ...sourceMeta(context, "ledger_search", { ledgers: matches.length }) };
  }
  if (report === "bank_summary") {
    const rows = ledgers.filter((r) => /bank|cash/i.test(`${r.name} ${r.parent} ${r.group_path}`)).map((r) => ({ Ledger: r.name, Parent: r.parent ?? "", Opening: r.opening ?? 0, ClosingBalance: r.closing ?? 0 }));
    if (!rows.length) warnings.push("No bank or cash ledger-master rows were found.");
    return { rows, totals: { closing: rows.reduce((s, r) => s + num(r.ClosingBalance), 0), ledgers: rows.length }, ...sourceMeta(context, "bank_summary", { ledgers: rows.length }, warnings) };
  }
  if (report === "balance_sheet") {
    const classified = ledgers.map((r) => {
      const name = String(r.name ?? "").trim(); const parent = String(r.parent ?? "").trim(); const groupPath = String(r.group_path ?? "").trim(); const label = `${name} ${parent} ${groupPath}`.toLowerCase(); const closing = Math.abs(num(r.closing));
      const depreciation = /depreciation|accumulated depreciation/.test(label);
      const equity = /capital|reserve|retained earning|surplus|share premium/.test(label);
      const liability = !depreciation && !equity && /liabilit|creditor|payable|duties? &? taxes?|gst payable|tax payable|provision|loan|borrowing|bank overdraft|debenture|lease liabilit/.test(label);
      const asset = !depreciation && !equity && !liability && /asset|bank|cash|debtor|receivable|inventory|stock|investment|security|deposit|advance|prepaid|input tax|gst receivable|tds receivable|fixed asset|land|building|plant|machinery|vehicle|furniture/.test(label);
      const income = !equity && !liability && !asset && /income|sales|revenue|receipt|profit|gain/.test(label);
      const expense = !equity && !liability && !asset && !income && /expense|purchase|cost|loss|wage|salary|rent|depreciation/.test(label);
      const classification = asset ? "Asset" : liability ? "Liability" : equity ? "Equity" : income ? "Income" : expense ? "Expense" : "Other / not classified";
      return { Ledger: name, Parent: parent, GroupPath: groupPath, Opening: r.opening ?? 0, ClosingBalance: closing, Classification: classification, asset, liability, equity, income, expense };
    }).filter((r) => r.ClosingBalance > 0.000001);
    const totals = {
      assets: classified.filter((r) => r.asset).reduce((s, r) => s + r.ClosingBalance, 0),
      liabilities: classified.filter((r) => r.liability).reduce((s, r) => s + r.ClosingBalance, 0),
      equity: classified.filter((r) => r.equity).reduce((s, r) => s + r.ClosingBalance, 0),
      income: classified.filter((r) => r.income).reduce((s, r) => s + r.ClosingBalance, 0),
      expenses: classified.filter((r) => r.expense).reduce((s, r) => s + r.ClosingBalance, 0),
      ledgers: classified.length,
    };
    const unclassified = classified.filter((r) => r.Classification === "Other / not classified").length;
    if (unclassified) warnings.push(`${unclassified} non-zero ledger(s) were not classified in the balance-sheet summary; they remain in the supporting rows.`);
    warnings.push("Balance-sheet totals use deterministic classification from each synchronized Tally ledger name, parent, and group path; review supporting rows for audit completeness.");
    return { rows: classified, totals, formula: "Balance-sheet totals are sums of closing balances classified as assets, liabilities, equity, income, or expenses from synchronized Tally ledger metadata.", ...sourceMeta(context, "balance_sheet", { ledgers: classified.length, assets: classified.filter((r) => r.asset).length, liabilities: classified.filter((r) => r.liability).length, equity: classified.filter((r) => r.equity).length }, warnings) };
  }
  if (report === "investment_summary") {
    const rows = ledgers.filter((r) => /invest|mutual fund|equity|share|security|bond|debenture|demat|portfolio/i.test(`${r.name} ${r.parent} ${r.group_path}`)).map((r) => ({ Ledger: r.name, Parent: r.parent ?? "", ClosingBalance: r.closing ?? 0 }));
    if (!rows.length) warnings.push("No investment-related ledger names or groups were found in the synchronized Tally ledger master; no investment total is inferred.");
    return { rows, totals: { investmentClosing: rows.reduce((s, r) => s + num(r.ClosingBalance), 0), ledgers: rows.length }, formula: "Investment total = sum of closing balances for synchronized ledgers classified by investment-related name or group.", ...sourceMeta(context, "investment_summary", { ledgers: rows.length }, warnings) };
  }
  if (report === "reconciliation") {
    const [vouchers, entries] = await Promise.all([
      restRows(`${context.supabaseUrl}/rest/v1/model3_vouchers?company_id=eq.${cid}&select=id,voucher_date,voucher_type,voucher_number,party,is_cancelled,is_optional&order=voucher_date.asc&limit=100000`, context.headers),
      restRows(`${context.supabaseUrl}/rest/v1/model3_entries?company_id=eq.${cid}&select=voucher_id,ledger_name,amount,line_no&limit=200000`, context.headers),
    ]);
    const grouped = new Map<string, { total: number; lines: number; ledgers: string[] }>();
    for (const entry of entries) { const id = String(entry.voucher_id ?? ""); if (!id) continue; const current = grouped.get(id) ?? { total: 0, lines: 0, ledgers: [] }; current.total += num(entry.amount); current.lines++; const ledger = String(entry.ledger_name ?? ""); if (ledger && !current.ledgers.includes(ledger)) current.ledgers.push(ledger); grouped.set(id, current); }
    const activeVouchers = vouchers.filter((voucher) => !Boolean(voucher.is_cancelled));
    const cancelled = vouchers.filter((voucher) => Boolean(voucher.is_cancelled)).length;
    const optional = activeVouchers.filter((voucher) => Boolean(voucher.is_optional)).length;
    const rows = activeVouchers.map((voucher) => { const id = String(voucher.id ?? ""); const item = grouped.get(id); const total = item?.total ?? 0; return { Date: voucher.voucher_date ?? "", VoucherType: voucher.voucher_type ?? "", VoucherNumber: voucher.voucher_number ?? "", Party: voucher.party ?? "", EntryLines: item?.lines ?? 0, NetEntryAmount: total, Difference: total, Status: !item ? "Missing entries" : Math.abs(total) <= 0.01 ? "Balanced" : "Unbalanced", Optional: Boolean(voucher.is_optional), Ledgers: item?.ledgers.join(", ") ?? "" }; }).filter((row) => row.Status !== "Balanced");
    const missing = activeVouchers.filter((voucher) => !grouped.has(String(voucher.id ?? ""))).length;
    const unbalanced = rows.filter((row) => row.Status === "Unbalanced").length;
    if (missing) warnings.push(`${missing} voucher(s) have no stored entry lines.`);
    if (unbalanced) warnings.push(`${unbalanced} voucher(s) have entry totals that do not net to zero within ₹0.01.`);
    if (entries.length === 0) warnings.push("No entry lines are stored, so reconciliation cannot be treated as complete.");
    return { rows, totals: { vouchers: activeVouchers.length, cancelledVouchers: cancelled, optionalVouchers: optional, vouchersWithEntries: grouped.size, balanced: activeVouchers.length - missing - unbalanced, unbalanced, missingEntries: missing, entryLines: entries.length }, formula: "Voucher difference = sum of stored active entry amounts for that voucher. A balanced double-entry voucher nets to zero within ₹0.01. Cancelled vouchers are excluded from the active balance test.", ...sourceMeta(context, "reconciliation", { vouchers: activeVouchers.length, cancelled, optional, entries: entries.length, exceptionVouchers: rows.length }, warnings) };
  }
  if (report === "trial_balance" || report === "sales_summary" || report === "purchase_summary") {
    const vouchers = await restRows(`${context.supabaseUrl}/rest/v1/model3_vouchers?company_id=eq.${cid}&voucher_date=gte.${from.slice(0, 4)}-${from.slice(4, 6)}-${from.slice(6, 8)}&voucher_date=lte.${to.slice(0, 4)}-${to.slice(4, 6)}-${to.slice(6, 8)}&select=id,voucher_date,voucher_type,voucher_number&order=voucher_date.asc&limit=100000`, context.headers);
    const ids = vouchers.map((r) => String(r.id)).filter(Boolean); const idSet = new Set(ids); const allEntries = await restRows(`${context.supabaseUrl}/rest/v1/model3_entries?company_id=eq.${cid}&select=voucher_id,ledger_name,normalized_ledger_name,amount,line_no&order=ledger_name.asc&limit=200000`, context.headers); const entries = allEntries.filter((r) => idSet.has(String(r.voucher_id ?? "")));
    const aggregate = new Map<string, { debit: number; credit: number; lines: number }>();
    for (const entry of entries) { const name = String(entry.ledger_name ?? ""); if ((report === "sales_summary" && !/sales/i.test(name)) || (report === "purchase_summary" && !/purchase/i.test(name))) continue; const current = aggregate.get(name) ?? { debit: 0, credit: 0, lines: 0 }; const value = num(entry.amount); if (value < 0) current.debit += Math.abs(value); else current.credit += value; current.lines++; aggregate.set(name, current); }
    const rows = [...aggregate.entries()].map(([Ledger, v]) => ({ Ledger, Debit: v.debit, Credit: v.credit, Lines: v.lines }));
    if (!rows.length) warnings.push(`No ${report === "trial_balance" ? "entry" : report.replace("_summary", "")} rows were found in the synchronized period.`);
    return { rows, totals: { debit: rows.reduce((s, r) => s + num(r.Debit), 0), credit: rows.reduce((s, r) => s + num(r.Credit), 0), vouchers: vouchers.length }, ...sourceMeta(context, report, { vouchers: vouchers.length, entries: entries.length, ledgers: rows.length }, warnings), period: { from, to } };
  }
  if (["billwise_outstanding", "debtors_ageing", "creditors_ageing"].includes(report)) {
    const bills = await restRows(`${context.supabaseUrl}/rest/v1/model3_bills?company_id=eq.${cid}&select=voucher_guid,voucher_date,ledger_name,normalized_ledger_name,bill_name,bill_type,bill_date,due_date,amount&order=ledger_name.asc,bill_name.asc&limit=100000`, context.headers);
    const asOf = `${String(plan.asOfDate ?? to).slice(0, 4)}-${String(plan.asOfDate ?? to).slice(4, 6)}-${String(plan.asOfDate ?? to).slice(6, 8)}`;
    const groups = new Map<string, { ledger: string; bill: string; type: string; billDate: string; dueDate: string; signed: number; allocations: number }>();
    for (const row of bills) { const ledger = String(row.ledger_name ?? ""); const key = `${normalize(ledger)}|${String(row.bill_name ?? "")}|${String(row.bill_type ?? "")}`; const group = groups.get(key) ?? { ledger, bill: String(row.bill_name ?? ""), type: String(row.bill_type ?? ""), billDate: isoDate(row.bill_date) || isoDate(row.voucher_date), dueDate: isoDate(row.due_date), signed: 0, allocations: 0 }; group.signed += num(row.amount); group.allocations++; if (!group.billDate) group.billDate = isoDate(row.voucher_date); if (!group.dueDate) group.dueDate = isoDate(row.due_date); groups.set(key, group); }
    const rows = [...groups.values()].map((g) => { const baseDate = g.dueDate || g.billDate; const age = daysBetween(baseDate, asOf); const outstanding = Math.abs(g.signed); const overdue = age !== null && age > 0 ? outstanding : 0; return { PartyLedger: g.ledger, BillReference: g.bill, BillType: g.type, BillDate: g.billDate || "", DueDate: g.dueDate || "", SignedNet: g.signed, Outstanding: outstanding, AgeDays: age ?? "", AgeBucket: age === null ? "Unknown" : age <= 0 ? "Not due" : age <= 30 ? "0-30" : age <= 60 ? "31-60" : age <= 90 ? "61-90" : age <= 180 ? "91-180" : "180+", Overdue: overdue, Allocations: g.allocations }; }).filter((r) => r.Outstanding > 0.000001);
    if (!bills.length) warnings.push("No bill-allocation rows are stored. Tally bill-wise ageing cannot be calculated from ledger closing balances alone.");
    if (rows.some((r) => !r.DueDate)) warnings.push("Some bills have no due date; their age uses bill date when available and is marked accordingly.");
    const filtered = report === "debtors_ageing" ? rows.filter((r) => r.SignedNet < 0 || /receivable|debtor|customer/i.test(String(r.PartyLedger))) : report === "creditors_ageing" ? rows.filter((r) => r.SignedNet > 0 || /payable|creditor|supplier/i.test(String(r.PartyLedger))) : rows;
    return { rows: filtered, asOf, totals: { outstanding: filtered.reduce((s, r) => s + num(r.Outstanding), 0), overdue: filtered.reduce((s, r) => s + num(r.Overdue), 0), bills: filtered.length }, ...sourceMeta(context, report, { bills: bills.length, groupedBills: filtered.length }, warnings) };
  }
  if (report === "financial_ratio") {
    const classified = ledgers.map((r) => {
      const name = String(r.name ?? "").trim();
      const parent = String(r.parent ?? "").trim();
      const groupPath = String(r.group_path ?? "").trim();
      const label = `${name} ${parent} ${groupPath}`.toLowerCase();
      const closing = Math.abs(num(r.closing));
      const depreciation = /depreciation|accumulated depreciation/.test(label);
      const explicitCurrentAsset = /current asset|other current asset|short[- ]term investment|marketable securit|cash[- ]in[- ]hand|bank account|bank balance|sundry debtor|trade receivable|account receivable|receivable|inventory|stock[- ]in[- ]hand|accrued income|prepaid|input tax|gst receivable|tds receivable|advance tax/.test(label);
      const explicitCurrentLiability = !depreciation && /current liabilit|other current liabilit|sundry creditor|trade payable|account payable|payable|duties? &? taxes?|gst payable|tax payable|provision|accrued expense|outstanding expense|bank overdraft|short[- ]term borrowing|current maturit/.test(label);
      const isCurrentAsset = !depreciation && explicitCurrentAsset && !explicitCurrentLiability;
      const isCurrentLiability = explicitCurrentLiability && !isCurrentAsset;
      const isDebt = /loan|borrowing|bank overdraft|debenture|lease liabilit/.test(label);
      const isEquity = /capital|reserve|retained earning|surplus/.test(label);
      const classification = isCurrentAsset ? "Current asset" : isCurrentLiability ? "Current liability" : isDebt ? "Debt / borrowing" : isEquity ? "Equity" : "Other / not included";
      return { name, parent, groupPath, closing, label, classification, isCurrentAsset, isCurrentLiability, isDebt, isEquity };
    });
    const currentAssetRows = classified.filter((r) => r.isCurrentAsset);
    const currentLiabilityRows = classified.filter((r) => r.isCurrentLiability);
    const currentAssets = currentAssetRows.reduce((s, r) => s + r.closing, 0);
    const currentLiabilities = currentLiabilityRows.reduce((s, r) => s + r.closing, 0);
    const debt = classified.filter((r) => r.isDebt).reduce((s, r) => s + r.closing, 0);
    const equity = classified.filter((r) => r.isEquity).reduce((s, r) => s + r.closing, 0);
    const currentRatio = currentLiabilities ? currentAssets / currentLiabilities : null;
    const debtToEquity = equity ? debt / equity : null;
    const rows = [
      { Metric: "Current assets", Value: currentAssets },
      { Metric: "Current liabilities", Value: currentLiabilities },
      { Metric: "Current ratio", Value: currentRatio },
      { Metric: "Debt", Value: debt },
      { Metric: "Equity", Value: equity },
      { Metric: "Debt-to-equity", Value: debtToEquity },
    ];
    const supportingRows = classified.map((r) => ({ Ledger: r.name, Parent: r.parent, GroupPath: r.groupPath, Classification: r.classification, IncludedInCurrentAssets: r.isCurrentAsset, IncludedInCurrentLiabilities: r.isCurrentLiability, ClosingBalance: r.closing }));
    const unclassifiedWithBalance = classified.filter((r) => !r.isCurrentAsset && !r.isCurrentLiability && !r.isDebt && !r.isEquity && r.closing > 0.000001).length;
    if (unclassifiedWithBalance) warnings.push(`${unclassifiedWithBalance} non-zero ledger(s) were not included in the ratio because their Tally group/name did not identify them as current assets, current liabilities, debt, or equity.`);
    warnings.push("Current-ratio classification uses synchronized Tally ledger name, parent, and group path; every ledger is included in supporting rows for audit review.");
    return {
      rows,
      supportingRows,
      totals: { currentAssets, currentLiabilities, currentRatio, debt, equity, debtToEquity, currentAssetLedgers: currentAssetRows.length, currentLiabilityLedgers: currentLiabilityRows.length, ledgers: ledgers.length },
      formula: "Current ratio = current assets ÷ current liabilities; debt-to-equity = debt ÷ equity. Current assets and liabilities are classified from each synchronized Tally ledger name, parent, and group path.",
      ...sourceMeta(context, "financial_ratio", { ledgers: ledgers.length, currentAssetLedgers: currentAssetRows.length, currentLiabilityLedgers: currentLiabilityRows.length }, warnings),
    };
  }
  const ledgerName = String(plan.ledgerName ?? "").trim(); if (!ledgerName) return null;
  const normalized = normalize(ledgerName); const ledger = ledgers.find((r) => normalize(r.name) === normalized);
  if (!ledger) return { rows: [], ...sourceMeta(context, report, { ledgers: ledgers.length }, [`The synchronized snapshot does not contain ledger “${ledgerName}”.`]) };
  if (report === "ledger_balance") return { ledger: ledger.name, rows: [{ Ledger: ledger.name, Parent: ledger.parent ?? "", Opening: ledger.opening ?? null, Closing: ledger.closing ?? null }], ...sourceMeta(context, "ledger_balance", { ledgers: 1 }) };
  const entries = await restRows(`${context.supabaseUrl}/rest/v1/model3_entries?company_id=eq.${cid}&normalized_ledger_name=eq.${encodeURIComponent(normalized)}&select=voucher_id,line_no,ledger_name,amount&order=line_no.asc&limit=100000`, context.headers);
  const ids = [...new Set(entries.map((r) => String(r.voucher_id ?? "")).filter(Boolean))]; const allVouchers = await restRows(`${context.supabaseUrl}/rest/v1/model3_vouchers?company_id=eq.${cid}&select=id,voucher_date,voucher_type,voucher_number,party,narration&order=voucher_date.asc&limit=100000`, context.headers); const voucherSet = new Set(ids); const vouchers = allVouchers.filter((r) => voucherSet.has(String(r.id ?? "")));
  const voucherMap = new Map(vouchers.map((r) => [String(r.id), r])); let running = 0; const rows = entries.map((e) => { const v = voucherMap.get(String(e.voucher_id)) ?? {}; const value = num(e.amount); const debit = value < 0 ? Math.abs(value) : 0; const credit = value > 0 ? value : 0; running += debit - credit; return { Date: v.voucher_date ?? "", VoucherNumber: v.voucher_number ?? "", VoucherType: v.voucher_type ?? "", Particulars: v.party ?? "", Narration: v.narration ?? "", Debit: debit || "", Credit: credit || "", RunningBalance: Math.abs(running), BalanceType: running >= 0 ? "Dr" : "Cr" }; });
  warnings.push("Running balance is calculated from synchronized entry lines. It is reconciled to Tally only when opening and closing balances are present and match.");
  return { ledger: ledger.name, rows, openingBalance: ledger.opening ?? null, closingBalance: ledger.closing ?? null, totals: { debit: rows.reduce((s, r) => s + num(r.Debit), 0), credit: rows.reduce((s, r) => s + num(r.Credit), 0), count: rows.length }, ...sourceMeta(context, "ledger_statement", { ledgers: 1, entries: entries.length, vouchers: vouchers.length }, warnings), period: { from, to } };
}

function formatVerified(question: string, plan: Row, data: Row) {
  const rows = Array.isArray(data.rows) ? data.rows as Row[] : []; const requested = Array.isArray(plan.requestedColumns) ? plan.requestedColumns.filter((value): value is string => typeof value === "string" && value.trim()) : []; const lines = [`Verified Accountra tool: ${text(data.tool ?? plan.report)}`, `Source: ${text(data.source)}`, `Company: ${text(data.company ?? "synchronized Tally company")}`, requested.length ? `Requested columns: ${requested.join(", ")}` : ""];
  if (data.syncPeriod || data.period) lines.push(`Period: ${JSON.stringify(data.syncPeriod ?? data.period)}`); lines.push("");
  if (data.formula) lines.push(`Formula: ${data.formula}`, "");
  if (data.totals) lines.push(`Deterministic totals: ${JSON.stringify(data.totals)}`, "");
  if (rows.length) { const allKeys = [...new Set(rows.slice(0, 5000).flatMap((r) => Object.keys(r)))]; const keys = requested.length ? [...requested.filter((key) => allKeys.includes(key)), ...allKeys.filter((key) => !requested.includes(key) && key.toLowerCase() === "status")] : allKeys; lines.push(keys.join(" | "), keys.map(() => "---").join(" | ")); for (const row of rows.slice(0, 5000)) lines.push(keys.map((k) => typeof row[k] === "number" ? money(row[k]) : text(row[k], "")).join(" | ")); }
  const supportingRows = Array.isArray(data.supportingRows) ? data.supportingRows as Row[] : [];
  if (supportingRows.length) { const supportKeys = [...new Set(supportingRows.slice(0, 5000).flatMap((r) => Object.keys(r)))]; lines.push("", "Supporting Supabase rows:", supportKeys.join(" | "), supportKeys.map(() => "---").join(" | ")); for (const row of supportingRows.slice(0, 5000)) lines.push(supportKeys.map((k) => typeof row[k] === "number" ? money(row[k]) : text(row[k], "")).join(" | ")); }
  if (data.warnings?.length) lines.push("", `Warnings: ${(data.warnings as string[]).join(" ")}`); lines.push("", `Question: ${question}`); return lines.join("\n");
}

async function ingestSnapshot(req: Request, body: Row) {
  const context = await backendContext(req, ""); if (!context) return errorResult("Your login session is invalid or expired. Sign in again.", 401);
  const company = (body.company && typeof body.company === "object" ? body.company : {}) as Row; const name = typeof company.name === "string" ? company.name.trim() : ""; if (!name) return errorResult("Company name is required for snapshot ingestion.", 400);
  const guid = typeof company.tallyGuid === "string" && company.tallyGuid.trim() ? company.tallyGuid.trim() : `name:${name.toUpperCase()}`; const companyResponse = await fetch(`${context.supabaseUrl}/rest/v1/model3_companies?on_conflict=owner_id,tally_guid`, { method: "POST", headers: { ...context.headers, Prefer: "resolution=merge-duplicates,return=representation" }, body: JSON.stringify({ owner_id: context.userId, tally_guid: guid, name, sync_mode: company.syncMode === "full" ? "full" : "period", synced_from: company.from || null, synced_to: company.to || null, synced_at: company.syncedAt || new Date().toISOString() }) });
  const companyRows = await companyResponse.json().catch(() => []); if (!companyResponse.ok || !Array.isArray(companyRows) || !companyRows[0]?.id) return errorResult(`Company snapshot upsert failed (${companyResponse.status}).`, 502); const companyId = companyRows[0].id; const kind = String(body.kind || ""); const rows = Array.isArray(body.rows) ? body.rows as Row[] : [];
  if (kind === "ledgers") await upsertRest(`${context.supabaseUrl}/rest/v1/model3_ledgers?on_conflict=company_id,normalized_name`, rows.map((r) => ({ company_id: companyId, name: r.name || "", normalized_name: normalize(r.name), parent: r.parent || null, alias: r.alias || null, opening: r.opening ?? null, closing: r.closing ?? null, gstin: r.gstin || null, pan: r.pan || null, alter_id: r.alterId ?? null, group_path: r.groupPath || null, is_msme: r.isMsme ?? null, udyam_no: r.udyamNo || null, msme_category: r.msmeCategory || null, credit_days: r.creditDays ?? null })), context.headers);
  else if (kind === "vouchers") await upsertRest(`${context.supabaseUrl}/rest/v1/model3_vouchers?on_conflict=company_id,tally_guid`, rows.map((r) => ({ company_id: companyId, tally_guid: r.tallyGuid || "", master_id: r.masterId ?? null, alter_id: r.alterId ?? null, voucher_date: r.voucherDate || null, voucher_type: r.voucherType || null, voucher_number: r.voucherNumber || null, party: r.party || null, narration: r.narration || null, is_cancelled: Boolean(r.isCancelled), is_optional: Boolean(r.isOptional), raw_xml: r.rawXml || null })), context.headers);
  else if (kind === "entries") { const vouchers = await restRows(`${context.supabaseUrl}/rest/v1/model3_vouchers?company_id=eq.${encodeURIComponent(String(companyId))}&select=id,tally_guid&limit=100000`, context.headers); const map = new Map(vouchers.map((r) => [String(r.tally_guid), r.id])); await upsertRest(`${context.supabaseUrl}/rest/v1/model3_entries?on_conflict=company_id,voucher_id,line_no`, rows.map((r) => ({ company_id: companyId, voucher_id: map.get(String(r.voucherGuid || "")), line_no: Number(r.lineNo || 0), ledger_name: r.ledgerName || "", normalized_ledger_name: normalize(r.ledgerName), amount: r.amount ?? 0, is_party: Boolean(r.isParty) })).filter((r) => r.voucher_id), context.headers); }
  else if (kind === "bills") await upsertRest(`${context.supabaseUrl}/rest/v1/model3_bills?on_conflict=company_id,voucher_guid,normalized_ledger_name,bill_name,bill_type`, rows.map((r) => ({ company_id: companyId, voucher_guid: String(r.voucherGuid || ""), voucher_date: r.voucherDate || null, ledger_name: r.ledgerName || "", normalized_ledger_name: normalize(r.ledgerName), bill_name: String(r.billName || ""), bill_type: String(r.billType || ""), bill_date: r.billDate || null, due_date: r.dueDate || null, amount: r.amount ?? 0 })).filter((r) => r.ledger_name && r.bill_name), context.headers);
  else if (kind === "inventory") await upsertRest(`${context.supabaseUrl}/rest/v1/model3_inventory?on_conflict=company_id,voucher_guid,line_no`, rows.map((r) => ({ company_id: companyId, voucher_guid: String(r.voucherGuid || ""), line_no: Number(r.lineNo || 0), voucher_date: r.voucherDate || null, voucher_type: r.voucherType || null, voucher_number: r.voucherNumber || null, party: r.party || null, item: String(r.item || ""), normalized_item: normalize(r.item), qty: r.qty || null, rate: r.rate || null, amount: r.amount ?? 0, godown: r.godown || null })).filter((r) => r.item && r.voucher_guid), context.headers);
  else if (kind === "objects") await upsertRest(`${context.supabaseUrl}/rest/v1/model3_objects?on_conflict=company_id,kind,normalized_name`, rows.map((r) => ({ company_id: companyId, kind: String(r.kind || ""), name: String(r.name || ""), normalized_name: normalize(r.name), tally_guid: r.guid || null, alter_id: r.alterId ?? null, data: (() => { try { return typeof r.json === "object" ? r.json : JSON.parse(String(r.json || "{}")); } catch { return {}; } })(), updated_at: new Date().toISOString() })).filter((r) => r.kind && r.name), context.headers);
  else if (kind) return errorResult(`Unknown snapshot kind '${kind}'.`, 400);
  return jsonResponse({ ok: true, mode: "ingest", companyId, kind, received: rows.length });
}

Deno.serve(async (req: Request): Promise<Response> => {
  if (req.method === "OPTIONS") return new Response(null, { status: 204, headers: corsHeaders });
  if (req.method === "GET") return jsonResponse({ ok: true, service: "accounting-agent", model: "manus-planned-deterministic-tools", tools: [...reports] });
  if (req.method !== "POST") return errorResult("Only POST requests are supported.", 405);
  let body: Row; try { const parsed = await req.json(); if (!parsed || typeof parsed !== "object" || Array.isArray(parsed)) return errorResult("Request body must be a JSON object.", 400); body = parsed as Row; } catch { return errorResult("Request body must contain valid JSON.", 400); }
  try {
    if (body.mode === "ingest") return await ingestSnapshot(req, body);
    const suppliedPlan = body.plan && typeof body.plan === "object" ? body.plan as Row : null;
    if (!suppliedPlan) return errorResult("A Manus accounting plan is required before deterministic analysis.", 400); if (typeof body.question !== "string" || !body.question.trim()) return errorResult("A non-empty question is required.", 400);
    const direct = body.mode === "direct" || body.mode === "plan"; const attachment = body.externalFile && typeof body.externalFile === "object" ? body.externalFile as Row : null; const attachmentRows = attachment && Array.isArray(attachment.rows) ? attachment.rows : [];
    if (attachment && (attachmentRows.length > 1500 || JSON.stringify(attachment).length > 5_000_000)) return errorResult("The uploaded reconciliation payload is too large. Use a file with at most 1,500 rows and 5 MB of normalized data.", 413);
    const knownLedgers = await loadBackendPlanContext(req, body); let plan = suppliedPlan;
    if (body.mode !== "plan" && attachmentRows.length) plan = { ...plan, report: "external_reconciliation", intent: "external_file_reconciliation", ledgerName: "", readOnly: true, clarification: "" };
    if (body.mode === "plan") return jsonResponse({ ok: true, mode: "plan", plan });
    if (plan.report === "clarify") return jsonResponse({ ok: true, answer: plan.clarification, title: "Clarification needed", mode: "clarify", plan });
    const data = await loadTool(req, body, plan); if (!data) return jsonResponse({ ok: true, answer: "I could not find a verified synchronized company snapshot for this account. Complete one Model 3 sync first.", title: "No verified source data", mode: "no_data", plan });
    const answer = formatVerified(body.question, plan, data);
    return jsonResponse({ ok: true, answer, title: plan.report === "conversation" ? "Accountra" : "Verified accounting result", mode: plan.report === "conversation" ? "conversation" : "analysis", plan, tool: data.tool, source: data.source, warnings: data.warnings ?? [], trace: data.trace ?? null, reconciliation: data.reconciliation ?? null, direct });
  } catch (error) { console.error("Accounting agent request failed", error); return errorResult(error instanceof Error ? error.message : "The accounting analysis could not be completed.", 502); }
});
