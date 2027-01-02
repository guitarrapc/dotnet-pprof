using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using DotNetPprof.Native;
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

        // The later one wins wherever it begins: it can take the memory of several, or only a part.
        names.Add(0x6010, 0x10, "Ns.E", "Small", "");
        names.Add(0x6000, 0x40, "Ns.E", "Large", "");
        Assert.True(names.TryFind(0x6011, out function, out _, out var reused));
        Assert.Equal(("Ns.E.Large", true), (function, reused));
        Assert.True(names.TryFind(0x6001, out function, out _, out reused));
        Assert.Equal(("Ns.E.Large", false), (function, reused));
        names.Add(0x6020, 0x10, "Ns.E", "Third", "");
        Assert.True(names.TryFind(0x6021, out function, out _, out reused));
        Assert.Equal(("Ns.E.Third", true), (function, reused));
        Assert.True(names.TryFind(0x6011, out function, out _, out _));
        Assert.Equal("Ns.E.Large", function);

        names.Add(0x500, 0x10, "Ns.D", "Late", "");
        Assert.True(names.TryFind(0x500, out function, out _, out _));
        Assert.Equal("Ns.D.Late", function);
    }
}

public unsafe class X64UnwinderBoundsTests
{
    [Theory]
    [InlineData("4881EC", 3)]         // sub rsp, imm32 without its immediate
    [InlineData("4881EC001000", 6)]
    [InlineData("4883EC", 3)]
    [InlineData("41", 1)]
    [InlineData("5541", 2)]
    public void Code_that_ends_in_the_middle_of_an_instruction_has_no_beginning_of_a_method(string code, int end)
    {
        var bytes = new byte[16].Concat(Convert.FromHexString(code)).ToArray();
        Assert.Null(X64Code.FrameFromStart(bytes, 0x10000, 16 + end));
    }

    [Fact]
    public void Any_bytes_can_be_read_as_code()
    {
        var random = new Random(1);
        ReadOnlySpan<byte> likely = [0x48, 0x81, 0x83, 0xEC, 0xC4, 0x41, 0x55, 0x5D, 0x0F, 0x38, 0x3A, 0x66, 0xF3, 0xC5, 0xC4, 0x62, 0xFF, 0x25, 0xE8, 0xE9, 0xEB, 0xC3, 0xCC, 0x8D, 0xA5, 0x65, 0x84, 0x04];
        var bytes = new byte[64];
        for (var n = 0; n < 300_000; n++)
        {
            for (var i = 0; i < bytes.Length; i++) bytes[i] = random.Next(4) == 0 ? (byte)random.Next(256) : likely[random.Next(likely.Length)];
            var code = bytes.AsSpan(0, random.Next(bytes.Length + 1));
            Assert.InRange(X64Code.Length(code), 0, code.Length);
            X64Code.Epilog(code);
            X64Code.JumpsAway(code);
            X64Code.BeginsFrame(code);
            X64Code.EndsWithCall(code);
            X64Code.FrameFromStart(code, 0x10000, random.Next(code.Length + 1));
        }
    }

    [Fact]
    public void Nothing_is_read_outside_the_copied_stack_whatever_the_address()
    {
        var memory = stackalloc ulong[4] { 1, 2, 3, 4 };
        const ulong at = 0x10_0000;
        var unwinder = new X64Unwinder();
        unwinder.Use(at, (byte*)memory, 32);
        Assert.True(unwinder.Load(at, out var value));
        Assert.Equal(1UL, value);
        Assert.True(unwinder.Load(at + 24, out value)); // exactly 8 bytes are left
        Assert.Equal(4UL, value);
        for (var left = 0UL; left < 8; left++) Assert.False(unwinder.Load(at + 32 - left, out _), $"{left} bytes left");
        // Rbp can have any value: the end of such a read wraps around to a small address.
        for (var back = 0UL; back < 16; back++) Assert.False(unwinder.Load(ulong.MaxValue - back, out _), $"ulong.MaxValue - {back}");
        foreach (var address in new ulong[] { 0, 1, at - 8, at - 1, at + 33, 1UL << 63 }) Assert.False(unwinder.Load(address, out _));
        // The same with a stack at the very end of the address space.
        unwinder.Use(ulong.MaxValue - 15, (byte*)memory, 15);
        Assert.True(unwinder.Load(ulong.MaxValue - 8, out _));
        Assert.False(unwinder.Load(ulong.MaxValue - 7, out _));
    }
}

