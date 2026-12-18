// Fake TallyPrime XML endpoint for local testing. Never touches a real company.
import http from "node:http";
export function startMock(port = 0) {
  const posted = [];
  const ledgers = [["Cash","Cash-in-Hand","No"],["HDFC Bank","Bank Accounts","No"],["Office Rent","Indirect Expenses","No"],
    ["Sharma & Sons","Sundry Creditors","Yes"],["Electricity Charges","Indirect Expenses","No"]];
  const srv = http.createServer((req, res) => {
    let body = ""; req.on("data", c => body += c); req.on("end", () => {
      res.setHeader("Content-Type", "text/xml");
      if (body.includes("<TYPE>Company</TYPE>")) return res.end(`<ENVELOPE><BODY><DATA><COLLECTION><COMPANY NAME="Demo Traders"><STARTINGFROM>20250401</STARTINGFROM></COMPANY></COLLECTION></DATA></BODY></ENVELOPE>`);
      if (body.includes("<TYPE>Ledger</TYPE>")) return res.end(`<ENVELOPE><BODY><DATA><COLLECTION>${ledgers.map(([n,p,b])=>`<LEDGER NAME="${n.replace(/&/g,"&amp;")}"><PARENT TYPE="String">${p}</PARENT><ISBILLWISEON>${b}</ISBILLWISEON><CLOSINGBALANCE>${n==="Cash"?"-1500.00":"0"}</CLOSINGBALANCE></LEDGER>`).join("")}&#4;</COLLECTION></DATA></BODY></ENVELOPE>`);
      if (body.includes("<TYPE>VoucherType</TYPE>")) return res.end(`<ENVELOPE><BODY><DATA><COLLECTION>${["Payment","Receipt","Journal","Contra","Sales"].map(n=>`<VOUCHERTYPE NAME="${n}"><PARENT>${n}</PARENT></VOUCHERTYPE>`).join("")}</COLLECTION></DATA></BODY></ENVELOPE>`);
      if (body.includes("<TYPE>Group</TYPE>")) return res.end(`<ENVELOPE><BODY><DATA><COLLECTION>${["Sundry Debtors","Sundry Creditors","Indirect Expenses","Bank Accounts","Cash-in-Hand"].map(n=>`<GROUP NAME="${n}"/>`).join("")}</COLLECTION></DATA></BODY></ENVELOPE>`);
      if (body.includes("<ID>Trial Balance</ID>")) return res.end(`<ENVELOPE><DSPACCNAME><DSPDISPNAME>Cash</DSPDISPNAME></DSPACCNAME><DSPACCINFO><DSPCLDRAMT><DSPCLDRAMTA>-1500.00</DSPCLDRAMTA></DSPCLDRAMT><DSPCLCRAMT><DSPCLCRAMTA></DSPCLCRAMTA></DSPCLCRAMT></DSPACCINFO><DSPACCNAME><DSPDISPNAME>Capital Account</DSPDISPNAME></DSPACCNAME><DSPACCINFO><DSPCLDRAMT><DSPCLDRAMTA></DSPCLDRAMTA></DSPCLDRAMT><DSPCLCRAMT><DSPCLCRAMTA>1500.00</DSPCLCRAMTA></DSPCLCRAMT></DSPACCINFO></ENVELOPE>`);
      // Like TallyPrime: VERSION 1 together with the classic "Import Data" request is not understood.
      if (body.includes("<VERSION>1</VERSION>") && body.includes("<TALLYREQUEST>Import Data</TALLYREQUEST>")) return res.end(`<RESPONSE>Unknown Request, cannot be processed</RESPONSE>`);
      if (body.includes("<ID>All Masters</ID>") || body.includes("<REPORTNAME>All Masters</REPORTNAME>")) { posted.push(body); const alter = body.includes('ACTION="Alter"'); return res.end(`<RESPONSE><CREATED>${alter?0:1}</CREATED><ALTERED>${alter?1:0}</ALTERED><ERRORS>0</ERRORS><EXCEPTIONS>0</EXCEPTIONS></RESPONSE>`); }
      if (body.includes("<TYPE>Voucher</TYPE>")) return res.end(`<ENVELOPE><BODY><DATA><COLLECTION><VOUCHER><DATE>20250605</DATE><VOUCHERTYPENAME>Payment</VOUCHERTYPENAME><VOUCHERNUMBER>7</VOUCHERNUMBER><NARRATION>June rent</NARRATION><ALLLEDGERENTRIES.LIST><LEDGERNAME>Office Rent</LEDGERNAME><AMOUNT>-25000.00</AMOUNT></ALLLEDGERENTRIES.LIST><ALLLEDGERENTRIES.LIST><LEDGERNAME>HDFC Bank</LEDGERNAME><AMOUNT>25000.00</AMOUNT></ALLLEDGERENTRIES.LIST></VOUCHER></COLLECTION></DATA></BODY></ENVELOPE>`);
      if (body.includes("<TALLYREQUEST>Import</TALLYREQUEST>") || body.includes("<TALLYREQUEST>Import Data</TALLYREQUEST>")) {
        const bad = body.match(/<LEDGERNAME>([^<]*)<\/LEDGERNAME>/g).find(x => !ledgers.some(([n]) => x.includes(n.replace(/&/g,"&amp;"))));
        if (bad) return res.end(`<RESPONSE><CREATED>0</CREATED><ERRORS>1</ERRORS><LINEERROR>Ledger ${bad} does not exist!</LINEERROR></RESPONSE>`);
        posted.push(body);
        return res.end(`<RESPONSE><CREATED>1</CREATED><ALTERED>0</ALTERED><LASTVCHID>${100+posted.length}</LASTVCHID><IGNORED>0</IGNORED><ERRORS>0</ERRORS><EXCEPTIONS>0</EXCEPTIONS></RESPONSE>`);
      }
      res.end("<RESPONSE>Unknown Request</RESPONSE>");
    });
  });
  return new Promise(r => srv.listen(port, () => r({ srv, posted, url: `http://127.0.0.1:${srv.address().port}` })));
}
if (process.argv[1]?.endsWith("mock-tally.js")) startMock(9000).then(m => console.log("Mock Tally on", m.url));
