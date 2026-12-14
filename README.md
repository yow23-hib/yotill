# Yotill

**Price in Naira. Get paid in USDC. Your customer pays with any Solana token they hold.**

Yotill is a checkout link for Nigerian merchants. The merchant sets a price in NGN and gets a pay link. The customer opens it, connects Phantom, picks any token in their wallet (SOL, JUP, BONK, ...). Yotill quotes the exact amount live, swaps it through Jupiter, and the merchant receives USDC in the same transaction. The server confirms the payment on-chain and it appears on the merchant's dashboard.

Built for the Long Tail hackathon (Consumer Apps track).

- Live app: https://yotill-001-site1.ctempurl.com
- Demo video: _VIDEO_URL_

## How it works

1. **Merchant** (`/merchant`): enters a business name, their Solana wallet, and an amount in NGN. They get a public **pay link** and a secret **dashboard link** (no account or password needed).
2. **Customer** (`/pay/{id}`): connects Phantom. Yotill reads the wallet's balances and shows which tokens can pay this invoice, with a live quote for each.
3. **Pay**: Yotill builds a Jupiter swap (ExactIn) whose receiver is the merchant's wallet. USDC lands in the merchant's USDC account in one transaction, and Jupiter creates that account if it's missing. If the customer pays in USDC, it is a direct transfer with no swap. The customer signs in Phantom. Before sending, the server checks that the signed message is the one it built.
4. **Verify**: the server reads the confirmed transaction from the chain. It checks that the merchant's USDC balance rose by at least the invoice amount, and only then marks the invoice paid. A background worker re-checks pending payments every 15 seconds.
5. **Dashboard** (`/m/{secret}`): the merchant sees each invoice's status, which token was paid, the USDC received, and a link to the transaction.

## How CoinGecko API is used

All calls are server-side, and the API key never reaches the browser.

| Purpose | Endpoint |
|---|---|
| NGN → USD rate (via USDC price in NGN) | `/simple/price?ids=usd-coin&vs_currencies=ngn,usd` |
| Price of the customer's tokens | `/onchain/networks/solana/tokens/multi/{addresses}` |
| Single token price + reserve | `/onchain/simple/networks/solana/token_price/{address}` |
| **Liquidity safety check** | `/onchain/networks/solana/tokens/{address}/pools` |

**Liquidity safety check.** Long-tail tokens often have thin or fake pools, so Yotill refuses a token when paying with it would be unsafe:
- It only counts pools paired with SOL, USDC or USDT, with at least 20 trades in 24h.
- A pool's counted reserve is capped at 50× its 24h volume. This filters out pools that report a huge reserve with almost no trading.
- It blocks the token if the deepest counted reserve is under $10k, if 24h volume is under $1k, or if the estimated price impact is over 2%.

The thresholds are in the `Liquidity` config section. Quotes are cached for 10 seconds. Every screen that shows CoinGecko data says "Data by CoinGecko API".

## How Solana is used

- **Wallet**: Phantom (its injected provider: connect + `signTransaction`). The small piece of `@solana/web3.js` the checkout needs is bundled locally with esbuild into `wwwroot/js` (source in `wallet-src/`), so no Node runs on the server.
- **Swap**: Jupiter Swap API (`/order` with `receiver` = the merchant wallet, then `/execute`).
- **RPC**: balances, token decimals, the merchant's USDC account, and transaction confirmation (Helius or any mainnet RPC).
- **Verification**: before an invoice is marked paid, the server checks the merchant's USDC balance change in the confirmed transaction against the invoice amount.

## Stack

ASP.NET Core 8 (Razor Pages + minimal APIs), EF Core with SQL Server, and plain JS. Hosted on SmarterASP.NET (IIS). Tests use xUnit (`tests/Yotill.Tests`).

## Run locally

Requires an SDK that can target `net8.0`, plus SQL Server LocalDB (or change `ConnectionStrings:Yotill`).

```bash
git clone https://github.com/yow23-hib/yotill.git
cd yotill
dotnet user-secrets set "CoinGecko:ApiKey" "<your key>"
dotnet user-secrets set "CoinGecko:Plan" "Pro"        # "Demo" for the free key
dotnet user-secrets set "Solana:RpcUrl" "<mainnet RPC URL>"
dotnet run
```

Open http://localhost:5082/merchant. The database migrations run on startup.

Tests: `dotnet test tests/Yotill.Tests`

## Configuration and secrets

`appsettings.Example.json` shows every setting. Real keys are never committed. Use `dotnet user-secrets` locally. On the host, use `appsettings.Secrets.json` (gitignored) or environment variables (`CoinGecko__ApiKey`, `ConnectionStrings__Yotill`, ...).

Data by CoinGecko API.
