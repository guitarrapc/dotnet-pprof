using DotNetPprof.Native.Sampling.Linux;

namespace DotNetPprof.Native.Symbols;

/// <summary>
/// Reads which address an arm64 call or stub jumps to, for <see cref="ISymbolizer.CallTarget"/>. .NET code calls
/// with <c>bl label</c>, or loads the target into a register and calls <c>blr xN</c>: the address of the
/// indirection cell is built with movz/movk (JIT code) or adrp/add (ReadyToRun), or read from a literal, then
/// loaded with ldr. A few instructions before the call are run on known register values to get it.
/// </summary>
internal static class Arm64
{
    private const int Window = 8; // instructions looked at before a call, or from the start of a stub

    public static ulong? CallTarget(ulong returnAddress)
    {
        var call = returnAddress - 4;
        if (!Read(call, out var insn)) return null;
        if ((insn & 0xFC000000) == 0x94000000) // bl imm26
            return call + (ulong)(SignExtend(insn & 0x03FFFFFF, 26) * 4);
        if ((insn & 0xFFFFFC1F) != 0xD63F0000) return null; // blr xN
        var reg = (int)((insn >> 5) & 31);
        return Run(call - Window * 4, call, reg);
    }

    /// <summary>A stub ends in <c>br xN</c> after loading xN (precode: ldr x11, [pc, #data]; br x11).</summary>
    public static ulong? StubTarget(ulong stubAddress)
    {
        for (var i = 0; i < Window; i++)
        {
            var pc = stubAddress + (ulong)i * 4;
            if (!Read(pc, out var insn)) return null;
            if ((insn & 0xFFFFFC1F) == 0xD61F0000) // br xN
                return Run(stubAddress, pc, (int)((insn >> 5) & 31));
            if ((insn & 0xFF000010) == 0x54000000) return null; // b.cond: call counting, follow neither way
        }
        return null;
    }

    /// <summary>Runs the instructions in [from, to) and returns the value of <paramref name="reg"/> at <paramref name="to"/>, if known.</summary>
    private static ulong? Run(ulong from, ulong to, int reg)
    {
        var known = new ulong?[32];
        for (var pc = from; pc < to; pc += 4)
        {
            if (!Read(pc, out var insn)) { Array.Clear(known); continue; }
            var rd = (int)(insn & 31);
            var rn = (int)((insn >> 5) & 31);
            if ((insn & 0xFF800000) == 0xD2800000) // movz xd, #imm16, lsl #hw*16
                known[rd] = (ulong)((insn >> 5) & 0xFFFF) << (int)(((insn >> 21) & 3) * 16);
            else if ((insn & 0xFF800000) == 0xF2800000) // movk xd, #imm16, lsl #hw*16
            {
                var shift = (int)(((insn >> 21) & 3) * 16);
                known[rd] = known[rd] is { } v ? (v & ~(0xFFFFUL << shift)) | ((ulong)((insn >> 5) & 0xFFFF) << shift) : null;
            }
            else if ((insn & 0x9F000000) == 0x90000000) // adrp xd, label
            {
                var imm = SignExtend(((insn >> 5) & 0x7FFFF) << 2 | ((insn >> 29) & 3), 21) << 12;
                known[rd] = (pc & ~0xFFFUL) + (ulong)imm;
            }
            else if ((insn & 0xFF800000) == 0x91000000) // add xd, xn, #imm12{, lsl #12}
                known[rd] = rn != 31 && known[rn] is { } v ? v + ((ulong)((insn >> 10) & 0xFFF) << ((insn & (1 << 22)) != 0 ? 12 : 0)) : null;
            else if ((insn & 0xFFC00000) == 0xF9400000) // ldr xt, [xn, #imm12*8]
                known[rd] = rn != 31 && known[rn] is { } v && LinuxSymbolizer.ReadPointer(v + ((ulong)((insn >> 10) & 0xFFF) << 3), out var loaded) ? loaded : null;
            else if ((insn & 0xFF000000) == 0x58000000) // ldr xt, literal
                known[rd] = LinuxSymbolizer.ReadPointer(pc + (ulong)(SignExtend((insn >> 5) & 0x7FFFF, 19) * 4), out var literal) ? literal : null;
            else if ((insn & 0xFFE0FFE0) == 0xAA0003E0) // mov xd, xm (orr xd, xzr, xm)
                known[rd] = known[(insn >> 16) & 31];
            else
                known[rd] = null; // anything else may write xd (bits 0-4 in most encodings)
        }
        return known[reg];
    }

    private static long SignExtend(uint value, int bits) => (long)((ulong)value << (64 - bits)) >> (64 - bits);

    private static bool Read(ulong address, out uint insn)
    {
        Span<byte> b = stackalloc byte[4];
        insn = 0;
        if (!LinuxInterop.TryRead(address, b)) return false;
        insn = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(b);
        return true;
    }
}
