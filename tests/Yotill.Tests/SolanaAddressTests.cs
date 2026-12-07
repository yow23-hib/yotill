using Yotill.Services;
using Yotill.Solana;

namespace Yotill.Tests;

public class SolanaAddressTests
{
    [Fact]
    public void Base58_roundtrips_including_leading_zeros()
    {
        var rnd = new Random(42);
        for (var n = 0; n < 200; n++)
        {
            var bytes = new byte[32];
            rnd.NextBytes(bytes);
            if (n % 10 == 0) { bytes[0] = 0; bytes[1] = 0; }
            Assert.True(Base58.TryDecode(Base58.Encode(bytes), out var back));
            Assert.Equal(bytes, back);
        }
    }

    [Fact]
    public void System_program_is_32_zero_bytes()
    {
        Assert.True(Base58.TryDecode("11111111111111111111111111111111", out var b));
        Assert.Equal(new byte[32], b);
    }

    [Theory]
    [InlineData("EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDt1v", true)]
    [InlineData("So11111111111111111111111111111111111111112", true)]
    [InlineData("0xc02aaa39b223fe8d0a0e5c4f27ead9083c756cc2", false)] // EVM address
    [InlineData("EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwy", false)] // truncated -> fewer than 32 bytes
    [InlineData("EPjFWdd5AufqSSqeM2qN1xzybapC8G4wEGGkZwyTDtIl", false)] // I and l are not base58
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValid(string? address, bool expected) => Assert.Equal(expected, SolanaAddress.IsValid(address));

    [Theory] // every hard-coded address must decode to 32 bytes (catches typos in program ids and mints)
    [InlineData(SolanaAddress.TokenProgram)]
    [InlineData(SolanaAddress.AssociatedTokenProgram)]
    [InlineData(WalletService.Token2022Program)]
    [InlineData(SolanaTokens.UsdcMint)]
    [InlineData(SolanaTokens.UsdtMint)]
    [InlineData(SolanaTokens.WrappedSolMint)]
    public void Hardcoded_addresses_are_valid(string address) => Assert.True(SolanaAddress.IsValid(address));

    [Theory] // keypair-generated addresses (program ids, USDC mint) are on the ed25519 curve
    [InlineData(SolanaAddress.TokenProgram)]
    [InlineData(SolanaAddress.AssociatedTokenProgram)]
    [InlineData(SolanaTokens.UsdcMint)]
    [InlineData("MemoSq4gqABAXKb96qnH8TysNcWxMyWCqXgDLGmfcHr")]
    public void Keypair_addresses_are_on_curve(string address) => Assert.True(SolanaAddress.IsWalletAddress(address));

    // Real mainnet pairs: wallet -> all of its USDC token accounts (RPC getTokenAccountsByOwner, 2026-12-07).
    // The canonical associated token account must be one of them.
    [Theory]
    [InlineData("8Vkgsarud8mSc1gkzayGA7XhNQfq4wDJRxTWDgq8RaJD", "Cp8wjBC7MVWeMeawTdyPzPdH7ThpBq1vRdBKtVRVTW2B")]
    [InlineData("DBD8hAwLDRQkTsu6EqviaYNGKPnsAMmQonxf7AH8ZcFY", "6oLj1d9659ryEm1daytQ32c9pg8LQCwUHvsGHMyn86K2,FSxJ85FXVsXSr51SeWf9ciJWTcRnqKFSmBgRDeL3KyWw")]
    [InlineData("4Dg89gRmz8rUrTRiBP6XzfWJWtEuAxEYAWXn64AE3xvi", "9piy5wGy8v1gpnGXigfmbssBgCuv2X6VKrACT5owmFVo")]
    [InlineData("7s1da8DduuBFqGra5bJBjpnvL5E9mGzCuMk1Qkh4or2Z", "BmkUoKMFYBxNSzWXyUjyMJjMAaVz4d8ZnxwwmhDCUXFB")]
    [InlineData("E1bQJ8eMMn3zmeSewW3HQ8zmJr7KR75JonbwAtWx2bux", "6xTBTqJMBr5m7BKqVxmW2x11DfqUwtD3TJsqpxELx72L,GWJMXgVw6vmrTdK4QA2ebd3nnYoNpWrAReUZwpyGCujF")]
    public void Associated_token_address_matches_mainnet(string wallet, string accounts)
    {
        var ata = SolanaAddress.GetAssociatedTokenAddress(wallet, SolanaTokens.UsdcMint);
        Assert.Contains(ata, accounts.Split(','));
        Assert.False(SolanaAddress.IsOnCurve(Decode(ata)));   // PDAs are off-curve by construction
        Assert.False(SolanaAddress.IsWalletAddress(ata));      // so a token account can't be a settlement wallet
    }

    [Fact] // H8Bg... holds USDC only in non-associated accounts; its derived ATA doesn't exist on mainnet (checked via RPC).
    public void Derived_ata_for_wallet_without_one_is_not_one_of_its_other_accounts() =>
        Assert.Equal("6HKsWU4sXAAfvNf7asoEEEuoXt4bNAR8hqaCpqnZ5oDx",
            SolanaAddress.GetAssociatedTokenAddress("H8BgJgae6qhMtf7BM2JtddywSQt11WdxHHxkGLNX5hss", SolanaTokens.UsdcMint));

    private static byte[] Decode(string a) { Base58.TryDecode(a, out var b); return b; }
}
