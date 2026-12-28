using System.Globalization;
using System.Reflection;
using BenchmarkDotNet.Analysers;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Exporters;
using BenchmarkDotNet.Loggers;
using BenchmarkDotNet.Parameters;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Validators;

namespace DotNetPprof.BenchmarkDotNet;

/// <summary>
/// The BenchmarkDotNet counterpart of <c>go test -bench . -memprofile mem.out -mutexprofile mutex.out</c>:
/// writes one pprof file per benchmark and profile kind into the artifacts folder.
/// <code>
/// [PprofDiagnoser]                    // allocs
/// [PprofDiagnoser(Mutex = true)]      // allocs + mutex
/// public class MyBenchmarks { ... }
/// </code>
/// There is no cpu profile: a benchmark runs in another process, where only the runtime's sampler can look, and that
/// one misplaces the time of short functions, which is what a benchmark is made of.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Assembly)]
public sealed class PprofDiagnoserAttribute : Attribute, IConfigSource
{
    public bool Wall { get; init; }
    public bool Allocs { get; init; } = true;
    public bool Mutex { get; init; }

    public IConfig Config => ManualConfig.CreateEmpty().AddDiagnoser(new PprofDiagnoser(Kinds()));

    private ProfileKind[] Kinds()
    {
        var kinds = new List<ProfileKind>();
        if (Wall) kinds.Add(ProfileKind.Wall);
        if (Allocs) kinds.Add(ProfileKind.Allocs);
        if (Mutex) kinds.Add(ProfileKind.Mutex);
        return kinds.ToArray();
    }
}

public sealed class PprofDiagnoser(IReadOnlyCollection<ProfileKind> kinds) : IDiagnoser
{
    private readonly ProfileKind[] _kinds = kinds.Count == 0 ? [ProfileKind.Allocs]
        : kinds.Contains(ProfileKind.Cpu) ? throw new ArgumentException(
            "There is no cpu profile of a benchmark: only the .NET runtime's sampler can record its process, and that one misplaces the time of short functions. " +
            "Run the same code in a loop in an app of its own, between Pprof.Start and Stop.", nameof(kinds))
        : kinds.Distinct().ToArray();
    private readonly List<(string Benchmark, ProfileKind Kind, string Path, RecordingQuality? Quality)> _written = [];
    private readonly List<string> _errors = [];
    // What degrades the profiles, and the profiles each message is about: the same one for every benchmark is said once.
    private readonly List<(string Message, List<string> Profiles)> _degraded = [];
    private ProfileRecording? _recording;

    public IEnumerable<string> Ids => ["PprofDiagnoser"];
    public IEnumerable<IExporter> Exporters => [];
    public IEnumerable<IAnalyser> Analysers => [];

    // An extra run only for profiling: the measured results are not affected by the EventPipe overhead.
    public RunMode GetRunMode(BenchmarkCase benchmarkCase) => RunMode.ExtraRun;

    // The benchmark process must wait until the session runs, so the first iterations are not missed.
    public bool RequiresBlockingAcknowledgments(BenchmarkCase benchmarkCase) => true;

    public void Handle(HostSignal signal, DiagnoserActionParameters parameters)
    {
        switch (signal)
        {
            // Only the actual workload iterations, like go test -cpuprofile (no jitting / pilot / warmup).
            case HostSignal.BeforeActualRun:
                try
                {
                    // The benchmark runs in another process. Its wall profile is degraded (RuntimeSampler), and the list of the run says so.
                    _recording = ProfileRecording.Start(_kinds, parameters.Process.Id);
                    _recording.Benchmark = true;
                }
                catch (Exception e)
                {
                    Lost(parameters, $"could not start: {e.Message}");
                }
                break;

            case HostSignal.AfterActualRun when _recording is not null:
                var recording = _recording;
                _recording = null;
                try
                {
                    var (profiles, errors) = recording.StopPartial(System.Diagnostics.Stopwatch.GetTimestamp());
                    Save(parameters.BenchmarkCase.DisplayInfo, OutputDirectory(parameters), FileName(parameters.BenchmarkCase), profiles, errors);
                }
                catch (Exception e)
                {
                    Lost(parameters, $"could not stop: {e.Message}");
                }
                break;

            // The benchmark process ended without the end of its run (it crashed, or was killed).
            case HostSignal.AfterProcessExit when _recording is not null:
                _recording.Abort();
                _recording = null;
                Lost(parameters, "the benchmark process ended before its run did");
                break;
        }
    }

