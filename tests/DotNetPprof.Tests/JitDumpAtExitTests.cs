using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using DotNetPprof.EventPipe;
using DotNetPprof.Native;
using System.Net.Sockets;

namespace DotNetPprof.Tests;

/// <summary>
/// What is left of a jitdump when the process really ends, and what dotnet-pprof leaves in a process that goes on.
/// The end is a real one: a child process (this test assembly, one test of <see cref="JitDumpAtExitChild"/>) that
/// returns from Main.
/// </summary>
public sealed class JitDumpAtExitTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dotnet-pprof-exit-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static bool Applies => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    /// <summary>Runs one scenario in a child process to its normal end. The runtime of the child writes its jitdump into "a".</summary>
    private (string A, string B) RunChild(string scenario)
    {
        var (a, b) = (Path.Combine(_dir, "a"), Path.Combine(_dir, "b"));
        Directory.CreateDirectory(a);
        Directory.CreateDirectory(b);
        var tests = typeof(JitDumpAtExitTests).Assembly.Location;
        var host = Environment.ProcessPath!;
        var start = Path.GetFileNameWithoutExtension(host) == "dotnet"
            ? new ProcessStartInfo(host, [tests])
            : new ProcessStartInfo(host);
        start.ArgumentList.Add("-method");
        start.ArgumentList.Add($"{typeof(JitDumpAtExitChild).FullName}.{nameof(JitDumpAtExitChild.Scenario)}");
        start.Environment[JitDumpAtExitChild.ScenarioVariable] = scenario;
        start.Environment[JitDumpAtExitChild.DirectoryVariable] = _dir;
        start.Environment["DOTNET_PerfMapJitDumpPath"] = a;
        start.Environment.Remove("DOTNET_PerfMapEnabled");
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var child = Process.Start(start)!;
        var output = child.StandardOutput.ReadToEndAsync();
        var errors = child.StandardError.ReadToEndAsync();
        if (!child.WaitForExit(TimeSpan.FromSeconds(120)))
        {
            child.Kill(entireProcessTree: true);
            Assert.Fail("the child process did not end");
        }
        // The child says how far it came: without this a child that did nothing would pass for one that cleaned up.
        var reached = Path.Combine(_dir, "reached");
        Assert.True(File.Exists(reached) && child.ExitCode == 0,
            $"the child failed (exit code {child.ExitCode}):\n{output.Result}\n{errors.Result}");
        Assert.Equal("kept", File.ReadAllText(reached));
        return (a, b);
    }

    [Fact]
    public void A_jitdump_that_was_kept_is_deleted_when_the_process_ends_with_no_recording()
    {
        Assert.SkipUnless(Applies, "the runtime writes a jitdump on Linux and macOS");
        var (a, _) = RunChild("kept");
        Assert.Empty(Directory.GetFiles(a, "jit-*.dump"));
    }

    [Fact]
    public void The_jitdump_that_is_deleted_at_the_end_is_the_one_that_was_asked_for()
    {
        Assert.SkipUnless(Applies, "the runtime writes a jitdump on Linux and macOS");
        // After the stop failed, the app pointed the variable at another directory, where a file of that name is.
        var (a, b) = RunChild("moved");
        Assert.Empty(Directory.GetFiles(a, "jit-*.dump"));
        Assert.Single(Directory.GetFiles(b, "jit-*.dump"));
    }

    [Fact]
    public void ClrCodeMap_leaves_no_ProcessExit_handler_that_holds_its_assembly_after_Release()
    {
        Assert.SkipUnless(Applies, "the runtime writes a jitdump on Linux and macOS");
        // An app may load dotnet-pprof into a context of its own and unload it: a handler left on ProcessExit would
        // hold the assembly for the rest of the process. Only ClrCodeMap's handler is meant: Acquire and Release, not a
        // whole recording (Pprof.Start keeps handlers of its own). The child has the process-wide jitdump to itself.
        RunChild("unload");
    }
}

/// <summary>The child side of <see cref="JitDumpAtExitTests"/>: does nothing unless that started it.</summary>
public sealed class JitDumpAtExitChild
{
    internal const string ScenarioVariable = "DOTNET_PPROF_TEST_EXIT_SCENARIO";
    internal const string DirectoryVariable = "DOTNET_PPROF_TEST_EXIT_DIRECTORY";

    [Fact]
    public void Scenario()
    {
        var scenario = Environment.GetEnvironmentVariable(ScenarioVariable);
        Assert.SkipWhen(string.IsNullOrEmpty(scenario), "runs in the child process of JitDumpAtExitTests only");
        var dir = Environment.GetEnvironmentVariable(DirectoryVariable)!;
        if (scenario == "unload")
        {
            var context = LoadAndRecord(Path.Combine(dir, "copy"));
            for (var i = 0; i < 20 && context.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            Assert.False(context.IsAlive, "the context with dotnet-pprof was not unloaded after a recording");
            File.WriteAllText(Path.Combine(dir, "reached"), "kept");
            return;
        }

        var mine = Path.Combine(dir, "a", $"jit-{Environment.ProcessId}.dump");
        ClrCodeMap.Acquire();
        Assert.Equal(mine, ClrCodeMap.JitDumpPath);
        // The stop cannot be sent: the file stays, and no recording follows.
        RuntimeClient.OpenHook = () => throw new SocketException((int)SocketError.TooManyOpenSockets);
        ClrCodeMap.Release();
        RuntimeClient.OpenHook = null;
        Assert.True(File.Exists(mine));
        Assert.True(ClrCodeMap.WatchesTheEnd);
        if (scenario == "moved")
        {
            var other = Path.Combine(dir, "b");
            File.WriteAllText(Path.Combine(other, Path.GetFileName(mine)), "not a jitdump of dotnet-pprof");
            Environment.SetEnvironmentVariable("DOTNET_PerfMapJitDumpPath", other);
            Assert.Equal(mine, ClrCodeMap.JitDumpPath);
        }
        File.WriteAllText(Path.Combine(dir, "reached"), "kept");
        // The process ends when the runner returns from Main: ProcessExit, with no recording.
    }

    /// <summary>In a method of its own, so that nothing of the context stays on the stack of the caller.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference LoadAndRecord(string copy)
    {
        // A copy of the assembly: the one of the tests is loaded in the default context already.
        Directory.CreateDirectory(copy);
        var source = typeof(ClrCodeMap).Assembly.Location;
        var path = Path.Combine(copy, Path.GetFileName(source));
        File.Copy(source, path);
        var context = new AssemblyLoadContext("dotnet-pprof, to unload", isCollectible: true);
        var map = context.LoadFromAssemblyPath(path).GetType(typeof(ClrCodeMap).FullName!, throwOnError: true)!;
        const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        map.GetMethod(nameof(ClrCodeMap.Acquire), Static)!.Invoke(null, null);
        Assert.True((bool)map.GetProperty(nameof(ClrCodeMap.WatchesTheEnd), Static)!.GetValue(null)!);
        map.GetMethod(nameof(ClrCodeMap.Release), Static)!.Invoke(null, null);
        Assert.False((bool)map.GetProperty(nameof(ClrCodeMap.WatchesTheEnd), Static)!.GetValue(null)!);
        context.Unload();
        return new WeakReference(context);
    }
}
