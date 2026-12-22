using System.Buffers.Binary;
using System.Text;

namespace DotNetPprof.EventPipe;

/// <summary>What a metadata event says about the events that point to it.</summary>
internal sealed record EventMetadata(int Id, string Provider, int EventId, string EventName, int Version);

/// <summary>One event of a trace. <see cref="Payload"/> and <see cref="Stack"/> are only valid during the callback.</summary>
internal readonly ref struct TraceEventRecord
{
    public required EventMetadata Metadata { get; init; }
    public required long ThreadId { get; init; }
    /// <summary>QPC ticks; see <see cref="NettraceReader.QpcFrequency"/>.</summary>
    public required long Timestamp { get; init; }
    /// <summary>Instruction addresses, leaf first. Empty when the event has no stack.</summary>
    public required ReadOnlySpan<ulong> Stack { get; init; }
    public required ReadOnlySpan<byte> Payload { get; init; }
}

/// <summary>
/// Reads the nettrace format of EventPipe (version 5, what .NET 5 to 10 write) without TraceEvent, so it runs
/// under NativeAOT. It gives raw events: metadata, thread, timestamp, the stack as addresses and the payload bytes.
/// Decoding a payload is up to the caller, by provider, event id and version.
/// It also counts the events the runtime dropped (<see cref="LostEvents"/>), for the traces of JIT apps too:
/// TraceEvent's own count (EventsLost) jumps to int.MaxValue when the OS gives a new thread the id of an ended one.
/// Format: https://github.com/microsoft/perfview/blob/main/src/TraceEvent/EventPipe/EventPipeFormat.md
/// </summary>
internal sealed class NettraceReader
{
    private const string RundownProvider = "Microsoft-Windows-DotNETRuntimeRundown";

    private const byte TagNullReference = 1;
    private const byte TagBeginPrivateObject = 5;
    private const byte TagEndObject = 6;

    // Compressed event header flags.
    private const byte FlagMetadataId = 1 << 0;
    private const byte FlagCaptureThreadAndSequence = 1 << 1;
    private const byte FlagThreadId = 1 << 2;
    private const byte FlagStackId = 1 << 3;
    private const byte FlagActivityId = 1 << 4;
    private const byte FlagRelatedActivityId = 1 << 5;
    private const byte FlagDataLength = 1 << 7;

    public delegate void EventHandler(in TraceEventRecord record);

    private readonly Dictionary<int, EventMetadata> _metadata = new();
    private readonly Dictionary<int, ulong[]> _stacks = new();
    // The last event of each writing thread: the runtime numbers a thread's events from 1, the dropped ones included.
    private readonly Dictionary<long, (int Sequence, bool Rundown, long Time)> _threads = new();

    public long QpcFrequency { get; private set; } = 1;
    public long SyncTimeQpc { get; private set; }
    public int PointerSize { get; private set; } = 8;
    public int ProcessId { get; private set; }
    /// <summary>The events read, the rundown's included.</summary>
    public long EventCount { get; private set; }
    /// <summary>The events of the runtime's rundown (method and module names, written at the stop) among <see cref="EventCount"/>.</summary>
    public long RundownEventCount { get; private set; }

    /// <summary>The time <see cref="LostEvents"/> and <see cref="EventsInWindow"/> are about. A trace of another clock counts whole.</summary>
    public RecordingWindow Window { get; init; } = RecordingWindow.All;

    /// <summary>The events inside <see cref="Window"/>, the rundown's aside.</summary>
    public long EventsInWindow { get; private set; }

    // The trace has its times in the ticks of its own clock, which is Stopwatch's on every OS (its header says the frequency).
    private bool OurClock => QpcFrequency == System.Diagnostics.Stopwatch.Frequency;

    /// <summary>Whether a time of the trace is inside <see cref="Window"/>.</summary>
    public bool InWindow(long timestamp) => !OurClock || Window.Contains(timestamp);

