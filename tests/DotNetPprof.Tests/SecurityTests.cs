using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using DotNetPprof.EventPipe;
using DotNetPprof.Native;
using DotNetPprof.Native.Symbols;
using Microsoft.Diagnostics.NETCore.Client;

namespace DotNetPprof.Tests;

/// <summary>
/// The files and sockets dotnet-pprof reads have predictable names in a shared temp directory. On a multi-user host
/// another user can create one first; these tests reproduce that and check that planted content is not trusted and a
/// crafted size cannot exhaust memory. The ownership-reject cases need a second user, so they run only as root (chown)
/// and are skipped on an ordinary CI runner; the size cap and the positive case run everywhere but Windows.
/// </summary>
public sealed partial class SecurityTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dotnet-pprof-security-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [LibraryImport("libc", EntryPoint = "chown", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Chown(string path, uint owner, uint group);

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint Geteuid();

    private static bool Unix => !OperatingSystem.IsWindows();
    private static bool CanPlantForeignFile => Unix && Geteuid() == 0; // only root can chown a file to another user
    private const uint OtherUid = 1; // some uid that is not root

    private static byte[] JitDumpHeader()
    {
        var h = new byte[40];
        BinaryPrimitives.WriteUInt32LittleEndian(h, 0x4A695444);       // "JiTD"
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(4), 1);      // version
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(8), 40);     // total_size
        return h;
    }

    /// <summary>A JIT_CODE_LOAD record whose declared code_size can differ from the bytes actually present.</summary>
    private static byte[] CodeLoad(ulong address, ulong codeSize, string name, ulong time = 1, int codeBytes = 16)
    {
        var nameBytes = System.Text.Encoding.UTF8.GetBytes(name + "\0");
        var r = new byte[56 + nameBytes.Length + codeBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(r, 0);                       // JIT_CODE_LOAD
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(4), (uint)r.Length); // total_size
        BinaryPrimitives.WriteUInt64LittleEndian(r.AsSpan(8), time);
        BinaryPrimitives.WriteUInt64LittleEndian(r.AsSpan(32), address);       // code_addr
        BinaryPrimitives.WriteUInt64LittleEndian(r.AsSpan(40), codeSize);      // code_size (attacker-controlled)
        nameBytes.CopyTo(r.AsSpan(56));
        return r;
    }

    // ---- The crafted-size memory-exhaustion guard (runs everywhere but Windows) ----

    [Fact]
    public void JitCodeHistory_leaves_out_an_absurd_code_size_and_keeps_the_real_methods()
    {
        if (!Unix) { Assert.Skip("jitdump is read on Unix only"); return; }
        // code_size ~ 2 TB: without the cap, the per-page bookkeeping would try ~5e8 entries and run out of memory.
        const ulong Bogus = 0x7e0000000000, Real = 0x10000;
        var path = Path.Combine(_dir, "jit.dump");
        File.WriteAllBytes(path, JitDumpHeader()
            .Concat(CodeLoad(Bogus, 0x1ffffffffff, "Injected.ByMallory", time: 10))
            .Concat(CodeLoad(Real, 0x40, "RealMethod", time: 20))
            .ToArray());

        var sw = Stopwatch.StartNew();
        using var history = new JitCodeHistory(path); // reads the whole dump in the constructor
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"construction took {sw.Elapsed}, the absurd size was not capped");

        // The real method is in the history: another one that takes its memory starts an epoch there. (A history that
        // kept no method at all would see nothing replaced.) The bogus one is not: code inside its range replaces nothing.
        using (var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        {
            file.Write(CodeLoad(Real, 0x40, "SecondMethod", time: 200));
            file.Write(CodeLoad(Bogus + 0x1000, 0x40, "InsideTheBogusRange", time: 300));
        }
        history.Update();
        Assert.Equal(0, history.EpochOf(100, [Real]));
        Assert.Equal(1, history.EpochOf(250, [Real]));
        Assert.Equal(0, history.EpochOf(400, [Bogus + 0x1000]));
    }

    // ---- The answer of the runtime has one time limit ----

    [Fact]
    public void An_answer_that_trickles_in_ends_at_the_deadline()
    {
        if (!Unix) { Assert.Skip("the diagnostics socket is a Unix socket here"); return; }
        var (listener, path) = Listen();
        using var _ = listener;
        using var stop = new CancellationTokenSource();
        var sent = 0;
        var server = Task.Run(() =>
        {
            using var peer = listener.Accept();
            // One byte every 50 ms: each read is in time, the answer as a whole never is.
            try { while (!stop.IsCancellationRequested) { peer.Send([1]); Interlocked.Increment(ref sent); Thread.Sleep(50); } }
            catch (SocketException) { }
        });
        using var socket = RuntimeClient.Open(path);
        using var stream = new NetworkStream(socket);
        // The limit starts only once the answer has begun to come: what ends the read below is not a peer that is silent.
        socket.ReceiveTimeout = 5000; // a server that never starts to send fails the test instead of hanging it
        Assert.Equal(1, stream.Read(new byte[1]));

        var buffer = new byte[1000];
        var sw = Stopwatch.StartNew();
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency; // 1 s
        // Either the time is up between two reads, or the last read runs into it.
        Assert.ThrowsAny<IOException>(() => RuntimeClient.ReadBy(socket, stream, buffer, deadline));
        var elapsed = sw.Elapsed;
        stop.Cancel();
        // Several reads were in time (a byte each), and the time went on all the same.
        var received = buffer.Count(b => b == 1);
        Assert.True(received >= 3, $"{received} bytes received of {sent} sent in {elapsed}");
        Assert.InRange(elapsed, TimeSpan.FromMilliseconds(900), TimeSpan.FromSeconds(4));
        socket.Dispose();
        Assert.True(server.Wait(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void A_peer_that_sends_nothing_is_given_up_at_the_deadline()
    {
        if (!Unix) { Assert.Skip("the diagnostics socket is a Unix socket here"); return; }
        var (listener, path) = Listen();
        using var _ = listener;
        using var socket = RuntimeClient.Open(path);
        using var stream = new NetworkStream(socket);
        var sw = Stopwatch.StartNew();
        var e = Assert.ThrowsAny<IOException>(() =>
            RuntimeClient.ReadBy(socket, stream, new byte[20], Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2));
        Assert.Equal(SocketError.TimedOut, (e.InnerException as SocketException)?.SocketErrorCode);
        Assert.InRange(sw.Elapsed, TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(3));
    }

    // ---- A connection that cannot be made leaves nothing open ----

    [Fact]
    public void A_connection_that_cannot_be_made_is_reported_as_such()
    {
        if (!Unix) { Assert.Skip("the diagnostics socket is a Unix socket here"); return; }
        var (listener, path) = Listen();
        using (RuntimeClient.Open(path)) { } // there: connects
        // A socket file that nothing listens on, as of a runtime that ended without removing it. (.NET removes the
        // file of a listener that it closes, by its first name: so the file gets another name before.)
        var stale = path + "-stale";
        File.Move(path, stale);
        listener.Dispose();
        Assert.True(File.Exists(stale));
        Assert.Throws<ServerNotAvailableException>(() => RuntimeClient.Open(stale));
        Assert.Throws<ServerNotAvailableException>(() => RuntimeClient.Open(path)); // no file
        Assert.Throws<ServerNotAvailableException>(() => RuntimeClient.Open(Path.Combine(_dir, new string('x', 200)))); // longer than a socket path may be
    }

    [Fact]
    public void A_connection_that_cannot_be_made_leaves_no_socket_open()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the open sockets are counted in /proc");
        static int Sockets() => Directory.GetFiles("/proc/self/fd").Count(f =>
        {
            try { return File.ResolveLinkTarget(f, false)?.Name.StartsWith("socket:", StringComparison.Ordinal) == true; }
            catch (IOException) { return false; } // closed meanwhile
        });
        var tooLong = Path.Combine(_dir, new string('x', 200));
        var missing = Path.Combine(_dir, "none");
        // What Open did not close, the GC would: only a run without a collection shows what Open itself closed.
        // Other tests open and close sockets of their own at the same time, far fewer than these.
        const int Times = 100;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var collections = Collections();
            var before = Sockets();
            for (var i = 0; i < Times; i++)
            {
                Assert.Throws<ServerNotAvailableException>(() => RuntimeClient.Open(tooLong));
                Assert.Throws<ServerNotAvailableException>(() => RuntimeClient.Open(missing));
            }
            var left = Sockets() - before;
            if (Collections() != collections) continue; // a GC ran in between: says nothing
            Assert.True(left < Times / 2, $"{left} sockets more than before, after {2 * Times} failed connections without a GC");
            return;
        }
        Assert.Fail("a GC ran during each of 20 attempts");

        static int Collections() => GC.CollectionCount(0) + GC.CollectionCount(1) + GC.CollectionCount(2);
    }

    private (Socket Listener, string Path) Listen()
    {
        var path = Path.Combine(_dir, "s" + Guid.NewGuid().ToString("N")[..8]);
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(1);
        return (listener, path);
    }

    // ---- Planted files are not trusted (needs a second user: root only) ----

    [Fact]
    public void FileOwner_trusts_a_file_this_user_created()
    {
        if (!Unix) { Assert.Skip("ownership check is for Unix temp files"); return; }
        var path = Path.Combine(_dir, "mine");
        File.WriteAllText(path, "x");
        using var handle = File.OpenHandle(path);
        Assert.True(FileOwner.OwnedByCurrentUser(handle));
        Assert.True(FileOwner.OwnedByCurrentUser(path));
    }

    [Fact]
    public void FileOwner_reads_the_owner_without_the_wrapper_of_libc()
    {
        if (!OperatingSystem.IsLinux()) { Assert.Skip("statx is Linux's"); return; }
        var path = Path.Combine(_dir, "mine");
        File.WriteAllText(path, "x");
        FileOwner.NoStatxWrapper = true; // as with a glibc before 2.28
        try
        {
            using var handle = File.OpenHandle(path);
            Assert.True(FileOwner.OwnedByCurrentUser(handle));
            Assert.True(FileOwner.OwnedByCurrentUser(path));
            Assert.False(FileOwner.OwnedByCurrentUser(Path.Combine(_dir, "missing")));
        }
        finally { FileOwner.NoStatxWrapper = false; }
    }

    [Fact]
    public void FileOwner_rejects_a_file_owned_by_another_user()
    {
        if (!CanPlantForeignFile) { Assert.Skip("needs root to create a file owned by another user"); return; }
        var path = Path.Combine(_dir, "planted");
        File.WriteAllText(path, "x");
        Assert.Equal(0, Chown(path, OtherUid, OtherUid));
        using var handle = File.OpenHandle(path);
        Assert.False(FileOwner.OwnedByCurrentUser(handle));
        Assert.False(FileOwner.OwnedByCurrentUser(path));
    }

    [Fact]
    public void JitDump_Read_ignores_a_dump_planted_by_another_user()
    {
        if (!CanPlantForeignFile) { Assert.Skip("needs root to plant a foreign-owned dump"); return; }
        var path = Path.Combine(_dir, "jit-foreign.dump");
        File.WriteAllBytes(path, JitDumpHeader().Concat(CodeLoad(0x1000, 0x40, "Injected.ByMallory")).ToArray());
        Assert.Equal(1, JitDump.Parse(File.ReadAllBytes(path)).Count); // readable as such
        Assert.Equal(0, Chown(path, OtherUid, OtherUid));
        Assert.Equal(0, JitDump.Read(path).Count); // but not trusted through the real read path
    }

    [Fact]
    public void GeneratedCode_ignores_a_perf_map_planted_by_another_user()
    {
        if (!CanPlantForeignFile) { Assert.Skip("needs root to plant a foreign-owned perf map"); return; }
        var perfMap = Path.Combine(_dir, "perf-foreign.map");
        File.WriteAllText(perfMap, "1000 40 Injected.ByMallory\n");
        Assert.Equal(0, Chown(perfMap, OtherUid, OtherUid));

        var notes = new List<string>();
        var generated = new GeneratedCode(perfMap, jitDumpPath: null, notes);
        generated.TryResolve(0x1000, JitCodeHistory.LatestEpoch, mapping: null, out var frame); // triggers the read
        Assert.False(frame.Function == "Injected.ByMallory", "a foreign-owned perf map was trusted");
        Assert.DoesNotContain(notes, n => n.Contains("Injected"));
        Assert.DoesNotContain(notes, n => n.Contains(perfMap));
    }

    [Fact]
    public void A_fifo_planted_by_another_user_is_not_opened()
    {
        if (!CanPlantForeignFile) { Assert.Skip("needs root to plant a FIFO of another user"); return; }
        // Opening a FIFO that nobody writes to never returns: the owner must be looked at before the open.
        var fifo = Path.Combine(_dir, "planted-fifo");
        Assert.Equal(0, Mkfifo(fifo, 0x1B6)); // 0666
        Assert.Equal(0, Chown(fifo, OtherUid, OtherUid));
        var done = Task.Run(() =>
        {
            Assert.Equal(0, JitDump.Read(fifo).Count);
            using var history = new JitCodeHistory(fifo);
            var generated = new GeneratedCode(fifo, jitDumpPath: fifo, []);
            generated.TryResolve(0x1000, JitCodeHistory.LatestEpoch, mapping: null, out _); // triggers the reads
        });
        Assert.True(done.Wait(TimeSpan.FromSeconds(10)), "a read of the planted FIFO blocks");
        done.GetAwaiter().GetResult();
    }

    [LibraryImport("libc", EntryPoint = "mkfifo", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Mkfifo(string path, uint mode);

    [Fact]
    public void GeneratedCode_reads_a_perf_map_this_user_owns()
    {
        if (!Unix) { Assert.Skip("perf map is read on Unix only"); return; }
        var perfMap = Path.Combine(_dir, "perf-mine.map");
        File.WriteAllText(perfMap, "1000 40 MyGeneratedMethod\n");
        var notes = new List<string>();
        var generated = new GeneratedCode(perfMap, jitDumpPath: null, notes);
        var found = generated.TryResolve(0x1010, JitCodeHistory.LatestEpoch, mapping: null, out var frame);
        Assert.True(found);
        Assert.Equal("MyGeneratedMethod", frame.Function);
    }
}
