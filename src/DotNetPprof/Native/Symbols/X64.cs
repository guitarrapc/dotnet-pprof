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

    /// <summary>
    /// Whether the call just before <paramref name="returnAddress"/> goes into the runtime's own native code, straight or
    /// through a jump stub: a helper of the JIT, which the patchpoint of a loop is. (A call of a method goes through its precode.)
    /// </summary>
    /// <param name="throughStubs">Also through a stub of the runtime's (a precode). Only for who checks what is on the stack as well: the call of a method that is not compiled yet is one.</param>
    public static bool CallsRuntime(ulong returnAddress, bool throughStubs) =>
        CallTarget(returnAddress) is { } target &&
        (RuntimeImage.Contains(target) || ((throughStubs ? JumpTarget(target) : JumpStubTarget(target)) is { } next && RuntimeImage.Contains(next)));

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

    /// <summary>Where a jump stub goes, which the JIT puts between its code and a target too far for a call: <c>mov rax, imm64; jmp rax</c>.</summary>
    public static ulong? JumpTarget(ulong stubAddress) => JumpStubTarget(stubAddress) ?? StubTarget(stubAddress);

    private static ulong? JumpStubTarget(ulong stubAddress)
    {
        Span<byte> stub = stackalloc byte[12];
        if (ProcessMemory.TryRead(stubAddress, stub) && stub[0] == 0x48 && stub[1] == 0xB8 && stub[10] == 0xFF && stub[11] == 0xE0)
            return System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(stub[2..]);
        return null;
    }

    /// <summary>
    /// How far above its stack pointer a JIT method sets its frame pointer, from the prologue: <c>push rbp</c>, other
    /// pushes, <c>sub rsp, n</c>, then <c>lea rbp, [rsp+m]</c> or <c>mov rbp, rsp</c>. Null for another prologue.
    /// </summary>
    public static int? FramePointerOffset(ulong method)
    {
        Span<byte> code = stackalloc byte[32];
        return ProcessMemory.TryRead(method, code) ? FramePointerOffset(code) : null;
    }

    internal static int? FramePointerOffset(ReadOnlySpan<byte> code)
    {
        if (code.StartsWith((ReadOnlySpan<byte>)[0xF3, 0x0F, 0x1E, 0xFA])) code = code[4..]; // endbr64
        if (code.IsEmpty || code[0] != 0x55) return null; // push rbp: the first, so the frame pointer points at it
        code = code[1..];
        var below = 0; // what is pushed or reserved after it
        while (code.Length >= 8)
        {
            if (code[0] is >= 0x50 and <= 0x57) { below += 8; code = code[1..]; }
            else if (code[0] == 0x41 && code[1] is >= 0x50 and <= 0x57) { below += 8; code = code[2..]; }
            else if (code[0] == 0x48 && code[1] == 0x83 && code[2] == 0xEC) { below += code[3]; code = code[4..]; }
            else if (code[0] == 0x48 && code[1] == 0x81 && code[2] == 0xEC) { below += System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(code[3..]); code = code[7..]; }
            else if (code[0] == 0x48 && code[1] == 0x8D && code[2] == 0x6C && code[3] == 0x24) return Above(code[4]);
            else if (code[0] == 0x48 && code[1] == 0x8D && code[2] == 0xAC && code[3] == 0x24) return Above(System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(code[4..]));
            else if (code[0] == 0x48 && ((code[1] == 0x8B && code[2] == 0xEC) || (code[1] == 0x89 && code[2] == 0xE5))) return Above(0);
            else return null;
        }
        return null;

        // Only a frame pointer that points at the pushed one is a link of the chain.
        int? Above(int offset) => offset == below ? offset : null;
    }

    private static ulong Rel(ulong next, ReadOnlySpan<byte> disp32) =>
        next + (ulong)(long)System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(disp32);
}
