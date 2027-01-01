using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using DotNetPprof.Native;
using DotNetPprof.Native.Symbols;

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
        var path = Path.Combine(_dir, "s");
        using var listener = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        listener.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
        listener.Listen(1);
        using var stop = new CancellationTokenSource();
        var server = Task.Run(() =>
        {
            using var peer = listener.Accept();
            // One byte every 50 ms: each read is in time, the answer as a whole never is.
            try { while (!stop.IsCancellationRequested) { peer.Send([1]); Thread.Sleep(50); } }
            catch (System.Net.Sockets.SocketException) { }
        });
        using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        socket.Connect(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
        using var stream = new System.Net.Sockets.NetworkStream(socket);

        var sw = Stopwatch.StartNew();
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2; // 500 ms
        Assert.ThrowsAny<IOException>(() => DotNetPprof.EventPipe.RuntimeClient.ReadBy(socket, stream, new byte[1000], deadline));
        Assert.InRange(sw.Elapsed, TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(3));
        stop.Cancel();
        socket.Dispose();
        server.Wait(TimeSpan.FromSeconds(5));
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
