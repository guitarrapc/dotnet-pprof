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
    /// <param name="profile">The profile.</param>
    /// <param name="path">Its full path.</param>
    /// <param name="written">
    /// The paths this recording has written already. When <paramref name="path"/> is one of those files by another name
    /// (a directory linked since the start, a mount, a short name), the write fails and that file stays.
    /// </param>
    public static (Exception? Error, Exception? Stale) Write(ProfileBuilder profile, string path, IReadOnlyCollection<string>? written = null)
    {
        string? temp = null;
        var shared = written?.FirstOrDefault(w => OutputPath.Comparer.Equals(OutputPath.Resolve(w), OutputPath.Resolve(path)));
        try
        {
            WriteHook?.Invoke(path);
            if (shared is not null) throw SameFile(path, shared);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var suffix = "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            using (var file = new FileStream(path + suffix, FileMode.CreateNew, FileAccess.Write))
            {
                temp = path + suffix;
                // The file system itself says whether two paths are one: the new file shows next to the other path too.
                shared = written?.FirstOrDefault(w => File.Exists(w + suffix));
                if (shared is not null) throw SameFile(path, shared);
                profile.WriteGzip(file);
            }
            File.Move(temp, path, overwrite: true);
            temp = null;
            return (null, null);
        }
        catch (Exception e)
        {
            if (temp is not null) TryDelete(temp);
            return (e, shared is null ? DeleteStale(path) : null);
        }
    }

    private static IOException SameFile(string path, string other) =>
        new($"{path} and {other} are the same file, which has another profile of this recording: each needs its own file.");

    /// <summary>Deletes the file of an earlier recording at <paramref name="path"/>; null when none is left.</summary>
    public static Exception? DeleteStale(string path) => File.Exists(path) ? TryDelete(path) : null;

    private static Exception? TryDelete(string path)
    {
        try { File.Delete(path); return null; }
        catch (IOException e) { return e; }
        catch (UnauthorizedAccessException e) { return e; }
    }
}
