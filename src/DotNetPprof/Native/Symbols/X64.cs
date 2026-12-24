namespace DotNetPprof.Native.Symbols;

/// <summary>Reads which address an x64 call or stub jumps to, for <see cref="ISymbolizer.CallTarget"/> (<see cref="Arm64"/> is its other half).</summary>
internal static class X64
{
    public static ulong? CallTarget(ulong returnAddress)
    {
        Span<byte> code = stackalloc byte[6];
        if (returnAddress < 6 || !ProcessMemory.TryRead(returnAddress - 6, code)) return null;
        if (code[0] == 0xFF && code[1] == 0x15) // call [rip+disp32]: the indirection cell of a JIT call
            return ProcessMemory.ReadPointer(Rel(returnAddress, code[2..]), out var target) ? target : null;
        if (code[1] == 0xE8) // call rel32
            return Rel(returnAddress, code[2..]);
        return null;
    }

    // FixupPrecode starts with jmp [rip+disp32]; StubPrecode (mov r10, [rip+x]) and the call counting stub
    // (mov rax, [rip+x]) reach one a few instructions in.
    public static ulong? StubTarget(ulong stubAddress)
    {
        Span<byte> stub = stackalloc byte[24];
        if (!ProcessMemory.TryRead(stubAddress, stub)) return null;
        var jmp = -1;
        if (stub[0] == 0xFF && stub[1] == 0x25) jmp = 0;
        else if ((stub[0] == 0x4C && stub[1] == 0x8B && stub[2] == 0x15) || (stub[0] == 0x48 && stub[1] == 0x8B && stub[2] == 0x05))
            for (var i = 7; i + 6 <= stub.Length; i++)
                if (stub[i] == 0xFF && stub[i + 1] == 0x25) { jmp = i; break; }
        if (jmp < 0) return null;
        return ProcessMemory.ReadPointer(Rel(stubAddress + (ulong)jmp + 6, stub[(jmp + 2)..]), out var target) ? target : null;
    }

    private static ulong Rel(ulong next, ReadOnlySpan<byte> disp32) =>
        next + (ulong)(long)System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(disp32);
}
