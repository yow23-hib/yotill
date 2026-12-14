using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Yotill.Solana;

/// <summary>
/// Parsed Solana wire transaction (legacy or v0): signatures + message. Used to check that a transaction the
/// customer signed is byte-for-byte the message Yotill issued, and to read who must sign it.
/// </summary>
public sealed class SolanaTransaction
{
    public required byte[][] Signatures { get; init; }
    public required byte[] Message { get; init; }
    public required bool IsVersioned { get; init; }
    public required int NumRequiredSignatures { get; init; }
    public required string[] StaticAccountKeys { get; init; }

    public string MessageHashHex => Convert.ToHexString(SHA256.HashData(Message));

    /// <summary>The fee payer's signature (index 0) in base58, or null if not signed yet.</summary>
    public string? FeePayerSignature => Signatures.Length > 0 && !IsEmpty(Signatures[0]) ? Base58.Encode(Signatures[0]) : null;

    public string FeePayer => StaticAccountKeys[0];

    /// <summary>True if <paramref name="signer"/> is a required signer and its signature slot is filled.</summary>
    public bool HasSignatureFrom(string signer)
    {
        var i = Array.IndexOf(StaticAccountKeys, signer);
        return i >= 0 && i < NumRequiredSignatures && i < Signatures.Length && !IsEmpty(Signatures[i]);
    }

    public bool RequiresSignatureFrom(string signer)
    {
        var i = Array.IndexOf(StaticAccountKeys, signer);
        return i >= 0 && i < NumRequiredSignatures;
    }

    public static string MessageHash(byte[] message) => Convert.ToHexString(SHA256.HashData(message));

    public static bool TryParse(string base64, out SolanaTransaction tx)
    {
        tx = null!;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64); } catch (FormatException) { return false; }
        return TryParse(bytes, out tx);
    }

    public static bool TryParse(byte[] bytes, out SolanaTransaction tx)
    {
        tx = null!;
        try
        {
            var o = 0;
            var sigCount = ReadCompactU16(bytes, ref o);
            if (sigCount is 0 or > 64) return false;
            var sigs = new byte[sigCount][];
            for (var i = 0; i < sigCount; i++) { sigs[i] = bytes[o..(o + 64)]; o += 64; }
            var message = bytes[o..];

            var m = 0;
            var versioned = (message[0] & 0x80) != 0;
            if (versioned)
            {
                if ((message[0] & 0x7F) != 0) return false; // only v0 is supported
                m = 1;
            }
            int required = message[m];
            m += 3; // header: required, readonly signed, readonly unsigned
            var keyCount = ReadCompactU16(message, ref m);
            var keys = new string[keyCount];
            for (var i = 0; i < keyCount; i++) { keys[i] = Base58.Encode(message.AsSpan(m, 32)); m += 32; }
            if (required != sigCount || required > keyCount) return false;

            tx = new SolanaTransaction
            {
                Signatures = sigs, Message = message, IsVersioned = versioned,
                NumRequiredSignatures = required, StaticAccountKeys = keys,
            };
            return true;
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentOutOfRangeException or ArgumentException)
        {
            return false;
        }
    }

    public static int ReadCompactU16(byte[] b, ref int o)
    {
        int value = 0, shift = 0;
        for (var n = 0; n < 3; n++)
        {
            var x = b[o++];
            value |= (x & 0x7F) << shift;
            if ((x & 0x80) == 0) return value;
            shift += 7;
        }
        throw new ArgumentException("Bad compact-u16.");
    }

    public static void WriteCompactU16(List<byte> o, int value)
    {
        while (true)
        {
            var b = value & 0x7F;
            value >>= 7;
            if (value == 0) { o.Add((byte)b); return; }
            o.Add((byte)(b | 0x80));
        }
    }

    private static bool IsEmpty(byte[] sig) => sig.All(b => b == 0);
}

public sealed record AccountMeta(string Address, bool IsSigner, bool IsWritable);
public sealed record Instruction(string ProgramId, IReadOnlyList<AccountMeta> Accounts, byte[] Data);

/// <summary>Builds unsigned legacy transactions (fee payer first, accounts ordered per the Solana message format).</summary>
public static class LegacyTransactionBuilder
{
    public const string ComputeBudgetProgram = "ComputeBudget111111111111111111111111111111";
    public const string MemoProgram = "MemoSq4gqABAXKb96qnH8TysNcWxMyWCqXgDLGmfcHr";
    public const string SystemProgram = "11111111111111111111111111111111";

