using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace Yotill.Solana;

/// <summary>
/// Minimal Solana address helpers: validation, ed25519 on-curve check, program-derived addresses
/// and associated token accounts. Kept dependency-free so the money path is easy to audit.
/// </summary>
public static class SolanaAddress
{
    public const string TokenProgram = "TokenkegQfeZyiNwAJbNbGKPFXCWuBvf9Ss623VQ5DA";
    public const string AssociatedTokenProgram = "ATokenGPvbdGVxr1b2hvZbsiqW5xWH25efTNsLJA8knL";

    /// <summary>True if the string is base58 and decodes to exactly 32 bytes.</summary>
    public static bool IsValid(string? address) =>
        address is { Length: >= 32 and <= 44 } && Base58.TryDecode(address, out var b) && b.Length == 32;

    /// <summary>
    /// A normal wallet (keypair) address lies on the ed25519 curve. PDAs (program-owned addresses,
    /// including token accounts) do not, so a settlement wallet must be on-curve.
    /// </summary>
    public static bool IsWalletAddress(string? address) =>
        IsValid(address) && Base58.TryDecode(address, out var b) && IsOnCurve(b);

    public static string GetAssociatedTokenAddress(string owner, string mint, string tokenProgram = TokenProgram)
    {
        byte[][] seeds = [Decode(owner), Decode(tokenProgram), Decode(mint)];
        return FindProgramAddress(seeds, Decode(AssociatedTokenProgram)).Address;
    }

    public static (string Address, byte Bump) FindProgramAddress(byte[][] seeds, byte[] programId)
    {
        for (var bump = 255; bump >= 0; bump--)
        {
            var candidate = CreateProgramAddress([.. seeds, [(byte)bump]], programId);
            if (!IsOnCurve(candidate)) return (Base58.Encode(candidate), (byte)bump);
        }
        throw new InvalidOperationException("Unable to find a viable program address bump seed.");
    }

    private static byte[] CreateProgramAddress(byte[][] seeds, byte[] programId)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var s in seeds)
        {
            if (s.Length > 32) throw new ArgumentException("Seed too long.");
            sha.AppendData(s);
        }
        sha.AppendData(programId);
        sha.AppendData("ProgramDerivedAddress"u8);
        return sha.GetHashAndReset();
    }

    private static byte[] Decode(string address) =>
        Base58.TryDecode(address, out var b) && b.Length == 32
            ? b : throw new ArgumentException($"Invalid Solana address: {address}");

    // ---- ed25519 point decompression check (RFC 8032 §5.1.3) ----
    private static readonly BigInteger P = BigInteger.Pow(2, 255) - 19;
    private static readonly BigInteger D = Mod(-121665 * ModInverse(121666));

    public static bool IsOnCurve(ReadOnlySpan<byte> point)
    {
        if (point.Length != 32) return false;
        Span<byte> y = stackalloc byte[32];
        point.CopyTo(y);
        y[31] &= 0x7F; // clear sign bit
        var yInt = new BigInteger(y, isUnsigned: true, isBigEndian: false);
        if (yInt >= P) return false;

        var y2 = Mod(yInt * yInt);
        var u = Mod(y2 - 1);
        var v = Mod(D * y2 + 1);
        // candidate root x = u v^3 (u v^7)^((p-5)/8)
        var v3 = Mod(v * v * v);
        var v7 = Mod(v3 * v3 * v);
        var x = Mod(u * v3 * BigInteger.ModPow(Mod(u * v7), (P - 5) / 8, P));
        var vx2 = Mod(v * x * x);
        return vx2 == u || vx2 == Mod(-u);
    }

    private static BigInteger Mod(BigInteger a) { var r = a % P; return r.Sign < 0 ? r + P : r; }
    private static BigInteger ModInverse(BigInteger a) => BigInteger.ModPow(Mod(a), P - 2, P);
}