/// <summary>The walk over memory that the test makes up (Windows).</summary>
public unsafe class X64UnwinderMemoryTests
{
    private const uint ExecuteReadWrite = 0x40;
    private const int Bytes = 64 << 10;

    private static byte* Memory()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64, "Windows x64");
        // What follows it is reserved only: no memory of anyone else.
        var memory = (byte*)WindowsInterop.VirtualAlloc(null, 2 << 20, WindowsInterop.MemReserve, ExecuteReadWrite);
        memory = (byte*)WindowsInterop.VirtualAlloc(memory, Bytes, WindowsInterop.MemCommit, ExecuteReadWrite);
        Assert.True(memory != null);
        return memory;
    }

    private static (int Count, bool Complete) Walk(X64Unwinder unwinder, ulong pc, ulong rsp = 0x1000)
    {
        var registers = stackalloc ulong[17];
        var stack = stackalloc byte[512]; // zeros: what a return address looks like at the thread's start
        new Span<byte>(stack, 512).Clear();
        new Span<ulong>(registers, 17).Clear();
        registers[4] = rsp;
        registers[16] = pc;
        var count = unwinder.Walk(registers, stack, 512, new ulong[16], out var complete);
        return (count, complete);
    }

    [Fact]
    public void Half_an_instruction_at_the_end_of_the_memory_stops_the_walk_and_nothing_else()
    {
        var memory = Memory();
        new Span<byte>(memory, Bytes).Fill(0x90);
        // Behind an int3, so as a method: its first instructions, and the memory ends in the middle of one. The address is in it.
        foreach (var code in new byte[][] { [0x48, 0x81, 0xEC], [0x48, 0x81, 0xEC, 0x00, 0x10], [0x55, 0x48, 0x81, 0xEC], [0x55, 0x41], [0x41], [0x48, 0x83, 0xEC] })
        {
            new Span<byte>(memory, Bytes).Fill(0x90);
            memory[Bytes - code.Length - 1] = 0xCC;
            code.CopyTo(new Span<byte>(memory + Bytes - code.Length, code.Length));
            for (var back = 0; back < 20; back++)
            {
                var unwinder = new X64Unwinder();
                Assert.False(Walk(unwinder, (ulong)memory + Bytes - (ulong)back).Complete);
                Assert.Equal(0, unwinder.Faults);
            }
        }
        WindowsInterop.VirtualFree(memory, 0, WindowsInterop.MemRelease);
    }

    [Fact]
    public void Only_a_function_that_has_no_entry_keeps_its_return_address_on_top()
    {
        var memory = Memory();
        var image = (ulong)memory;
        void U32(int at, uint value) => *(uint*)(memory + at) = value;
        // A module as the loader lays it out: its header, the table of functions, and their unwind information.
        memory[0] = (byte)'M'; memory[1] = (byte)'Z';
        U32(0x3C, 0x80);
        U32(0x80, 0x4550);                   // PE
        *(ushort*)(memory + 0x84) = 0x8664;
        *(ushort*)(memory + 0x98) = 0x20B;   // PE32+
        U32(0x98 + 56, Bytes);               // size of the image
        const int table = 0x98 + 112 + 3 * 8;
        U32(table, 0x400);
        U32(table + 4, 3 * 12);
        void Entry(int n, uint begin, uint end, uint unwind) { U32(0x400 + n * 12, begin); U32(0x404 + n * 12, end); U32(0x408 + n * 12, unwind); }
        Entry(0, 0x1000, 0x1100, 0x500);     // no codes: the return address is on top
        Entry(1, 0x1100, 0x1200, 0x510);     // of a version that is not known
        Entry(2, 0x1200, 0x1300, 0x10_0000); // outside the memory
        memory[0x500] = 1;
        memory[0x510] = 3;
        new Span<byte>(memory + 0x1000, 0x1000).Fill(0x90);
        Assert.Equal((1, true), Walk(new(), image + 0x1010));
        Assert.Equal((1, false), Walk(new(), image + 0x1110));
        Assert.Equal((1, false), Walk(new(), image + 0x1210));
        Assert.Equal((1, true), Walk(new(), image + 0x1310));  // no entry: a leaf
        U32(table, 0x10_0000);               // the table itself cannot be read
        var again = new X64Unwinder();
        Assert.False(Walk(again, image + 0x1310).Complete);
        U32(table, 0x400);                   // and then it can: the failure was not kept
        Assert.Equal((1, true), Walk(again, image + 0x1310));
        WindowsInterop.VirtualFree(memory, 0, WindowsInterop.MemRelease);
    }
}

