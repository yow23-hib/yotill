# Yotill

A Solana checkout for Nigerian merchants who price in Naira (NGN). The customer pays with any Solana token they hold; the merchant receives USDC.

Built for the Long Tail hackathon (Consumer Apps track). Work in progress.

## Setup (local)

Requires the .NET 8 runtime (any SDK that can target `net8.0`).

```bash
git clone https://github.com/yow23-hib/yotill.git
cd yotill
dotnet user-secrets set "CoinGecko:ApiKey" "<your key>"
dotnet user-secrets set "CoinGecko:Plan" "Demo"   # or "Pro"
dotnet run
```

Config shape: see `appsettings.Example.json` / `.env.example`. Real keys are never committed.
On the host, put them in `appsettings.Secrets.json` (gitignored) or environment variables (`CoinGecko__ApiKey`).

## How CoinGecko API is used
_TODO_: NGN→USD fiat price, onchain Solana token price, pool liquidity check.

## How Solana is used
_TODO_: wallet connect + signing, swap to USDC via Jupiter, settle to merchant wallet.

## Demo
_TODO_: live link, video link, screenshots.

Data by CoinGecko API.
