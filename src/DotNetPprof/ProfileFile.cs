using DotNetPprof.Proto;

namespace DotNetPprof;

/// <summary>
/// Puts a profile at its path, for every entry point that writes files (<see cref="PprofSession"/>, the
/// BenchmarkDotNet diagnoser): the path holds either the whole new profile or no file, never a cut one or one of
/// an earlier recording.
/// </summary>
internal static class ProfileFile
{
    /// <summary>Tests only: called with the path before a profile is written there.</summary>
    internal static Action<string>? WriteHook;

    /// <summary>
    /// Writes the profile to a temporary file next to <paramref name="path"/> (a full path) and moves it there. On a
    /// failure the file of an earlier recording is deleted; the second result is why that failed too (the OS can
    /// refuse it, for example while another process has the file open on Windows).
    /// </summary>
    public static (Exception? Error, Exception? Stale) Write(ProfileBuilder profile, string path)
    {
        string? temp = null;
        try
        {
            WriteHook?.Invoke(path);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                profile.WriteGzip(file);
            File.Move(temp, path, overwrite: true);
            temp = null;
            return (null, null);
        }
        catch (Exception e)
        {
            if (temp is not null) TryDelete(temp);
            return (e, DeleteStale(path));
        }
    }

    /// <summary>Deletes the file of an earlier recording at <paramref name="path"/>; null when none is left.</summary>
    public static Exception? DeleteStale(string path) => File.Exists(path) ? TryDelete(path) : null;

    private static Exception? TryDelete(string path)
    {
        try { File.Delete(path); return null; }
        catch (IOException e) { return e; }
        catch (UnauthorizedAccessException e) { return e; }
    }
}
