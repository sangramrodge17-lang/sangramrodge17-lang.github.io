# Accountra Tally Connector

**The bridge between TallyPrime and AI models.**

Most cloud accounting software has a web API, so AI assistants can connect to it. TallyPrime doesn't. It runs on your own computer and only exchanges data (XML, and JSON in newer releases) on a local port (`127.0.0.1:9000`). It has no cloud API and no API keys, so an AI model like Claude or ChatGPT can't reach it on its own.

Accountra Tally Connector is a small Windows app that runs next to TallyPrime and gives AI models a safe, direct way in. The AI asks for Tally data or proposes an entry, the connector talks to Tally on your PC, and nothing goes through a third-party server.

![Accountra Tally Connector](docs/panel.png)

## What it does

- **Live Tally data:** companies, ledgers with closing balances, voucher types, Day Book, Trial Balance, Balance Sheet, P&L, bills receivable and payable, stock summary, registers, and cash flow.
- **Post entries:** Payment, Receipt, Journal, Contra, Sales, Purchase and custom voucher types, with bill references.
- **Create and alter ledgers:** group, opening balance, address, state, PIN, GSTIN, phone and email. Up to 5,000 ledgers or 2,000 vouchers per batch.
- **Export to Excel (CSV):** ledgers, vouchers or any report, in the layout you ask for.

## AI models

| Model | |
|---|---|
| Claude (Anthropic) | Works today through Claude Desktop |
| Accountra (locally hosted), ChatGPT, Perplexity | Upcoming |

## Safeguards

- Posting is **off** until you turn it on in the app.
- Every change is previewed first. The AI can only save exactly what you approved. Previews are single-use and expire after 15 minutes.
- Debit must equal credit to the paisa. Ledgers and voucher types must exist, with "did you mean" suggestions.
- A per-voucher limit (default ₹10,00,000) and a duplicate guard.
- Nothing can be deleted.
- Every preview and post is logged with Tally's voucher ID.

## Install

1. Install [Claude Desktop](https://claude.ai/download) and sign in.
2. Download [`AccountraTallyConnector-2.4.0.zip`](download/AccountraTallyConnector-2.4.0.zip), unzip it and run `AccountraTallyConnector.exe`.
3. Click **Connect**. The app installs itself into Claude Desktop and restarts Claude.
4. Keep TallyPrime open (with port 9000 enabled) and ask Claude: *"Check my Tally connection"*.

## Build from source

Requires the .NET 8 SDK.

```
cd src
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o bin/publish
```

Tests run the app against a mock TallyPrime (Node.js is needed for the tests only):

```
cd test && npm install
EXE=../src/bin/publish/AccountraTallyConnector npm test
```

This folder is separate from the existing Universal Tally Connector (`/connector`) and the website, and doesn't change them.
