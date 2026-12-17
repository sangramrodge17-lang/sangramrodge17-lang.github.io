/* GSTR 9 Return Summary — monthly GSTR-1 / GSTR-1A / GSTR-3B PDFs → 12-month Return Summary workbook.
   Runs entirely in the browser. PDF text via the bundled PDF.js chunk, workbook via ExcelJS (template keeps all formatting). */

const MONTHS = ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];
const MON3 = MONTHS.map((m) => m.slice(0, 3));
export const MONTH_COLS = Array.from({ length: 12 }, (_, i) => 3 + 4 * i);
const G1_ROWS = {
  B2B: 9, B2CL: 10, CDNR: 11, CDNUR: 12, EXPORT: 13, EXPORT_WOP: 14, SEZWP: 15, SEZWOP: 16, DEEMED_EXPORTS: 17, B2CS: 18, NIL: 19,
  ADV_RECEIVED: 20, ADV_ADJUSTED: 21, B2B_AMENDED: 22, B2CL_AMENDED: 23, CDNR_AMENDED: 24, CDNUR_AMENDED: 25,
  EXPORT_AMENDED: 26, SEZ_AMENDED: 27, B2CS_AMENDED: 28, NIL_AMENDED: 29, ADV_RECEIVED_AMENDED: 30, ADV_ADJUSTED_AMENDED: 31,
};
const G3_ROWS = {
  OUTWARD: 39, ZERO: 40, NIL: 41, RCM: 42, NONGST: 43, ITC_IMPORT_GOODS: 48, ITC_IMPORT_SERVICES: 49, ITC_RCM: 50, ITC_ISD: 51,
  ITC_OTHER: 52, ITC_REV_RULES: 55, ITC_REV_OTHER: 56, ITC_RECLAIM: 59, ITC_INELIGIBLE: 60,
};

const escRe = (s) => s.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
const splitLines = (s) => s.split(/\r\n|[\n\r\v\f\x1c-\x1e\x85\u2028\u2029]/);
const strip = (s) => s.replace(/^[\s\u00a0]+|[\s\u00a0]+$/g, "");
const cleanLines = (s) => splitLines(s).map(strip).filter((x) => x);
const zeros4 = () => [0, 0, 0, 0];

/* ---------- text helpers (ported 1:1 from the desktop tool) ---------- */
export function numbers(s) {
  const pattern = /(?<![A-Za-z0-9])(?:[-−–]\s*)?(?:\d{1,3}(?:,\d{2,3})+|\d+)(?:\.\d+)?|(?<![A-Za-z0-9])\(\s*(?:\d{1,3}(?:,\d{2,3})+|\d+)(?:\.\d+)?\s*\)/g;
  const out = [];
  for (const token of s.match(pattern) || []) {
    let c = token.replace(/,/g, "").replace(/−/g, "-").replace(/–/g, "-").replace(/\s+/g, "");
    if (c.startsWith("(") && c.endsWith(")")) c = "-" + c.slice(1, -1).trim();
    out.push(parseFloat(c));
  }
  return out;
}

export function parsePeriod(text) {
  const fy = /^[ \t]*(?:Financial[ \t]+year|Year)[ \t]*(?:\r?\n[ \t]*)?(20\d{2}-\d{2})[ \t]*$/im.exec(text);
  const period = /^[ \t]*(?:Tax[ \t]+period|Period)[ \t]*(?:\r?\n[ \t]*)?([A-Za-z]+)[ \t]*$/im.exec(text);
  if (!fy || !period) throw new Error("Could not read the Financial year and Tax period from the PDF header.");
  const name = period[1].charAt(0).toUpperCase() + period[1].slice(1).toLowerCase();
  const idx = MONTHS.indexOf(name);
  if (idx < 0) throw new Error(`Unrecognised tax period in PDF header: ${name}`);
  const month = idx + 1;
  const fyStart = parseInt(fy[1].slice(0, 4), 10);
  const year = month >= 4 ? fyStart : fyStart + 1;
  return { y: year, m: month, key: year * 12 + month, fy: fy[1], monthName: name };
}

