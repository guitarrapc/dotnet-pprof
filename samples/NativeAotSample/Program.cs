using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DotNetPprof;

// The same Pprof.Start as under JIT. Under NativeAOT the CPU profile is sampled by the OS (Linux perf_event),
// so AOT-compiled code, code generated at run time (here: two blocks of x86-64 code in memfd, like a JIT of
// the app) and native libraries all show up.
//
//   dotnet publish -c Release -r linux-x64 && ./bin/Release/net10.0/linux-x64/publish/NativeAotSample
//   go tool pprof -top out/cpu.pb.gz     (the OS sampler: CPU time of every kind of code)
//   go tool pprof -top out/wall.pb.gz    (the runtime's SampleProfiler: also time spent waiting)
//   go tool pprof -top out/block.pb.gz   (with --block: where threads block, and for how long)
// Made before the profile, so its memory is still mapped when the profile is written and its code can be saved.
using var code = GeneratedCode.IsAvailable ? new GeneratedCode() : null;
using var profile = Pprof.Start(new()
{
    Cpu = "out/cpu.pb.gz",
    Wall = "out/wall.pb.gz",
    // The code generated below has no file: save it, so pprof -disasm can show its instructions.
    CodeDirectory = "out/code",
    // Off-CPU time (where threads block): needs kernel.perf_event_paranoid 1 or lower.
    Block = args.Contains("--block") ? "out/block.pb.gz" : null,
});

Console.WriteLine($"primes: {Work.Primes(400)}");
Console.WriteLine($"hash rounds: {Work.Hash(300)}");
// Threads that start after the profile: the sampler finds them within 100 ms.
var workers = Enumerable.Range(0, 2).Select(_ => new Thread(() => Work.Primes(300)) { Name = "worker" }).ToList();
var sleeper = new Thread(() => Work.Wait(300)) { Name = "sleeper" };
sleeper.Start();
workers.ForEach(t => t.Start());
workers.ForEach(t => t.Join());
sleeper.Join();
Console.WriteLine($"lock count: {Work.Contend(4, 300)}");
Console.WriteLine("workers: done");
if (code is not null)
{
    // One block is registered and gets its name; the other one stays "[memfd:sample-jit]" with its address.
    NativeCode.Register(code.Named, GeneratedCode.BlockSize, "jit_block_hot");
    code.Run(code.Named, milliseconds: 400);
    code.Run(code.Unnamed, milliseconds: 200);
    Console.WriteLine("generated code: ran two memfd blocks");
}
else
{
    Console.WriteLine($"generated code: skipped on {RuntimeInformation.ProcessArchitecture}");
}

// Environment.Exit skips Dispose; the session still writes the file on ProcessExit.
if (args.Contains("--exit")) Environment.Exit(3);

static class Work
{
    public static int Primes(int milliseconds)
    {
        var end = Environment.TickCount64 + milliseconds;
        var count = 0;
        for (var n = 2; Environment.TickCount64 < end; n++)
            if (IsPrime(n)) count++;
        return count;
    }

    private static bool IsPrime(int n)
    {
        for (var d = 2; d * d <= n; d++)
            if (n % d == 0) return false;
        return true;
    }

    private static readonly Lock Gate = new();

    // Threads that wait for one lock: in the block profile, at the lock.
    public static long Contend(int threads, int milliseconds)
    {
        long n = 0;
        var end = Environment.TickCount64 + milliseconds;
        var all = Enumerable.Range(0, threads).Select(_ => new Thread(() =>
        {
            while (Environment.TickCount64 < end)
                lock (Gate) { n++; Thread.Sleep(1); } // holds the lock while it sleeps: the others block
        }) { Name = "contender" }).ToList();
        all.ForEach(t => t.Start());
        all.ForEach(t => t.Join());
        return n;
    }

    // Waits without using the CPU: in the wall profile, not in the CPU profile.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Wait(int milliseconds) => Thread.Sleep(milliseconds);

