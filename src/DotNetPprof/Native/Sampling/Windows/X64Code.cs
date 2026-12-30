using System.Runtime.CompilerServices;
using System.Buffers.Binary;

namespace DotNetPprof.Native.Sampling.Windows;

/// <summary>Reads x64 machine code as far as <see cref="X64Unwinder"/> needs it: how long an instruction is, and what an epilog does.</summary>
internal static class X64Code
{
    public const int Rsp = 4, Rbp = 5;

    /// <summary>
    /// What frees the frame of a function: the stack pointer becomes <see cref="FromFrame"/> ? rbp : rsp, plus
    /// <see cref="Add"/>, and then these registers are popped, before the return.
    /// </summary>
    public sealed record Frame(bool FromFrame, int Add, byte[] Pops);

    /// <summary>
    /// The epilog that begins at the start of <paramref name="code"/>, up to its return or its jump out, or null. A jump
    /// alone, with nothing freed before it, is not told from one inside the function: it is no epilog here.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Frame? Epilog(ReadOnlySpan<byte> code)
    {
        var fromFrame = false;
        int add = 0, i = 0;
        if (code is [0x48, 0x83, 0xC4, var small, ..]) { add = (sbyte)small; i = 4; }                                                               // add rsp, imm8
        else if (code.Length >= 7 && code is [0x48, 0x81, 0xC4, ..]) { add = BinaryPrimitives.ReadInt32LittleEndian(code[3..]); i = 7; }           // add rsp, imm32
        else if (code is [0x48, 0x8D, 0x65, var near, ..]) { (fromFrame, add) = (true, (sbyte)near); i = 4; }                                       // lea rsp, [rbp + disp8]
        else if (code.Length >= 7 && code is [0x48, 0x8D, 0xA5, ..]) { (fromFrame, add) = (true, BinaryPrimitives.ReadInt32LittleEndian(code[3..])); i = 7; }
        var freed = i > 0;
        Span<byte> pops = stackalloc byte[16];
        var count = 0;
        while (i < code.Length && count < 16)
        {
            if ((code[i] & 0xF8) == 0x58 && code[i] != 0x5C) pops[count++] = (byte)(code[i++] & 7);
            else if (i + 1 < code.Length && code[i] == 0x41 && (code[i + 1] & 0xF8) == 0x58) { pops[count++] = (byte)((code[i + 1] & 7) + 8); i += 2; }
            else break;
        }
        var end = code[i..];
        if (end is [0xC3, ..] or [0xF3, 0xC3, ..] or [0xC2, _, _, ..]) return new Frame(fromFrame, add, pops[..count].ToArray());
        if (!freed && count == 0) return null;
        // A tail call: jmp rel32, or jmp through memory (any address) or a register.
        if (end is [0xE9, _, _, _, _, ..] || (end.Length > 2 && JumpsAway(end)))
            return new Frame(fromFrame, add, pops[..count].ToArray());
        return null;
    }

    /// <summary>A push, or <c>sub rsp</c>: compilers make them at the beginning of a function only.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static bool BeginsFrame(ReadOnlySpan<byte> code) =>
        code is [(>= 0x50 and <= 0x57), ..] or [0x41, (>= 0x50 and <= 0x57), ..] or [0x48, 0x83 or 0x81, 0xEC, ..];

    /// <summary><c>jmp</c> through a register or memory.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static bool JumpsAway(ReadOnlySpan<byte> code)
    {
        var i = code.Length > 0 && (code[0] & 0xF0) == 0x40 ? 1 : 0;
        return code.Length > i + 1 && code[i] == 0xFF && (code[i + 1] & 0x38) == 0x20;
    }

    /// <summary>The length of the instruction at the start of <paramref name="code"/>, 0 when it is none that a compiler makes, or is cut off.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static int Length(ReadOnlySpan<byte> code)
    {
        var length = Told(code);
        return length <= code.Length ? length : 0;
    }

