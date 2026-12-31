using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DotNetPprof.Native;

/// <summary>
/// Whether a file (or a Unix socket) belongs to the user this process runs as. dotnet-pprof reads a few files with
/// predictable names in a shared temp directory (<c>/tmp/jit-&lt;pid&gt;.dump</c>, <c>/tmp/perf-&lt;pid&gt;.map</c>) and
/// connects to the runtime's diagnostics socket there (<c>/tmp/dotnet-diagnostic-&lt;pid&gt;-*-socket</c>). On a shared
/// host another user can create a file or a socket with that name first; trusting its contents lets them put false
/// names in another user's profile or make the profiled process allocate without bound, and a socket that stalls the
/// handshake could hang the stop. So these are read only when they are owned by the current effective user, which the
/// runtime always is for the real files. Unix only: on Windows dotnet-pprof uses none of these paths.
/// </summary>
internal static unsafe partial class FileOwner
{
    private const string Libc = "libc";
    private const string LibSystem = "libSystem";

    [LibraryImport(Libc, EntryPoint = "geteuid")]
    private static partial uint GetEuid();

    // statx(2), glibc >= 2.28 and musl >= 1.2.5 export the wrapper, so no per-architecture syscall number is needed.
    // The struct has the same layout on every architecture: stx_uid is a u32 at offset 20.
    [LibraryImport(Libc, EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Statx(int dirfd, string path, int flags, uint mask, byte* buffer);

    // macOS stat. The 64-bit-inode layout (st_uid is a u32 at offset 16) is the only one on arm64; on x64 its symbol
    // carries the $INODE64 suffix, as it does in .NET's own shim.
    [LibraryImport(LibSystem, EntryPoint = "fstat", SetLastError = true)]
    private static partial int FstatArm64(int fd, byte* buffer);

    [LibraryImport(LibSystem, EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static partial int FstatX64(int fd, byte* buffer);

    [LibraryImport(LibSystem, EntryPoint = "lstat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int LstatArm64(string path, byte* buffer);

    [LibraryImport(LibSystem, EntryPoint = "lstat$INODE64", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int LstatX64(string path, byte* buffer);

    private const int AT_EMPTY_PATH = 0x1000;
    private const int AT_SYMLINK_NOFOLLOW = 0x100;
    private const uint STATX_UID = 0x00000008;
    private const int StatxUidOffset = 20;
    private const int MacStatUidOffset = 16;

    private static uint? s_euid;
    private static uint Euid => s_euid ??= GetEuid();

    /// <summary>
    /// Whether the open file is owned by the current effective user. False when it is owned by anyone else, and also
    /// when it cannot be determined (fail closed: a file whose owner is unknown is not trusted), so a caller that reads
    /// an attacker-plantable file should treat false as "do not use it". Not called on Windows.
    /// </summary>
    public static bool OwnedByCurrentUser(SafeFileHandle handle)
    {
        if (handle.IsInvalid) return false;
        return TryOwnerOfHandle((int)handle.DangerousGetHandle(), out var uid) && uid == Euid;
    }

    /// <summary>
    /// Whether the file or socket at <paramref name="path"/> is owned by the current effective user, the link itself
    /// not followed (a symbolic link planted by another user is therefore rejected). False when it is owned by anyone
    /// else or cannot be determined. For the diagnostics socket, which is reached by connecting, not by opening. Not
    /// called on Windows.
    /// </summary>
    public static bool OwnedByCurrentUser(string path) =>
        TryOwnerOfPath(path, out var uid) && uid == Euid;

    private static bool TryOwnerOfHandle(int fd, out uint uid)
    {
        uid = 0;
        if (fd < 0) return false;
        if (OperatingSystem.IsMacOS())
        {
            var buffer = stackalloc byte[256];
            var arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
            if ((arm ? FstatArm64(fd, buffer) : FstatX64(fd, buffer)) != 0) return false;
            uid = *(uint*)(buffer + MacStatUidOffset);
            return true;
        }
        if (OperatingSystem.IsLinux())
        {
            var buffer = stackalloc byte[256];
            if (Statx(fd, "", AT_EMPTY_PATH, STATX_UID, buffer) != 0) return false;
            uid = *(uint*)(buffer + StatxUidOffset);
            return true;
        }
        return false;
    }

    private static bool TryOwnerOfPath(string path, out uint uid)
    {
        uid = 0;
        if (OperatingSystem.IsMacOS())
        {
            var buffer = stackalloc byte[256];
            var arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
            if ((arm ? LstatArm64(path, buffer) : LstatX64(path, buffer)) != 0) return false;
            uid = *(uint*)(buffer + MacStatUidOffset);
            return true;
        }
        if (OperatingSystem.IsLinux())
        {
            var buffer = stackalloc byte[256];
            if (Statx(-100 /* AT_FDCWD */, path, AT_SYMLINK_NOFOLLOW, STATX_UID, buffer) != 0) return false;
            uid = *(uint*)(buffer + StatxUidOffset);
            return true;
        }
        return false;
    }
}
