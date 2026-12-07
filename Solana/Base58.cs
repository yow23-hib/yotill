using System.Numerics;
using System.Text;

namespace Yotill.Solana;

/// <summary>Bitcoin-alphabet Base58, as used for Solana addresses and signatures.</summary>
public static class Base58
{
    private const string Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
    private static readonly int[] Index = BuildIndex();

    private static int[] BuildIndex()
    {
        var idx = Enumerable.Repeat(-1, 128).ToArray();
        for (var i = 0; i < Alphabet.Length; i++) idx[Alphabet[i]] = i;
        return idx;
    }

    public static bool TryDecode(string? s, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(s) || s.Length > 128) return false;
        BigInteger n = 0;
        foreach (var c in s)
        {
            if (c >= 128 || Index[c] < 0) return false;
            n = n * 58 + Index[c];
        }
        var body = n.IsZero ? [] : n.ToByteArray(isUnsigned: true, isBigEndian: true);
        var leadingZeros = s.TakeWhile(c => c == '1').Count();
        bytes = new byte[leadingZeros + body.Length];
        body.CopyTo(bytes, leadingZeros);
        return true;
    }

    public static string Encode(ReadOnlySpan<byte> data)
    {
        var n = new BigInteger(data, isUnsigned: true, isBigEndian: true);
        var sb = new StringBuilder();
        while (n > 0)
        {
            n = BigInteger.DivRem(n, 58, out var rem);
            sb.Insert(0, Alphabet[(int)rem]);
        }
        foreach (var b in data)
        {
            if (b != 0) break;
            sb.Insert(0, '1');
        }
        return sb.ToString();
    }
}