    // The length that the bytes there are tell, also where the end is not among them.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int Told(ReadOnlySpan<byte> code)
    {
        var i = 0;
        bool operand16 = false, wide = false;
        for (; i < code.Length && code[i] is 0x66 or 0xF2 or 0xF3 or 0xF0 or 0x2E or 0x3E or 0x26 or 0x36 or 0x64 or 0x65; i++)
            if (i >= 4) return 0; else operand16 |= code[i] == 0x66;
        if (i < code.Length && (code[i] & 0xF0) == 0x40) wide = (code[i++] & 8) != 0;
        if (i >= code.Length) return 0;
        var op = code[i++];
        var wordOrDword = operand16 ? 2 : 4;
        switch (op)
        {
            case 0xC5: // VEX, 2 bytes: map 0F
                if (i + 1 >= code.Length) return 0;
                op = code[i + 1];
                return op == 0x77 ? Fits(i + 2) : ModRm(code, i + 2, HasByteAfter0F(op) ? 1 : 0);
            case 0xC4: // VEX, 3 bytes
                if (i + 2 >= code.Length) return 0;
                return Map(code[i] & 31, code[i + 2], code, i + 3);
            case 0x62: // EVEX
                if (i + 3 >= code.Length) return 0;
                return Map(code[i] & 7, code[i + 3], code, i + 4);
            case 0x0F:
                if (i >= code.Length) return 0;
                op = code[i++];
                if (op == 0x38) return ModRm(code, i + 1, 0);
                if (op == 0x3A) return ModRm(code, i + 1, 1);
                if (op is >= 0x80 and <= 0x8F) return Fits(i + 4);                                         // jcc rel32
                if (op is 0x05 or 0x06 or 0x07 or 0x08 or 0x09 or 0x0B or (>= 0x30 and <= 0x37) or 0x77 or 0xA0 or 0xA1 or 0xA2 or 0xA8 or 0xA9 or 0xAA or (>= 0xC8 and <= 0xCF)) return Fits(i);
                return ModRm(code, i, HasByteAfter0F(op) ? 1 : 0);
        }
        if (op < 0x40)
            return (op & 7) switch { < 4 => ModRm(code, i, 0), 4 => Fits(i + 1), 5 => Fits(i + wordOrDword), _ => 0 };
        return op switch
        {
            >= 0x50 and <= 0x5F => Fits(i),
            0x63 => ModRm(code, i, 0),
            0x68 => Fits(i + 4),
            0x69 => ModRm(code, i, wordOrDword),
            0x6A => Fits(i + 1),
            0x6B => ModRm(code, i, 1),
            >= 0x70 and <= 0x7F => Fits(i + 1),
            0x80 or 0x83 or 0xC0 or 0xC1 or 0xC6 => ModRm(code, i, 1),
            0x81 or 0xC7 => ModRm(code, i, wordOrDword),
            >= 0x84 and <= 0x8F or >= 0xD0 and <= 0xD3 or >= 0xD8 and <= 0xDF or 0xFE or 0xFF => ModRm(code, i, 0),
            >= 0x90 and <= 0x99 or >= 0x9B and <= 0x9F or >= 0xA4 and <= 0xA7 or >= 0xAA and <= 0xAF => Fits(i),
            >= 0xA0 and <= 0xA3 => Fits(i + 8),
            0xA8 => Fits(i + 1),
            0xA9 => Fits(i + wordOrDword),
            >= 0xB0 and <= 0xB7 => Fits(i + 1),
            >= 0xB8 and <= 0xBF => Fits(i + (wide ? 8 : wordOrDword)),
            0xC2 => Fits(i + 2),
            0xC3 or 0xC9 or 0xCC or 0xF4 or 0xF5 or (>= 0xF8 and <= 0xFD) => Fits(i),
            0xCD or (>= 0xE0 and <= 0xE3) or 0xEB => Fits(i + 1),
            0xE8 or 0xE9 => Fits(i + 4),
            0xF6 => ModRm(code, i, i < code.Length && (code[i] & 0x38) < 0x10 ? 1 : 0),
            0xF7 => ModRm(code, i, i < code.Length && (code[i] & 0x38) < 0x10 ? wordOrDword : 0),
            _ => 0,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int Fits(int length) => length;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int Map(int map, byte op, ReadOnlySpan<byte> code, int at) => map switch
    {
        1 => op == 0x77 ? at : ModRm(code, at, HasByteAfter0F(op) ? 1 : 0),
        2 => ModRm(code, at, 0),
        3 => ModRm(code, at, 1),
        _ => 0,
    };

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool HasByteAfter0F(byte op) => op is (>= 0x70 and <= 0x73) or 0xA4 or 0xAC or 0xBA or 0xC2 or (>= 0xC4 and <= 0xC6);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int ModRm(ReadOnlySpan<byte> code, int at, int immediate)
    {
        if (at >= code.Length) return 0;
        int mode = code[at] >> 6, rm = code[at] & 7, length = at + 1;
        if (mode == 3) return length + immediate;
        if (rm == 4)
        {
            if (length >= code.Length) return 0;
            if (mode == 0 && (code[length] & 7) == 5) length += 4;
            length++;
        }
        else if (mode == 0 && rm == 5) length += 4;
        return length + (mode == 1 ? 1 : mode == 2 ? 4 : 0) + immediate;
    }

    /// <summary>
    /// The frame of a method that never returns (it only throws), from its beginning: pushes and <c>sub rsp</c>. Methods
    /// begin at a multiple of 16, and the instructions from there must come to the address exactly.
    /// </summary>
    /// <param name="bytes">The code before the address and some of it after, if there is any.</param>
    /// <param name="from">The address of the first byte.</param>
    /// <param name="end">Where in it the address is.</param>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static Frame? FrameFromStart(ReadOnlySpan<byte> bytes, ulong from, int end)
    {
        Span<byte> pops = stackalloc byte[8];
        for (var start = end - 1; start > 0; start--)
        {
            // A method begins at a multiple of 16; a funclet right behind a return, a jump or an int3.
            if (((from + (ulong)start) & 15) != 0 && bytes[start - 1] is not (0xC3 or 0xCC)) continue;
            if (!BeginsFrame(bytes[start..])) continue;
            // The JIT pushes in one order: r15 .. r12, rdi, rsi, rbp, rbx, or rbp first.
            int i = start, count = 0, previous = 99;
            var ordered = true;
            while (i < end && count < 8 && bytes[i..] is [>= 0x50 and <= 0x57, ..] or [0x41, >= 0x54 and <= 0x57, ..])
            {
                var extended = bytes[i] == 0x41;
                var register = (bytes[extended ? i + 1 : i] & 7) + (extended ? 8 : 0);
                if (!(register == 5 && count == 0))
                {
                    ordered &= register < previous && register is 3 or 5 or 6 or 7 or >= 12;
                    previous = register;
                }
                pops[7 - count++] = (byte)register;
                i += extended ? 2 : 1;
            }
            // A method that calls has room for the arguments of the callee, and the stack is aligned then. (The code can end
            // in the middle of an instruction: at the end of its memory, or what looked like the beginning was none.)
            int allocated;
            if (bytes[i..] is [0x48, 0x83, 0xEC, var small, ..]) allocated = (sbyte)small;
            else if (bytes[i..] is [0x48, 0x81, 0xEC, _, _, _, _, ..]) allocated = BinaryPrimitives.ReadInt32LittleEndian(bytes[(i + 3)..]);
            else continue;
            if (!ordered || allocated < 32 || (allocated + count * 8 + 8) % 16 != 0) continue;
            // (Two int3 in a row are the gap between two methods.)
            while (i < end && bytes[i..] is not [0xCC, 0xCC, ..] && Length(bytes[i..]) is var length and > 0) i += length;
            if (i == end) return new Frame(false, allocated, pops[(8 - count)..].ToArray());
        }
        return null;
    }

    /// <summary>True when the bytes before a return address, which are at the end of <paramref name="before"/>, can be a call.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static bool EndsWithCall(ReadOnlySpan<byte> before)
    {
        // call rel32; call [rip + x]; call register or memory with every form of address.
        if (before.Length < 8) return false;
        if (before[^5] == 0xE8) return true;
        for (var length = 2; length <= 8; length++)
        {
            var at = before[^length..];
            var rex = (at[0] & 0xF0) == 0x40 ? 1 : 0;
            if (at.Length > rex + 1 && at[rex] == 0xFF && (at[rex + 1] & 0x38) == 0x10 && Length(at) == length) return true;
        }
        return false;
    }
}