function block(text, heading, nextHeading) {
  const low = text.toLowerCase();
  const i = low.indexOf(heading.toLowerCase());
  if (i < 0) return "";
  const j = nextHeading ? low.indexOf(nextHeading.toLowerCase(), i + heading.length) : -1;
  return text.slice(i, j >= 0 ? j : text.length);
}

function hasGstr1DocumentType(lines, start) {
  const nextRow = /^(?:total\b|net\s+differential\s+amount\b|amended\s+amount\b|[-–]\s+|[0-9]{1,2}[A-Z]?\s*[-–])/i;
  const part = lines.slice(start, start + 6);
  for (let offset = 0; offset < part.length; offset++) {
    const line = part[offset];
    if (offset && nextRow.test(line)) break;
    if (/\b(?:invoice|note|net\s+value)\b/i.test(line)) return true;
  }
  return false;
}

// NOTE: the original stop-pattern contains a literal "\\s" and therefore never fires; kept identical on purpose.
const STOP_ROW = /^(?:4[A-Z]?\\s*[-–]|5\\s*[-–]|6[A-Z]?\\s*[-–]|7\\s*[-–]|8\\s*[-–]|9[A-Z]?\\s*[-–]|10\\s*[-–]|11[A-Z]?\\s*[-–]|12\\s*[-–]|13\\s*[-–]|14[A-Z]?\\s*[-–]|15[A-Z]?\\s*[-–])/i;
const dropGstr1Word = (s) => s.replace(/\bGSTR\s*-\s*1A?\b/gi, "");

function numbersFromLines(lines, start, limit) {
  const out = [];
  for (const line of lines.slice(start)) {
    const vals = numbers(dropGstr1Word(line));
    if (vals.length) {
      out.push(...vals);
      if (out.length >= limit) break;
    }
    if (!vals.length && out.length && STOP_ROW.test(line)) break;
  }
  return out;
}

function g1Values(text, heading, nextHeading, diff, rowLabel) {
  const b = block(text, heading, nextHeading);
  if (!b) return zeros4();
  const lines = cleanLines(b);
  const wanted = rowLabel || (diff ? "net differential amount" : "total");
  const ix = lines.findIndex((x) => x.toLowerCase().startsWith(wanted.toLowerCase()));
  if (ix < 0) return zeros4();
  let vals = numbersFromLines(lines, ix, 6);
  const isNet = diff || wanted.toLowerCase().includes("differential");
  if (wanted.toLowerCase().startsWith("total") && !isNet && vals.length && hasGstr1DocumentType(lines, ix)) vals = vals.slice(1);
  return vals.concat(zeros4()).slice(0, 4);
}

function g3bValues(text, label, count) {
  const lines = cleanLines(text);
  const prefix = label.toLowerCase();
  for (let i = 0; i < lines.length; i++) {
    if (!lines[i].toLowerCase().startsWith(prefix)) continue;
    const table31 = ["(a) Outward taxable supplies", "(b) Outward taxable supplies (zero rated)", "(c ) Other outward supplies", "(d) Inward supplies (liable to reverse charge)", "(e) Non-GST outward supplies"].some((p) => label.startsWith(p));
    let rows = lines.slice(i + 1);
    if (table31) {
      const nextRow = /^(?:\(a\) Outward taxable supplies|\(b\) Outward taxable supplies|\(c\s*\)?\s*Other outward supplies|\(d\) Inward supplies|\(e\) Non-GST outward supplies)/i;
      const j = rows.findIndex((c) => nextRow.test(c));
      if (j >= 0) rows = rows.slice(0, j);
    } else {
      const stops = ["3.1.1 details", "3.2 out of supplies", "4. eligible itc", "5 values of exempt", "5.1 interest", "6.1 payment"];
      const j = rows.findIndex((c) => { const low = c.toLowerCase(); return stops.some((x) => low.includes(x)); });
      if (j >= 0) rows = rows.slice(0, j);
    }
    const vals = [];
    for (const ln of rows) {
      vals.push(...numbers(ln));
      if (vals.length >= count) break;
    }
    if (label.startsWith("(b) Outward taxable supplies (zero rated)")) return (vals.length >= 2 ? vals.slice(0, 2).concat([0, 0]) : vals.slice(0, 1).concat([0, 0, 0])).slice(0, 4);
    if (label.startsWith("(c ) Other outward supplies") || label.startsWith("(e) Non-GST outward supplies")) return vals.slice(0, 1).concat([0, 0, 0]).slice(0, 4);
    return vals.concat(new Array(count).fill(0)).slice(0, count);
  }
  return new Array(count).fill(0);
}

