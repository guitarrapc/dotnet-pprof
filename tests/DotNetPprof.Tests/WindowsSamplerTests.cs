using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Sampling.Windows;
using DotNetPprof.Native.Symbols;

namespace DotNetPprof.Tests;

/// <summary>What the Windows sampler reads from machine code, on every OS. The bytes are from llvm-mc.</summary>
public class X64CodeTests
{
    [Theory]
    [InlineData("C3", 1)]                         // ret
    [InlineData("55", 1)]                         // push rbp
    [InlineData("4157", 2)]                       // push r15
    [InlineData("4883EC20", 4)]                   // sub rsp, 32
    [InlineData("4881EC00010000", 7)]             // sub rsp, 256
    [InlineData("488D6C2430", 5)]                 // lea rbp, [rsp+48]
    [InlineData("488B0512345678", 7)]             // mov rax, [rip+x]
    [InlineData("48B8EFCDAB8967452301", 10)]      // movabs rax, imm64
    [InlineData("B801000000", 5)]                 // mov eax, 1
    [InlineData("66B80100", 4)]                   // mov ax, 1
    [InlineData("66C745F80100", 6)]               // mov word [rbp-8], 1
    [InlineData("C745F801000000", 7)]             // mov dword [rbp-8], 1
    [InlineData("F6C101", 3)]                     // test cl, 1
    [InlineData("F7D8", 2)]                       // neg eax
    [InlineData("F7C100010000", 6)]               // test ecx, 256
    [InlineData("0F8410000000", 6)]               // je rel32
    [InlineData("7405", 2)]                       // je rel8
    [InlineData("0FB6C0", 3)]                     // movzx eax, al
    [InlineData("0FBAE003", 4)]                   // bt eax, 3
    [InlineData("660F3A0FC108", 6)]               // palignr xmm0, xmm1, 8
    [InlineData("C5F877", 3)]                     // vzeroupper
    [InlineData("C5FC1006", 4)]                   // vmovups ymm0, [rsi]
    [InlineData("C4E37D39C101", 6)]               // vextracti128 xmm1, ymm0, 1
    [InlineData("62F17C48104601", 7)]             // vmovups zmm0, [rsi+64]
    [InlineData("F0480FB10B", 5)]                 // lock cmpxchg [rbx], rcx
    [InlineData("FF1512345678", 6)]               // call [rip+x]
    [InlineData("41FF5318", 4)]                   // call [r11+24]
    [InlineData("0F1F840000000000", 8)]           // nop dword [rax+rax]
    [InlineData("06", 0)]                         // no instruction in 64-bit code
    public void The_length_of_an_instruction(string code, int length) =>
        Assert.Equal(length, X64Code.Length([.. Convert.FromHexString(code), .. new byte[16]]));

