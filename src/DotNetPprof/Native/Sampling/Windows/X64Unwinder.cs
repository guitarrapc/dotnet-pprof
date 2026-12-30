using System.Runtime.CompilerServices;
using System.Buffers.Binary;
using static DotNetPprof.Native.Sampling.Windows.WindowsInterop;

namespace DotNetPprof.Native.Sampling.Windows;

/// <summary>
/// Walks a copied x64 stack. Code in a module (native, ReadyToRun) has the unwind tables that Windows requires, and
/// they are followed as RtlVirtualUnwind does it: most native functions keep no frame pointer. For code that the JIT
/// made, the frame is told from the code itself: the next epilog after the address says how the frame is freed.
/// </summary>
/// <remarks>
/// Everything is read with <see cref="TryRead"/>, and neither RtlVirtualUnwind nor RtlLookupFunctionEntry is called:
/// the thread runs on meanwhile, and code can be freed (a dynamic method, a collectible assembly, a library). Windows
/// asks the .NET runtime for the tables of JIT code, and in a stress test the runtime crashed the app there, on code
/// that it had just freed. Not thread safe.
/// </remarks>
internal sealed unsafe class X64Unwinder
{
    private const int Rsp = 4, Rbp = 5, Rip = 16;

    private sealed class Function
    {
        public ulong Begin, End;
        public int Prolog;
        public int FrameRegister;
        public ulong FrameOffset;
        public ushort[] Codes = [];
        public Function? Parent; // chained unwind info
    }

    // Per address looked up, dropped every second: code can be freed and other code take its place.
    private readonly Dictionary<ulong, Function?> _byAddress = [];
    private readonly Dictionary<(ulong Image, int Entry), Function?> _byEntry = [];
    private readonly Dictionary<ulong, X64Code.Frame?> _generated = [];
    private readonly Dictionary<ulong, bool> _afterCall = [];
    private readonly List<Region> _regions = [];
    private readonly Dictionary<(ulong Start, uint Stamp), byte[]> _tables = [];
    private readonly byte[] _before = new byte[16384 + 32];
    private readonly HashSet<ulong> _jumps = [];
    private readonly byte[] _code = new byte[512];
    private readonly HashSet<ulong> _seen = [];
    private readonly Stack<ulong> _ways = new();
    private readonly List<ulong> _switches = [];
    private long _cleared = Environment.TickCount64;

    private byte* _stack;
    private ulong _low, _high;

    /// <summary>
    /// Writes the addresses of the frames, leaf first, and returns how many. <paramref name="complete"/>: the walk came
    /// to the thread's start. <paramref name="registers"/> (17, as in <see cref="NativeRecord"/>) are changed.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public int Walk(ulong* registers, byte* stack, int stackBytes, Span<ulong> frames, out bool complete)
    {
        if (Environment.TickCount64 - _cleared > 1000)
        {
            _byAddress.Clear();
            _byEntry.Clear();
            _generated.Clear();
            _afterCall.Clear();
            _regions.Clear();
            _cleared = Environment.TickCount64;
        }
        _stack = stack;
        _low = registers[Rsp];
        _high = _low + (ulong)stackBytes;
        complete = false;
        var count = 0;
        while (count < frames.Length)
        {
            var pc = registers[Rip];
            if (pc == 0) { complete = true; break; }
            var leaf = count == 0;
            frames[count++] = pc;
            var sp = registers[Rsp];
            if (!Step(registers, leaf) || registers[Rsp] <= sp) break;
        }
        return count;
    }