function gstr1ExportSubrow(lines, label, hasIgst) {
  const pattern = new RegExp("^[-–]\\s*" + escRe(label) + "\\b", "i");
  const start = lines.findIndex((l) => pattern.test(strip(l)));
  if (start < 0) return zeros4();
  let collected = [];
  const part = lines.slice(start);
  for (let offset = 0; offset < part.length; offset++) {
    const stripped = strip(part[offset]);
    if (offset && (/^[-–]\s*(?:EXPWP|EXPWOP)\b/i.test(stripped) || /^6[B-C]\s*[-–]/i.test(stripped) || /^Total(?:\s|$)/i.test(stripped))) break;
    collected.push(...numbers(dropGstr1Word(stripped)));
    if (collected.length >= 6) break;
  }
  if (collected.length && hasGstr1DocumentType(lines, start)) collected = collected.slice(1);
  const taxable = collected.length ? collected[0] : 0;
  const igst = hasIgst && collected.length > 1 ? collected[1] : 0;
  return [taxable, igst, 0, 0];
}

function gstr1NilTotal(text, heading, nextHeading, rowLabel) {
  const section = block(text, heading, nextHeading);
  if (!section) return 0;
  const lines = cleanLines(section);
  const start = lines.findIndex((l) => l.toLowerCase().startsWith(rowLabel.toLowerCase()));
  if (start < 0) return 0;
  const part = lines.slice(start);
  for (let offset = 0; offset < part.length; offset++) {
    const stripped = strip(part[offset]);
    if (offset && /^[-–]\s*/.test(stripped)) break;
    const values = numbers(dropGstr1Word(stripped));
    if (values.length) return values[0];
  }
  return 0;
}

const SPECS = [
  ["B2B", "4A - Taxable outward supplies", "4B -", false],
  ["B2CL", "5 - Taxable outward inter-state supplies", "6A", false],
  ["SEZWP", "6B - Supplies made to SEZ", "6C", false],
  ["DEEMED_EXPORTS", "6C - Deemed Exports", "7- Taxable supplies", false],
  ["B2CS", "7- Taxable supplies", "8 - Nil", false],
  ["NIL", "8 - Nil rated", "9A - Amendment", false],
  ["B2B_AMENDED", "9A - Amendment to taxable outward supplies made to registered person", "9A - Amendment to taxable outward supplies made to registered person in returns of earlier tax periods in table 4 - B2B Reverse", true],
  ["B2CS_AMENDED", "10 - Amendment to taxable outward supplies", "11A(1)", true],
  ["ADV_RECEIVED", "11A(1), 11A(2) - Advances received", "11B(1)", false],
  ["ADV_ADJUSTED", "11B(1), 11B(2) - Advance amount received", "11A - Amendment", false],
  ["CDNR", "9B - Credit/Debit Notes (Registered)", "9B - Credit/Debit Notes (Unregistered)", false],
  ["CDNUR", "9B - Credit/Debit Notes (Unregistered)", "9C - Amended", false],
];
const COMBINED = "Total (GSTR-1+GSTR-1A)";
const COMBINED_LABELS = {
  B2B: COMBINED, B2CL: COMBINED, SEZWP: COMBINED, DEEMED_EXPORTS: COMBINED, B2CS: COMBINED, NIL: COMBINED,
  B2B_AMENDED: "Total Net differential amount", B2CS_AMENDED: "Total Net differential amount", ADV_RECEIVED: COMBINED, ADV_ADJUSTED: COMBINED,
  CDNR: "Total Net off debit/credit notes", CDNUR: "Total Net off debit/credit notes",
};
const COMBINED_START = /^Total\s*\(\s*GSTR\s*-\s*1\s*\+\s*GSTR\s*-\s*1A\s*\)/i;