/// <summary>The sampler itself (Windows x64). samples/SamplerStress has the checks that take longer.</summary>
[Collection(nameof(LifecycleState))]
public partial class WindowsSamplerTests
{
    private static void SkipElsewhere() =>
        Assert.SkipUnless(OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64, "the Windows sampler");

    /// <summary>A thread that waits until it is given work, once, and has ended after the test in any case.</summary>
    private sealed class Waiter : IDisposable
    {
        private readonly ManualResetEventSlim _go = new(false);
        private readonly Thread _thread;
        private volatile int _milliseconds;
        public int Id;
        public Waiter()
        {
            using var ready = new ManualResetEventSlim();
            _thread = new Thread(() =>
            {
                Id = (int)WindowsInterop.GetCurrentThreadId();
                ready.Set();
                _go.Wait();
                for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < _milliseconds;) { }
            }) { IsBackground = true, Name = "test waiter" };
            _thread.Start();
            ready.Wait();
        }
        /// <summary>Returns once it is done.</summary>
        public void Work(int milliseconds)
        {
            _milliseconds = milliseconds;
            _go.Set();
            _thread.Join();
        }
        public void Dispose()
        {
            _go.Set();
            _thread.Join();
            _go.Dispose();
        }
    }

    private sealed class Spinner : IDisposable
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
        public void Dispose() => End(); // also when the test fails before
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
        using var burns = new Spinner(wait: false);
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
        using var source = new WindowsCpuSource(1_000_000);
        source.Start();
        // Cycles, as Process.TotalProcessorTime counts steps of 15.6 ms: it can be far off for threads this short.
        WindowsInterop.QueryProcessCycleTime(WindowsInterop.GetCurrentProcess(), out var before);
        source.OpenWindow(Stopwatch.GetTimestamp());
        ulong work = 0;
        for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 1000;)
        {
            var thread = new Thread(() =>
            {
                Thread.SpinWait(20_000);
                WindowsInterop.QueryThreadCycleTime(WindowsInterop.GetCurrentThread(), out var cycles);
                work += cycles; // one at a time
            });
            thread.Start();
            thread.Join();
        }
        source.CloseWindow(Stopwatch.GetTimestamp());
        WindowsInterop.QueryProcessCycleTime(WindowsInterop.GetCurrentProcess(), out var after);
        var total = source.Stop().Stacks.Sum(s => s.Value);
        // At least what these threads used, and no more than the process, which has the sampler's own threads as well.
        Assert.InRange(total / 1e6, WindowsCpuSource.Nanos(work) / 1e6 - 5, WindowsCpuSource.Nanos(after - before) / 1e6 + 5);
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

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void A_start_that_fails_half_way_leaves_nothing_behind(int thread)
    {
        SkipElsewhere();
        var watches = ProfilerThreads.WatchCount;
        for (var i = 0; i < 3; i++)
            Assert.Throws<ProfilerUnavailableException>(() => NativeRecording.Start(new WindowsCpuSource(1_000_000) { FailingThread = thread }));
        Assert.Throws<ProfilerUnavailableException>(() => NativeRecording.Start(new WindowsCpuSource(1_000_000) { FailingLists = 100 }));
        Assert.Equal(watches, ProfilerThreads.WatchCount);
    }

    [Fact]
    public void CPU_time_from_before_the_window_is_in_no_sample_when_the_threads_cannot_be_listed_then()
    {
        SkipElsewhere();
        var known = new Spinner(wait: false);
        using var source = new WindowsCpuSource(1_000_000);
        source.Start();
        source.FailingLists = int.MaxValue;
        var unknown = new Spinner(wait: false); // no list has it before the window
        Thread.Sleep(1000);
        var clock = Stopwatch.StartNew();
        source.OpenWindow(Stopwatch.GetTimestamp());
        source.FailingLists = 0;
        var late = new Spinner(wait: false); // begins in the window: all of it counts
        Thread.Sleep(300);
        source.CloseWindow(Stopwatch.GetTimestamp());
        var most = clock.Elapsed.TotalMilliseconds + 5;
        var set = source.Stop();
        foreach (var spinner in new[] { known, unknown, late })
        {
            spinner.End();
            Assert.InRange(set.Stacks.Where(s => s.Tid == spinner.Id).Sum(s => s.Value) / 1e6, 20, most);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void BurnWithALargeStack(ref bool stop)
    {
        var memory = stackalloc byte[100_000];
        memory[0] = 1;
        while (!Volatile.Read(ref stop)) memory[1]++;
    }

    [Fact]
    public void Samples_lost_before_the_window_are_not_of_the_recording()
    {
        SkipElsewhere();
        var stop = false;
        var burns = new Thread(() => BurnWithALargeStack(ref stop)) { IsBackground = true };
        burns.Start();
        // The reader stands still in the snapshot of the modules, so the buffer runs full: 64 KB a sample.
        using var go = new ManualResetEventSlim();
        using var source = new WindowsCpuSource(1_000_000, () => go.Wait());
        source.Start();
        for (var clock = Stopwatch.StartNew(); source.Counters().Lost < 50 && clock.ElapsedMilliseconds < 30_000;) Thread.Sleep(10);
        source.OpenWindow(Stopwatch.GetTimestamp());
        go.Set();
        Thread.Sleep(500);
        source.CloseWindow(Stopwatch.GetTimestamp());
        var set = source.Stop();
        Volatile.Write(ref stop, true);
        burns.Join();
        Assert.True(source.Statistics.Lost >= 50, $"{source.Statistics.Lost} lost");
        Assert.True(set.Records > 0);
        Assert.Equal(0, set.Lost);
        Assert.InRange(source.InWindow.Ticks, 1UL, source.Statistics.Ticks - 50);
        NativeRecording.CheckLoss(ProfileKind.Cpu, set, "CPU samples");
    }

    [Fact]
    public unsafe void The_watcher_resumes_a_thread_also_after_the_loop_was_told_to_stop()
    {
        SkipElsewhere();
        long count = 0;
        var stop = false;
        var id = 0;
        using var ready = new ManualResetEventSlim();
        var burns = new Thread(() => { id = (int)WindowsInterop.GetCurrentThreadId(); ready.Set(); while (!Volatile.Read(ref stop)) Interlocked.Increment(ref count); }) { IsBackground = true };
        burns.Start();
        ready.Wait();
        using ManualResetEvent stopLoop = new(true), stopWatch = new(false);
        var handle = WindowsInterop.OpenThread(WindowsInterop.ThreadSuspendResume, 0, (uint)id);
        var sampler = (NativeSampler*)NativeMemory.AllocZeroed((nuint)sizeof(NativeSampler));
        sampler->Stop = stopLoop.SafeWaitHandle.DangerousGetHandle();
        sampler->WatchStop = stopWatch.SafeWaitHandle.DangerousGetHandle();
        sampler->Stopping = 1;
        // As the loop leaves it when it is stuck: suspended, and held.
        Assert.Equal(0u, SuspendThread(handle));
        sampler->Holds = 1;
        Volatile.Write(ref sampler->Held, handle);
        var watch = new Thread(() => WindowsInterop.dpp_sampler_watch(sampler, 20)) { IsBackground = true };
        watch.Start();
        for (var clock = Stopwatch.StartNew(); Volatile.Read(ref sampler->Rescued) == 0 && clock.ElapsedMilliseconds < 10_000;) Thread.Sleep(5);
        var rescued = Volatile.Read(ref sampler->Rescued);
        if (rescued == 0) ResumeThread(handle);
        var before = Interlocked.Read(ref count);
        for (var clock = Stopwatch.StartNew(); Interlocked.Read(ref count) == before && clock.ElapsedMilliseconds < 10_000;) Thread.Sleep(5);
        Assert.NotEqual(before, Interlocked.Read(ref count));
        stopWatch.Set();
        Assert.True(watch.Join(10_000), "the watcher goes on");
        Volatile.Write(ref stop, true);
        burns.Join();
        WindowsInterop.CloseHandle(handle);
        NativeMemory.Free(sampler);
        Assert.Equal(1UL, rescued);
    }

    private static unsafe NativeSampler* s_stopped;
    private static int s_tries;

    // In the place of LdrLockLoaderLock: says that the lock is taken, so no thread is suspended, and stops the loop.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int StopAtTheFirst(uint flags, uint* disposition, ulong* cookie)
    {
        Interlocked.Increment(ref s_tries);
        Volatile.Write(ref s_stopped->Stopping, 1);
        return -1;
    }

    [Fact]
    public unsafe void The_loop_goes_to_no_other_thread_once_it_is_told_to_stop()
    {
        SkipElsewhere();
        var burns = Enumerable.Range(0, 8).Select(_ => new Spinner(wait: false)).ToArray();
        using ManualResetEvent stop = new(false), data = new(false);
        var sampler = (NativeSampler*)NativeMemory.AllocZeroed((nuint)sizeof(NativeSampler));
        var slots = (NativeSlot*)NativeMemory.AllocZeroed((nuint)burns.Length, (nuint)sizeof(NativeSlot));
        for (var i = 0; i < burns.Length; i++)
            slots[i] = new NativeSlot
            {
                Tid = (uint)burns[i].Id, State = NativeSlot.Live,
                Thread = WindowsInterop.OpenThread(WindowsInterop.ThreadSuspendResume | WindowsInterop.ThreadGetContext | WindowsInterop.ThreadQueryLimitedInformation, 0, (uint)burns[i].Id),
            };
        sampler->Slots = slots;
        sampler->SlotCount = (uint)burns.Length;
        sampler->Stop = stop.SafeWaitHandle.DangerousGetHandle();
        sampler->Data = data.SafeWaitHandle.DangerousGetHandle();
        sampler->Timer = WindowsInterop.HighResolutionTimer();
        sampler->RingSize = 1 << 20;
        sampler->Ring = (byte*)NativeMemory.AlignedAlloc(1 << 20, 16);
        sampler->MaxStack = 1024;
        sampler->Processors = (uint)Environment.ProcessorCount;
        sampler->CyclesPerMillisecond = 3_000_000;
        sampler->Period = 10_000;
        sampler->LockLoader = (nint)(delegate* unmanaged[Stdcall]<uint, uint*, ulong*, int>)&StopAtTheFirst;
        s_stopped = sampler;
        s_tries = 0;
        var loop = new Thread(() => WindowsInterop.dpp_sampler_run(sampler)) { IsBackground = true };
        loop.Start();
        for (var clock = Stopwatch.StartNew(); Volatile.Read(ref s_tries) == 0 && clock.ElapsedMilliseconds < 10_000;) Thread.Sleep(5);
        Thread.Sleep(200); // the rest of the round, and many more, if it went on
        stop.Set();
        Assert.True(loop.Join(10_000), "the loop goes on");
        foreach (var b in burns) b.End();
        for (var i = 0; i < burns.Length; i++) WindowsInterop.CloseHandle(slots[i].Thread);
        WindowsInterop.CloseHandle(sampler->Timer);
        NativeMemory.AlignedFree(sampler->Ring);
        NativeMemory.Free(slots);
        NativeMemory.Free(sampler);
        Assert.Equal(1, s_tries);
    }

    [Fact]
    public void Time_in_which_no_thread_may_be_stopped_is_not_given_to_what_runs_after_it()
    {
        SkipElsewhere();
        using var source = new WindowsCpuSource(1_000_000);
        source.Start();
        source.OpenWindow(Stopwatch.GetTimestamp());
        var id = 0;
        var works = new Thread(() =>
        {
            id = (int)WindowsInterop.GetCurrentThreadId();
            Assert.Equal(0, LdrLockLoaderLock(0, out _, out var cookie)); // as while a library is loaded
            For(500);
            LdrUnlockLoaderLock(0, cookie);
            For(100);
        });
        works.Start();
        works.Join();
        source.CloseWindow(Stopwatch.GetTimestamp());
        var mine = source.Stop().Stacks.Where(s => s.Tid == id).ToList();
        var unknown = mine.Where(s => s.Stack[0] == SampleSet.WithoutSampleFrame).Sum(s => s.Value) / 1e6;
        var known = mine.Sum(s => s.Value) / 1e6 - unknown;
        Assert.InRange(unknown, 350, 650);
        Assert.InRange(known, 20, 200); // before the fix nearly all of the 600 ms

        static void For(int milliseconds) { for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < milliseconds;) { } }
    }

    [Fact]
    public void A_Windows_without_the_timer_is_refused_at_the_start()
    {
        SkipElsewhere();
        var watches = ProfilerThreads.WatchCount;
        var e = Assert.Throws<ProfilerUnavailableException>(() => NativeRecording.Start(new WindowsCpuSource(1_000_000) { WithoutTimer = true }));
        Assert.Contains("1803", e.Message);
        Assert.Equal(watches, ProfilerThreads.WatchCount);
    }

    [Fact]
    public void A_function_is_found_in_whichever_library_has_it()
    {
        SkipElsewhere();
        Assert.NotEqual(0, WindowsInterop.Export("GetThreadDescription", "KernelBase.dll")); // where Windows Server 2016 has it
        Assert.NotEqual(0, WindowsInterop.Export("GetThreadDescription", "no-such-library.dll", "KernelBase.dll"));
        Assert.Equal(0, WindowsInterop.Export("NoSuchFunction", "kernel32.dll", "KernelBase.dll"));
    }

    [Fact]
    public void A_failure_of_the_reader_fails_the_recording_and_not_the_app()
    {
        SkipElsewhere();
        using var source = new WindowsCpuSource(1_000_000, () => throw new FormatException("(test)"));
        source.Start();
        source.OpenWindow(Stopwatch.GetTimestamp());
        Thread.Sleep(100);
        source.CloseWindow(Stopwatch.GetTimestamp());
        Assert.Contains("(test)", Assert.Throws<InvalidOperationException>(() => source.Stop()).Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public unsafe void What_happens_after_the_end_is_not_the_recording_s_while_the_reader_is_busy(bool largeStack)
    {
        SkipElsewhere();
        using ManualResetEventSlim work = new(false), busy = new(false), go = new(false);
        var hold = false;
        var stop = false;
        var id = 0;
        var worker = new Thread(() =>
        {
            id = (int)WindowsInterop.GetCurrentThreadId();
            work.Wait();
            if (largeStack) BurnWithALargeStack(ref stop);
            else while (!Volatile.Read(ref stop)) { }
        }) { IsBackground = true };
        worker.Start();
        using var burns = new Spinner(wait: false); // has the samples that the reader is busy with
        using var source = new WindowsCpuSource(1_000_000);
        source.RecordHook = _ =>
        {
            if (!Volatile.Read(ref hold)) return;
            busy.Set();
            go.Wait();
        };
        source.Start();
        source.OpenWindow(Stopwatch.GetTimestamp());
        Thread.Sleep(300); // the worker waits: it could have used all of this time
        Volatile.Write(ref hold, true);
        Assert.True(busy.Wait(10_000));
        var lost = source.Counters().Lost;
        var close = new Thread(() => source.CloseWindow(Stopwatch.GetTimestamp()));
        close.Start();
        var closed = close.Join(5_000); // it does not wait for the reader
        work.Set();
        Thread.Sleep(largeStack ? 1000 : 120);
        Volatile.Write(ref hold, false);
        go.Set();
        close.Join();
        var set = source.Stop();
        Volatile.Write(ref stop, true);
        worker.Join();
        burns.End();
        Assert.True(closed, "the end of the window waited for the reader");
        Assert.InRange(set.Stacks.Where(s => s.Tid == id).Sum(s => s.Value) / 1e6, 0, 10);
        Assert.Equal((long)lost, set.Lost);
        NativeRecording.CheckLoss(ProfileKind.Cpu, set, "CPU samples");
    }

    [Fact]
    public void What_happens_after_the_end_is_not_the_recording_s_while_the_reader_changes_the_list()
    {
        SkipElsewhere();
        using ManualResetEventSlim work = new(false), busy = new(false), go = new(false);
        var (hold, stop, id) = (false, false, 0);
        var worker = new Thread(() =>
        {
            id = (int)WindowsInterop.GetCurrentThreadId();
            work.Wait();
            while (!Volatile.Read(ref stop)) { }
        }) { IsBackground = true };
        worker.Start();
        using var source = new WindowsCpuSource(1_000_000);
        source.ListHook = () =>
        {
            if (!Volatile.Read(ref hold)) return;
            busy.Set();
            go.Wait();
        };
        source.Start();
        source.OpenWindow(Stopwatch.GetTimestamp());
        Thread.Sleep(300);
        Volatile.Write(ref hold, true);
        Assert.True(busy.Wait(10_000));
        var close = new Thread(() => source.CloseWindow(Stopwatch.GetTimestamp()));
        close.Start();
        var closed = close.Join(5_000);
        work.Set();
        Thread.Sleep(120);
        Volatile.Write(ref hold, false);
        go.Set();
        close.Join();
        var set = source.Stop();
        Volatile.Write(ref stop, true);
        worker.Join();
        Assert.True(closed, "the end of the window waited for the reader");
        Assert.InRange(set.Stacks.Where(s => s.Tid == id).Sum(s => s.Value) / 1e6, 0, 10);
    }

    [Fact]
    public void The_recording_begins_when_the_reader_is_ready_and_not_when_it_is_asked()
    {
        SkipElsewhere();
        using var burns = new Spinner(wait: false);
        using ManualResetEventSlim busy = new(false), go = new(false);
        var hold = false;
        using var source = new WindowsCpuSource(1_000_000);
        // Before the window no sample is taken, so the reader stands still in the change of the list.
        source.ListHook = () =>
        {
            if (!Volatile.Read(ref hold)) return;
            busy.Set();
            go.Wait();
        };
        source.Start();
        Volatile.Write(ref hold, true);
        Assert.True(busy.Wait(10_000));
        long start = 0;
        var asked = Stopwatch.GetTimestamp();
        var open = new Thread(() => start = source.OpenWindow(asked));
        open.Start();
        Thread.Sleep(200);
        Volatile.Write(ref hold, false);
        go.Set();
        open.Join();
        Thread.Sleep(200);
        var end = Stopwatch.GetTimestamp();
        source.CloseWindow(end);
        var set = source.Stop();
        burns.End();
        Assert.True(Stopwatch.GetElapsedTime(asked, start).TotalMilliseconds >= 190);
        var share = set.Stacks.Where(s => s.Tid == burns.Id).Sum(s => s.Value) / Stopwatch.GetElapsedTime(start, end).TotalNanoseconds;
        Assert.InRange(share, 0.5, 1.05); // it used a core all the time, if it had one
    }

    [Fact]
    public void A_thread_that_works_only_after_the_end_has_no_time_when_the_end_takes_long()
    {
        SkipElsewhere();
        using var waits = new Waiter();
        using var burns = new Spinner(wait: false);
        using var source = new WindowsCpuSource(1_000_000);
        // As when the thread that closes the window loses its core, once it has read the process's time.
        source.CloseHook = () =>
        {
            waits.Work(100);
            var late = new Thread(() => { for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 100;) { } }); // and a new one
            late.Start();
            late.Join();
        };
        source.Start();
        source.OpenWindow(Stopwatch.GetTimestamp());
        var clock = Stopwatch.StartNew();
        Thread.Sleep(300);
        var most = clock.Elapsed.TotalMilliseconds;
        source.CloseWindow(Stopwatch.GetTimestamp());
        var set = source.Stop();
        burns.End();
        Assert.InRange(set.Stacks.Where(s => s.Tid == waits.Id).Sum(s => s.Value) / 1e6, 0, 10);
        Assert.InRange(set.Stacks.Where(s => s.Tid == burns.Id).Sum(s => s.Value) / 1e6, 150, most + 5); // and the other keeps its own
        Assert.InRange(set.Stacks.Where(s => s.Tid == 0).Sum(s => s.Value) / 1e6, 0, 50); // nor is it time that no list had
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_end_that_was_held_up_degrades_only_when_the_app_worked_meanwhile(bool worked)
    {
        SkipElsewhere();
        using var waits = new Waiter();
        using var burns = new Spinner(wait: false);
        using var source = new WindowsCpuSource(1_000_000);
        source.EndHook = () => { if (worked) waits.Work(200); else Thread.Sleep(200); };
        source.Start();
        var start = source.OpenWindow(Stopwatch.GetTimestamp());
        Thread.Sleep(500);
        var end = source.CloseWindow(Stopwatch.GetTimestamp());
        var set = source.Stop();
        burns.End();
        // What the thread that went on used after the end is not in it.
        Assert.InRange(set.Stacks.Where(s => s.Tid == burns.Id).Sum(s => s.Value) / 1e6, 200, Stopwatch.GetElapsedTime(start, end).TotalMilliseconds + 5);
        if (worked) Assert.Contains(set.Notes, n => n.Message.Contains("held up"));
        Assert.True(worked == set.Notes.Any(n => n is { Kind: QualityIssueKind.ThreadsNotSampled, Degrades: true }),
            string.Join("; ", set.Notes.Select(n => n.Message)) + "; by thread, ms: " + string.Join(", ", set.Stacks.GroupBy(s => s.Tid).Select(g => $"{g.Key}: {g.Sum(s => s.Value) / 1e6:0}")) + $"; spinner {burns.Id}, waiter {waits.Id}");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)] // and a thread that waited until then works meanwhile,
    [InlineData(500)] // also for longer than the recording was
    public void Time_of_a_thread_that_no_list_had_stays_when_the_end_takes_long(int late)
    {
        SkipElsewhere();
        using var waits = new Waiter();
        using var burns = new Spinner(wait: false);
        using var source = new WindowsCpuSource(1_000_000);
        source.EndHook = () => Thread.Sleep(150); // held up on both sides of the look at the process's time
        source.CloseHook = () => { Thread.Sleep(150); if (late > 0) waits.Work(late); }; // as when the thread that closes the window loses its core
        source.Start();
        source.OpenWindow(Stopwatch.GetTimestamp());
        source.FailingLists = int.MaxValue;
        Thread.Sleep(50); // a list that had begun
        var unlisted = new Thread(() => { for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 80;) { } });
        unlisted.Start();
        unlisted.Join();
        Thread.Sleep(100);
        source.CloseWindow(Stopwatch.GetTimestamp());
        var set = source.Stop();
        burns.End();
        // It can have lost its core for some of the 80 ms, but not for most. What the burning thread used in the 150 ms before the
        // look at the process comes off only when it had a core all the time; else some of it stays here.
        Assert.InRange(set.Stacks.Where(s => s.Tid == 0).Sum(s => s.Value) / 1e6, 40, 270);
        Assert.Contains(set.Notes, n => n.Kind == QualityIssueKind.ThreadsNotSampled);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 500)] // a thread that waited until then works once the process's time and the clock were read,
    [InlineData(true, 500)] // or between the two
    public void Time_of_a_thread_that_no_list_had_is_all_there_whenever_the_end_is_held_up(bool betweenReads, int late)
    {
        SkipElsewhere();
        using var waits = new Waiter();
        using var source = new WindowsCpuSource(1_000_000);
        var hold = () => { if (late > 0) waits.Work(late); };
        if (betweenReads) source.ReadHook = hold; else source.CloseHook = hold;
        source.Start();
        source.OpenWindow(Stopwatch.GetTimestamp());
        source.FailingLists = int.MaxValue;
        Thread.Sleep(50); // a list that had begun
        var unlisted = new Thread(() => { for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 80;) { } });
        unlisted.Start();
        unlisted.Join();
        Thread.Sleep(100);
        source.CloseWindow(Stopwatch.GetTimestamp());
        var set = source.Stop();
        // No other thread works, so this is that thread's time alone. It can have lost its core for some of the 80 ms.
        Assert.InRange(set.Stacks.Where(s => s.Tid == 0).Sum(s => s.Value) / 1e6, 40, 120);
        Assert.Contains(set.Notes, n => n.Kind == QualityIssueKind.ThreadsNotSampled);
    }

    [LibraryImport("ntdll")] private static partial int LdrLockLoaderLock(uint flags, out uint disposition, out nuint cookie);
    [LibraryImport("ntdll")] private static partial int LdrUnlockLoaderLock(uint flags, nuint cookie);
    [LibraryImport("kernel32")] private static partial uint SuspendThread(nint thread);
    [LibraryImport("kernel32")] private static partial uint ResumeThread(nint thread);

    private static double CpuMilliseconds(nint thread)
    {
        Assert.NotEqual(0, GetThreadTimes(thread, out _, out _, out var kernel, out var user));
        return (kernel + user) / 10_000.0;
    }

    [LibraryImport("kernel32")]
    private static partial int GetThreadTimes(nint thread, out long created, out long ended, out long kernel, out long user);
}
