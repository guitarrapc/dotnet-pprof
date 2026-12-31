using System.Diagnostics;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Symbols;

namespace DotNetPprof.Tests;

/// <summary>JIT code whose memory is used again: a sample has the name of the method that was there at its time.</summary>
[Collection(nameof(LifecycleState))]
public sealed class JitCodeHistoryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dotnet-pprof-reuse-").FullName;
    private string Dump => Path.Combine(_dir, "jit.dump");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static byte[] Record(ulong time, ulong start, int size, string name)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write(0u); w.Write((uint)(56 + name.Length + 1 + size)); w.Write(time);
        w.Write(1); w.Write(1); w.Write(start); w.Write(start); w.Write((ulong)size); w.Write(1UL);
        w.Write(Encoding.ASCII.GetBytes(name)); w.Write((byte)0);
        w.Write(new byte[size]);
        w.Flush();
        return stream.ToArray();
    }

    private void Append(params byte[][] parts)
    {
        using var file = new FileStream(Dump, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        foreach (var part in parts) file.Write(part);
    }

    private void Header()
    {
        var header = new byte[40];
        BitConverter.TryWriteBytes(header, 0x4A695444u);
        BitConverter.TryWriteBytes(header.AsSpan(4), 1u);
        BitConverter.TryWriteBytes(header.AsSpan(8), 40u);
        File.WriteAllBytes(Dump, header);
    }

    [Fact]
    public void ASampleHasTheNameFromItsTime()
    {
        Header();
        Append(Record(10, 0x10000, 64, "before"), Record(20, 0x10000, 64, "first"), Record(20, 0x90000, 64, "stays"));
        using var history = new JitCodeHistory(Dump);
        var generated = new GeneratedCode(Path.Combine(_dir, "none"), Dump, [], history);

        // Half a record, then the rest: read once, when it is whole. Its code is longer than what is read at a time.
        var second = Record(200, 0x10020, 300_000, "second");
        Append(second[..70]);
        history.Update();
        Append(second[70..], Record(300, 0x10000, 32, "third"), Record(350, 0x10000, 32, "fourth"),
            Record(360, 0x90000, 64, "stays"), // written again: the same code
            Record(370, 0x59800, 64, "neighbour")); // on the last page of "second", in memory that no other had
        history.Update();

        string? NameAt(ulong address, long time) =>
            generated.TryResolve(address, history.EpochOf(time, [address]), null, out var f) ? f.Function : null;
        Assert.Equal("first", NameAt(0x10000, 100)); // "before" was replaced before the recording
        Assert.Equal("first", NameAt(0x10030, 199));
        Assert.Equal("second", NameAt(0x10030, 200));
        Assert.Equal("third", NameAt(0x10000, 300));
        Assert.Equal("fourth", NameAt(0x10000, 350));
        Assert.Equal("second", NameAt(0x10030, 400));
        Assert.Equal("stays", NameAt(0x90000, 400));

        // Only a method whose own memory was reused counts as reused (it has no line numbers).
        bool Reused(ulong address, long time) =>
            generated.TryResolve(address, history.EpochOf(time, [address]), null, out var f) && f.Reused;
        Assert.Equal("neighbour", NameAt(0x59800, 400));
        Assert.False(Reused(0x59800, 400));
        Assert.True(Reused(0x10000, 350));

        // Of a stack in no reused memory there is one epoch, whatever happens elsewhere; a caller counts as the leaf does.
        Assert.Equal(0, history.EpochOf(400, [0x90000, 0x90010]));
        Assert.Equal(2, history.EpochOf(400, [0x90000, 0x10010]));
        Assert.Equal(1, history.EpochOf(250, [0x90000, 0x10010 | SampleSet.LinkRegisterTag]));
    }

    [Fact]
    public unsafe void CallsInReplacedCodeSayNothingAboutOlderStacks()
    {
        Assert.SkipUnless(RuntimeInformation.ProcessArchitecture == Architecture.X64, "the test code is x86-64");
        var code = SharedStateInvariantTests.Executable(1);
        var call = (byte*)code + 0x10; // call +0x200, in the code that comes later
        call[0] = 0xE8;
        *(int*)(call + 1) = 0x200 - 0x15;
        Header();
        Append(Record(10, code + 0x200, 64, "callee"), Record(20, code, 64, "old"));
        using var history = new JitCodeHistory(Dump);
        Append(Record(200, code, 64, "new"));
        history.Update();
        var symbols = new LinuxSymbolizer(Path.Combine(_dir, "none"), Dump, history);
        symbols.Snapshot();
        symbols.Resolve(code, false);
        Assert.Equal(code + 0x200, symbols.CallTarget(code + 0x15, history.EpochOf(200, [code])));
        Assert.Null(symbols.CallTarget(code + 0x15, history.EpochOf(199, [code])));
    }

    [Fact]
    public void EpochAtATime()
    {
        List<long> starts = [100, 200, 300];
        Assert.Equal(0, JitCodeHistory.EpochAt(starts, 50));
        Assert.Equal(1, JitCodeHistory.EpochAt(starts, 100));
        Assert.Equal(1, JitCodeHistory.EpochAt(starts, 199));
        Assert.Equal(2, JitCodeHistory.EpochAt(starts, 250));
        Assert.Equal(3, JitCodeHistory.EpochAt(starts, 1000));
        Assert.Equal(0, JitCodeHistory.EpochAt([], 1000));
    }

    private static Func<long, long> Compile(string name, OpCode step)
    {
        var method = new DynamicMethod(name, typeof(long), [typeof(long)], typeof(object).Module, skipVisibility: true);
        var il = method.GetILGenerator();
        var loop = il.DefineLabel();
        il.DeclareLocal(typeof(long));
        il.MarkLabel(loop);
        il.Emit(OpCodes.Ldloc_0); il.Emit(OpCodes.Ldarg_0); il.Emit(step); il.Emit(OpCodes.Stloc_0);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Starg_S, (byte)0);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Brtrue, loop);
        il.Emit(OpCodes.Ldloc_0); il.Emit(OpCodes.Ret);
        var run = method.CreateDelegate<Func<long, long>>();
        run(1); // compiled
        return run;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static double Run(string name, OpCode step, long rounds)
    {
        var run = Compile(name, step);
        var clock = Stopwatch.StartNew();
        run(rounds);
        return clock.Elapsed.TotalMilliseconds;
    }

    /// <summary>Where the names come from the runtime's events (Windows), code that was freed before the end needs its own.</summary>
    [Fact]
    public void CollectedMethodsHaveTheirNamesInTheEvents()
    {
        const int Methods = 200;
        var recording = EventPipeRecording.Start([], Environment.ProcessId);
        recording.OpenWindow();
        var start = Stopwatch.GetTimestamp();
        for (var n = 0; n < Methods; n++) Run("Freed", OpCodes.Add, 1);
        for (var n = 0; n < 3; n++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers(); // frees the code
        }
        recording.CloseWindow();
        recording.KeepNames = true;
        recording.Stop(new RecordingWindow(DateTimeOffset.UtcNow, start, Stopwatch.GetTimestamp()));
        var named = recording.Lines!.Methods.All.Count(m => m.EndsWith(".Freed", StringComparison.Ordinal));
        Assert.True(named >= Methods * 0.9, $"{named} of {Methods}");
    }

    [Fact]
    public void TheTimeOfCollectedMethodsIsNotGivenToLaterOnes()
    {
        var path = Path.Combine(_dir, "cpu.pb.gz");
        double longer = 0, shorter = 0;
        // The shares are of random samples: a slow virtual Mac looks at a thread every 7 ms only, and needs more time for as many.
        var length = OperatingSystem.IsMacOS() ? 8000 : 1500;
        PprofOutput output;
        using (var session = Pprof.Start(new() { Cpu = path }))
        {
            var clock = Stopwatch.StartNew();
            for (var n = 1; clock.ElapsedMilliseconds < length; n++)
            {
                longer += Run("Longer", OpCodes.Add, 4_000_000);
                shorter += Run("Shorter", OpCodes.Xor, 1_000_000);
                if (n % 20 != 0) continue;
                GC.Collect();
                GC.WaitForPendingFinalizers(); // frees the code
                GC.Collect();
            }
            output = Assert.Single(session.Stop().Outputs);
        }
        Assert.True(output.Written, output.Error?.Message);
        Assert.SkipUnless(output.Quality!.Source == ProfileSource.Os, "the OS sampler cannot run here");

        if (OperatingSystem.IsWindows())
        {
            // No jitdump with times there: the last method at an address has the time of all of them, and the profile has to say so.
            var issue = Assert.Single(output.Quality.Issues, i => i.Kind == QualityIssueKind.CodeMemoryReused);
            Assert.True(issue.Degrades);
            return;
        }

        var p = KnownWorkloadTests.Read(path);
        Assert.Contains(p.Comment, c => p.StringTable[(int)c].Contains("shared their memory", StringComparison.Ordinal)); // it did happen
        double Of(string name) => p.Sample.Where(s => KnownWorkloadTests.Functions(p, s).First().EndsWith("." + name, StringComparison.Ordinal)).Sum(s => s.Value[^1]) / 1e6;
        // By their share, which other processes on the machine do not change. By the last name of each address it was 2 to 3 times as much.
        var expected = shorter / (longer + shorter);
        var actual = Of("Shorter") / (Of("Longer") + Of("Shorter"));
        var samples = p.Sample.Sum(s => s.Value[0]);
        Assert.True(actual / expected is > 0.7 and < 1.3, $"{actual / expected:0.00} times its share of {expected:0.000}, {samples} samples; {output.Quality}");
    }
}