export const isConsolidatedGstr1a = (t) => /consolidated\s+summary\s+of\s+form\s+GSTR\s*-\s*1\s+and\s+GSTR\s*-\s*1A/i.test(t);

export function parseGstr1Text(t) {
  const period = parsePeriod(t);
  const consolidated = isConsolidatedGstr1a(t);
  const data = {};
  for (const [key, heading, next, diff] of SPECS) data[key] = g1Values(t, heading, next, diff, consolidated ? COMBINED_LABELS[key] : null);
  let exportLines = cleanLines(block(t, "6A – Exports", "6B"));
  if (consolidated) {
    const g = exportLines.findIndex((l) => COMBINED_START.test(l));
    if (g < 0) throw new Error("This consolidated GSTR-1A PDF does not contain the combined GSTR-1 + GSTR-1A export total group in Table 6A.");
    exportLines = exportLines.slice(g);
  }
  data.EXPORT = gstr1ExportSubrow(exportLines, "EXPWP", true);
  data.EXPORT_WOP = gstr1ExportSubrow(exportLines, "EXPWOP", false);
  data.NIL = [gstr1NilTotal(t, "8 - Nil rated", "9A - Amendment", consolidated ? COMBINED : "Total"), 0, 0, 0];
  let sezLines = cleanLines(block(t, "6B - Supplies made to SEZ", "6C"));
  if (consolidated) {
    const g = sezLines.findIndex((l) => COMBINED_START.test(l));
    if (g < 0) throw new Error("This PDF is identified as a consolidated GSTR-1A summary, but its combined SEZ total group could not be found.");
    sezLines = sezLines.slice(g);
  }
  const sezRow = (rowLabel, hasIgst) => {
    const re = new RegExp("^[-–]\\s*" + escRe(rowLabel) + "\\b", "i");
    const ix = sezLines.findIndex((l) => re.test(l));
    if (ix < 0) return zeros4();
    let vals = numbersFromLines(sezLines, ix, 6);
    if (vals.length && Number.isInteger(vals[0])) vals = vals.slice(1);
    return [vals.length ? vals[0] : 0, hasIgst && vals.length > 1 ? vals[1] : 0, 0, 0];
  };
  data.SEZWP = sezRow("SEZWP", true);
  data.SEZWOP = sezRow("SEZWOP", false);
  for (const k of ["B2CL_AMENDED", "CDNR_AMENDED", "CDNUR_AMENDED", "EXPORT_AMENDED", "SEZ_AMENDED", "NIL_AMENDED", "ADV_RECEIVED_AMENDED", "ADV_ADJUSTED_AMENDED"]) data[k] = zeros4();
  for (const k of ["B2CL", "EXPORT", "SEZWP", "SEZWOP", "CDNUR", "B2CL_AMENDED", "EXPORT_AMENDED", "CDNUR_AMENDED"]) { data[k][2] = 0; data[k][3] = 0; }
  return { period, data, consolidated };
}

const G3_LABELS = {
  OUTWARD: "(a) Outward taxable supplies (other than zero rated, nil rated and",
  ZERO: "(b) Outward taxable supplies (zero rated)",
  NIL: "(c ) Other outward supplies (nil rated, exempted)",
  RCM: "(d) Inward supplies (liable to reverse charge)",
  NONGST: "(e) Non-GST outward supplies",
  ITC_IMPORT_GOODS: "(1) Import of goods",
  ITC_IMPORT_SERVICES: "(2) Import of services",
  ITC_RCM: "(3) Inward supplies liable to reverse charge",
  ITC_ISD: "(4) Inward supplies from ISD",
  ITC_OTHER: "(5) All other ITC",
  ITC_REV_RULES: "(1) As per rules 38,42 & 43",
  ITC_REV_OTHER: "(2) Others",
  ITC_RECLAIM: "(1) ITC reclaimed which was reversed",
  ITC_INELIGIBLE: "(2) Ineligible ITC under section 16(4)",
};

