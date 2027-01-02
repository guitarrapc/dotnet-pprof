using DotNetPprof.Native.Sampling.Linux;
using DotNetPprof.Native.Sampling.MacOS;

namespace DotNetPprof.Native.Symbols;

/// <summary>The native code of the .NET runtime in this process (Linux, macOS): libcoreclr, or the executable of a single-file app, which has the runtime in it.</summary>
internal static class RuntimeImage
{
    private static readonly Lazy<(ulong Start, ulong End)[]> Ranges = new(Read);

    public static bool Contains(ulong address)
    {
        if (OperatingSystem.IsMacOS())
            return MacInterop.TryFindImage(address, out var image, out _) && (image.EndsWith("/libcoreclr.dylib", StringComparison.Ordinal) || image == Environment.ProcessPath);
        foreach (var (start, end) in Ranges.Value)
            if (address >= start && address < end) return true;
        return false;
    }

    private static (ulong, ulong)[] Read()
    {
        if (!OperatingSystem.IsLinux()) return [];
        var executable = Environment.ProcessPath;
        var found = new List<(ulong, ulong)>();
        try
        {
            foreach (var line in File.ReadLines("/proc/self/maps"))
                if (LinuxSymbolizer.TryParseMapsLine(System.Text.Encoding.UTF8.GetBytes(line), out var start, out var limit, out _, out var path) &&
                    System.Text.Encoding.UTF8.GetString(path) is var file && (file.EndsWith("/libcoreclr.so", StringComparison.Ordinal) || file == executable))
                    found.Add((start, limit));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return [.. found];
    }
}
