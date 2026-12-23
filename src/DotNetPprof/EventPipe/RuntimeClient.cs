using System.Buffers.Binary;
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
        try
        {
            socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified); // fails without a free file descriptor
            socket.Connect(new UnixDomainSocketEndPoint(path));
            var stream = new NetworkStream(socket, ownsSocket: true);
            stream.Write(message);
            var header = new byte[HeaderSize];
            stream.ReadExactly(header);
            if (!header.AsSpan().StartsWith(Magic)) throw new ServerErrorException("The answer of the runtime's diagnostics port is not known.");
            var answer = new byte[Math.Max(0, BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(14)) - HeaderSize)];
            stream.ReadExactly(answer);
            if (header[16] != ServerResponse || header[17] != Ok)
                throw new ServerErrorException("The runtime refused a diagnostics command" +
                    (answer.Length >= 4 ? $": HRESULT 0x{BinaryPrimitives.ReadUInt32LittleEndian(answer):X8}." : "."));
            return (stream, answer);
        }
        catch (Exception e)
        {
            socket?.Dispose();
            if (e is SocketException or IOException) throw new ServerNotAvailableException($"The diagnostics port {path} did not answer: {e.Message}", e);
            throw;
        }
    }

    /// <summary>The socket of the current process: the newest, as one of an earlier process with the same id may be left.</summary>
    private static string Port()
    {
        var directory = StartTempPath();
        try
        {
            if (new DirectoryInfo(directory).EnumerateFileSystemInfos($"dotnet-diagnostic-{Environment.ProcessId}-*-socket").MaxBy(f => f.LastWriteTimeUtc) is { } port)
                return port.FullName;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ServerNotAvailableException($"The diagnostics port is not found in {directory}: {e.Message}", e);
        }
        throw new ServerNotAvailableException($"The diagnostics port is not found in {directory}.");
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

/// <summary>A running EventPipe session. Its stream must be read to the end, or <see cref="Stop"/> does not return.</summary>
internal sealed class RuntimeSession(Stream events, Action stop, IDisposable connection) : IDisposable
{
    public Stream EventStream => events;

    public void Stop() => stop();

    public void Dispose() => connection.Dispose();
}
