# Yotill: notes for Claude

App name: **Yotill** (use it for project name, page titles, README, demo). Same plan as before.

Hackathon: Long Tail, Consumer Apps track. Submissions close 15 Dec 2026 23:59 UTC; target 14 Dec. New work only (from 1 Dec).

## Stack (decided by user, do not switch)
- ASP.NET Core **net8.0** Razor Pages + minimal API. Host: SmarterASP.NET (IIS, Windows), HTTPS required for wallets.
- Local machine only has .NET SDK 10 (+ .NET 8 runtime). The `webapp` template only offers net10, so the csproj was retargeted to net8.0. Avoid .NET 9+ APIs (`MapStaticAssets`, `WithStaticAssets`, `@Assets`, `<ImportMap/>`).
- Frontend: Razor + plain JS in `wwwroot`. Wallet JS (@solana/web3.js / wallet-standard) bundled locally with esbuild into one file in `wwwroot/js`, committed. No Node on the server.
- Swap: Jupiter swap API. Fallback: direct token transfer.

## Secrets (leaked key = disqualified)
- CoinGecko key ONLY server-side: `CoinGecko:ApiKey`, `CoinGecko:Plan` (Demo|Pro).
- Local: `dotnet user-secrets`. Host: `appsettings.Secrets.json` (gitignored, loaded optionally in Program.cs) or env vars.
- Gitignored: `.env*` (except `.env.example`), `appsettings.Development.json`, `appsettings.Production.json`, `appsettings.Secrets.json`, publish profiles.
- Before every commit: `git diff --cached` must not contain a key.

## Endpoints (planned)
- `/api/health` (done): deploy smoke test.
- `/api/quote` (done): NGN -> USDC (via usd-coin price in ngn) -> token amount; includes `canPay` + liquidity verdict. USDC pays 1:1, no swap. 10s IMemoryCache; test page `/Quote`.
- `/api/liquidity-check` (done): CoinGecko top pools by token. Only pools paired with SOL/USDC/USDT, ≥20 trades/24h; counted reserve capped at 50× 24h volume (fake "MONERO / SOL" pools reported $1.9B with ~150 trades). Block if deepest effective reserve < $10k, 24h volume < $1k, or est. impact (2×payment/reserve) > 2%. Thresholds in `Liquidity` config.
- `/api/merchant-link`: merchant sets NGN price + wallet -> pay link (QR optional).
- Show "Data by CoinGecko API" on every screen with CoinGecko data.
- Confirm CoinGecko endpoint names from live docs (coingecko skill / coingecko-docs MCP), not memory.

## Schedule
8-9 quote engine; 10 liquidity; 11-12 wallet + payment (devnet first); 13 merchant page + polish; 14 deploy, README, video, submit; 15 buffer.
Cut order: QR, merchant dashboard, swap (-> direct transfer). Never cut: live quote, liquidity check, wallet payment, README, video.
