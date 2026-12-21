using System.Runtime.InteropServices;
using DotNetPprof.Native.Symbols;

namespace DotNetPprof.Tests;

/// <summary>
/// The ELF files that hold generated code for -disasm: read back with the ELF reader, and with objdump where it is
/// installed. The code is a buffer of this process (read with process_vm_readv, Linux).
/// </summary>
public sealed unsafe class CodeDumpTests : IDisposable
{
    private const int Size = 3 * 4096;
    private readonly byte* _code = (byte*)NativeMemory.AlignedAlloc(Size, 4096);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dotnet-pprof-tests-" + Guid.NewGuid().ToString("N"));
    private ulong Base => (ulong)_code;

    public CodeDumpTests()
    {
        var span = new Span<byte>(_code, Size);
        for (var i = 0; i < Size; i++) span[i] = (byte)(i * 7 + 3);
        // x86-64 at +0x100: push rbp; mov rbp, rsp; dec rdi; jnz -5; pop rbp; ret
        new byte[] { 0x55, 0x48, 0x89, 0xE5, 0x48, 0xFF, 0xCF, 0x75, 0xFB, 0x5D, 0xC3 }.CopyTo(span[0x100..]);
    }

    public void Dispose()
    {
        NativeMemory.AlignedFree(_code);
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static void SkipOffLinux()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "reads memory with process_vm_readv (Linux)");
        // A sandbox or seccomp profile can refuse it (EPERM): what is tested cannot run there.
        var errno = Native.Sampling.Linux.LinuxInterop.ReadMemoryErrno;
        Assert.SkipWhen(errno != 0, $"process_vm_readv is refused here (errno {errno})");
    }

    private (string Path, ulong Start, ulong Limit, ulong Offset) Write() =>
        CodeDump.Write(_dir, "memfd:test (deleted)", [new(Base + 0x100, Base + 0x10B, "hot_block"), new(Base + 0x1010, Base + 0x1020, "Ns.Type.Method")],
            (Base, Base + Size))!.Value;

    [Fact]
    public void The_file_has_the_code_at_its_runtime_address_and_a_symbol_per_function()
    {
        SkipOffLinux();
        var (path, start, limit, offset) = Write();
        // Whole pages around the functions, inside the mapping.
        Assert.Equal(Base, start);
        Assert.Equal(Base + 0x2000, limit);
        Assert.Equal(0UL, offset % 4096);
        Assert.Matches("^memfd_test[_a-z]*-" + Base.ToString("x") + @"\.elf$", Path.GetFileName(path));

        var elf = ElfFile.TryRead(path)!;
        Assert.True(elf.HasFullSymbols);
        var (segmentOffset, vaddr, size) = Assert.Single(elf.LoadSegments);
        Assert.Equal((offset, start, limit - start), (segmentOffset, vaddr, size));
        // The profile's mapping (start, limit, offset) gives the symbol address = the runtime address.
        Assert.True(elf.TryToSymbolAddress(Base + 0x105, start, offset, out var symbolAddress));
        Assert.Equal(Base + 0x105, symbolAddress);
        Assert.True(elf.Symbols.TryFind(Base + 0x105, out var name, out var symbolStart, out var symbolEnd));
        Assert.Equal(("hot_block", Base + 0x100, Base + 0x10B), (name, symbolStart, symbolEnd));
        Assert.True(elf.Symbols.TryFind(Base + 0x101F, out name, out _));
        Assert.Equal("Ns.Type.Method", name);

        var text = elf.ReadSection(".text");
        Assert.Equal(new ReadOnlySpan<byte>(_code, (int)(limit - start)).ToArray(), text);
    }

    [Fact]
    public void Objdump_disassembles_the_function()
    {
        SkipOffLinux();
        Assert.SkipUnless(RuntimeInformation.ProcessArchitecture == Architecture.X64, "the test code is x86-64");
        var objdump = new[] { "/usr/bin/objdump", "/usr/local/bin/objdump" }.FirstOrDefault(File.Exists);
        Assert.SkipWhen(objdump is null, "objdump is not installed");
        var (path, _, _, _) = Write();
        var start = Base + 0x100;
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(objdump!,
            ["-d", "--no-show-raw-insn", $"--start-address=0x{start:x}", $"--stop-address=0x{start + 11:x}", path])
            { RedirectStandardOutput = true })!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.Contains("<hot_block>:", output);
        Assert.Contains("push", output);
        Assert.Matches(@"dec\s+%rdi", output);
        Assert.Contains("ret", output);
    }

    [Fact]
    public void Unreadable_memory_gives_no_file()
    {
        SkipOffLinux();
        Assert.Null(CodeDump.Write(_dir, "x", [new(0x1000, 0x1010, "f")], (0x1000, 0x2000)));
    }
}