    [Fact]
    public void The_sampler_s_own_code_is_compiled_once_outside_the_tiers_of_the_runtime()
    {
        // Code that is compiled a second time in the middle of a recording can leave an app that makes code all the
        // time with a runtime whose table of code addresses grows without end (docs/native.md, How it works on Windows).
        var missing = new[] { typeof(WindowsCpuSource), typeof(X64Unwinder), typeof(X64Code) }
            .SelectMany(t => t.GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly))
            .OfType<System.Reflection.MethodBase>()
            .Where(m => !m.IsAbstract && m.GetMethodBody() is not null && !m.IsSpecialName && !m.Name.Contains('<') && !m.IsDefined(typeof(CompilerGeneratedAttribute), false))
            .Where(m => (m.MethodImplementationFlags & System.Reflection.MethodImplAttributes.AggressiveOptimization) == 0)
            .Select(m => $"{m.DeclaringType!.Name}.{m.Name}").Distinct().ToList();
        Assert.Empty(missing);
    }

    [Fact]
    public void An_epilog_says_how_the_frame_is_freed()
    {
        // add rsp, 40; pop rbx; pop rsi; pop r14; pop rbp; ret
        var frame = X64Code.Epilog(Convert.FromHexString("4883C4285B5E415E5DC3"));
        Assert.NotNull(frame);
        Assert.Equal((false, 40), (frame.FromFrame, frame.Add));
        Assert.Equal([3, 6, 14, 5], frame.Pops);
        // lea rsp, [rbp-8]; pop rbx; pop rbp; ret
        frame = X64Code.Epilog(Convert.FromHexString("488D65F85B5DC3"));
        Assert.NotNull(frame);
        Assert.Equal((true, -8), (frame.FromFrame, frame.Add));
        // A tail call frees the frame and jumps.
        Assert.NotNull(X64Code.Epilog(Convert.FromHexString("4883C420E900010000")));
        Assert.NotNull(X64Code.Epilog(Convert.FromHexString("4883C42048FFE0")));
        // ret alone: nothing to free.
        Assert.Equal(0, X64Code.Epilog([0xC3])!.Add);
        // Not epilogs: a jump inside the method, a pop that code follows, the frame freed and then used.
        Assert.Null(X64Code.Epilog(Convert.FromHexString("E900010000")));
        Assert.Null(X64Code.Epilog(Convert.FromHexString("5B4889C8C3")));
        Assert.Null(X64Code.Epilog(Convert.FromHexString("4883C4204889C8C3")));
    }

    [Theory]
    [InlineData("909090E800010000", true)]        // call rel32
    [InlineData("9090FF1512345678", true)]        // call [rip+x]
    [InlineData("90909090909041FFD3"  , true)]    // call r11
    [InlineData("909090909090FFD0", true)]        // call rax
    [InlineData("90909090909090C3", false)]       // ret
    [InlineData("9090909090FFE090", false)]       // jmp rax; nop
    public void A_return_address_has_a_call_before_it(string before, bool call) =>
        Assert.Equal(call, X64Code.EndsWithCall(Convert.FromHexString(before)));
}

public class MethodNamesTests
{
    [Fact]
    public void An_address_gives_the_method_and_the_later_of_two_at_one_place()
    {
        var names = new MethodNames();
        names.Add(0x2000, 0x100, "Ns.B", "Old", "void  ()");
        names.Add(0x1000, 0x80, "Ns.A", "M", "instance int32  (int32,class System.String)");
        names.Add(0x2000, 0x100, "Ns.B", "New", "void  ()");
        names.Add(0x3000, 0, "Ns.C", "Empty", "");
        names.Add(0x4000, 0x10, "", "Global", "");

        Assert.True(names.TryFind(0x107F, out var function, out var systemName, out _));
        Assert.Equal(("Ns.A.M", "Ns.A.M(int32,class System.String)"), (function, systemName));
        Assert.True(names.TryFind(0x2000, out function, out _, out _));
        Assert.Equal("Ns.B.New", function);
        Assert.True(names.TryFind(0x4001, out function, out _, out _));
        Assert.Equal("Global", function);
        foreach (ulong nowhere in new ulong[] { 0, 0xFFF, 0x1080, 0x2100, 0x3000, 0x4010 }) Assert.False(names.TryFind(nowhere, out _, out _, out _));

        names.Add(0x500, 0x10, "Ns.D", "Late", "");
        Assert.True(names.TryFind(0x500, out function, out _, out _));
        Assert.Equal("Ns.D.Late", function);
    }
}

/// <summary>The sampler itself (Windows x64). samples/SamplerStress has the checks that take longer.</summary>
[Collection(nameof(LifecycleState))]
public partial class WindowsSamplerTests
{
    private static void SkipElsewhere() =>
        Assert.SkipUnless(OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64, "the Windows sampler");

    private sealed class Spinner
    {
        private volatile bool _stop;
        private readonly Thread _thread;
        public int Id;
        public Spinner(bool wait)
        {
            using var ready = new ManualResetEventSlim();
            _thread = new Thread(() =>
            {
                Id = CurrentId();
                ready.Set();
                if (wait) while (!_stop) Thread.Sleep(5); else Burn();
            }) { IsBackground = true, Name = wait ? "test waits" : "test burns" };
            _thread.Start();
            ready.Wait();
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void Burn() { while (!_stop) { } }
        public void End() { _stop = true; _thread.Join(); }
        private static int CurrentId() => (int)WindowsInterop.GetCurrentThreadId();
    }

