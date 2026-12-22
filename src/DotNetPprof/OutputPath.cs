namespace DotNetPprof;

/// <summary>
/// Tells whether two paths are one file. Their text is not enough: a directory of one can be a symbolic link or a
/// Windows junction to a directory of the other.
/// </summary>
internal static class OutputPath
{
    private const int MaxLinks = 40; // as Linux: more is a loop

    /// <summary>How file names compare on this OS, by default.</summary>
    public static StringComparer Comparer { get; } =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// <paramref name="fullPath"/> with the links in its directory followed, also where the directory does not exist yet.
    /// The file itself is not followed: a profile is moved to its path, which replaces a link there, not what it points to.
    /// A path that cannot be resolved (a loop, no access) comes back as it is.
    /// </summary>
    public static string Resolve(string fullPath)
    {
        if (Path.GetDirectoryName(fullPath) is not { Length: > 0 } directory) return fullPath;
        try { return Path.Combine(ResolveDirectory(directory), Path.GetFileName(fullPath)); }
        catch (IOException) { return fullPath; }
        catch (UnauthorizedAccessException) { return fullPath; }
    }

    private static string ResolveDirectory(string directory)
    {
        var resolved = Path.GetPathRoot(directory)!;
        var rest = new Stack<string>();
        Push(directory[resolved.Length..]);
        var links = 0;
        while (rest.TryPop(out var name))
        {
            if (name == ".") continue;
            if (name == "..")
            {
                resolved = Path.GetDirectoryName(resolved) ?? resolved; // of what a link pointed to, as the OS does
                continue;
            }
            var next = Path.Combine(resolved, name);
            if (new DirectoryInfo(next).LinkTarget is not { } target)
            {
                resolved = next;
                continue;
            }
            if (++links > MaxLinks) throw new IOException($"too many links in {directory}");
            if (Path.IsPathRooted(target))
            {
                target = Path.GetFullPath(target, resolved); // Windows: \dir is on the drive of the link
                resolved = Path.GetPathRoot(target)!;
                target = target[resolved.Length..];
            }
            Push(target);
        }
        return resolved;

        void Push(string path)
        {
            var names = path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            for (var i = names.Length - 1; i >= 0; i--) rest.Push(names[i]);
        }
    }
}