    /// <summary>
    /// The events the runtime dropped because its buffer was full, the rundown's aside: the gaps in the threads'
    /// sequence numbers. Which events they were is not in the trace. Exact for each thread in the trace, and a lower bound for the
    /// recording: a thread whose events were all dropped leaves nothing in it. A gap counts when a part of it is inside
    /// <see cref="Window"/>: the events were dropped somewhere between the two around it.
    /// </summary>
    public long LostEvents { get; private set; }

    /// <summary>The dropped events of the rundown: names are missing for them, no samples.</summary>
    public long LostRundownEvents { get; private set; }

    /// <summary>True when the trace has its end: a session cut off (process exit) has none.</summary>
    public bool Complete { get; private set; }

    /// <summary>The ticks per second of the timestamps of a trace file, from its header; 0 when it has none.</summary>
    public static long ReadQpcFrequency(string nettrace)
    {
        using var file = File.OpenRead(nettrace);
        var reader = new NettraceReader { _headerOnly = true, QpcFrequency = 0 };
        try { reader.Read(file, onEvent: null); }
        catch (Exception) { return 0; }
        return reader.QpcFrequency;
    }

    private bool _headerOnly;

    /// <summary>Reads the whole trace, one block in memory at a time, and calls <paramref name="onEvent"/> for every event, in file order.</summary>
    /// <param name="data">The trace, from its start.</param>
    /// <param name="onEvent">Null to only count the events; the stacks are not read then.</param>
    public void Read(Stream data, EventHandler? onEvent)
    {
        var r = new BlockReader(data);
        if (!r.Bytes(8).SequenceEqual("Nettrace"u8)) throw new InvalidDataException("not a nettrace file");
        var serializerLength = r.Int32();
        r.Bytes(serializerLength); // "!FastSerialization.1"

        while (!r.AtEnd)
        {
            var tag = r.Byte();
            if (tag == TagNullReference) // end of the stream
            {
                Complete = true;
                break;
            }
            Expect(tag, TagBeginPrivateObject);
            Expect(r.Byte(), TagBeginPrivateObject);
            Expect(r.Byte(), TagNullReference);
            r.Int32(); // version
            r.Int32(); // minimum reader version
            var name = Encoding.UTF8.GetString(r.Bytes(r.Int32()));
            Expect(r.Byte(), TagEndObject);

            if (name == "Trace")
            {
                r.Bytes(16); // SYSTEMTIME of the sync point
                SyncTimeQpc = r.Int64();
                QpcFrequency = Math.Max(1, r.Int64());
                PointerSize = r.Int32();
                ProcessId = r.Int32();
                r.Int32(); // number of processors
                r.Int32(); // expected CPU sampling rate
                if (_headerOnly) return;
            }
            else
            {
                var size = r.Int32();
                r.AlignTo4();
                var block = r.Bytes(size);
                switch (name)
                {
                    case "MetadataBlock": ReadEventBlock(block, metadata: true, onEvent); break;
                    case "EventBlock": ReadEventBlock(block, metadata: false, onEvent); break;
                    case "StackBlock" when onEvent is not null: ReadStackBlock(block); break;
                    case "SPBlock": ReadSequencePoint(block); break;
                }
            }
            Expect(r.Byte(), TagEndObject);
        }
    }

    private void ReadStackBlock(ReadOnlySpan<byte> block)
    {
        var r = new SpanReader(block);
        var id = r.Int32();
        var count = r.Int32();
        for (var i = 0; i < count; i++, id++)
        {
            var size = r.Int32();
            var bytes = r.Bytes(size);
            var stack = new ulong[size / PointerSize];
            for (var j = 0; j < stack.Length; j++)
                stack[j] = PointerSize == 8
                    ? BinaryPrimitives.ReadUInt64LittleEndian(bytes[(j * 8)..])
                    : BinaryPrimitives.ReadUInt32LittleEndian(bytes[(j * 4)..]);
            _stacks[id] = stack;
        }
    }

