using System.Text;

namespace DotNetPprof.Proto;

/// <summary>Minimal protobuf wire-format writer: only the field kinds profile.proto uses.</summary>
internal sealed class ProtoWriter(Stream stream)
{
    private const int WireVarint = 0;
    private const int WireLengthDelimited = 2;

    public void UInt64(int field, ulong value)
    {
        if (value == 0) return;
        Tag(field, WireVarint);
        Varint(value);
    }

    public void Int64(int field, long value)
    {
        if (value == 0) return;
        Tag(field, WireVarint);
        Varint((ulong)value);
    }

    public void Bool(int field, bool value)
    {
        if (!value) return;
        Tag(field, WireVarint);
        Varint(1);
    }

    /// <summary>Writes a string. Empty strings are written too: string_table[0] must be "".</summary>
    public void String(int field, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Tag(field, WireLengthDelimited);
        Varint((ulong)bytes.Length);
        stream.Write(bytes);
    }

    public void PackedUInt64(int field, ReadOnlySpan<ulong> values)
    {
        if (values.IsEmpty) return;
        using var ms = new MemoryStream();
        var inner = new ProtoWriter(ms);
        foreach (var v in values) inner.Varint(v);
        Bytes(field, ms);
    }

    public void PackedInt64(int field, ReadOnlySpan<long> values)
    {
        if (values.IsEmpty) return;
        using var ms = new MemoryStream();
        var inner = new ProtoWriter(ms);
        foreach (var v in values) inner.Varint((ulong)v);
        Bytes(field, ms);
    }

    public void Message(int field, Action<ProtoWriter> body)
    {
        using var ms = new MemoryStream();
        body(new ProtoWriter(ms));
        Bytes(field, ms);
    }

    private void Bytes(int field, MemoryStream ms)
    {
        Tag(field, WireLengthDelimited);
        Varint((ulong)ms.Length);
        ms.Position = 0;
        ms.CopyTo(stream);
    }

    private void Tag(int field, int wireType) => Varint((ulong)((field << 3) | wireType));

    private void Varint(ulong value)
    {
        Span<byte> buf = stackalloc byte[10];
        var i = 0;
        while (value >= 0x80)
        {
            buf[i++] = (byte)(value | 0x80);
            value >>= 7;
        }
        buf[i++] = (byte)value;
        stream.Write(buf[..i]);
    }
}
