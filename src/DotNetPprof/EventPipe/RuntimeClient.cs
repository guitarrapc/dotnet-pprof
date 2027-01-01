using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Microsoft.Diagnostics.NETCore.Client;

namespace DotNetPprof.EventPipe;

/// <summary>
/// Asks the runtime for what a recording needs, over its diagnostics port: DiagnosticsClient, except for the current
/// process on Linux and macOS.
/// </summary>
/// <remarks>
/// DiagnosticsClient makes its Unix sockets non-blocking. A synchronous read of such a socket waits for .NET's socket
/// engine, which leaves an event to the thread pool when the read is not registered yet: while every thread of the pool
/// is blocked, the event is lost and the read never ends. The start and the stop of a profile hung there. Here the socket
/// is a blocking one, so its reads are system calls and need nothing of the process that is being profiled.
/// The protocol: https://github.com/dotnet/diagnostics/blob/main/documentation/design-docs/ipc-protocol.md
/// </remarks>
internal static class RuntimeClient
{
    private const byte EventPipeCommands = 2, StopTracing = 1, CollectTracing2 = 3;
    private const byte ProcessCommands = 4, EnablePerfMapCommand = 5, DisablePerfMapCommand = 6;
    private const byte ServerResponse = 0xFF, Ok = 0;
    private const uint NetTraceFormat = 1;
    private const int HeaderSize = 20;

    private static ReadOnlySpan<byte> Magic => "DOTNET_IPC_V1\0"u8;

    public static RuntimeSession StartSession(int pid, IReadOnlyCollection<EventPipeProvider> providers, bool requestRundown, int bufferMB)
    {
        if (pid != Environment.ProcessId || OperatingSystem.IsWindows())
        {
            var session = new DiagnosticsClient(pid).StartEventPipeSession(providers, requestRundown, bufferMB);
            return new RuntimeSession(session.EventStream, session.Stop, session);
        }
        using var payload = new MemoryStream();
        using (var writer = new BinaryWriter(payload, Encoding.Unicode, leaveOpen: true))
        {
            writer.Write(bufferMB);
            writer.Write(NetTraceFormat);
            writer.Write(requestRundown);
            writer.Write(providers.Count);
            foreach (var provider in providers)
            {
                writer.Write(provider.Keywords);
                writer.Write((uint)provider.EventLevel);
                WriteString(writer, provider.Name);
                WriteString(writer, ""); // no arguments
            }
        }
        var (stream, answer) = Send(EventPipeCommands, CollectTracing2, payload.ToArray());
        // The events follow the answer on the same connection.
        return new RuntimeSession(stream, () => Request(EventPipeCommands, StopTracing, answer), stream);

        static void WriteString(BinaryWriter writer, string text)
        {
            writer.Write(text.Length + 1);
            writer.Write(Encoding.Unicode.GetBytes(text + "\0"));
        }
    }

    /// <summary>Turns the jitdump of the current process on.</summary>
    public static void EnableJitDump()
    {
        if (OperatingSystem.IsWindows()) new DiagnosticsClient(Environment.ProcessId).EnablePerfMap(PerfMapType.JitDump);
        else Request(ProcessCommands, EnablePerfMapCommand, BitConverter.GetBytes((uint)PerfMapType.JitDump));
    }

    public static void DisableJitDump()
    {
        if (OperatingSystem.IsWindows()) new DiagnosticsClient(Environment.ProcessId).DisablePerfMap();
        else Request(ProcessCommands, DisablePerfMapCommand, []);
    }

    private static void Request(byte set, byte command, byte[] payload) => Send(set, command, payload).Stream.Dispose();

    /// <summary>Sends one command and reads the answer. The caller disposes the connection.</summary>
    /// <exception cref="ServerNotAvailableException">The port is off, or closed already (the process is ending).</exception>
    /// <exception cref="RuntimeAnswerLostException">The command was sent, and no whole answer came in time.</exception>
    private static (Stream Stream, byte[] Answer) Send(byte set, byte command, byte[] payload)
    {
        var message = new byte[HeaderSize + payload.Length];
        Magic.CopyTo(message);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(14), (ushort)message.Length);
        message[16] = set;
        message[17] = command;
        payload.CopyTo(message, HeaderSize);