export function parseGstr3bText(t) {
  const period = parsePeriod(t);
  const data = {};
  for (const [k, l] of Object.entries(G3_LABELS)) data[k] = g3bValues(t, l, 4);
  return { period, data };
}

/* ---------- source selection (GSTR-1A preferred over GSTR-1 for a period) ---------- */
export function selectGstr1Sources(g1, g1a) {
  const index = (items, label) => {
    const m = new Map();
    for (const it of items) {
      if (m.has(it.period.key)) throw new Error(`More than one ${label} PDF is selected for ${MON3[it.period.m - 1]}-${it.period.y}. Keep only one PDF for each tax period in that upload section.`);
      m.set(it.period.key, it);
    }
    return m;
  };
  const regular = index(g1, "GSTR-1"), cons = index(g1a, "GSTR-1A");
  const selected = [], status = new Map();
  for (const k of [...new Set([...regular.keys(), ...cons.keys()])].sort((a, b) => a - b)) {
    if (cons.has(k)) {
      const c = cons.get(k);
      selected.push({ item: c, type: "GSTR-1A (Consolidated)" });
      status.set("GSTR-1A|" + c.name, regular.has(k) ? "Selected - replaces GSTR-1" : "Selected - no GSTR-1 uploaded");
      if (regular.has(k)) status.set("GSTR-1|" + regular.get(k).name, "Not used - GSTR-1A available");
    } else {
      const r = regular.get(k);
      selected.push({ item: r, type: "GSTR-1" });
      status.set("GSTR-1|" + r.name, "Selected - no GSTR-1A uploaded");
    }
  }
  return { selected, status };
}

/* ---------- workbook ---------- */
const colLetter = (n) => { let s = ""; while (n > 0) { const r = (n - 1) % 26; s = String.fromCharCode(65 + r) + s; n = Math.floor((n - 1) / 26); } return s; };
const excelSerialDate = (y, m, d) => new Date(Date.UTC(y, m - 1, d));

function setMonthHeader(ws, row, fyStart) {
  MONTH_COLS.forEach((col, i) => {
    const c = ws.getCell(row, col);
    c.numFmt = "mmm-yy";
    if (i === 0) { c.value = excelSerialDate(fyStart, 4, 1); return; }
    const tot = 3 + i;
    c.value = { formula: `EOMONTH(${colLetter(MONTH_COLS[i - 1])}${row},1)`, result: new Date(Date.UTC(fyStart + Math.floor(tot / 12), (tot % 12) + 1, 0)) };
  });
}

const fillValues = (ws, row, col, vals) => vals.forEach((v, j) => { ws.getCell(row, col + j).value = Number(parseFloat(v).toFixed(2)); });