    public static int Hash(int milliseconds)
    {
        var data = new byte[4096];
        var end = Environment.TickCount64 + milliseconds;
        var n = 0;
        while (Environment.TickCount64 < end)
        {
            SHA256.HashData(data); // OpenSSL: native code the runtime's sampler would not see
            n++;
        }
        return n;
    }
}

/// <summary>
/// Machine code written at run time into a memfd and mapped executable, as a dynamic recompiler does
/// (written through a read-write mapping, run through a read-execute one). Each block keeps a frame
/// pointer (x64: push rbp; mov rbp, rsp, arm64: stp x29, x30) so the sampler can walk back to the C# caller.
/// </summary>
sealed unsafe partial class GeneratedCode : IDisposable
{
    public const int BlockSize = 64;
    private const int Size = 4096;

    // void spin(long n)
    private static readonly byte[] Spin = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
        ? Arm64Code(
            0xA9BF7BFD,  // stp x29, x30, [sp, #-16]!
            0x910003FD,  // mov x29, sp
            0xF1000400,  // loop: subs x0, x0, #1
            0x54FFFFE1,  // b.ne loop
            0xA8C17BFD,  // ldp x29, x30, [sp], #16
            0xD65F03C0)  // ret
        : [0x55, 0x48, 0x89, 0xE5, 0x48, 0xFF, 0xCF, 0x75, 0xFB, 0x5D, 0xC3]; // push rbp; mov rbp, rsp; loop: dec rdi; jnz loop; pop rbp; ret

    private static byte[] Arm64Code(params uint[] instructions) =>
        instructions.SelectMany(BitConverter.GetBytes).ToArray();

    private readonly int _fd;
    private readonly byte* _rw;
    private readonly byte* _rx;

    public static bool IsAvailable => RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    public GeneratedCode()
    {
        _fd = MemfdCreate("sample-jit", 0);
        if (_fd < 0 || Ftruncate(_fd, Size) != 0) throw new InvalidOperationException("memfd_create failed");
        _rw = (byte*)Mmap(null, Size, 0x1 | 0x2, 0x01, _fd, 0); // PROT_READ|PROT_WRITE, MAP_SHARED
        if (_rw == (byte*)-1) throw new InvalidOperationException("mmap failed");
        Spin.CopyTo(new Span<byte>(_rw, Spin.Length));
        Spin.CopyTo(new Span<byte>(_rw + BlockSize, Spin.Length));
        // Mapped executable only after the code is written: on arm64 the kernel makes the instruction cache
        // see the page when it first maps it executable.
        _rx = (byte*)Mmap(null, Size, 0x1 | 0x4, 0x01, _fd, 0); // PROT_READ|PROT_EXEC, MAP_SHARED
        if (_rx == (byte*)-1) throw new InvalidOperationException("mmap failed");
    }

    public nint Named => (nint)_rx;
    public nint Unnamed => (nint)(_rx + BlockSize);

    [MethodImpl(MethodImplOptions.NoInlining)] // stays a frame of its own in the profile
    public void Run(nint block, int milliseconds)
    {
        var spin = (delegate* unmanaged<long, void>)block;
        var end = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < end) spin(10_000_000);
    }

    public void Dispose()
    {
        Munmap(_rw, Size);
        Munmap(_rx, Size);
        Close(_fd);
    }

    [LibraryImport("libc", EntryPoint = "memfd_create", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int MemfdCreate(string name, uint flags);
    [LibraryImport("libc", EntryPoint = "ftruncate")]
    private static partial int Ftruncate(int fd, long length);
    [LibraryImport("libc", EntryPoint = "mmap")]
    private static partial void* Mmap(void* addr, nuint length, int prot, int flags, int fd, nint offset);
    [LibraryImport("libc", EntryPoint = "munmap")]
    private static partial int Munmap(void* addr, nuint length);
    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int fd);
}