    /// <summary>A sequence point: how far each thread had counted, so events dropped after its last written one show too.</summary>
    private void ReadSequencePoint(ReadOnlySpan<byte> block)
    {
        _stacks.Clear(); // the stack ids start over
        var r = new SpanReader(block);
        var time = r.Int64();
        var count = r.Int32();
        for (var i = 0; i < count; i++)
        {
            var thread = r.Int64();
            var sequence = r.Int32();
            CountLost(thread, sequence, time, rundown: null);
        }
    }

    /// <summary>Moves <paramref name="thread"/> to <paramref name="sequence"/>; the numbers skipped are dropped events.</summary>
    /// <param name="thread">The thread that wrote the events.</param>
    /// <param name="sequence">The number of the event read, or the thread's last number at a sequence point.</param>
    /// <param name="time">When the event was written, or the time of the sequence point.</param>
    /// <param name="rundown">Whether the event read is one of the rundown; null at a sequence point.</param>
    private void CountLost(long thread, int sequence, long time, bool? rundown)
    {
        if (!_threads.TryGetValue(thread, out var last)) last.Time = long.MinValue; // a new thread: nothing written yet, 0
        var expected = rundown is null ? last.Sequence : last.Sequence + 1;
        var lost = unchecked(sequence - expected);
        // Going back: the id was given to a new thread, which counts from 1 again.
        if (lost < 0) lost = rundown is null ? 0 : Math.Max(0, sequence - 1);
        if (lost > 0)
        {
            // The rundown's own thread wrote nothing before: what it misses at its start is rundown too.
            if (last.Rundown || (rundown == true && last.Sequence == 0)) LostRundownEvents += lost;
            else if (!OurClock || (time >= Window.Start && last.Time <= Window.Stop)) LostEvents += lost;
        }
        _threads[thread] = (sequence, rundown ?? last.Rundown, time);
    }

    private void ReadEventBlock(ReadOnlySpan<byte> block, bool metadata, EventHandler? onEvent)
    {
        var r = new SpanReader(block);
        var headerSize = r.Int16();
        var flags = r.Int16();
        r.Skip(headerSize - 4);
        var compressed = (flags & 1) != 0;

        // The compressed header carries only what changed since the previous event of the block.
        int metadataId = 0, stackId = 0, sequence = 0;
        long threadId = 0, captureThreadId = 0, timestamp = 0;
        var payloadSize = 0;
        while (r.Remaining > 0)
        {
            if (compressed)
            {
                var f = r.Byte();
                if ((f & FlagMetadataId) != 0) metadataId = (int)r.VarUInt32();
                if ((f & FlagCaptureThreadAndSequence) != 0)
                {
                    sequence = unchecked(sequence + (int)r.VarUInt32() + 1);
                    captureThreadId = (long)r.VarUInt64();
                    r.VarUInt32(); // processor
                }
                else if (metadataId != 0) sequence++;
                if ((f & FlagThreadId) != 0) threadId = (long)r.VarUInt64();
                if ((f & FlagStackId) != 0) stackId = (int)r.VarUInt32();
                timestamp += (long)r.VarUInt64();
                if ((f & FlagActivityId) != 0) r.Skip(16);
                if ((f & FlagRelatedActivityId) != 0) r.Skip(16);
                if ((f & FlagDataLength) != 0) payloadSize = (int)r.VarUInt32();
            }
            else
            {
                r.Int32(); // event size
                metadataId = r.Int32() & 0x7FFFFFFF; // the high bit says "sorted"
                sequence = r.Int32();
                threadId = r.Int64();
                captureThreadId = r.Int64();
                r.Int32(); // processor
                stackId = r.Int32();
                timestamp = r.Int64();
                r.Skip(32); // activity ids
                payloadSize = r.Int32();
            }
            var payload = r.Bytes(payloadSize);
            if (!compressed) r.AlignTo4();

            if (metadata)
            {
                ReadMetadata(payload);
                continue;
            }
            var known = _metadata.TryGetValue(metadataId, out var meta);
            var rundown = known && meta!.Provider == RundownProvider;
            CountLost(captureThreadId, sequence, timestamp, rundown);
            if (!known) continue;
            EventCount++;
            if (rundown) RundownEventCount++;
            else if (InWindow(timestamp)) EventsInWindow++;
            onEvent?.Invoke(new TraceEventRecord
            {
                Metadata = meta!,
                ThreadId = threadId,
                Timestamp = timestamp,
                Stack = stackId != 0 && _stacks.TryGetValue(stackId, out var stack) ? stack : [],
                Payload = payload,
            });
        }
    }

