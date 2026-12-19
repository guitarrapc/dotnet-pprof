using System.Text;

namespace DotNetPprof.Proto;

/// <summary>
/// Minimal protobuf wire-format writer: only the field kinds profile.proto uses. It writes into one reused
/// buffer: a nested message is written in place and its length put in front when it ends, so there is no
/// buffer or delegate per message. Complete top-level fields go to the stream in large writes.
/// </summary>
internal sealed class ProtoWriter(Stream stream)
{
    private const int WireVarint = 0;
    private const int WireLengthDelimited = 2;
    private const int FlushAt = 64 * 1024;

    private byte[] _buffer = new byte[FlushAt * 2];
    private int _length;
    private int _depth;

    /// <summary>A message being written: where its body starts.</summary>
    public readonly struct MessageMark(int bodyStart)
    {
        internal int BodyStart { get; } = bodyStart;
    }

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
        Tag(field, WireLengthDelimited);
        var max = Encoding.UTF8.GetMaxByteCount(value.Length);
        var count = max < 128 ? -1 : Encoding.UTF8.GetByteCount(value);
        if (count < 0)
        {
            // Short: the length takes one byte; encode straight after it.
            Ensure(1 + max);
            count = Encoding.UTF8.GetBytes(value, _buffer.AsSpan(_length + 1));
            _buffer[_length++] = (byte)count;
            _length += count;
        }
        else
        {
            Varint((ulong)count);
            Ensure(count);
            _length += Encoding.UTF8.GetBytes(value, _buffer.AsSpan(_length));
        }
        FlushIfTop();
    }

    public void PackedUInt64(int field, ReadOnlySpan<ulong> values)
    {
        if (values.IsEmpty) return;
        var m = BeginMessage(field);
        foreach (var v in values) Varint(v);
        EndMessage(m);
    }

    public void PackedInt64(int field, ReadOnlySpan<long> values)
    {
        if (values.IsEmpty) return;
        var m = BeginMessage(field);
        foreach (var v in values) Varint((ulong)v);
        EndMessage(m);
    }

    /// <summary>Starts a length-delimited field (a message or a packed list); <see cref="EndMessage"/> closes it.</summary>
    public MessageMark BeginMessage(int field)
    {
        Tag(field, WireLengthDelimited);
        _depth++;
        return new MessageMark(_length);
    }

    public void EndMessage(MessageMark mark)
    {
        _depth--;
        var bodyLength = _length - mark.BodyStart;
        var prefix = VarintSize((ulong)bodyLength);
        // Move the body to make room for its length (bodies are small: a sample, a location).
        Ensure(prefix);
        _buffer.AsSpan(mark.BodyStart, bodyLength).CopyTo(_buffer.AsSpan(mark.BodyStart + prefix));
        var at = mark.BodyStart;
        var value = (ulong)bodyLength;
        while (value >= 0x80)
        {
            _buffer[at++] = (byte)(value | 0x80);
            value >>= 7;
        }
        _buffer[at] = (byte)value;
        _length += prefix;
        FlushIfTop();
    }

    /// <summary>Writes what is left to the stream.</summary>
    public void Flush()
    {
        if (_length == 0) return;
        stream.Write(_buffer, 0, _length);
        _length = 0;
    }

    private void FlushIfTop()
    {
        if (_depth == 0 && _length >= FlushAt) Flush();
    }

    private void Tag(int field, int wireType)
    {
        Varint((ulong)((field << 3) | wireType));
        if (wireType == WireVarint) FlushIfTop();
    }

    private void Varint(ulong value)
    {
        Ensure(10);
        var b = _buffer;
        var i = _length;
        while (value >= 0x80)
        {
            b[i++] = (byte)(value | 0x80);
            value >>= 7;
        }
        b[i++] = (byte)value;
        _length = i;
    }

    private static int VarintSize(ulong value)
    {
        var n = 1;
        while (value >= 0x80) { value >>= 7; n++; }
        return n;
    }

    private void Ensure(int count)
    {
        if (_length + count > _buffer.Length) Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + count));
    }
}
