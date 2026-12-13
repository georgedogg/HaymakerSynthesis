using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace HaymakerMP.Quest;

/// <summary>
/// APK Signature Scheme v2 (what Android 7+ verifies; Quest runs Android 12-14). Inserts the APK Signing Block
/// between the zip entries and the central directory. RSA-2048 / SHA-256 (algorithm id 0x0103).
/// Spec: https://source.android.com/docs/security/features/apksigning/v2
/// </summary>
public static class ApkSigner
{
    const uint V2BlockId = 0x7109871a;
    const uint RsaPkcs1Sha256 = 0x0103;
    const int Chunk = 1 << 20;

    /// <summary>Loads the user's signing key, or creates one. Keeping the same key lets later mod updates install over the top.</summary>
    public static X509Certificate2 LoadOrCreateKey(string pfxPath)
    {
        if (File.Exists(pfxPath))
            return X509CertificateLoader.LoadPkcs12FromFile(pfxPath, "", X509KeyStorageFlags.Exportable);
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=HaymakerMP Quest (local), O=HaymakerMP", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(30));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(pfxPath))!);
        File.WriteAllBytes(pfxPath, cert.Export(X509ContentType.Pkcs12, ""));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12, ""), "", X509KeyStorageFlags.Exportable);
    }

    public static void Sign(string unsignedApk, string signedApk, X509Certificate2 cert)
    {
        using var rsa = cert.GetRSAPrivateKey() ?? throw new ArgumentException("certificate has no RSA private key");
        using var input = File.OpenRead(unsignedApk);
        var (cdOffset, cdSize, _) = ApkPatcher.FindEocd(input);
        long eocdOffset = cdOffset + cdSize;
        var cd = new byte[cdSize];
        input.Position = cdOffset; input.ReadExactly(cd);
        var eocd = new byte[input.Length - eocdOffset];
        input.Position = eocdOffset; input.ReadExactly(eocd);

        // Content digest over: entries [0, cdOffset), central directory, EOCD (its CD offset already = cdOffset).
        byte[] digest = ContentDigest(input, cdOffset, cd, eocd);

        // signed data = digests, certificates, additional attributes
        byte[] signedData = Seq(
            LenPrefixed(Seq(LenPrefixed(Cat(U32(RsaPkcs1Sha256), LenPrefixed(digest))))),
            LenPrefixed(Seq(LenPrefixed(cert.RawData))),
            LenPrefixed([]));
        byte[] signature = rsa.SignData(signedData, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        byte[] signer = Seq(
            LenPrefixed(signedData),
            LenPrefixed(Seq(LenPrefixed(Cat(U32(RsaPkcs1Sha256), LenPrefixed(signature))))),
            LenPrefixed(rsa.ExportSubjectPublicKeyInfo()));
        byte[] v2Value = LenPrefixed(Seq(LenPrefixed(signer)));

        // APK Signing Block: size, (len, id, value) pairs, size, magic
        byte[] pair = Cat(U64((ulong)(4 + v2Value.Length)), U32(V2BlockId), v2Value);
        ulong blockSize = (ulong)(pair.Length + 8 + 16);
        byte[] block = Cat(U64(blockSize), pair, U64(blockSize), "APK Sig Block 42"u8.ToArray());

        using var output = File.Create(signedApk);
        input.Position = 0;
        Copy(input, output, cdOffset);
        output.Write(block);
        output.Write(cd);
        var newEocd = (byte[])eocd.Clone();
        BitConverter.GetBytes((uint)(cdOffset + block.Length)).CopyTo(newEocd, 16);
        output.Write(newEocd);
    }

    static byte[] ContentDigest(Stream apk, long entriesLen, byte[] cd, byte[] eocd)
    {
        var chunkDigests = new List<byte[]>();
        var buf = new byte[Chunk];
        using var sha = SHA256.Create();
        void Add(ReadOnlySpan<byte> data)
        {
            var prefix = new byte[5]; prefix[0] = 0xa5; BitConverter.GetBytes((uint)data.Length).CopyTo(prefix, 1);
            using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            h.AppendData(prefix); h.AppendData(data);
            chunkDigests.Add(h.GetHashAndReset());
        }
        apk.Position = 0;
        long left = entriesLen;
        while (left > 0)
        {
            int n = (int)Math.Min(Chunk, left);
            apk.ReadExactly(buf, 0, n);
            Add(buf.AsSpan(0, n));
            left -= n;
        }
        for (int i = 0; i < cd.Length; i += Chunk) Add(cd.AsSpan(i, Math.Min(Chunk, cd.Length - i)));
        for (int i = 0; i < eocd.Length; i += Chunk) Add(eocd.AsSpan(i, Math.Min(Chunk, eocd.Length - i)));
        using var top = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var head = new byte[5]; head[0] = 0x5a; BitConverter.GetBytes((uint)chunkDigests.Count).CopyTo(head, 1);
        top.AppendData(head);
        foreach (var d in chunkDigests) top.AppendData(d);
        return top.GetHashAndReset();
    }

    /// <summary>Checks a v2 signature the way Android does (used by tests and after patching).</summary>
    public static bool Verify(string apk, out string detail)
    {
        using var s = File.OpenRead(apk);
        var (cdOffset, cdSize, _) = ApkPatcher.FindEocd(s);
        var tail = new byte[24];
        s.Position = cdOffset - 24; s.ReadExactly(tail);
        if (System.Text.Encoding.ASCII.GetString(tail, 8, 16) != "APK Sig Block 42") { detail = "no APK Signing Block"; return false; }
        ulong size = BitConverter.ToUInt64(tail, 0);
        long blockStart = cdOffset - (long)size - 8;
        var block = new byte[size + 8];
        s.Position = blockStart; s.ReadExactly(block);
        int p = 8;
        byte[]? v2 = null;
        while (p < block.Length - 24)
        {
            long len = (long)BitConverter.ToUInt64(block, p);
            uint id = BitConverter.ToUInt32(block, p + 8);
            if (id == V2BlockId) v2 = block.AsSpan(p + 12, (int)len - 4).ToArray();
            p += 8 + (int)len;
        }
        if (v2 == null) { detail = "no v2 signature"; return false; }
        var r = new Reader(v2);
        var signers = new Reader(r.Bytes());
        var signer = new Reader(signers.Bytes());
        byte[] signedData = signer.Bytes();
        var sigs = new Reader(signer.Bytes());
        var sig = new Reader(sigs.Bytes());
        uint alg = sig.U32(); byte[] signature = sig.Bytes();
        byte[] pub = signer.Bytes();
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(pub, out _);
        if (alg != RsaPkcs1Sha256 || !rsa.VerifyData(signedData, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) { detail = "signature invalid"; return false; }
        var sd = new Reader(signedData);
        var digests = new Reader(sd.Bytes());
        var dg = new Reader(digests.Bytes());
        dg.U32(); byte[] expected = dg.Bytes();
        var cd = new byte[cdSize]; s.Position = cdOffset; s.ReadExactly(cd);
        var eocd = new byte[s.Length - cdOffset - cdSize]; s.ReadExactly(eocd);
        BitConverter.GetBytes((uint)blockStart).CopyTo(eocd, 16);
        byte[] actual = ContentDigest(s, blockStart, cd, eocd);
        detail = actual.AsSpan().SequenceEqual(expected) ? "v2 signature valid" : "content digest mismatch";
        return detail == "v2 signature valid";
    }

    sealed class Reader(byte[] b)
    {
        int _p;
        public uint U32() { uint v = BitConverter.ToUInt32(b, _p); _p += 4; return v; }
        public byte[] Bytes() { int n = (int)U32(); var r = b.AsSpan(_p, n).ToArray(); _p += n; return r; }
    }

    static void Copy(Stream from, Stream to, long count)
    {
        var buf = new byte[Chunk];
        while (count > 0) { int n = from.Read(buf, 0, (int)Math.Min(buf.Length, count)); if (n <= 0) throw new EndOfStreamException(); to.Write(buf, 0, n); count -= n; }
    }
    static byte[] U32(uint v) => BitConverter.GetBytes(v);
    static byte[] U64(ulong v) => BitConverter.GetBytes(v);
    static byte[] LenPrefixed(byte[] b) => Cat(U32((uint)b.Length), b);
    static byte[] Seq(params byte[][] items) => Cat(items);
    static byte[] Cat(params byte[][] parts) { var ms = new MemoryStream(); foreach (var x in parts) ms.Write(x); return ms.ToArray(); }
}
