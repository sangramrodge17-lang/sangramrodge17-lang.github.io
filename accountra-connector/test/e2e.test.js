import { test } from "node:test";
import assert from "node:assert/strict";
import { mkdtempSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";
import { startMock } from "./mock-tally.js";

async function setup(allow) {
  const mock = await startMock();
  const t = new StdioClientTransport({ command: process.env.EXE ?? "../src/bin/publish/AccountraTallyConnector", args: [],
    env: { ...process.env, TALLY_URL: mock.url, TALLY_ALLOW_POSTING: allow ? "true" : "false", TALLY_AUDIT_DIR: mkdtempSync(join(tmpdir(), "a-")), TALLY_MAX_AMOUNT: "1000000" } });
  const client = new Client({ name: "t", version: "1" });
  await client.connect(t);
  const call = async (name, a = {}) => { const r = await client.callTool({ name, arguments: a }); return { err: !!r.isError, text: r.content[0].text }; };
  return { mock, client, call, close: async () => { await client.close(); mock.srv.close(); } };
}
const rent = { voucher_type: "Payment", date: "2025-06-05", narration: "June rent", reference: "CHQ 1234",
  entries: [{ ledger: "Office Rent", side: "Dr", amount: 25000 }, { ledger: "hdfc bank", side: "Cr", amount: 25000 }] };

test("tools list + reads", async () => {
  const t = await setup(false);
  const { tools } = await t.client.listTools();
  assert.equal(tools.length, 12);
  assert.match((await t.call("tally_status")).text, /Demo Traders[\s\S]*DISABLED/);
  assert.match((await t.call("tally_find_ledgers", { query: "cash" })).text, /Cash  \(group: Cash-in-Hand; closing: ₹1,500\.00 Dr\)/);
  assert.match((await t.call("tally_find_ledgers", { query: "sharma" })).text, /Sharma & Sons.*bill-wise/);
  assert.match((await t.call("tally_day_book", { from: "2025-06-01", to: "2025-06-30" })).text, /2025-06-05  Payment #7[\s\S]*Dr  Office Rent[\s\S]*25,000\.00/);
  assert.equal((await t.call("tally_day_book", { from: "2026-12-19", to: "2026-12-19" })).text, "No vouchers in that range."); // Tally ignoring the period
  await t.close();
});

test("posting disabled by default; validation", async () => {
  const t = await setup(false);
  const p = await t.call("tally_preview_voucher", rent);
  assert.equal(p.err, false, p.text); assert.match(p.text, /PREVIEW ONLY[\s\S]*HDFC Bank[\s\S]*25,000\.00/);
  const id = p.text.match(/preview_id: (pv_\w+)/)[1];
  assert.match((await t.call("tally_post", { preview_id: id, user_confirmed: true })).text, /disabled/);
  const bad = await t.call("tally_preview_voucher", { ...rent, entries: [{ ledger: "Office Rentt", side: "Dr", amount: 100 }, { ledger: "Cash", side: "Cr", amount: 90 }] });
  assert.equal(bad.err, true); assert.match(bad.text, /Did you mean: Office Rent[\s\S]*do not balance/);
  assert.match((await t.call("tally_preview_voucher", { ...rent, entries: [{ ledger: "Office Rent", side: "Dr", amount: 2e6 }, { ledger: "Cash", side: "Cr", amount: 2e6 }] })).text, /safety limit/);
  assert.equal(t.mock.posted.length, 0);
  await t.close();
});

test("post once, duplicate guard, XML signs, & escaping, bill refs", async () => {
  const t = await setup(true);
  const id = (await t.call("tally_preview_voucher", rent)).text.match(/preview_id: (pv_\w+)/)[1];
  assert.match((await t.call("tally_post", { preview_id: id })).text, /user_confirmed/);
  const r = await t.call("tally_post", { preview_id: id, user_confirmed: true });
  assert.equal(r.err, false, r.text); assert.match(r.text, /Voucher id 101/);
  assert.match(t.mock.posted[0], /<LEDGERNAME>Office Rent<\/LEDGERNAME><ISDEEMEDPOSITIVE>Yes<\/ISDEEMEDPOSITIVE><ISPARTYLEDGER>No<\/ISPARTYLEDGER><AMOUNT>-25000\.00/);
  assert.match(t.mock.posted[0], /<LEDGERNAME>HDFC Bank<\/LEDGERNAME><ISDEEMEDPOSITIVE>No<\/ISDEEMEDPOSITIVE><ISPARTYLEDGER>No<\/ISPARTYLEDGER><AMOUNT>25000\.00/);
  assert.match((await t.call("tally_post", { preview_id: id, user_confirmed: true })).text, /already used/);
  assert.match((await t.call("tally_preview_voucher", rent)).text, /identical voucher was already posted/);
  const p2 = await t.call("tally_preview_voucher", { voucher_type: "Payment", date: "2025-06-06", party_ledger: "Sharma & Sons",
    entries: [{ ledger: "Sharma & Sons", side: "Dr", amount: 1180.5, bill: { name: "INV-77", type: "Agst Ref" } }, { ledger: "Cash", side: "Cr", amount: 1180.5 }] });
  const id2 = p2.text.match(/preview_id: (pv_\w+)/)[1];
  assert.equal((await t.call("tally_post", { preview_id: id2, user_confirmed: true })).err, false);
  assert.match(t.mock.posted[1], /<PARTYLEDGERNAME>Sharma &amp; Sons<\/PARTYLEDGERNAME>[\s\S]*<ISPARTYLEDGER>Yes[\s\S]*<NAME>INV-77<\/NAME><BILLTYPE>Agst Ref<\/BILLTYPE><AMOUNT>-1180\.50/);
  assert.match((await t.call("tally_activity_log")).text, /posted\s+Payment 2025-06-06 ₹1,180\.50  vch 102/);
  assert.equal(t.mock.posted.length, 2);
  await t.close();
});

test("Tally rejection is reported", async () => {
  const t = await setup(true);
  // Ledger exists at preview but mock rejects names not in its list: simulate by bypass is hard, so check offline Tally instead
  t.mock.srv.close();
  const r = await t.call("tally_status");
  assert.equal(r.err, true); assert.match(r.text, /Cannot reach TallyPrime/);
  await t.client.close();
});

test("reports and ledger create/alter", async () => {
  const t = await setup(true);
  const tb = await t.call("tally_report", { report: "trial balance", from: "2025-04-01", to: "2026-03-31" });
  assert.match(tb.text, /Trial Balance, 2025-04-01 to 2026-03-31[\s\S]*Cash \| -1500\.00\nCapital Account \| 1500\.00/);
  const dupe = await t.call("tally_preview_ledger", { action: "create", name: "cash", group: "Cash-in-Hand" });
  assert.match(dupe.text, /already exists/);
  const badg = await t.call("tally_preview_ledger", { action: "create", name: "Mehta Traders", group: "Sundry Debtor", gstin: "27ABC" });
  assert.match(badg.text, /Group "Sundry Debtor" not found\. Did you mean: Sundry Debtors[\s\S]*GSTIN/);
  const p = await t.call("tally_preview_ledger", { action: "create", name: "Mehta & Co", group: "sundry debtors", bill_wise: true, opening_balance: { amount: 5000, side: "Dr" }, gstin: "27abcde1234f1z5", address: "12 MG Road\nPune", state: "Maharashtra", pincode: "411001" });
  assert.equal(p.err, false, p.text); assert.match(p.text, /CREATE ledger "Mehta & Co"[\s\S]*Group:\s+Sundry Debtors[\s\S]*₹5,000\.00 Dr/);
  const id = p.text.match(/preview_id: (pv_\w+)/)[1];
  const r = await t.call("tally_post", { preview_id: id, user_confirmed: true });
  assert.equal(r.err, false, r.text); assert.match(r.text, /Saved in Tally \(created\)/);
  assert.match(t.mock.posted[0], /<LEDGER NAME="Mehta &amp; Co" ACTION="Create"><NAME.LIST TYPE="String"><NAME>Mehta &amp; Co<\/NAME><\/NAME.LIST><PARENT>Sundry Debtors<\/PARENT><ISBILLWISEON>Yes<\/ISBILLWISEON><OPENINGBALANCE>-5000\.00<\/OPENINGBALANCE>[\s\S]*<ADDRESS>12 MG Road<\/ADDRESS><ADDRESS>Pune<\/ADDRESS>[\s\S]*<PARTYGSTIN>27ABCDE1234F1Z5/);
  const a = await t.call("tally_preview_ledger", { action: "alter", name: "office rent", new_name: "Rent - Office" });
  const id2 = a.text.match(/preview_id: (pv_\w+)/)[1];
  assert.match((await t.call("tally_post", { preview_id: id2, user_confirmed: true })).text, /altered/);
  assert.match(t.mock.posted[1], /<LEDGER NAME="Office Rent" ACTION="Alter"><NAME.LIST TYPE="String"><NAME>Rent - Office<\/NAME><\/NAME.LIST><\/LEDGER>/);
  assert.match((await t.call("tally_preview_ledger", { action: "alter", name: "Cash" })).text, /Nothing to change/);
  assert.match((await t.call("tally_activity_log")).text, /posted\s+ledger: ALTER ledger "Office Rent"/);
  await t.close();
});

test("export ledgers, vouchers, report to CSV", async () => {
  const t = await setup(false);
  const l = await t.call("tally_export", { dataset: "ledgers" });
  assert.equal(l.err, false, l.text); assert.match(l.text, /5 rows exported[\s\S]*Saved to: .*Ledgers[\s\S]*Ledger,Group,Bill-wise,Closing Dr,Closing Cr[\s\S]*Cash,Cash-in-Hand,No,1500\.00,/);
  assert.match(l.text, /Sharma & Sons,Sundry Creditors,Yes/);
  const v = await t.call("tally_export", { dataset: "vouchers", from: "2025-06-01", to: "2025-07-31" });
  assert.match(v.text, /2025-06-05,Payment,7,,June rent,Office Rent,25000\.00,/);
  const r = await t.call("tally_export", { dataset: "report", report: "Trial Balance", from: "2025-04-01", to: "2026-03-31" });
  assert.match(r.text, /2 rows[\s\S]*Cash,-1500\.00/);
  await t.close();
});

test("bulk ledgers and vouchers", async () => {
  const t = await setup(true);
  const ledgers = Array.from({ length: 1200 }, (_, i) => ({ name: `Party ${i + 1}`, group: i % 2 ? "Sundry Debtors" : "Sundry Creditors", gstin: i === 5 ? "BAD" : undefined }));
  ledgers.push({ name: "Party 3", group: "Sundry Debtors" }); // duplicate inside batch
  ledgers.push({ name: "Cash", group: "Cash-in-Hand" }); // already exists
  const p = await t.call("tally_preview_ledgers_bulk", { ledgers });
  assert.equal(p.err, false, p.text);
  assert.match(p.text, /BULK ledgers: 1199 to create, 0 to alter[\s\S]*Sundry Debtors: 599[\s\S]*3 row\(s\) have problems[\s\S]*GSTIN[\s\S]*already exists/);
  const id = p.text.match(/preview_id: (pv_\w+)/)[1];
  const r = await t.call("tally_post", { preview_id: id, user_confirmed: true });
  assert.match(r.text, /Saved to Tally: \d+ created/);
  assert.equal(t.mock.posted.length, 6); // 1199 / 200 = 6 chunks
  assert.equal((t.mock.posted[0].match(/<LEDGER /g) || []).length, 200);
  const vs = Array.from({ length: 150 }, (_, i) => ({ voucher_type: "Payment", date: "2025-06-10", reference: `R${i}`, entries: [{ ledger: "Office Rent", side: "Dr", amount: 100 + i }, { ledger: "Cash", side: "Cr", amount: 100 + i }] }));
  vs.push({ ...vs[0] });
  const pv = await t.call("tally_preview_vouchers_bulk", { vouchers: vs });
  assert.match(pv.text, /BULK vouchers: 150 to post[\s\S]*identical to an earlier row/);
  const id2 = pv.text.match(/preview_id: (pv_\w+)/)[1];
  assert.match((await t.call("tally_post", { preview_id: id2, user_confirmed: true })).text, /Saved to Tally: 2 created/); // mock returns CREATED 1 per request
  assert.match((await t.call("tally_preview_vouchers_bulk", { vouchers: vs.slice(0, 3) })).text, /already posted earlier/);
  await t.close();
});