    /// <summary>Returns the unsigned wire transaction (empty signature slots) and its message bytes.</summary>
    public static (byte[] Transaction, byte[] Message) Build(string feePayer, string recentBlockhash, IReadOnlyList<Instruction> instructions)
    {
        // Merge account metas: fee payer is always a writable signer at index 0.
        var metas = new Dictionary<string, (bool Signer, bool Writable)>(StringComparer.Ordinal) { [feePayer] = (true, true) };
        var order = new List<string> { feePayer };
        void Add(string a, bool s, bool w)
        {
            if (metas.TryGetValue(a, out var cur)) metas[a] = (cur.Signer || s, cur.Writable || w);
            else { metas[a] = (s, w); order.Add(a); }
        }
        foreach (var ix in instructions)
        {
            foreach (var a in ix.Accounts) Add(a.Address, a.IsSigner, a.IsWritable);
            Add(ix.ProgramId, false, false);
        }

        int Rank(string a) { var (s, w) = metas[a]; return a == feePayer ? -1 : s && w ? 0 : s ? 1 : w ? 2 : 3; }
        var keys = order.Select((a, i) => (a, i)).OrderBy(x => Rank(x.a)).ThenBy(x => x.i).Select(x => x.a).ToList();
        var numSigners = keys.Count(k => metas[k].Signer);
        var roSigned = keys.Count(k => metas[k].Signer && !metas[k].Writable);
        var roUnsigned = keys.Count(k => !metas[k].Signer && !metas[k].Writable);

        var msg = new List<byte> { (byte)numSigners, (byte)roSigned, (byte)roUnsigned };
        SolanaTransaction.WriteCompactU16(msg, keys.Count);
        foreach (var k in keys) msg.AddRange(Decode(k));
        msg.AddRange(Decode(recentBlockhash));
        SolanaTransaction.WriteCompactU16(msg, instructions.Count);
        foreach (var ix in instructions)
        {
            msg.Add((byte)keys.IndexOf(ix.ProgramId));
            SolanaTransaction.WriteCompactU16(msg, ix.Accounts.Count);
            foreach (var a in ix.Accounts) msg.Add((byte)keys.IndexOf(a.Address));
            SolanaTransaction.WriteCompactU16(msg, ix.Data.Length);
            msg.AddRange(ix.Data);
        }

        var message = msg.ToArray();
        var tx = new List<byte>();
        SolanaTransaction.WriteCompactU16(tx, numSigners);
        tx.AddRange(new byte[64 * numSigners]);
        tx.AddRange(message);
        return (tx.ToArray(), message);
    }

    /// <summary>Decodes a legacy (non-versioned) message back into fee payer, blockhash and instructions.</summary>
    public static (string FeePayer, string Blockhash, List<Instruction> Instructions) Decompile(byte[] message)
    {
        if ((message[0] & 0x80) != 0) throw new ArgumentException("Only legacy messages can be decompiled.");
        int req = message[0], roSigned = message[1], roUnsigned = message[2];
        var m = 3;
        var keyCount = SolanaTransaction.ReadCompactU16(message, ref m);
        var keys = new string[keyCount];
        for (var i = 0; i < keyCount; i++) { keys[i] = Base58.Encode(message.AsSpan(m, 32)); m += 32; }
        var blockhash = Base58.Encode(message.AsSpan(m, 32)); m += 32;
        bool Signer(int i) => i < req;
        bool Writable(int i) => i < req ? i < req - roSigned : i < keyCount - roUnsigned;
        var ixCount = SolanaTransaction.ReadCompactU16(message, ref m);
        var ixs = new List<Instruction>(ixCount);
        for (var n = 0; n < ixCount; n++)
        {
            var program = keys[message[m++]];
            var accCount = SolanaTransaction.ReadCompactU16(message, ref m);
            var accs = new List<AccountMeta>(accCount);
            for (var a = 0; a < accCount; a++) { var idx = message[m++]; accs.Add(new(keys[idx], Signer(idx), Writable(idx))); }
            var len = SolanaTransaction.ReadCompactU16(message, ref m);
            ixs.Add(new(program, accs, message[m..(m + len)])); m += len;
        }
        if (m != message.Length) throw new ArgumentException("Trailing bytes in message.");
        return (keys[0], blockhash, ixs);
    }

    /// <summary>Re-builds a legacy transaction with <paramref name="ix"/> inserted right after its compute-budget instructions.</summary>
    public static (byte[] Transaction, byte[] Message) InsertAfterComputeBudget(byte[] message, Instruction ix)
    {
        var (payer, blockhash, ixs) = Decompile(message);
        var at = 0;
        while (at < ixs.Count && ixs[at].ProgramId == ComputeBudgetProgram) at++;
        ixs.Insert(at, ix);
        return Build(payer, blockhash, ixs);
    }

    public const int MaxTransactionBytes = 1232;

    public static Instruction SetComputeUnitLimit(uint units)
    {
        var d = new byte[5]; d[0] = 2; BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(1), units);
        return new(ComputeBudgetProgram, [], d);
    }

    public static Instruction SetComputeUnitPrice(ulong microLamports)
    {
        var d = new byte[9]; d[0] = 3; BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan(1), microLamports);
        return new(ComputeBudgetProgram, [], d);
    }

    /// <summary>Associated Token Account program: CreateIdempotent (no-op if the account already exists).</summary>
    public static Instruction CreateAtaIdempotent(string payer, string ata, string owner, string mint) =>
        new(SolanaAddress.AssociatedTokenProgram,
        [
            new(payer, true, true), new(ata, false, true), new(owner, false, false),
            new(mint, false, false), new(SystemProgram, false, false), new(SolanaAddress.TokenProgram, false, false),
        ], [1]);

    /// <summary>SPL Token TransferChecked (instruction 12): amount in base units, checked against mint decimals.</summary>
    public static Instruction TransferChecked(string source, string mint, string destination, string owner, ulong amount, byte decimals)
    {
        var d = new byte[10]; d[0] = 12; BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan(1), amount); d[9] = decimals;
        return new(SolanaAddress.TokenProgram,
            [new(source, false, true), new(mint, false, false), new(destination, false, true), new(owner, true, false)], d);
    }

    public static Instruction Memo(string text, string signer) =>
        new(MemoProgram, [new(signer, true, false)], System.Text.Encoding.UTF8.GetBytes(text));

    private static byte[] Decode(string a) =>
        Base58.TryDecode(a, out var b) && b.Length == 32 ? b : throw new ArgumentException($"Bad address {a}");
}