    /// <summary>One frame: the registers become the caller's. False when it cannot be told.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool Step(ulong* r, bool leaf)
    {
        var pc = r[Rip];
        // A return address can be the first byte after the function (a call that does not return is its last instruction).
        var lookup = leaf ? pc : pc - 1;
        if (RegionOf(lookup) is not { Executable: true } region) return false;
        if (region.Table is null) return StepGenerated(r, pc, region, leaf);
        // A function without a table keeps the stack pointer where it was at the call.
        if (Find(lookup, region) is not { } f) return Pop(r, Rip);
        return StepWith(f, r, leaf);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool StepWith(Function f, ulong* r, bool leaf)
    {
        var pc = r[Rip];
        if (leaf && Epilog(r, f, pc)) return true;

        // In the prolog only the instructions before the address have run. The code of a chained entry has all of its parent's.
        var offset = pc - f.Begin;
        var done = leaf && offset < (ulong)f.Prolog ? (int)offset : 255;
        for (var (part, depth) = (f, 0); part is not null && depth < 32; part = part.Parent, done = 255, depth++)
            if (!Undo(r, part, done, out var machineFrame)) return false;
            else if (machineFrame) return true;
        return Pop(r, Rip);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool Undo(ulong* r, Function f, int done, out bool machineFrame)
    {
        machineFrame = false;
        var version2 = false;
        var frame = r[Rsp];
        if (f.FrameRegister != 0)
        {
            // Saves are relative to the frame pointer once it is set.
            var set = done == 255;
            for (var i = 0; !set && i < f.Codes.Length; i += Slots(f.Codes[i])) set = ((f.Codes[i] >> 8) & 15) == 3 && (f.Codes[i] & 0xFF) <= done;
            if (set) frame = r[f.FrameRegister] - f.FrameOffset;
        }
        for (var i = 0; i < f.Codes.Length;)
        {
            var code = f.Codes[i];
            var slots = Slots(code);
            if (i + slots > f.Codes.Length) return version2 || ((code >> 8) & 15) == 6;
            int at = code & 0xFF, operation = (code >> 8) & 15, info = code >> 12;
            if (at <= done || operation == 6)
            {
                switch (operation)
                {
                    case 0: // PUSH_NONVOL
                        if (!Pop(r, info)) return false;
                        break;
                    case 1: // ALLOC_LARGE
                        r[Rsp] += info == 0 ? f.Codes[i + 1] * 8UL : f.Codes[i + 1] | (ulong)f.Codes[i + 2] << 16;
                        break;
                    case 2: // ALLOC_SMALL
                        r[Rsp] += (ulong)info * 8 + 8;
                        break;
                    case 3: // SET_FPREG
                        r[Rsp] = r[f.FrameRegister] - f.FrameOffset;
                        break;
                    case 4: // SAVE_NONVOL
                        if (!Load(frame + f.Codes[i + 1] * 8UL, out r[info])) return false;
                        break;
                    case 5: // SAVE_NONVOL_FAR
                        if (!Load(frame + (f.Codes[i + 1] | (ulong)f.Codes[i + 2] << 16), out r[info])) return false;
                        break;
                    case 6: // EPILOG (version 2): where the epilogs are; they are read from the code
                        version2 = true;
                        break;
                    case 8 or 9: // SAVE_XMM128: not needed for the walk
                        break;
                    case 10: // PUSH_MACHFRAME: an interrupt or exception frame
                        var top = r[Rsp] + (ulong)info * 8;
                        if (!Load(top, out r[Rip]) || !Load(top + 24, out r[Rsp])) return false;
                        machineFrame = true;
                        return true;
                    default:
                        return false;
                }
            }
            i += slots;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int Slots(ushort code) => ((code >> 8) & 15) switch
    {
        1 => (code >> 12) == 0 ? 2 : 3,
        4 or 6 or 8 => 2,
        5 or 7 or 9 => 3,
        _ => 1,
    };

    /// <summary>
    /// True when the address is in an epilog, and then the rest of it has been carried out. An epilog has a fixed
    /// form: it frees the stack (<c>add rsp</c> or <c>lea rsp</c>), pops registers, and returns or jumps out.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool Epilog(ulong* r, Function f, ulong pc)
    {
        Span<byte> code = stackalloc byte[48];
        var length = (int)Math.Min(48, f.End > pc ? f.End - pc : 0);
        if (length == 0) return false;
        code = code[..length];
        if (!TryRead(pc, code)) return false;
        Span<ulong> after = stackalloc ulong[17];
        new Span<ulong>(r, 17).CopyTo(after);
        var i = 0;
        // add rsp, imm8 / imm32
        if (code is [0x48, 0x83, 0xC4, var small, ..]) { after[Rsp] += (ulong)(sbyte)small; i = 4; }
        else if (code.Length >= 7 && code is [0x48, 0x81, 0xC4, ..]) { after[Rsp] += (ulong)BinaryPrimitives.ReadInt32LittleEndian(code[3..]); i = 7; }
        // lea rsp, [frame register + disp8 / disp32]
        else if (f.FrameRegister != 0 && code.Length >= 4 && (code[0] & 0xFE) == 0x48 && code[1] == 0x8D && (code[2] & 0x38) == 0x20)
        {
            int mode = code[2] >> 6, register = (code[2] & 7) | (code[0] & 1) << 3;
            if (register == f.FrameRegister && mode is 1 or 2)
            {
                var displaced = 3;
                if ((code[2] & 7) == 4) displaced++; // r12 has a SIB byte
                if (code.Length < displaced + (mode == 1 ? 1 : 4)) return false;
                after[Rsp] = after[register] + (ulong)(mode == 1 ? (sbyte)code[displaced] : BinaryPrimitives.ReadInt32LittleEndian(code[displaced..]));
                i = displaced + (mode == 1 ? 1 : 4);
            }
        }
        while (i < code.Length)
        {
            if ((code[i] & 0xF8) == 0x58 && code[i] != 0x5C) { if (!Pop(after, code[i] & 7)) return false; i++; }
            else if (i + 1 < code.Length && code[i] == 0x41 && (code[i + 1] & 0xF8) == 0x58) { if (!Pop(after, (code[i + 1] & 7) + 8)) return false; i += 2; }
            else break;
        }
        var rest = code[i..];
        if (rest is [0xF3, 0xC3, ..] or [0xC3, ..] or [0xC2, _, _, ..]) { }
        else if (rest is [0x48 or 0x49, 0xFF, var target, ..] && (target & 0x38) == 0x20) { }                     // rex.w jmp: a tail call
        else if (rest is [0xFF, 0x25, _, _, _, _, ..] && f.Parent is null) { }                                     // jmp [rip + x]
        else if (rest is [0xE9, _, _, _, _, ..] && Leaves(pc + (ulong)i + 5 + (ulong)BinaryPrimitives.ReadInt32LittleEndian(rest[1..]))) { }
        else if (rest is [0xEB, var near, ..] && Leaves(pc + (ulong)i + 2 + (ulong)(sbyte)near)) { }
        else return false;
        if (!Pop(after, Rip)) return false;
        after.CopyTo(new Span<ulong>(r, 17));
        return true;

        // A jump to another function, not to another part of this one.
        bool Leaves(ulong to) => (to < f.Begin || to >= f.End) && f.Parent is null && Find(to) is not { Parent: not null };
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool Pop(ulong* r, int register) => Pop(new Span<ulong>(r, 17), register);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool Pop(Span<ulong> r, int register)
    {
        if (!Load(r[Rsp], out var value)) return false;
        r[Rsp] += 8;
        r[register] = value;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool Load(ulong address, out ulong value)
    {
        // The address is whatever a register had: the end is not computed from it, as that can wrap around.
        if (address < _low || address > _high || _high - address < 8) { value = 0; return false; }
        value = System.Runtime.CompilerServices.Unsafe.ReadUnaligned<ulong>(_stack + (address - _low));
        return true;
    }

    /// <summary>Tests: what the walk takes the memory at an address for.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal string Explain(ulong address)
    {
        var region = RegionOf(address);
        MemoryInformation info = default;
        VirtualQuery((void*)address, &info, (nuint)sizeof(MemoryInformation));
        return (region is null ? $"no region ({_refused})" : $"region {region.Start:x}-{region.End:x} executable {region.Executable} table {region.Table?.Length.ToString() ?? "none"} first {_regions.IndexOf(region)} of {_regions.Count}") +
            $"; now allocation {info.AllocationBase:x} base {info.Base:x} size {info.Size:x} state {info.State:x} protect {info.Protect:x} type {info.Type:x}";
    }

    /// <summary>Tests: the walk reads this memory as the stack.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal void Use(ulong address, byte* stack, int bytes) 
    {
        _low = address;
        _high = address + (ulong)bytes;
        _stack = stack;
    }

    /// <summary>
    /// Memory with one allocation: a module with its table of functions (12 bytes each, sorted), or executable memory
    /// without one, which holds generated code.
    /// </summary>
    private sealed class Region(ulong start, ulong end, bool executable, byte[]? table)
    {
        public readonly ulong Start = start;
        public ulong End = end;
        public readonly bool Executable = executable;
        public readonly byte[]? Table = table;
    }

    private const uint MemImage = 0x1000000;
    private string _refused = "";

    /// <summary>
    /// Generated code: the runtime commits more of its memory as it compiles, so the end that was true when the region was
    /// first seen is not the end of the code any more. (A method that lay across that end had no epilog for the walk, and
    /// for up to a second 1 to 2 % of the stacks stopped there.) True when executable memory of the same allocation follows.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool Grow(Region region)
    {
        MemoryInformation info;
        if (region.Table is not null || !region.Executable) return false;
        if (VirtualQuery((void*)region.End, &info, (nuint)sizeof(MemoryInformation)) == 0 || info.State != MemCommit || (info.Protect & 0xF0) == 0) return false;
        if (info.AllocationBase != region.Start || info.Base != region.End || info.Type == MemImage) return false;
        region.End = info.Base + info.Size;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Region? RegionOf(ulong address)
    {
        foreach (var known in _regions) if (address >= known.Start && address < known.End) return known;
        MemoryInformation info;
        if (VirtualQuery((void*)address, &info, (nuint)sizeof(MemoryInformation)) == 0 || info.State != MemCommit) return null;
        // A module: Windows maps all of it at once, and the runtime lays out one from a single-file app the same way.
        var region = Module(info.AllocationBase, address);
        // A module whose headers could not be read at this moment is not generated code: its functions have tables, and
        // taken for generated code every stack stopped at them, for as long as the region was kept (seen with ntdll.dll).
        // (And ntdll.dll has a page of code behind the size that its header gives: that page is code without tables, and
        // only that page.)
        if (region is null && info.Type == MemImage && !_behind) { _refused = $"{info.AllocationBase:x}: {_moduleError}"; return null; }
        var whole = info.Type != MemImage && (info.Protect & 0xF0) != 0;
        region = region
            // (VirtualQuery gives the pages from the address on: the code before it is in the same allocation.)
            ?? new Region(whole ? info.AllocationBase : info.Base, info.Base + info.Size, (info.Protect & 0xF0) != 0, null);
        _regions.Add(region);
        return region;
    }

    private string _moduleError = "";
    private bool _behind;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Region? Module(ulong image, ulong address)
    {
        Span<byte> head = stackalloc byte[0x40];
        Span<byte> pe = stackalloc byte[24 + 112 + 4 * 8];
        _moduleError = "";
        _behind = false;
        if (!TryRead(image, head)) { _moduleError = $"header unreadable, error {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()}"; return null; }
        if (head is not [(byte)'M', (byte)'Z', ..]) { _moduleError = "no MZ: " + Convert.ToHexString(head[..8]); return null; }
        var at = BinaryPrimitives.ReadInt32LittleEndian(head[0x3C..]);
        if (at is < 0 or > 4096 || !TryRead(image + (ulong)at, pe)) { _moduleError = $"PE header at {at:x} unreadable"; return null; }
        if (pe is not [(byte)'P', (byte)'E', 0, 0, 0x64, 0x86, ..] || pe[24] != 0x0B || pe[25] != 0x02) { _moduleError = "not PE32+ x64: " + Convert.ToHexString(pe[..26]); return null; }
        ulong size = BinaryPrimitives.ReadUInt32LittleEndian(pe[(24 + 56)..]);
        if (address >= image + size) { _behind = true; _moduleError = $"address {address:x} behind the image of {size:x}"; return null; }
        var stamp = BinaryPrimitives.ReadUInt32LittleEndian(pe[8..]);
        if (!_tables.TryGetValue((image, stamp), out var table))
        {
            uint rva = BinaryPrimitives.ReadUInt32LittleEndian(pe[(24 + 112 + 3 * 8)..]), bytes = BinaryPrimitives.ReadUInt32LittleEndian(pe[(24 + 112 + 3 * 8 + 4)..]);
            table = new byte[bytes is > 0 and < 64 << 20 ? bytes / 12 * 12 : 0];
            if (table.Length > 0 && !TryRead(image + rva, table)) table = [];
            _tables[(image, stamp)] = table;
        }
        return new Region(image, image + size, true, table);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Function? Find(ulong pc) => RegionOf(pc) is { Table: not null } module ? Find(pc, module) : null;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Function? Find(ulong pc, Region module)
    {
        if (_byAddress.TryGetValue(pc, out var known)) return known;
        Function? function = null;
        var table = module.Table.AsSpan();
        var rva = (uint)(pc - module.Start);
        int lo = 0, hi = table.Length / 12 - 1, found = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            if (rva < BinaryPrimitives.ReadUInt32LittleEndian(table[(mid * 12)..])) hi = mid - 1;
            else { found = mid; lo = mid + 1; }
        }
        if (found >= 0 && rva < BinaryPrimitives.ReadUInt32LittleEndian(table[(found * 12 + 4)..]) && !_byEntry.TryGetValue((module.Start, found), out function))
            _byEntry[(module.Start, found)] = function = Read(module.Start, table.Slice(found * 12, 12), 0);
        _byAddress[pc] = function;
        return function;
    }

    /// <summary>
    /// A frame of JIT code. Its frame stays the same between prolog and epilog, so the next epilog of the method says
    /// where the return address is, and which registers the caller gets back. The result is taken only when a call is
    /// before the return address; otherwise the frame pointer is followed, which most JIT code keeps.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool StepGenerated(ulong* r, ulong pc, Region region, bool leaf)
    {
        // The scans below read up to some hundred bytes from the address on.
        if (region.End - pc < 1024) Grow(region);
        if (leaf && Prolog(r, pc, region)) return true;
        // A stub of the runtime (a call through an interface or a delegate): it jumps on, with nothing on the stack.
        if (leaf && IsTailJump(pc) && Load(r[Rsp], out var jumper) && AfterCall(jumper)) return Pop(r, Rip);
        if (leaf && IsStub(pc, region) && Load(r[Rsp], out var direct) && AfterCall(direct)) return Pop(r, Rip);
        if (!_generated.TryGetValue(pc, out var frame))
        {
            _switches.Clear();
            frame = NextEpilog(pc, region) ?? FrameFromStart(pc, region);
            // The code behind a jump table is one of its cases.
            for (var i = 0; frame is null && i < _switches.Count && i < 8; i++) frame = NextEpilog(_switches[i], region);
            _generated[pc] = frame;
        }
        if (frame is not null)
        {
            var at = (frame.FromFrame ? r[Rbp] : r[Rsp]) + (ulong)(long)frame.Add;
            var returnAt = at + (ulong)frame.Pops.Length * 8;
            if (Load(returnAt, out var caller) && AfterCall(caller))
            {
                for (var i = 0; i < frame.Pops.Length; i++)
                    if (!Load(at + (ulong)i * 8, out r[frame.Pops[i]])) return false;
                r[Rip] = caller;
                r[Rsp] = returnAt + 8;
                return true;
            }
        }
        if (r[Rbp] < r[Rsp] || !Load(r[Rbp], out var saved) || !Load(r[Rbp] + 8, out var returnAddress) || !AfterCall(returnAddress)) return false;
        r[Rsp] = r[Rbp] + 16;
        r[Rbp] = saved;
        r[Rip] = returnAddress;
        return true;
    }

    /// <summary>
    /// The first instructions of a method: pushes, then the stack pointer moves, then rbp is set (<c>push rbp; push rbx;
    /// sub rsp, 32; lea rbp, [rsp + 40]</c>). Anywhere in there the return address is told from what has run already.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool Prolog(ulong* r, ulong pc, Region region)
    {
        // The pushes before the address, read backwards, and the instruction at it.
        Span<byte> code = stackalloc byte[48];
        var before = (int)Math.Min(24, pc - region.Start);
        var after = (int)Math.Min(24, region.End - pc);
        code = code[..(before + after)];
        if (!TryRead(pc - (ulong)before, code)) return false;
        var next = code[before..];
        // lea rbp, [rsp + x]: the slot of the saved rbp, once it is set.
        int saved = next is [0x48, 0x8D, 0x6C, 0x24, var small, ..] ? small
            : next.Length >= 8 && next is [0x48, 0x8D, 0xAC, 0x24, ..] ? BinaryPrimitives.ReadInt32LittleEndian(next[4..]) : -1;
        if (saved >= 0)
        {
            if (!Load(r[Rsp] + (ulong)saved + 8, out var beyond) || !AfterCall(beyond) || !Load(r[Rsp] + (ulong)saved, out r[Rbp])) return false;
            r[Rsp] += (ulong)saved + 16;
            r[Rip] = beyond;
            return true;
        }
        var push = !next.StartsWith((ReadOnlySpan<byte>)[0x48]) && X64Code.BeginsFrame(next);
        if (!push && next is not [0x48, 0x83 or 0x81, 0xEC, ..]) return false;
        Span<int> pushed = stackalloc int[8];
        int count = 0, i = before;
        while (count < 8 && i > 0 && code[i - 1] is >= 0x50 and <= 0x57)
        {
            var extended = i > 1 && code[i - 2] == 0x41;
            pushed[count++] = (code[i - 1] & 7) + (extended ? 8 : 0);
            i -= extended ? 2 : 1;
        }
        if (!Load(r[Rsp] + (ulong)count * 8, out var caller) || !AfterCall(caller)) return false;
        for (var n = 0; n < count; n++) if (!Load(r[Rsp] + (ulong)n * 8, out r[pushed[n]])) return false;
        r[Rsp] += (ulong)count * 8 + 8;
        r[Rip] = caller;
        return true;
    }

    /// <summary>
    /// Follows the instructions from the address on, through jumps and both ways of a branch, to an epilog: every way
    /// that returns frees the same frame. Null when no way does (a block that only throws), or it is far.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private X64Code.Frame? NextEpilog(ulong pc, Region region)
    {
        const int MaxInstructions = 4000;
        _seen.Clear();
        _ways.Clear();
        _jumps.Clear();
        _ways.Push(pc);
        var instructions = 0;
        Span<byte> entry = stackalloc byte[4];
        while (_ways.TryPop(out var at))
        {
            var code = Span<byte>.Empty;
            ulong table = 0, origin = 0;
            var bound = 0;
            var jumpedTo = at != pc && _jumps.Contains(at);
            while (_seen.Add(at))
            {
                if (++instructions > MaxInstructions) return null;
                if (code.Length < 24)
                {
                    if (at < region.Start || (at >= region.End && !(Grow(region) && at < region.End))) break;
                    code = _code.AsSpan(0, (int)Math.Min((ulong)_code.Length, region.End - at));
                    if (!TryRead(at, code)) break;
                }
                // The first instruction of another method, jumped to with nothing on the stack: a tail call. (Not a sub rsp in
                // the middle of the method: that is a stackalloc.)
                if (jumpedTo && (at & 15) == 0 && X64Code.BeginsFrame(code)) return new X64Code.Frame(false, 0, []);
                jumpedTo = false;
                if (X64Code.Epilog(code) is { } epilog) return epilog;
                var length = X64Code.Length(code);
                if (length == 0 || length > code.Length || code[0] == 0xCC) break; // an int3 is behind a call that does not return
                var next = at + (ulong)length;
                if (code[0] is 0xE9 or 0xEB)
                {
                    var to = next + (ulong)(long)(code[0] == 0xEB ? (sbyte)code[1] : BinaryPrimitives.ReadInt32LittleEndian(code[1..]));
                    _jumps.Add(to);
                    _ways.Push(to);
                    break;
                }
                if (code[0] is >= 0x70 and <= 0x7F) _ways.Push(next + (ulong)(long)(sbyte)code[1]);
                else if (code[0] == 0x0F && code[1] is >= 0x80 and <= 0x8F) _ways.Push(next + (ulong)(long)BinaryPrimitives.ReadInt32LittleEndian(code[2..]));
                else if (X64Code.JumpsAway(code))
                {
                    // A switch jumps to a register. Through memory, or with rex.w: a tail call, and the frame would be freed already.
                    if (table == 0 && ((code[0] & 0xF8) == 0x48 || (code[(code[0] & 0xF0) == 0x40 ? 2 : 1] >> 6) != 3)) return new X64Code.Frame(false, 0, []);
                    _switches.Add(next);
                    // The JIT's switch: lea a, [table]; mov b, [a + i * 4]; lea c, [origin]; add b, c; jmp b.
                    for (var i = 0; table != 0 && i <= Math.Min(bound, 255); i++)
                    {
                        if (!TryRead(table + (ulong)i * 4, entry)) break;
                        var target = origin + (ulong)(long)BinaryPrimitives.ReadInt32LittleEndian(entry);
                        if (target < region.Start || target >= region.End || Math.Abs((long)(target - at)) > 1 << 20) break;
                        _ways.Push(target);
                    }
                    break;
                }
                if (length == 7 && (code[0] & 0xFB) == 0x48 && code[1] == 0x8D && (code[2] & 0xC7) == 5) (table, origin) = (origin, next + (ulong)(long)BinaryPrimitives.ReadInt32LittleEndian(code[3..])); // lea r, [rip + x]
                else if (code[0] == 0x83 && (code[1] & 0xF8) == 0xF8) bound = code[2];            // cmp r32, imm8
                else if (code[0] == 0x41 && code[1] == 0x83 && (code[2] & 0xF8) == 0xF8) bound = code[3];
                else if (code[0] == 0x81 && (code[1] & 0xF8) == 0xF8) bound = BinaryPrimitives.ReadInt32LittleEndian(code[2..]);
                code = code[length..];
                at = next;
            }
        }
        return null;
    }

    /// <summary>The jump of a tail call, right after the frame was freed.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool IsTailJump(ulong pc)
    {
        Span<byte> code = stackalloc byte[5];
        return TryRead(pc - 4, code) && code[4] is 0xE9 or 0xEB && (code[..3] is [0x48, 0x83, 0xC4] || code[3] is >= 0x58 and <= 0x5F);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool IsStub(ulong pc, Region region)
    {
        var length = (int)Math.Min(96, region.End - pc);
        if (length < 16 || !TryRead(pc, _code.AsSpan(0, length))) return false;
        var code = _code.AsSpan(0, length);
        for (var i = 0; i < 16 && code.Length >= 16; i++)
        {
            if (X64Code.JumpsAway(code)) return true;
            var next = X64Code.Length(code);
            if (next == 0 || code[0] is 0xE8 or 0xE9 or 0xEB or 0xC3 or 0xCC || X64Code.BeginsFrame(code)) return false;
            code = code[next..];
        }
        return false;
    }

    /// <summary>
    /// The frame of a method that never returns (it only throws), from its beginning: pushes and <c>sub rsp</c>. Methods
    /// begin at a multiple of 16, and the instructions from there must come to the address exactly.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private X64Code.Frame? FrameFromStart(ulong pc, Region region)
    {
        const int Back = 16384;
        var from = Math.Max(region.Start, pc - Back);
        var bytes = _before.AsSpan(0, (int)Math.Min(Back + 32, region.End - from));
        if (!TryRead(from, bytes)) return null;
        var end = (int)(pc - from);
        Span<byte> pops = stackalloc byte[8];
        for (var start = end - 1; start > 0; start--)
        {
            // A method begins at a multiple of 16; a funclet right behind a return, a jump or an int3.
            if (((from + (ulong)start) & 15) != 0 && bytes[start - 1] is not (0xC3 or 0xCC)) continue;
            if (!X64Code.BeginsFrame(bytes[start..])) continue;
            // The JIT pushes in one order: r15 .. r12, rdi, rsi, rbp, rbx, or rbp first.
            int i = start, count = 0, previous = 99;
            var ordered = true;
            while (i < end && count < 8 && (bytes[i] is >= 0x50 and <= 0x57 || (bytes[i] == 0x41 && bytes[i + 1] is >= 0x54 and <= 0x57)))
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
            // A method that calls has room for the arguments of the callee, and the stack is aligned then.
            int allocated;
            if (bytes[i..] is [0x48, 0x83, 0xEC, var small, ..]) allocated = (sbyte)small;
            else if (bytes[i..] is [0x48, 0x81, 0xEC, ..]) allocated = BinaryPrimitives.ReadInt32LittleEndian(bytes[(i + 3)..]);
            else continue;
            if (!ordered || allocated < 32 || (allocated + count * 8 + 8) % 16 != 0) continue;
            // (Two int3 in a row are the gap between two methods.)
            while (i < end && !(bytes[i] == 0xCC && bytes[i + 1] == 0xCC) && X64Code.Length(bytes[i..]) is var length and > 0) i += length;
            if (i == end) return new X64Code.Frame(false, allocated, pops[(8 - count)..].ToArray());
        }
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool AfterCall(ulong address)
    {
        if (address < 0x10000) return false;
        if (_afterCall.TryGetValue(address, out var known)) return known;
        Span<byte> before = stackalloc byte[8];
        return _afterCall[address] = RegionOf(address - 1) is { Executable: true } && TryRead(address - 8, before) && X64Code.EndsWithCall(before);
    }

    /// <summary>Tests: one frame of any code by the table entry that RtlLookupFunctionEntry gave, as a reference.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal bool StepByEntry(ulong* r, ulong image, uint* entry, bool leaf)
    {
        Span<byte> raw = stackalloc byte[12];
        return TryRead((ulong)entry, raw) && Read(image, raw, 0) is { } f && StepWith(f, r, leaf);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static Function? Read(ulong image, ReadOnlySpan<byte> entry, int depth)
    {
        var f = new Function
        {
            Begin = image + BinaryPrimitives.ReadUInt32LittleEndian(entry),
            End = image + BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]),
        };
        var unwind = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
        Span<byte> parent = stackalloc byte[12];
        if ((unwind & 1) != 0) // the entry of another function, which has the information
            return depth < 32 && TryRead(image + (unwind & ~1u), parent) && Read(image, parent, depth + 1) is { } other
                ? new Function { Begin = f.Begin, End = f.End, Prolog = other.Prolog, FrameRegister = other.FrameRegister, FrameOffset = other.FrameOffset, Codes = other.Codes, Parent = other.Parent }
                : null;
        Span<byte> header = stackalloc byte[4];
        if (!TryRead(image + unwind, header)) return null;
        int version = header[0] & 7, flags = header[0] >> 3, count = header[2];
        if (version is not (1 or 2)) return null; // 3 is for code with Intel APX
        f.Prolog = header[1];
        f.FrameRegister = header[3] & 15;
        f.FrameOffset = (ulong)(header[3] >> 4) * 16;
        f.Codes = new ushort[count];
        if (count > 0 && !TryRead(image + unwind + 4, System.Runtime.InteropServices.MemoryMarshal.AsBytes(f.Codes.AsSpan()))) return null;
        if ((flags & 4) != 0)
        {
            if (depth >= 32 || !TryRead(image + unwind + 4 + (ulong)((count + 1) & ~1) * 2, parent)) return null;
            f.Parent = Read(image, parent, depth + 1);
            if (f.Parent is null) return null;
        }
        return f;
    }
}
