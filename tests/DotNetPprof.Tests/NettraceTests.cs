using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Runtime.CompilerServices;
using DotNetPprof.EventPipe;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;

namespace DotNetPprof.Tests;

/// <summary>
/// Our nettrace reader (used under NativeAOT, where TraceEvent cannot run) against TraceEvent on the same trace,
/// recorded from this process: the same events, threads, payloads and stacks.
/// </summary>
public class NettraceTests
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Spin(TimeSpan duration)
    {
        var sw = Stopwatch.StartNew();
        long x = 1;
        while (sw.Elapsed < duration) for (var i = 0; i < 10_000; i++) x = x * 6364136223846793005 + 1;
        return x;
    }

    private static byte[] Record()
    {
        var providers = new[]
        {
            new EventPipeProvider("Microsoft-DotNETCore-SampleProfiler", EventLevel.Informational),
            // Runtime events with payloads (GC, allocation ticks) next to the samples.
            new EventPipeProvider("Microsoft-Windows-DotNETRuntime", EventLevel.Verbose, 0x1),
        };
        using var session = new DiagnosticsClient(Environment.ProcessId).StartEventPipeSession(providers, requestRundown: false, circularBufferMB: 64);
        using var trace = new MemoryStream();
        var copy = session.EventStream.CopyToAsync(trace);
        var spinner = new Thread(() => Spin(TimeSpan.FromMilliseconds(400))) { Name = "spinner" };
        spinner.Start();
        for (var i = 0; i < 2000; i++) GC.KeepAlive(new byte[1000]);
        spinner.Join();
        session.Stop();
        copy.Wait();
        return trace.ToArray();
    }

    [Fact]
    public void Reads_the_same_events_as_TraceEvent()
    {
        var bytes = Record();
        // TraceEvent names a provider without a registered parser by its GUID: compare events by id, thread and payload.
        var ours = new List<(int EventId, long Thread, string Payload)>();
        var ourStacks = new List<(long Thread, string Stack)>();
        var reader = new NettraceReader();
        reader.Read(new MemoryStream(bytes), (in TraceEventRecord e) =>
        {
            ours.Add((e.Metadata.EventId, e.ThreadId, Convert.ToHexString(e.Payload)));
            if (e.Metadata.Provider == "Microsoft-DotNETCore-SampleProfiler" && !e.Stack.IsEmpty)
                ourStacks.Add((e.ThreadId, string.Join(",", e.Stack.ToArray().Select(a => a.ToString("x")))));
        });
        Assert.Equal(Environment.ProcessId, reader.ProcessId);
        Assert.True(reader.QpcFrequency > 0);
        Assert.True(reader.Complete);
        Assert.Equal(0, reader.LostEvents);

        var path = Path.Combine(Path.GetTempPath(), $"dotnet-pprof-test-{Guid.NewGuid():N}.nettrace");
        File.WriteAllBytes(path, bytes);
        try
        {
            var theirs = new List<(int EventId, long Thread, string Payload)>();
            using (var source = new EventPipeEventSource(path))
            {
                source.AllEvents += e => theirs.Add(((int)e.ID, e.ThreadID, Convert.ToHexString(e.EventData())));
                source.Process();
            }
            Assert.True(ours.Count > 200, $"{ours.Count} events");
            Assert.Equal(theirs.Count, ours.Count);
            // Same events with the same payloads (TraceEvent may order the blocks of different threads differently).
            Assert.Equal(theirs.Order(), ours.Order());

            var etlx = TraceLog.CreateFromEventPipeDataFile(path);
            try
            {
                using var log = new TraceLog(etlx);
                var theirStacks = new List<(long Thread, string Stack)>();
                foreach (var e in log.Events)
                {
                    if (e.ProviderName != "Microsoft-DotNETCore-SampleProfiler") continue;
                    var addresses = new List<ulong>();
                    for (var f = e.CallStack(); f is not null; f = f.Caller) addresses.Add(f.CodeAddress.Address);
                    if (addresses.Count > 0) theirStacks.Add((e.ThreadID, string.Join(",", addresses.Select(a => a.ToString("x")))));
                }
                Assert.True(ourStacks.Count > 100, $"{ourStacks.Count} stacks");
                Assert.Equal(theirStacks.Order(), ourStacks.Order());
            }
            finally { File.Delete(etlx); }
        }
        finally { File.Delete(path); }
    }

    [EventSource(Name = "DotNetPprof-Tests-Loss")]
    private sealed class LossSource : EventSource
    {
        [Event(1)]
        public void Numbered(int number, string padding) => WriteEvent(1, number, padding);
    }

    /// <summary>
    /// The independent count: every event written by a thread is either in the trace or counted as lost.
    /// A thread that never got a buffer is not in the trace at all, so its events are not counted.
    /// </summary>
    [Fact]
    public async Task Lost_and_read_events_add_up_to_the_written_ones()
    {
        const int Threads = 32, PerThread = 2000;
        using var source = new LossSource();
        using var session = new DiagnosticsClient(Environment.ProcessId).StartEventPipeSession(
            [new EventPipeProvider("DotNetPprof-Tests-Loss", EventLevel.Informational)], requestRundown: false, circularBufferMB: 1);
        using var trace = new MemoryStream();
        var copy = session.EventStream.CopyToAsync(trace, TestContext.Current.CancellationToken);
        Assert.True(SpinWait.SpinUntil(source.IsEnabled, TimeSpan.FromSeconds(10)));
        var padding = new string('x', 200);
        var threads = Enumerable.Range(0, Threads).Select(_ => new Thread(() =>
        {
            for (var i = 0; i < PerThread; i++) source.Numbered(i, padding);
        })).ToArray();
        foreach (var t in threads) t.Start();
        foreach (var t in threads) t.Join();
        await session.StopAsync(TestContext.Current.CancellationToken);
        await copy;

        var read = 0;
        var seen = new HashSet<long>();
        var reader = new NettraceReader();
        trace.Position = 0;
        reader.Read(trace, (in TraceEventRecord e) => { if (e.Metadata is { Provider: "DotNetPprof-Tests-Loss", EventId: 1 }) { read++; seen.Add(e.ThreadId); } });
        Assert.True(reader.LostEvents > 0, "nothing was dropped: the test says nothing");
        // The source's manifest is an event too, and can be dropped like the others.
        Assert.InRange(read + reader.LostEvents, seen.Count * PerThread, seen.Count * PerThread + 5);
    }

    [Fact]
    public void Counts_gaps_in_the_sequence_numbers()
    {
        var reader = new NettraceReader();
        reader.Read(new MemoryStream(Trace(end: true,
            Events((1, 1, 1), (1, 1, 2), (1, 1, 5)), // 2 dropped
            Events((1, 2, 4)),                       // a new thread counts from 1: 3 dropped
            Events((1, 1, 1), (1, 1, 2)),            // the id of thread 1 given to a new one: nothing dropped
            SequencePoint((1, 4), (2, 4), (3, 6)),   // 2 dropped at the end of thread 1, and all 6 of thread 3
            Events((2, 1, 5), (2, 1, 8)),            // the rundown: 2 dropped
            Events((2, 9, 3)),                       // and 2 before its first event on a thread of its own
            SequencePoint((1, 9)))), null);          // and 1 more
        Assert.Equal(13, reader.LostEvents);
        Assert.Equal(5, reader.LostRundownEvents);
        Assert.Equal(9, reader.EventCount);
        Assert.Equal(3, reader.RundownEventCount);
        Assert.True(reader.Complete);
    }

    [Fact]
    public void Events_dropped_outside_the_recording_do_not_count()
    {
        // The recording is from 100 to 200.
        var bytes = Trace(end: true,
            TimedEvents((1, 10, 1), (1, 50, 5),     // 3 dropped before it
                (1, 120, 7),                        // 1 across its start: may be inside
                (1, 150, 10),                       // 2 inside
                (1, 210, 12),                       // 1 across its end: may be inside
                (1, 220, 20)),                      // 7 after it
            TimedEvents((2, 230, 4)));              // a thread with nothing before: 3 at any time until then
        (long Lost, long Events) Count(RecordingWindow window)
        {
            var reader = new NettraceReader { Window = window };
            reader.Read(new MemoryStream(bytes), null);
            return (reader.LostEvents, reader.EventsInWindow);
        }
        Assert.Equal((1 + 2 + 1 + 3, 2), Count(new RecordingWindow(default, 100, 200)));
        Assert.Equal((3 + 1 + 2 + 1 + 7 + 3, 7), Count(RecordingWindow.All));
    }

    [Fact]
    public void A_trace_cut_off_is_not_complete()
    {
        var bytes = Trace(end: false, Events((1, 1, 1), (1, 1, 3)));
        var reader = new NettraceReader();
        reader.Read(new MemoryStream(bytes), null);
        Assert.False(reader.Complete);
        Assert.Equal(1, reader.LostEvents);
        // In the middle of a block.
        Assert.Throws<InvalidDataException>(() => new NettraceReader().Read(new MemoryStream(bytes[..^10]), null));
    }

    /// <summary>A trace of the blocks given, with metadata 1 (a runtime event) and 2 (a rundown event).</summary>
    private static byte[] Trace(bool end, params (string Name, byte[] Block)[] blocks)
    {
        var file = new MemoryStream();
        var w = new BinaryWriter(file);
        w.Write("Nettrace"u8);
        w.Write(20);
        w.Write("!FastSerialization.1"u8);
        // The header, with the clock's frequency.
        w.Write([5, 5, 1]);
        w.Write(4);
        w.Write(4);
        w.Write(5);
        w.Write("Trace"u8);
        w.Write((byte)6);
        w.Write(new byte[24]);
        w.Write(System.Diagnostics.Stopwatch.Frequency);
        w.Write(8); // pointer size
        w.Write(new byte[12]);
        w.Write((byte)6);
        foreach (var (name, block) in blocks.Prepend(("MetadataBlock", Block(
            (0, 0, 0, 0, Metadata(1, "Microsoft-Windows-DotNETRuntime")), (0, 0, 0, 0, Metadata(2, "Microsoft-Windows-DotNETRuntimeRundown"))))))
        {
            w.Write([5, 5, 1]);
            w.Write(4);
            w.Write(4);
            w.Write(name.Length);
            w.Write(System.Text.Encoding.UTF8.GetBytes(name));
            w.Write((byte)6);
            w.Write(block.Length);
            while (file.Position % 4 != 0) w.Write((byte)0);
            w.Write(block);
            w.Write((byte)6);
        }
        if (end) w.Write((byte)1);
        return file.ToArray();

        static byte[] Metadata(int id, string provider)
        {
            var m = new MemoryStream();
            var w = new BinaryWriter(m);
            w.Write(id);
            w.Write(System.Text.Encoding.Unicode.GetBytes(provider + "\0"));
            w.Write(1); // event id
            w.Write((short)0); // no name
            w.Write(0L); // keywords
            w.Write(0); // version
            return m.ToArray();
        }
    }

    private static (string, byte[]) Events(params (int Metadata, long Thread, int Sequence)[] events) =>
        ("EventBlock", Block(events.Select(e => (e.Metadata, e.Thread, e.Sequence, 0L, Array.Empty<byte>())).ToArray()));

    /// <summary>Runtime events with their times.</summary>
    private static (string, byte[]) TimedEvents(params (long Thread, long Time, int Sequence)[] events) =>
        ("EventBlock", Block(events.Select(e => (1, e.Thread, e.Sequence, e.Time, Array.Empty<byte>())).ToArray()));

    /// <summary>An event block with uncompressed headers.</summary>
    private static byte[] Block(params (int Metadata, long Thread, int Sequence, long Time, byte[] Payload)[] events)
    {
        var m = new MemoryStream();
        var w = new BinaryWriter(m);
        w.Write((short)20);
        w.Write((short)0);
        w.Write(new byte[16]);
        foreach (var (metadata, thread, sequence, time, payload) in events)
        {
            w.Write(0); // event size, not read
            w.Write(metadata);
            w.Write(sequence);
            w.Write(thread);
            w.Write(thread); // the thread that wrote it
            w.Write(0); // processor
            w.Write(0); // stack
            w.Write(time);
            w.Write(new byte[32]);
            w.Write(payload.Length);
            w.Write(payload);
            while (m.Position % 4 != 0) w.Write((byte)0);
        }
        return m.ToArray();
    }

    private static (string, byte[]) SequencePoint(params (long Thread, int Sequence)[] threads)
    {
        var m = new MemoryStream();
        var w = new BinaryWriter(m);
        w.Write(0L);
        w.Write(threads.Length);
        foreach (var (thread, sequence) in threads)
        {
            w.Write(thread);
            w.Write(sequence);
        }
        return ("SPBlock", m.ToArray());
    }

    [Fact]
    public void Not_a_nettrace_file_throws()
    {
        var reader = new NettraceReader();
        Assert.Throws<InvalidDataException>(() => reader.Read(new MemoryStream("NotATrace!!!!!!!"u8.ToArray()), (in TraceEventRecord _) => { }));
    }
}
