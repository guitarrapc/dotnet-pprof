using System.Buffers.Binary;
using System.Runtime.InteropServices;
using DotNetPprof.Native.Symbols;

namespace DotNetPprof.Tests;

/// <summary>
/// The call and stub decoders that put back frames the frame-pointer walk skips. They read memory of this
/// process (process_vm_readv, Linux), so the instructions are written into a buffer here and decoded in place,
/// for both architectures whatever the machine running the tests.
/// </summary>
public sealed unsafe class DecoderTests : IDisposable
{
    private readonly byte* _code = (byte*)NativeMemory.AlignedAlloc(8192, 4096);
    private ulong Base => (ulong)_code;

    public DecoderTests() => new Span<byte>(_code, 8192).Clear();
    public void Dispose() => NativeMemory.AlignedFree(_code);

    private static void SkipOffLinux()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "reads memory with process_vm_readv (Linux)");
        // A sandbox or seccomp profile can refuse it (EPERM): what is tested cannot run there.
        var errno = Native.Sampling.Linux.LinuxInterop.ReadMemoryErrno;
        Assert.SkipWhen(errno != 0, $"process_vm_readv is refused here (errno {errno})");
    }

    private void Bytes(int offset, params byte[] bytes) => bytes.CopyTo(new Span<byte>(_code + offset, bytes.Length));
    private void UInt32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(_code + offset, 4), value);
    private void Int32(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(new Span<byte>(_code + offset, 4), value);
    private void Pointer(int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(new Span<byte>(_code + offset, 8), value);

    // ---- x64

    [Fact]
    public void X64_call_rel32()
    {
        SkipOffLinux();
        Bytes(0x100, 0x90, 0xE8); // nop; call rel32
        Int32(0x102, 0x300 - 0x106);
        Assert.Equal(Base + 0x300, LinuxSymbolizer.X64CallTarget(Base + 0x106));
    }

    [Fact]
    public void X64_call_through_an_indirection_cell()
    {
        SkipOffLinux();
        Bytes(0x100, 0xFF, 0x15); // call [rip+disp32]
        Int32(0x102, 0x800 - 0x106);
        Pointer(0x800, 0x7f00_1234_5678);
        Assert.Equal(0x7f00_1234_5678UL, LinuxSymbolizer.X64CallTarget(Base + 0x106));
    }

    [Fact]
    public void X64_other_instructions_are_no_call()
    {
        SkipOffLinux();
        Bytes(0x100, 0x48, 0x89, 0xC7, 0x48, 0x89, 0xC6); // mov rdi, rax; mov rsi, rax
        Assert.Null(LinuxSymbolizer.X64CallTarget(Base + 0x106));
    }

    [Fact]
    public void X64_fixup_precode_jumps_through_its_cell()
    {
        SkipOffLinux();
        Bytes(0x200, 0xFF, 0x25); // jmp [rip+disp32]
        Int32(0x202, 0x900 - 0x206);
        Pointer(0x900, 0x1111_2222);
        Assert.Equal(0x1111_2222UL, LinuxSymbolizer.X64StubTarget(Base + 0x200));
    }

    [Fact]
    public void X64_stub_precode_finds_the_jump_after_the_load()
    {
        SkipOffLinux();
        Bytes(0x200, 0x4C, 0x8B, 0x15, 0, 0, 0, 0); // mov r10, [rip+x]
        Bytes(0x207, 0xFF, 0x25);                   // jmp [rip+disp32]
        Int32(0x209, 0x900 - 0x20D);
        Pointer(0x900, 0x3333_4444);
        Assert.Equal(0x3333_4444UL, LinuxSymbolizer.X64StubTarget(Base + 0x200));
    }

    // ---- arm64

    private static uint Movz(int rd, ushort imm, int hw) => 0xD2800000u | (uint)hw << 21 | (uint)imm << 5 | (uint)rd;
    private static uint Movk(int rd, ushort imm, int hw) => 0xF2800000u | (uint)hw << 21 | (uint)imm << 5 | (uint)rd;
    private static uint LdrImm(int rt, int rn, int imm12) => 0xF9400000u | (uint)imm12 << 10 | (uint)rn << 5 | (uint)rt;
    private static uint Blr(int rn) => 0xD63F0000u | (uint)rn << 5;
    private static uint Br(int rn) => 0xD61F0000u | (uint)rn << 5;

    [Fact]
    public void Arm64_bl()
    {
        SkipOffLinux();
        UInt32(0x100, 0x94000000u | (uint)((0x400 - 0x100) / 4));        // bl +0x300
        Assert.Equal(Base + 0x400, Arm64.CallTarget(Base + 0x104));
        UInt32(0x500, 0x94000000u | (unchecked((uint)(-(0x500 - 0x100) / 4)) & 0x03FFFFFF)); // bl backwards
        Assert.Equal(Base + 0x100, Arm64.CallTarget(Base + 0x504));
    }

    [Fact]
    public void Arm64_blr_after_movz_movk_and_ldr()
    {
        SkipOffLinux();
        var cell = Base + 0x1000;
        Pointer(0x1000, 0x0000_7f12_3456_7890);
        var at = 0x100;
        foreach (var insn in new[]
                 {
                     Movz(16, (ushort)cell, 0), Movk(16, (ushort)(cell >> 16), 1),
                     Movk(16, (ushort)(cell >> 32), 2), Movk(16, (ushort)(cell >> 48), 3),
                     LdrImm(16, 16, 0), Blr(16),
                 })
        {
            UInt32(at, insn);
            at += 4;
        }
        Assert.Equal(0x0000_7f12_3456_7890UL, Arm64.CallTarget(Base + (ulong)at));
    }

    [Fact]
    public void Arm64_blr_after_adrp_add_and_ldr()
    {
        SkipOffLinux();
        var pc = Base + 0x100;
        var cell = Base + 0x1008;
        Pointer(0x1008, 0xABCD_0000);
        var pages = (long)((cell & ~0xFFFUL) - (pc & ~0xFFFUL)) >> 12;
        var adrp = 0x90000000u | (uint)(pages & 3) << 29 | (uint)((pages >> 2) & 0x7FFFF) << 5 | 9u; // adrp x9
        UInt32(0x100, adrp);
        UInt32(0x104, 0x91000000u | (uint)(cell & 0xFFF) << 10 | 9u << 5 | 9u); // add x9, x9, #lo12
        UInt32(0x108, LdrImm(9, 9, 0));
        UInt32(0x10C, Blr(9));
        Assert.Equal(0xABCD_0000UL, Arm64.CallTarget(Base + 0x110));
    }

    [Fact]
    public void Arm64_blr_after_ldr_literal()
    {
        SkipOffLinux();
        Pointer(0x180, 0x5555_6666);
        UInt32(0x100, 0x58000000u | (uint)((0x180 - 0x100) / 4) << 5 | 3u); // ldr x3, literal
        UInt32(0x104, Blr(3));
        Assert.Equal(0x5555_6666UL, Arm64.CallTarget(Base + 0x108));
    }

    [Fact]
    public void Arm64_unknown_register_value_is_no_target()
    {
        SkipOffLinux();
        UInt32(0x100, 0x8B020020u); // add x0, x1, x2: x0 unknown
        UInt32(0x104, Blr(0));
        Assert.Null(Arm64.CallTarget(Base + 0x108));
    }

    [Fact]
    public void Arm64_precode_stub_loads_then_branches()
    {
        SkipOffLinux();
        Pointer(0x210, 0x7777_8888);
        UInt32(0x200, 0x58000000u | (uint)((0x210 - 0x200) / 4) << 5 | 11u); // ldr x11, [pc, #16]
        UInt32(0x204, Br(11));
        Assert.Equal(0x7777_8888UL, Arm64.StubTarget(Base + 0x200));
    }

    [Fact]
    public void Arm64_call_counting_stub_is_not_followed()
    {
        SkipOffLinux();
        UInt32(0x200, 0x54000001u); // b.ne
        UInt32(0x204, Br(11));
        Assert.Null(Arm64.StubTarget(Base + 0x200));
    }
}
