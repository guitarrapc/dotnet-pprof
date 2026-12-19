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
        reader.Read(bytes, (in TraceEventRecord e) =>
        {
            ours.Add((e.Metadata.EventId, e.ThreadId, Convert.ToHexString(e.Payload)));
            if (e.Metadata.Provider == "Microsoft-DotNETCore-SampleProfiler" && !e.Stack.IsEmpty)
                ourStacks.Add((e.ThreadId, string.Join(",", e.Stack.ToArray().Select(a => a.ToString("x")))));
        });
        Assert.Equal(Environment.ProcessId, reader.ProcessId);
        Assert.True(reader.QpcFrequency > 0);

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

    [Fact]
    public void Not_a_nettrace_file_throws()
    {
        var reader = new NettraceReader();
        Assert.Throws<InvalidDataException>(() => reader.Read("NotATrace!!!!!!!"u8, (in TraceEventRecord _) => { }));
    }
}