export async function buildWorkbook(ExcelJS, templateBuffer, g1, g1a, g3) {
  const { selected, status } = selectGstr1Sources(g1, g1a);
  const dates = selected.map((s) => s.item.period).concat(g3.map((x) => x.period));
  if (!dates.length) throw new Error("Upload at least one GSTR-1, GSTR-1A or GSTR-3B PDF.");
  const fyStart = Math.min(...dates.map((d) => (d.m >= 4 ? d.y : d.y - 1)));
  const wb = new ExcelJS.Workbook();
  await wb.xlsx.load(templateBuffer);
  const ws = wb.getWorksheet("Return Summary");
  setMonthHeader(ws, 7, fyStart);
  setMonthHeader(ws, 36, fyStart);
  ws.getCell("B5").value = `FY ${fyStart}-${String(fyStart + 1).slice(-2)}`;
  for (const r of [...Object.values(G1_ROWS), ...Object.values(G3_ROWS)]) for (const mc of MONTH_COLS) for (let j = 0; j < 4; j++) ws.getCell(r, mc + j).value = 0;
  const order = [4, 5, 6, 7, 8, 9, 10, 11, 12, 1, 2, 3];
  const monthCol = (d) => {
    if (d.y < fyStart || d.y > fyStart + 1) return -1;
    const idx = order.indexOf(d.m);
    const expectY = d.m >= 4 ? fyStart : fyStart + 1;
    return d.y === expectY ? MONTH_COLS[idx] : -1;
  };
  for (const { item, type } of selected) {
    const col = monthCol(item.period);
    if (col < 0) throw new Error(`${type} period ${MON3[item.period.m - 1]}-${item.period.y} is outside selected FY.`);
    for (const [key, row] of Object.entries(G1_ROWS)) fillValues(ws, row, col, item.data[key] || [0, 0, 0, 0]);
  }
  for (const it of g3) {
    const col = monthCol(it.period);
    if (col < 0) throw new Error(`GSTR-3B period ${MON3[it.period.m - 1]}-${it.period.y} is outside selected FY.`);
    for (const [key, row] of Object.entries(G3_ROWS)) {
      const vals = it.data[key] || [0, 0, 0, 0];
      if (row >= 48) fillValues(ws, row, col + 1, vals.slice(0, 3)); else fillValues(ws, row, col, vals);
    }
  }
  setMonthHeader(ws, 64, fyStart);
  ws.getCell("B2").value = "GST Return Summary";
  ws.getCell("B3").value = "PDF-based monthly extraction with GSTR-1A preference";
  const old = wb.getWorksheet("Upload Log");
  if (old) wb.removeWorksheet(old.id);
  const log = wb.addWorksheet("Upload Log");
  log.addRow(["Return Type", "Source PDF", "Financial Year", "Tax Period", "Mapped Month", "Selection Status"]);
  const add = (type, items, key) => items.forEach((it) => log.addRow([type, it.name, it.period.fy, it.period.monthName, `${MON3[it.period.m - 1]}-${it.period.y}`, key ? status.get(`${key}|${it.name}`) || "Not selected" : "Selected"]));
  add("GSTR-1", g1, "GSTR-1");
  add("GSTR-1A (Consolidated)", g1a, "GSTR-1A");
  add("GSTR-3B", g3, null);
  log.views = [{ state: "frozen", ySplit: 1 }];
  log.getColumn(1).width = 31; log.getColumn(2).width = 38; log.getColumn(6).width = 37;
  const hdr = ws.getCell("B7");
  log.getRow(1).eachCell((c) => { c.font = { ...(hdr.font || {}) }; c.fill = hdr.fill ? JSON.parse(JSON.stringify(hdr.fill)) : c.fill; });
  wb.calcProperties = { fullCalcOnLoad: true };
  return { buffer: await wb.xlsx.writeBuffer(), fyStart, selected, status };
}

/* ---------- PDF → fitz-style text ---------- */
export async function pdfToText(file, getLib, password) {
  const lib = await getLib();
  const doc = await lib.getDocument({ data: new Uint8Array(await file.arrayBuffer()), password: password || undefined }).promise;
  const out = [];
  for (let p = 1; p <= doc.numPages; p++) {
    const tc = await (await doc.getPage(p)).getTextContent();
    let cur = null, lastY = null, lastEnd = null;
    const lines = [];
    for (const it of tc.items) {
      const s = String(it.str ?? "");
      if (!s.trim()) { if (cur !== null && s) cur += s; continue; }
      const x = it.transform[4], y = it.transform[5], w = it.width || 0;
      const gap = lastEnd === null ? 0 : x - lastEnd;
      if (cur !== null && lastY !== null && Math.abs(y - lastY) <= 1.5 && gap < 3 && gap > -3) cur += s;
      else { if (cur !== null) lines.push(cur); cur = s; }
      lastY = y; lastEnd = x + w;
    }
    if (cur !== null) lines.push(cur);
    out.push(lines.filter((l) => l.trim()).join("\n"));
  }
  const text = out.join("\n");
  if (!text.trim()) throw new Error("This PDF has no selectable text. Please download the PDF directly from the GST portal.");
  return text;
}