        var path = Port();
        Socket? socket = null;
        var sent = false;
        try
        {
            socket = Open(path);
            var stream = new NetworkStream(socket, ownsSocket: true);
            socket.ReceiveTimeout = AnswerTimeoutMs; // set while the other end is surely open; each read lowers it
            stream.Write(message);
            sent = true;
            SentHook?.Invoke(set, command);
            // The whole answer has one time limit, not each read of it. The event stream that follows has none: it
            // stays idle between events. Without a limit, a socket that never answers would hang the start or the
            // stop for ever, the stop on the signal and exit path too.
            var deadline = Stopwatch.GetTimestamp() + AnswerTimeoutMs * Stopwatch.Frequency / 1000;
            var header = new byte[HeaderSize];
            ReadBy(socket, stream, header, deadline);
            if (!header.AsSpan().StartsWith(Magic)) throw new ServerErrorException("The answer of the runtime's diagnostics port is not known.");
            var answer = new byte[Math.Max(0, BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(14)) - HeaderSize)];
            ReadBy(socket, stream, answer, deadline);
            if (header[16] != ServerResponse || header[17] != Ok)
                throw new ServerErrorException("The runtime refused a diagnostics command" +
                    (answer.Length >= 4 ? $": HRESULT 0x{BinaryPrimitives.ReadUInt32LittleEndian(answer):X8}." : "."));
            // The events that follow may be far apart. After a command without events the runtime has closed its end
            // already, and macOS refuses to set an option on such a socket (EINVAL): nothing is left to wait for then.
            try { socket.ReceiveTimeout = 0; }
            catch (SocketException) { }
            return (stream, answer);
        }
        catch (Exception e)
        {
            socket?.Dispose();
            if (e is ServerNotAvailableException) throw; // from Open: says itself what is known
            if (e is SocketException or IOException)
            {
                var message2 = $"The diagnostics port {path} did not answer: {e.Message}";
                // The runtime may have the command, and may carry it out: the caller must not take it for undone.
                throw sent ? new RuntimeAnswerLostException(message2, e) : new ServerNotAvailableException(message2, e);
            }
            throw;
        }
    }

    /// <summary>
    /// Connects to the diagnostics port at <paramref name="path"/>. Nothing has been sent when this fails.
    /// </summary>
    /// <exception cref="RuntimePortGoneException">Nothing listens there any more: the runtime has closed its port.</exception>
    /// <exception cref="ServerNotAvailableException">Any other failure (no free file descriptor, ...): the port may well be there.</exception>
    internal static Socket Open(string path)
    {
        Socket? socket = null;
        try
        {
            OpenHook?.Invoke();
            socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified); // fails without a free file descriptor
            socket.Connect(new UnixDomainSocketEndPoint(path));
            return socket;
        }
        catch (Exception e) when (e is SocketException or IOException)
        {
            var connecting = socket is not null;
            socket?.Dispose();
            var text = $"The diagnostics port {path} did not answer: {e.Message}";
            // A socket file without a listener refuses; a removed one is not found. Both only once the runtime closed it.
            if (connecting && e is SocketException { SocketErrorCode: var code } &&
                (code == SocketError.ConnectionRefused || !File.Exists(path)))
                throw new RuntimePortGoneException(text, e);
            throw new ServerNotAvailableException(text, e);
        }
    }

    /// <summary>Tests only: called before the connection is made; what it throws stands for a failure before anything is sent.</summary>
    internal static Action? OpenHook;

    /// <summary>Fills <paramref name="buffer"/> by <paramref name="deadline"/> (a Stopwatch timestamp), however many reads that takes.</summary>
    internal static void ReadBy(Socket socket, Stream stream, Span<byte> buffer, long deadline)
    {
        while (!buffer.IsEmpty)
        {
            var left = (deadline - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
            if (left <= 0) throw new TimeoutIOException();
            // Once the runtime has closed its end (it does so right after the answer to a command without events),
            // macOS refuses to set an option on the socket (EINVAL). A read of such a socket does not wait: it gives
            // what is left of the answer, or the end. The limit of the read before stays in force besides.
            try { socket.ReceiveTimeout = (int)Math.Min(left, int.MaxValue); }
            catch (SocketException) { }
            var read = stream.Read(buffer);
            if (read == 0) throw new EndOfStreamException("the connection was closed before the answer was whole");
            buffer = buffer[read..];
        }
    }

    /// <summary>Tests only: called when a command is sent, before its answer is read; what it throws stands for a lost answer.</summary>
    internal static Action<byte, byte>? SentHook;

    /// <summary>
    /// How long the whole answer to a diagnostics command may take, in milliseconds, from the moment the command is
    /// sent: one limit for all of its reads, not one per read.
    /// </summary>
    private const int AnswerTimeoutMs = 5000;

    /// <summary>
    /// The socket of the current process: the newest, as one of an earlier process with the same id may be left. On a
    /// shared host another user can create a socket with this predictable name; one owned by anyone else is skipped, so
    /// its holder cannot feed a false answer or stall the connection (the runtime's own socket is owned by us).
    /// </summary>
    private static string Port()
    {
        var directory = StartTempPath();
        try
        {
            if (new DirectoryInfo(directory).EnumerateFileSystemInfos($"dotnet-diagnostic-{Environment.ProcessId}-*-socket")
                    .Where(f => OperatingSystem.IsWindows() || Native.FileOwner.OwnedByCurrentUser(f.FullName))
                    .MaxBy(f => f.LastWriteTimeUtc) is { } port)
                return port.FullName;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ServerNotAvailableException($"The diagnostics port is not found in {directory}: {e.Message}", e);
        }
        throw new RuntimePortGoneException($"The diagnostics port is not found in {directory}.", null);
    }

    /// <summary>The temp directory that the runtime saw at its start; the app may have changed TMPDIR since.</summary>
    private static string StartTempPath()
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                const string Name = "TMPDIR=";
                var variable = File.ReadAllText("/proc/self/environ").Split('\0').FirstOrDefault(v => v.StartsWith(Name, StringComparison.Ordinal));
                return variable is { Length: > 7 } ? variable[Name.Length..] : "/tmp";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return Path.GetTempPath();
    }
}

/// <summary>
/// A command was sent to the runtime and its answer did not come (in time): whether the runtime carried it out is not
/// known. Unlike a port that could not be reached, where nothing happened.
/// </summary>
internal sealed class RuntimeAnswerLostException(string message, Exception inner) : ServerNotAvailableException(message, inner);

/// <summary>
/// The runtime's diagnostics port is not there (any more): no socket of ours, or one that nothing listens on. The
/// runtime closes its port when the process ends. Unlike a connection that failed for a reason on our side.
/// </summary>
internal sealed class RuntimePortGoneException(string message, Exception? inner) : ServerNotAvailableException(message, inner);

internal sealed class TimeoutIOException() : IOException("no whole answer in time");

/// <summary>A running EventPipe session. Its stream must be read to the end, or <see cref="Stop"/> does not return.</summary>
internal sealed class RuntimeSession(Stream events, Action stop, IDisposable connection) : IDisposable
{
    public Stream EventStream => events;

    public void Stop() => stop();

    public void Dispose() => connection.Dispose();
}