    private static string OutputDirectory(DiagnoserActionParameters parameters) => Path.Combine(parameters.Config.ArtifactsPath, "pprof");

    private static string FilePath(string directory, string name, ProfileKind kind) =>
        Path.Combine(directory, $"{name}.{kind.ToString().ToLowerInvariant()}.pb.gz");

    /// <summary>No profile of this benchmark: says why, and deletes the ones of an earlier run (the names are the same every run).</summary>
    private void Lost(DiagnoserActionParameters parameters, string reason)
    {
        var benchmark = parameters.BenchmarkCase.DisplayInfo;
        _errors.Add($"{benchmark}: {reason}");
        foreach (var kind in _kinds)
        {
            var path = FilePath(OutputDirectory(parameters), FileName(parameters.BenchmarkCase), kind);
            ReportStale(benchmark, path, ProfileFile.DeleteStale(path));
        }
    }

    private void ReportStale(string benchmark, string path, Exception? stale)
    {
        if (stale is not null) _errors.Add($"{benchmark}: {path} is of an earlier run, not of this one: it could not be deleted ({stale.Message})");
    }

    /// <summary>
    /// Writes each profile on its own, as Pprof.Start does: one that could not be made or written does not take the
    /// others with it, and leaves neither a part of a file nor the file of an earlier run at its path.
    /// </summary>
    internal void Save(string benchmark, string directory, string name,
        IReadOnlyDictionary<ProfileKind, Proto.ProfileBuilder> profiles, IReadOnlyDictionary<ProfileKind, Exception> errors)
    {
        foreach (var kind in _kinds)
        {
            var label = kind.ToString().ToLowerInvariant();
            var path = FilePath(directory, name, kind);
            if (!profiles.TryGetValue(kind, out var profile))
            {
                _errors.Add($"{benchmark}: no {label} profile: {errors.GetValueOrDefault(kind)?.Message ?? "it was not recorded"}");
                ReportStale(benchmark, path, ProfileFile.DeleteStale(path));
                continue;
            }
            profile.AddComment("dotnet-pprof benchmark: " + benchmark); // the file name can have a hash for it
            var (error, stale) = ProfileFile.Write(profile, path);
            if (error is not null)
            {
                _errors.Add($"{benchmark}: could not write the {label} profile to {path}: {error.Message}");
                ReportStale(benchmark, path, stale);
                continue;
            }
            _written.Add((benchmark, kind, path, profile.Quality));
            if (profile.Quality is { Level: QualityLevel.Degraded } quality)
            {
                var message = string.Join("; ", quality.Issues.Where(i => i.Degrades).Select(i => i.Message));
                var same = _degraded.Find(d => d.Message == message);
                if (same.Profiles is null) _degraded.Add(same = (message, []));
                same.Profiles.Add($"{benchmark}: {label}");
            }
        }
    }

    public IEnumerable<Metric> ProcessResults(DiagnoserResults results) => [];

    public void DisplayResults(ILogger logger)
    {
        if (_written.Count == 0 && _errors.Count == 0) return;
        logger.WriteLineHeader("// * pprof profiles *");
        // Each profile with its quality, so a profile that cannot be compared (DEGRADED) or holds few samples shows.
        foreach (var (benchmark, kind, path, quality) in _written)
        {
            var line = $"{benchmark}: {kind.ToString().ToLowerInvariant()} [{quality?.Summary() ?? "quality unknown"}]: go tool pprof -http=: \"{path}\"";
            if (quality is { Level: QualityLevel.Degraded }) logger.WriteLineHint(line);
            else logger.WriteLineInfo(line);
        }
        foreach (var line in DegradedLines())
            logger.WriteLineHint(line);
        foreach (var error in _errors)
            logger.WriteLineError(error);
    }