    [Fact]
    public void The_native_part_has_the_layout_that_the_managed_part_expects()
    {
        SkipElsewhere();
        Assert.Equal((uint)(Unsafe.SizeOf<NativeSampler>() | Unsafe.SizeOf<NativeSlot>() << 16), WindowsInterop.dpp_sampler_size());
    }

    [Fact]
    public void A_thread_has_its_CPU_time_and_a_waiting_one_next_to_none()
    {
        SkipElsewhere();
        Spinner burns = new(wait: false), waits = new(wait: true);
        SampleSet set;
        double before, after;
        var handle = WindowsInterop.OpenThread(WindowsInterop.ThreadQueryLimitedInformation, 0, (uint)burns.Id);
        using (var source = new WindowsCpuSource(1_000_000))
        {
            source.Start();
            source.OpenWindow(Stopwatch.GetTimestamp());
            before = CpuMilliseconds(handle);
            Thread.Sleep(1000);
            after = CpuMilliseconds(handle);
            source.CloseWindow(Stopwatch.GetTimestamp());
            set = source.Stop();
            Assert.Equal(0UL, source.Statistics.Lost);
        }
        WindowsInterop.CloseHandle(handle);
        burns.End();
        waits.End();
        var perThread = set.Stacks.GroupBy(s => s.Tid).ToDictionary(g => g.Key, g => g.Sum(s => s.Value) / 1e6);
        Assert.Equal("test burns", set.ThreadNames[burns.Id]);
        // The OS counts that time in steps of 15.6 ms.
        Assert.InRange(perThread[burns.Id], (after - before) * 0.85 - 32, (after - before) * 1.15 + 32);
        Assert.True(perThread.GetValueOrDefault(waits.Id) < 50, $"{perThread.GetValueOrDefault(waits.Id)} ms for a thread that waits");
        // The sampler's own threads are not the app's. (Those of a recording before, which end just now, can be there.)
        foreach (var (id, name) in set.ThreadNames)
            if (name.StartsWith("dotnet-pprof", StringComparison.Ordinal))
                Assert.True(perThread.GetValueOrDefault(id) < 5, $"{perThread.GetValueOrDefault(id)} ms of the sampler's own thread {name}");
    }

    [Fact]
    public void CPU_time_from_before_the_window_is_in_no_sample()
    {
        SkipElsewhere();
        var burns = new Spinner(wait: false);
        Thread.Sleep(1000); // much more than any window below
        for (var i = 0; i < 20; i++)
        {
            using var source = new WindowsCpuSource(1_000_000);
            source.Start();
            Thread.Sleep(20);
            var clock = Stopwatch.StartNew();
            source.OpenWindow(Stopwatch.GetTimestamp());
            Thread.Sleep(20);
            source.CloseWindow(Stopwatch.GetTimestamp());
            var most = clock.Elapsed.TotalMilliseconds + 5;
            Thread.Sleep(20); // what runs on until the stop is not in it either
            var time = source.Stop().Stacks.Where(s => s.Tid == burns.Id).Sum(s => s.Value) / 1e6;
            Assert.InRange(time, 0, most);
        }
        burns.End();
    }

    [Fact]
    public void Threads_too_short_for_a_sample_are_in_the_total()
    {
        SkipElsewhere();
        using var process = Process.GetCurrentProcess();
        using var source = new WindowsCpuSource(1_000_000);
        source.Start();
        source.OpenWindow(Stopwatch.GetTimestamp());
        process.Refresh();
        var before = process.TotalProcessorTime;
        for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 1000;)
        {
            var thread = new Thread(() => Thread.SpinWait(20_000));
            thread.Start();
            thread.Join();
        }
        process.Refresh();
        var used = (process.TotalProcessorTime - before).TotalMilliseconds;
        source.CloseWindow(Stopwatch.GetTimestamp());
        var total = source.Stop().Stacks.Sum(s => s.Value) / 1e6;
        Assert.InRange(total, used * 0.75 - 50, used * 1.1 + 50); // less the sampler's own threads; the OS counts steps of 15.6 ms
    }