    private void ReadMetadata(ReadOnlySpan<byte> payload)
    {
        var r = new SpanReader(payload);
        var id = r.Int32();
        var provider = r.Utf16String();
        var eventId = r.Int32();
        var eventName = r.Utf16String();
        r.Int64(); // keywords
        var version = r.Int32();
        _metadata[id] = new EventMetadata(id, provider, eventId, eventName, version);
    }

    private static void Expect(byte actual, byte expected)
    {
        if (actual != expected) throw new InvalidDataException($"nettrace: expected tag {expected}, found {actual}");
    }

    /// <summary>Little-endian reads over the file, up to the size of a block. A span is valid until the next read.</summary>
    private sealed class BlockReader(Stream stream)
    {
        private byte[] _buffer = new byte[256];
        private long _pos;

        public bool AtEnd => stream.Position >= stream.Length;

        public ReadOnlySpan<byte> Bytes(int count)
        {
            if (count < 0 || count > stream.Length - stream.Position) throw new InvalidDataException("nettrace: unexpected end of data");
            if (_buffer.Length < count) _buffer = new byte[Math.Max(count, _buffer.Length * 2)];
            var bytes = _buffer.AsSpan(0, count);
            stream.ReadExactly(bytes);
            _pos += count;
            return bytes;
        }

        public void AlignTo4() => Bytes((int)(-_pos & 3));
        public byte Byte() => Bytes(1)[0];
        public int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Bytes(4));
        public long Int64() => BinaryPrimitives.ReadInt64LittleEndian(Bytes(8));
    }
}

/// <summary>Little-endian reads over a span, for the trace and for event payloads.</summary>
internal ref struct SpanReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;
    private int _pos;

    public readonly int Remaining => _data.Length - _pos;
    public readonly int Position => _pos;

    public ReadOnlySpan<byte> Bytes(int count)
    {
        if (count < 0 || count > Remaining) throw new InvalidDataException("nettrace: unexpected end of data");
        var s = _data.Slice(_pos, count);
        _pos += count;
        return s;
    }

    public void Skip(int count) => Bytes(count);
    public void AlignTo4() => _pos = Math.Min(_data.Length, (_pos + 3) & ~3);
    public byte Byte() => Bytes(1)[0];
    public short Int16() => BinaryPrimitives.ReadInt16LittleEndian(Bytes(2));
    public ushort UInt16() => BinaryPrimitives.ReadUInt16LittleEndian(Bytes(2));
    public int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Bytes(4));
    public uint UInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Bytes(4));
    public long Int64() => BinaryPrimitives.ReadInt64LittleEndian(Bytes(8));
    public ulong UInt64() => BinaryPrimitives.ReadUInt64LittleEndian(Bytes(8));
    public double Double() => BinaryPrimitives.ReadDoubleLittleEndian(Bytes(8));
    public ulong Pointer(int size) => size == 8 ? UInt64() : UInt32();

    public uint VarUInt32() => (uint)VarUInt64();

    public ulong VarUInt64()
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            var b = Byte();
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return value;
        }
        throw new InvalidDataException("nettrace: bad varint");
    }

    /// <summary>A null-terminated UTF-16 string.</summary>
    public string Utf16String()
    {
        var rest = _data[_pos..];
        var chars = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(rest[..(rest.Length & ~1)]);
        var end = chars.IndexOf('\0');
        if (end < 0) throw new InvalidDataException("nettrace: unterminated string");
        var s = new string(chars[..end]);
        _pos += (end + 1) * 2;
        return s;
    }
}
