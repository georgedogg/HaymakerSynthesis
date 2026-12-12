using System.Buffers.Binary;
using System.Text;

namespace HaymakerMP.Core;

/// <summary>Little-endian packet writer over a growable buffer. Not thread-safe.</summary>
public sealed class WireWriter
{
    private byte[] _buf;
    public int Length { get; private set; }

    public WireWriter(int capacity = 256) => _buf = new byte[capacity];

    public ReadOnlySpan<byte> Span => _buf.AsSpan(0, Length);
    public byte[] ToArray() => _buf.AsSpan(0, Length).ToArray();
    public void Reset() => Length = 0;

    private Span<byte> Take(int n)
    {
        if (Length + n > _buf.Length) Array.Resize(ref _buf, Math.Max(_buf.Length * 2, Length + n));
        var s = _buf.AsSpan(Length, n);
        Length += n;
        return s;
    }

    public void U8(byte v) => Take(1)[0] = v;
    public void Bool(bool v) => U8(v ? (byte)1 : (byte)0);
    public void U16(ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(Take(2), v);
    public void I16(short v) => BinaryPrimitives.WriteInt16LittleEndian(Take(2), v);
    public void U32(uint v) => BinaryPrimitives.WriteUInt32LittleEndian(Take(4), v);
    public void I32(int v) => BinaryPrimitives.WriteInt32LittleEndian(Take(4), v);
    public void U64(ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(Take(8), v);
    public void F32(float v) => BinaryPrimitives.WriteSingleLittleEndian(Take(4), v);
    public void Bytes(ReadOnlySpan<byte> b) => b.CopyTo(Take(b.Length));

    /// <summary>UTF-8 string, u16 length prefix, truncated to maxBytes.</summary>
    public void Str(string? s, int maxBytes = 256)
    {
        var bytes = Encoding.UTF8.GetBytes(s ?? "");
        int n = Math.Min(bytes.Length, maxBytes);
        U16((ushort)n);
        Bytes(bytes.AsSpan(0, n));
    }
}

/// <summary>Bounds-checked little-endian reader. Throws <see cref="WireException"/> on truncation.</summary>
public ref struct WireReader
{
    private readonly ReadOnlySpan<byte> _s;
    public int Pos { get; private set; }

    public WireReader(ReadOnlySpan<byte> s) { _s = s; Pos = 0; }

    public int Remaining => _s.Length - Pos;

    private ReadOnlySpan<byte> Take(int n)
    {
        if (n < 0 || Pos + n > _s.Length) throw new WireException($"truncated packet (need {n} at {Pos}/{_s.Length})");
        var r = _s.Slice(Pos, n);
        Pos += n;
        return r;
    }

    public byte U8() => Take(1)[0];
    public bool Bool() => U8() != 0;
    public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    public short I16() => BinaryPrimitives.ReadInt16LittleEndian(Take(2));
    public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    public int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
    public ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
    public float F32() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));
    public ReadOnlySpan<byte> Bytes(int n) => Take(n);
    public string Str() => Encoding.UTF8.GetString(Take(U16()));
}

public sealed class WireException(string msg) : Exception(msg);