/* ---------- UI ---------- */
const esc = (s) => String(s).replace(/[&<>"]/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));

const BASE = import.meta.url;
const defaultDeps = {
  async getPdfLib() {
    const lib = await import("./pdf-DUBE1-_c.js");
    if (!lib.GlobalWorkerOptions.workerSrc) lib.GlobalWorkerOptions.workerSrc = new URL("./pdf.worker.min.mjs", BASE).href;
    return lib;
  },
  async getExcelJS() {
    if (window.ExcelJS) return window.ExcelJS;
    await new Promise((res, rej) => { const s = document.createElement("script"); s.src = new URL("./exceljs.min.js", BASE).href; s.onload = res; s.onerror = () => rej(new Error("Could not load the workbook library.")); document.head.appendChild(s); });
    return window.ExcelJS;
  },
  async getTemplate() {
    const r = await fetch(new URL("./gstr9-return-summary-template.xlsx", BASE).href);
    if (!r.ok) throw new Error("Could not load the Return Summary template.");
    return r.arrayBuffer();
  },
};

export function mount(root, deps = defaultDeps) {
  const state = { g1: [], g1a: [], g3: [], msg: "", err: "", busy: false };
  const KINDS = [
    { id: "g1", n: "01", title: "GSTR-1 PDFs", sub: "Monthly GSTR-1 summaries downloaded from the GST portal." },
    { id: "g1a", n: "02", title: "GSTR-1A PDFs", sub: "Filed consolidated summary of FORM GSTR-1 and GSTR-1A. Preferred over GSTR-1 for the same month." },
    { id: "g3", n: "03", title: "GSTR-3B PDFs", sub: "Monthly GSTR-3B returns." },
  ];
  async function addFiles(kind, files) {
    state.err = ""; state.msg = ""; state.busy = true; render();
    const notes = [];
    for (const f of files) {
      try {
        if (!/\.pdf$/i.test(f.name)) throw new Error(`${f.name}: please choose PDF files only.`);
        const text = await pdfToText(f, deps.getPdfLib);
        let item;
        if (kind === "g3") { const r = parseGstr3bText(text); item = { name: f.name, period: r.period, data: r.data }; }
        else {
          const r = parseGstr1Text(text);
          if (kind === "g1" && r.consolidated) throw new Error(`${f.name}: this is a consolidated GSTR-1 + GSTR-1A PDF. Please upload it in Section 02 - GSTR-1A.`);
          if (kind === "g1a" && !r.consolidated) throw new Error(`${f.name}: this does not appear to be the filed consolidated GSTR-1 + GSTR-1A summary. Upload the consolidated PDF in this section.`);
          item = { name: f.name, period: r.period, data: r.data };
        }
        const list = state[kind];
        const dup = list.findIndex((x) => x.period.key === item.period.key);
        if (dup >= 0) { notes.push(`${MON3[item.period.m - 1]}-${item.period.y}: replaced ${list[dup].name} with ${item.name}.`); list.splice(dup, 1); }
        list.push(item);
        list.sort((a, b) => a.period.key - b.period.key);
      } catch (e) { state.err += (state.err ? "\n" : "") + (e && e.name === "PasswordException" ? `${f.name}: this PDF is password-protected.` : e.message || String(e)); }
    }
    state.msg = notes.join(" ");
    state.busy = false; render();
  }
  async function build() {
    state.err = ""; state.msg = ""; state.busy = true; render();
    try {
      const [ExcelJS, tpl] = await Promise.all([deps.getExcelJS(), deps.getTemplate()]);
      const r = await buildWorkbook(ExcelJS, tpl, state.g1, state.g1a, state.g3);
      const blob = new Blob([r.buffer], { type: "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" });
      const a = document.createElement("a");
      a.href = URL.createObjectURL(blob); a.download = "GST_Return_Summary.xlsx"; document.body.appendChild(a); a.click(); a.remove();
      setTimeout(() => URL.revokeObjectURL(a.href), 4000);
      state.msg = `GST Return Summary workbook created for FY ${r.fyStart}-${String(r.fyStart + 1).slice(-2)}.`;
    } catch (e) { state.err = e.message || String(e); }
    state.busy = false; render();
  }
  function statusFor(kind, it) {
    try {
      const s = selectGstr1Sources(state.g1, state.g1a).status;
      if (kind === "g1") return s.get("GSTR-1|" + it.name) || "";
      if (kind === "g1a") return s.get("GSTR-1A|" + it.name) || "";
    } catch (e) { return ""; }
    return "Selected";
  }
  function render() {
    const total = state.g1.length + state.g1a.length + state.g3.length;
    root.innerHTML = `
<section class="consolidation-card container-wide" id="gstr9">
  <div class="consolidation-heading">
    <div class="consolidation-icon"><svg width="20" height="20" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><path d="M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8z"/><path d="M14 3v5h5M9 13h6M9 17h6"/></svg></div>
    <div><p class="section-kicker">GST annual return working</p><h2>GSTR 9 Return Summary</h2>
    <p>Upload the monthly GSTR-1, GSTR-1A and GSTR-3B PDFs for the year. The tool reads each PDF and builds a 12-month Return Summary workbook, preferring GSTR-1A where both exist.</p></div>
    <span class="local-chip">Local-only</span>
  </div>
  <div class="consolidation-body">
    ${KINDS.map((k) => `
    <div class="subsection" data-kind="${k.id}">
      <div class="subsection-heading"><p class="subsection-label">${k.n} · ${k.title}</p><span>${state[k.id].length} file(s)</span></div>
      <p class="mapping-note">${k.sub}</p>
      <div class="dropzone" data-drop="${k.id}" style="cursor:pointer">
        <input type="file" accept=".pdf,application/pdf" multiple hidden data-input="${k.id}">
        <div><strong>Drop ${k.title} here</strong><span>or click to browse — you can select many files at once</span></div>
      </div>
      ${state[k.id].length ? `<div class="mini-table-wrap"><table><thead><tr><th>Tax period</th><th>File</th><th>Financial year</th><th>Status</th><th></th></tr></thead><tbody>
        ${state[k.id].map((it, i) => `<tr><td>${MON3[it.period.m - 1]}-${it.period.y}</td><td>${esc(it.name)}</td><td>${esc(it.period.fy)}</td><td>${esc(statusFor(k.id, it))}</td><td><button class="button button-light" data-remove="${k.id}:${i}" type="button">Remove</button></td></tr>`).join("")}
      </tbody></table></div>` : ""}
    </div>`).join("")}
    ${state.err ? `<div class="warning-box"><div class="warning-title">Please check</div>${state.err.split("\n").map((l) => `<p>${esc(l)}</p>`).join("")}</div>` : ""}
    ${state.msg ? `<p class="mapping-note" role="status">${esc(state.msg)}</p>` : ""}
    <div class="consolidation-actions">
      <button class="button button-navy" type="button" data-build ${total && !state.busy ? "" : "disabled"}>${state.busy ? "Working…" : "Build GST_Return_Summary.xlsx"}</button>
      <span>${total} PDF(s) selected · files are read in your browser and never uploaded.</span>
    </div>
  </div>
</section>`;
    root.querySelectorAll("[data-drop]").forEach((z) => {
      const kind = z.dataset.drop, inp = z.querySelector("input");
      z.addEventListener("click", (e) => { if (e.target !== inp) inp.click(); });
      inp.addEventListener("change", () => { const fs = [...inp.files]; inp.value = ""; if (fs.length) addFiles(kind, fs); });
      z.addEventListener("dragover", (e) => e.preventDefault());
      z.addEventListener("drop", (e) => { e.preventDefault(); const fs = [...e.dataTransfer.files]; if (fs.length) addFiles(kind, fs); });
    });
    root.querySelectorAll("[data-remove]").forEach((b) => b.addEventListener("click", () => { const [k, i] = b.dataset.remove.split(":"); state[k].splice(+i, 1); state.err = ""; state.msg = ""; render(); }));
    const bb = root.querySelector("[data-build]"); if (bb) bb.addEventListener("click", build);
  }
  render();
}