    /// <summary>Why profiles are degraded: each reason once, with the profiles it is about.</summary>
    internal IEnumerable<string> DegradedLines() => _degraded.Select(d =>
        (d.Profiles.Count == 1 ? $"{d.Profiles[0]}: degraded: " : $"{d.Profiles.Count} profiles are degraded (marked above): ") + d.Message);

    // The file name of each benchmark of this run, unique within the run (see BenchmarkFileNames).
    private readonly Dictionary<BenchmarkCase, string> _names = [];

    public IEnumerable<ValidationError> Validate(ValidationParameters validationParameters)
    {
        var benchmarks = validationParameters.Benchmarks.ToArray();
        var names = BenchmarkFileNames.Assign(benchmarks.Select(NameCase).ToArray());
        for (var i = 0; i < benchmarks.Length; i++) _names[benchmarks[i]] = names[i];
        return [];
    }

    internal string FileName(BenchmarkCase benchmarkCase) =>
        _names.TryGetValue(benchmarkCase, out var name) ? name : _names[benchmarkCase] = BenchmarkFileNames.Assign([NameCase(benchmarkCase)])[0];

    internal static BenchmarkFileNames.Case NameCase(BenchmarkCase benchmarkCase) =>
        new(BaseName(benchmarkCase), benchmarkCase.Job.ResolvedId, Identity(benchmarkCase),
            benchmarkCase.Parameters.Items.Any(IsShortened) || SharesItsName(benchmarkCase.Descriptor.Type));

    /// <summary>Another benchmark class of the assembly has the same name (in another namespace or class), or the type arguments are not in it.</summary>
    private static bool SharesItsName(Type type)
    {
        if (type.IsGenericType) return true;
        Type?[] types;
        try { types = type.Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException e) { types = e.Types; }
        return types.Any(t => t is not null && t != type && t.Name.Equals(type.Name, StringComparison.OrdinalIgnoreCase) && HasBenchmarks(t));

        static bool HasBenchmarks(Type t)
        {
            try { return t.GetMethods().Any(m => m.IsDefined(typeof(BenchmarkAttribute), inherit: true)); }
            catch (Exception) { return true; } // a type that does not load: better a hash too many
        }
    }

    private static string BaseName(BenchmarkCase benchmarkCase)
    {
        var name = $"{benchmarkCase.Descriptor.Type.Name}.{benchmarkCase.Descriptor.WorkloadMethod.Name}";
        if (benchmarkCase.HasParameters)
            name += "-" + benchmarkCase.Parameters.FolderInfo;
        return name;
    }

    // What tells two benchmarks apart: the full type name (namespace, nesting), the method, the parameters, the job.
    private static string Identity(BenchmarkCase benchmarkCase) =>
        $"{benchmarkCase.Descriptor.Type.FullName}.{benchmarkCase.Descriptor.WorkloadMethod.Name}({string.Join(", ", benchmarkCase.Parameters.Items.Select(Whole))})@{benchmarkCase.Job.ResolvedId}";

    // BenchmarkDotNet shows a long value as "xxxxx(...)xxxxx [61]".
    private static bool IsShortened(ParameterInstance parameter) => parameter.ToDisplayText().Contains("(...)", StringComparison.Ordinal);

    /// <summary>
    /// The parameter in full, not as it is displayed: its value as text, and the source code BenchmarkDotNet generates for it,
    /// which is a literal, or the source of the values and the index in it (an array or an object says little as text).
    /// </summary>
    private static string Whole(ParameterInstance parameter)
    {
        string? text, code = null;
        // The text is code of the app: a value that has none (it throws) must not end the run.
        try { text = parameter.Value is IFormattable value ? value.ToString(null, CultureInfo.InvariantCulture) : parameter.Value?.ToString(); }
        catch (Exception) { text = parameter.Value?.GetType().FullName; }
        // Not every value has source code (the in-process toolchains need none): the text has to do then.
        try { code = parameter.ToSourceCode(); }
        catch (Exception) { }
        return $"{parameter.Name}={text}|{code}";
    }
}
