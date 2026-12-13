using System.IO.Compression;
using System.Text;

namespace HaymakerMP.Quest;

/// <summary>
/// Rewrites an APK: drops the old signature, replaces or adds files, keeps every other entry byte-for-byte
/// (compressed data is copied, not recompressed), and 4-byte aligns stored entries as Android requires.
/// The result is unsigned; sign it with <see cref="ApkSigner"/>.
/// </summary>
public static class ApkPatcher
{
    const uint LocalSig = 0x04034b50, CentralSig = 0x02014b50, EocdSig = 0x06054b50;

    public sealed record Entry(string Name, ushort Method, uint Crc, long CompressedSize, long Size, long LocalOffset,
                               ushort Time, ushort Date, uint ExternalAttr);

    public static List<Entry> ReadCentralDirectory(Stream s)
    {
        var (cdOffset, cdSize, count) = FindEocd(s);
        var list = new List<Entry>(count);
        s.Position = cdOffset;
        var r = new BinaryReader(s, Encoding.UTF8, leaveOpen: true);
        for (int i = 0; i < count; i++)
        {
            if (r.ReadUInt32() != CentralSig) throw new InvalidDataException("bad central directory");
            r.ReadUInt16(); r.ReadUInt16();                 // version made by / needed
            ushort flags = r.ReadUInt16(), method = r.ReadUInt16(), time = r.ReadUInt16(), date = r.ReadUInt16();
            uint crc = r.ReadUInt32(), csize = r.ReadUInt32(), size = r.ReadUInt32();
            ushort nlen = r.ReadUInt16(), elen = r.ReadUInt16(), clen = r.ReadUInt16();
            r.ReadUInt16(); r.ReadUInt16();                 // disk, internal attr
            uint ext = r.ReadUInt32(), off = r.ReadUInt32();
            string name = Encoding.UTF8.GetString(r.ReadBytes(nlen));
            r.ReadBytes(elen + clen);
            if (csize == uint.MaxValue || off == uint.MaxValue) throw new NotSupportedException("ZIP64 APKs are not supported");
            _ = flags;
            list.Add(new Entry(name, method, crc, csize, size, off, time, date, ext));
        }
        return list;
    }

    public static (long cdOffset, long cdSize, int count) FindEocd(Stream s)
    {
        int max = (int)Math.Min(s.Length, 65557);
        var buf = new byte[max];
        s.Position = s.Length - max;
        s.ReadExactly(buf);
        for (int i = max - 22; i >= 0; i--)
            if (BitConverter.ToUInt32(buf, i) == EocdSig)
                return (BitConverter.ToUInt32(buf, i + 16), BitConverter.ToUInt32(buf, i + 12), BitConverter.ToUInt16(buf, i + 10));
        throw new InvalidDataException("not a zip/APK (no end of central directory)");
    }

    static bool IsOldSignature(string n) =>
        n.StartsWith("META-INF/", StringComparison.Ordinal) &&
        (n == "META-INF/MANIFEST.MF" || n.EndsWith(".SF") || n.EndsWith(".RSA") || n.EndsWith(".DSA") || n.EndsWith(".EC"));