    [Fact]
    public void A_thread_that_has_ended_is_let_go_of_while_the_recording_goes_on()
    {
        SkipElsewhere();
        using var source = new WindowsCpuSource(1_000_000);
        source.Start();
        source.OpenWindow(Stopwatch.GetTimestamp());
        var before = source.Held.Listed;
        for (var i = 0; i < 400; i++)
        {
            var thread = new Thread(() => Thread.SpinWait(20_000));
            thread.Start();
            thread.Join();
        }
        Thread.Sleep(500); // the threads are listed every 20 ms
        var held = source.Held;
        source.CloseWindow(Stopwatch.GetTimestamp());
        source.Stop();
        // Windows lists a thread that has ended for as long as a handle of it is open: the sampler's own must not keep it there.
        Assert.InRange(held.Listed + held.Retiring, 0, before + 50);
    }

    [Fact]
    public void Threads_that_begin_to_run_at_the_ticks_of_the_clock_are_told()
    {
        SkipElsewhere();
        var stop = false;
        // After a Sleep a thread goes on at a tick of the clock, where the sampler looks too.
        var threads = Enumerable.Range(0, 2).Select(_ => new Thread(() => { while (!Volatile.Read(ref stop)) { Thread.Sleep(2); Thread.SpinWait(30_000); } }) { IsBackground = true }).ToArray();
        foreach (var t in threads) t.Start();
        // Whether the looks fall on the first moments of such a thread depends on how the clock of the machine stands
        // (one recording in eight on a runner had too few of them): up to three recordings.
        QualityIssue? note = null;
        for (var attempt = 0; attempt < 3 && note is null; attempt++)
        {
            using var source = new WindowsCpuSource(1_000_000);
            source.Start();
            source.OpenWindow(Stopwatch.GetTimestamp());
            Thread.Sleep(4000);
            source.CloseWindow(Stopwatch.GetTimestamp());
            note = source.Stop().Notes.FirstOrDefault(n => n.Kind == QualityIssueKind.StartsAtClockTicks);
        }
        Volatile.Write(ref stop, true);
        foreach (var t in threads) t.Join();
        Assert.NotNull(note);
        Assert.False(note.Degrades);
    }

    [Fact]
    public void Recordings_one_after_the_other_start_and_stop_while_the_GC_runs()
    {
        SkipElsewhere();
        var stop = false;
        var threads = Enumerable.Range(0, 4).Select(_ => new Thread(() => { while (!Volatile.Read(ref stop)) { GC.KeepAlive(new byte[1000]); GC.Collect(0); } }) { IsBackground = true }).ToArray();
        foreach (var t in threads) t.Start();
        for (var i = 0; i < 10; i++)
        {
            using var source = new WindowsCpuSource(1_000_000);
            source.Start();
            source.OpenWindow(Stopwatch.GetTimestamp());
            Thread.Sleep(50);
            source.CloseWindow(Stopwatch.GetTimestamp());
            Assert.True(source.Stop().Samples > 0);
        }
        // Dispose without Stop, and without a window.
        using (var source = new WindowsCpuSource(1_000_000)) source.Start();
        Volatile.Write(ref stop, true);
        foreach (var t in threads) Assert.True(t.Join(10_000), "a thread stands still");
    }

    private static double CpuMilliseconds(nint thread)
    {
        Assert.NotEqual(0, GetThreadTimes(thread, out _, out _, out var kernel, out var user));
        return (kernel + user) / 10_000.0;
    }

    [LibraryImport("kernel32")]
    private static partial int GetThreadTimes(nint thread, out long created, out long ended, out long kernel, out long user);
}