    /// <param name="replace">Entry name → new contents. Existing entries are replaced in place, new ones appended.</param>
    /// <param name="remove">Entry names to drop.</param>
    public static void Patch(string inApk, string outApk, IReadOnlyDictionary<string, byte[]> replace, IEnumerable<string>? remove = null, Action<string>? log = null)
    {
        var drop = new HashSet<string>(remove ?? []);
        using var input = File.OpenRead(inApk);
        var entries = ReadCentralDirectory(input);
        using var output = new FileStream(outApk, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 20);
        var w = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        var central = new MemoryStream();
        var cw = new BinaryWriter(central);
        int written = 0;
        var done = new HashSet<string>();

        void WriteEntry(string name, ushort method, uint crc, long csize, long size, ushort time, ushort date, uint ext, Action<Stream> writeData)
        {
            var nameBytes = Encoding.UTF8.GetBytes(name);
            long headerStart = output.Position;
            // Stored entries: pad the local extra field so the data starts on a 4-byte boundary (zipalign).
            int pad = 0;
            if (method == 0) pad = (int)((4 - (headerStart + 30 + nameBytes.Length) % 4) % 4);
            w.Write(LocalSig); w.Write((ushort)(method == 0 ? 10 : 20)); w.Write((ushort)0x0800); w.Write(method);
            w.Write(time); w.Write(date); w.Write(crc); w.Write((uint)csize); w.Write((uint)size);
            w.Write((ushort)nameBytes.Length); w.Write((ushort)pad); w.Write(nameBytes);
            for (int i = 0; i < pad; i++) w.Write((byte)0);
            w.Flush();
            writeData(output);
            cw.Write(CentralSig); cw.Write((ushort)0x031E); cw.Write((ushort)(method == 0 ? 10 : 20)); cw.Write((ushort)0x0800);
            cw.Write(method); cw.Write(time); cw.Write(date); cw.Write(crc); cw.Write((uint)csize); cw.Write((uint)size);
            cw.Write((ushort)nameBytes.Length); cw.Write((ushort)0); cw.Write((ushort)0); cw.Write((ushort)0); cw.Write((ushort)0);
            cw.Write(ext); cw.Write((uint)headerStart); cw.Write(nameBytes);
            written++;
        }

        void WriteNew(string name, byte[] data, ushort time, ushort date, uint ext)
        {
            bool store = name.EndsWith(".arsc") || name.EndsWith(".png") || name.EndsWith(".obb");
            uint crc = System.IO.Hashing.Crc32.HashToUInt32(data);
            byte[] body = data;
            if (!store)
            {
                var ms = new MemoryStream();
                using (var d = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true)) d.Write(data);
                body = ms.ToArray();
            }
            WriteEntry(name, (ushort)(store ? 0 : 8), crc, body.Length, data.Length, time, date, ext, o => o.Write(body));
            log?.Invoke($"  wrote {name} ({data.Length:N0} bytes)");
        }

        foreach (var e in entries)
        {
            if (IsOldSignature(e.Name) || drop.Contains(e.Name)) { log?.Invoke($"  dropped {e.Name}"); continue; }
            if (replace.TryGetValue(e.Name, out var data)) { WriteNew(e.Name, data, e.Time, e.Date, e.ExternalAttr); done.Add(e.Name); continue; }
            input.Position = e.LocalOffset;
            var lh = new byte[30];
            input.ReadExactly(lh);
            if (BitConverter.ToUInt32(lh, 0) != LocalSig) throw new InvalidDataException($"bad local header for {e.Name}");
            long dataStart = e.LocalOffset + 30 + BitConverter.ToUInt16(lh, 26) + BitConverter.ToUInt16(lh, 28);
            WriteEntry(e.Name, e.Method, e.Crc, e.CompressedSize, e.Size, e.Time, e.Date, e.ExternalAttr, o =>
            {
                input.Position = dataStart;
                CopyBytes(input, o, e.CompressedSize);
            });
        }
        var first = entries.FirstOrDefault();
        foreach (var (name, data) in replace)
            if (!done.Contains(name)) WriteNew(name, data, first?.Time ?? 0, first?.Date ?? 0x21, 0x81A40000);   // rw-r--r--

        long cdStart = output.Position;
        central.Position = 0;
        central.CopyTo(output);
        long cdLen = output.Position - cdStart;
        w.Write(EocdSig); w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)written); w.Write((ushort)written);
        w.Write((uint)cdLen); w.Write((uint)cdStart); w.Write((ushort)0);
        w.Flush();
    }

    static void CopyBytes(Stream from, Stream to, long count)
    {
        var buf = new byte[1 << 20];
        while (count > 0)
        {
            int n = from.Read(buf, 0, (int)Math.Min(buf.Length, count));
            if (n <= 0) throw new EndOfStreamException();
            to.Write(buf, 0, n);
            count -= n;
        }
    }

    public static byte[] ReadEntry(string apk, string name)
    {
        using var z = ZipFile.OpenRead(apk);
        var e = z.GetEntry(name) ?? throw new FileNotFoundException(name);
        using var s = e.Open();
        var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
