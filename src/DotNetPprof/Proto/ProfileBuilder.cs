using System.IO.Compression;

namespace DotNetPprof.Proto;

/// <summary>
/// Builds a pprof profile (github.com/google/pprof/proto/profile.proto) and writes it gzip-compressed.
/// Interns strings, functions and locations so that equal frames share one entry.
/// </summary>
public sealed class ProfileBuilder
{
    private readonly List<string> _strings = [""];
    private readonly Dictionary<string, long> _stringIndex = new() { [""] = 0 };

    private readonly List<(long Type, long Unit)> _sampleTypes = [];
    private readonly List<SampleEntry> _samples = [];
    private readonly Dictionary<SampleKey, SampleEntry> _sampleIndex = new();

    // function key: (name, file) -> id. Frames without a source line keep the module as file, so pprof's
    // list command shows them apart from the source (a few samples, mostly in prologs and epilogs).
    private readonly Dictionary<(string Name, string File), ulong> _functionIndex = new();
    private readonly List<(ulong Id, long Name, long SystemName, long File)> _functions = [];

    // one location per function and line (no addresses: the runtime gives us resolved names)
    private readonly Dictionary<(ulong FunctionId, long Line), ulong> _locationByFunction = new();
    private readonly List<(ulong Id, ulong FunctionId, long Line, ulong MappingId, ulong Address)> _locations = [];

    // Mappings of native code (the OS sampler). Without any, one "[dotnet]" mapping holds every location.
    private readonly List<(ulong Id, ulong Start, ulong Limit, ulong Offset, long File, long BuildId)> _mappings = [];

    private (long Type, long Unit)? _periodType;
    private long _period;
    private long _timeNanos;
    private long _durationNanos;
    private readonly List<long> _comments = [];

    /// <summary>Adds a value that every sample has. All of them come before the first sample.</summary>
    /// <exception cref="InvalidOperationException">A sample was already added: it has no value of this type, and pprof refuses such a profile.</exception>
    public ProfileBuilder AddSampleType(string type, string unit)
    {
        if (_samples.Count != 0) throw new InvalidOperationException("Sample types cannot be added after the first sample.");
        _sampleTypes.Add((Intern(type), Intern(unit)));
        return this;
    }

    public ProfileBuilder SetPeriod(string type, string unit, long period)
    {
        _periodType = (Intern(type), Intern(unit));
        _period = period;
        return this;
    }

    public ProfileBuilder SetTime(DateTimeOffset start, TimeSpan duration)
    {
        _timeNanos = (start - DateTimeOffset.UnixEpoch).Ticks * 100;
        _durationNanos = duration.Ticks * 100;
        if (Quality is not null) Quality.Duration = duration;
        return this;
    }

    /// <summary>
    /// How far the profile can be trusted, for the profiles dotnet-pprof records (<see cref="PprofCollector"/>);
    /// null for a profile built by hand.
    /// </summary>
    public RecordingQuality? Quality { get; private set; }

    /// <summary>Less CPU time than this share of one core, and the cpu profile says so: a profile of an app without load is mostly the runtime's own work.</summary>
    internal const double LittleCpu = 0.25;

    /// <summary>After the samples and the time: says so when a cpu profile (its second value is the CPU time) has little to show.</summary>
    internal void NoteLittleCpu()
    {
        if (Quality is null || _durationNanos <= 0) return;
        var cpu = _samples.Sum(s => s.Values[1]);
        if (cpu >= _durationNanos * LittleCpu) return;
        Quality.Hint = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"the app used only {cpu / 1e9:0.00} s of CPU time in {_durationNanos / 1e9:0.0} s, so this profile shows mostly the .NET runtime itself. ") +
            "Record while the app does the work that is slow (for a web app: send requests during the recording). If it is slow but uses no CPU, it waits: record a wall profile";
        AddComment("dotnet-pprof: " + Quality.Hint);
    }

    /// <summary>Stacks cut at the runtime's depth limit (EventPipe profiles).</summary>
    internal long TruncatedStacks { get; set; }

    /// <summary>The frames of the profile's stacks, one per frame and sample, and which code had no name for them.</summary>
    internal FrameNames Names { get; } = new();

    /// <summary>Starts the quality record of a profile dotnet-pprof makes.</summary>
    internal ProfileBuilder WithQuality(ProfileSource source)
    {
        Quality = new RecordingQuality(source) { Duration = TimeSpan.FromTicks(_durationNanos / 100) };
        return this;
    }

    /// <summary>An issue of the profile's quality, also written as a comment, so the file and the API say the same.</summary>
    internal ProfileBuilder AddIssue(QualityIssueKind kind, string message, bool degrades, string commentPrefix = "dotnet-pprof: ")
    {
        Quality?.Add(new QualityIssue(kind, message, degrades));
        return AddComment(commentPrefix + message);
    }

    internal ProfileBuilder AddIssue(QualityIssue issue, string commentPrefix = "dotnet-pprof: ") =>
        AddIssue(issue.Kind, issue.Message, issue.Degrades, commentPrefix);

    public ProfileBuilder AddComment(string comment)
    {
        _comments.Add(Intern(comment));
        return this;
    }

    /// <summary>Returns the location id for a frame. Call it leaf first when you build a stack.</summary>
    /// <param name="functionName">The name pprof shows and matches (top, list, -focus).</param>
    /// <param name="fileName">Source file of the frame, empty if unknown.</param>
    /// <param name="line">Source line of the frame, 0 if unknown.</param>
    /// <param name="systemName">The full name, e.g. with the parameter types. The first one seen is kept.</param>
    public ulong Location(string functionName, string fileName = "", long line = 0, string? systemName = null)
    {
        var fid = Function(functionName, fileName, systemName);
        if (!_locationByFunction.TryGetValue((fid, line), out var lid))
        {
            lid = (ulong)_locations.Count + 1;
            _locationByFunction[(fid, line)] = lid;
            _locations.Add((lid, fid, line, 1, 0));
        }
        return lid;
    }

    /// <summary>Adds a mapping of native code (an executable, a library, a memfd) and returns its id.</summary>
    internal ulong AddMapping(ulong start, ulong limit, ulong fileOffset, string file, string? buildId)
    {
        var id = (ulong)_mappings.Count + 1;
        _mappings.Add((id, start, limit, fileOffset, Intern(file), buildId is null ? 0 : Intern(buildId)));
        return id;
    }

    /// <summary>
    /// A new location at a machine address, for profiles of native code: pprof keeps the address, so
    /// -addresses and -disasm work. The caller deduplicates addresses. A mapping id of 0 means "unknown".
    /// </summary>
    internal ulong AddressLocation(ulong mappingId, ulong address, string functionName, string systemName, string fileName,
        long line = 0)
    {
        var fid = Function(functionName, fileName, systemName);
        var lid = (ulong)_locations.Count + 1;
        _locations.Add((lid, fid, line, mappingId, address));
        return lid;
    }

    private ulong Function(string name, string file, string? systemName)
    {
        if (!_functionIndex.TryGetValue((name, file), out var fid))
        {
            fid = (ulong)_functions.Count + 1;
            _functionIndex[(name, file)] = fid;
            _functions.Add((fid, Intern(name), Intern(systemName ?? name), Intern(file)));
        }
        return fid;
    }

    /// <summary>
    /// Adds values to the sample for this stack (leaf first) and label set.
    /// A sample with the same stack and the same labels is merged, which keeps the profile small.
    /// </summary>
    public void AddSample(ulong[] stack, long[] values, IReadOnlyList<(string Key, string? Str, long Num)>? labels = null)
    {
        if (_sampleTypes.Count == 0) throw new InvalidOperationException("Add the sample types (AddSampleType) before the first sample.");
        if (values.Length != _sampleTypes.Count)
            throw new ArgumentException($"Expected {_sampleTypes.Count} values, got {values.Length}.", nameof(values));

        var internedLabels = labels is null or { Count: 0 }
            ? []
            : labels.Select(l => (Intern(l.Key), l.Str is null ? 0 : Intern(l.Str), l.Num)).ToArray();

        var key = new SampleKey(stack, internedLabels);
        if (_sampleIndex.TryGetValue(key, out var existing))
        {
            for (var i = 0; i < values.Length; i++) existing.Values[i] += values[i];
            return;
        }
        // pprof refuses the whole profile for one location that is not in it.
        foreach (var id in stack)
            if (id == 0 || id > (ulong)_locations.Count)
                throw new ArgumentException($"{id} is not the id of a location of this profile (Location gives them).", nameof(stack));
        // The caller may reuse its array for the next sample: keep a copy, shared by the key and the sample.
        var owned = (ulong[])stack.Clone();
        var entry = new SampleEntry(owned, (long[])values.Clone(), internedLabels);
        _sampleIndex[new SampleKey(owned, internedLabels)] = entry;
        _samples.Add(entry);
    }

    public int SampleCount => _samples.Count;

    public void WriteGzip(Stream output)
    {
        using var gz = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true);
        var w = new ProtoWriter(gz);
        Write(w);
    }

    public byte[] ToGzipBytes()
    {
        using var ms = new MemoryStream();
        WriteGzip(ms);
        return ms.ToArray();
    }

    private void Write(ProtoWriter w)
    {
        foreach (var (type, unit) in _sampleTypes)
        {
            var m = w.BeginMessage(1);
            w.Int64(1, type);
            w.Int64(2, unit);
            w.EndMessage(m);
        }

        foreach (var s in _samples)
        {
            var m = w.BeginMessage(2);
            w.PackedUInt64(1, s.Stack);
            w.PackedInt64(2, s.Values);
            foreach (var (k, str, num) in s.Labels)
            {
                var l = w.BeginMessage(3);
                w.Int64(1, k);
                if (str != 0) w.Int64(2, str); else w.Int64(3, num);
                w.EndMessage(l);
            }
            w.EndMessage(m);
        }

        if (_mappings.Count == 0)
        {
            // A single mapping marked as already symbolized, so pprof does not try to resolve addresses.
            var m = w.BeginMessage(3);
            w.UInt64(1, 1);
            w.Int64(5, Intern("[dotnet]"));
            w.Bool(7, true); // has_functions
            w.Bool(8, true); // has_filenames
            w.Bool(9, true); // has_line_numbers
            w.EndMessage(m);
        }
        foreach (var (id, start, limit, offset, file, buildId) in _mappings)
        {
            var m = w.BeginMessage(3);
            w.UInt64(1, id);
            w.UInt64(2, start);
            w.UInt64(3, limit);
            w.UInt64(4, offset);
            w.Int64(5, file);
            w.Int64(6, buildId);
            w.Bool(7, true); // has_functions: names are resolved, pprof must not symbolize again
            w.EndMessage(m);
        }

        foreach (var (id, fid, line, mappingId, address) in _locations)
        {
            var m = w.BeginMessage(4);
            w.UInt64(1, id);
            w.UInt64(2, mappingId);
            w.UInt64(3, address);
            var l = w.BeginMessage(4);
            w.UInt64(1, fid);
            if (line != 0) w.Int64(2, line);
            w.EndMessage(l);
            w.EndMessage(m);
        }

        foreach (var (id, name, systemName, file) in _functions)
        {
            var m = w.BeginMessage(5);
            w.UInt64(1, id);
            w.Int64(2, name);
            w.Int64(3, systemName);
            w.Int64(4, file);
            w.EndMessage(m);
        }

        // string_table must be written after every Intern call above.
        foreach (var s in _strings) w.String(6, s);

        if (_timeNanos != 0) w.Int64(9, _timeNanos);
        if (_durationNanos != 0) w.Int64(10, _durationNanos);
        if (_periodType is { } pt)
        {
            var m = w.BeginMessage(11);
            w.Int64(1, pt.Type);
            w.Int64(2, pt.Unit);
            w.EndMessage(m);
        }
        if (_period != 0) w.Int64(12, _period);
        foreach (var c in _comments) w.Int64(13, c);
        w.Flush();
    }

    private long Intern(string s)
    {
        if (_stringIndex.TryGetValue(s, out var i)) return i;
        i = _strings.Count;
        _strings.Add(s);
        _stringIndex[s] = i;
        return i;
    }

    private sealed record SampleEntry(ulong[] Stack, long[] Values, (long Key, long Str, long Num)[] Labels);

    private readonly struct SampleKey(ulong[] stack, (long, long, long)[] labels) : IEquatable<SampleKey>
    {
        private readonly ulong[] _stack = stack;
        private readonly (long, long, long)[] _labels = labels;

        public bool Equals(SampleKey other) =>
            _stack.AsSpan().SequenceEqual(other._stack) && _labels.AsSpan().SequenceEqual(other._labels);

        public override bool Equals(object? obj) => obj is SampleKey k && Equals(k);

        public override int GetHashCode()
        {
            var h = new HashCode();
            foreach (var x in _stack) h.Add(x);
            foreach (var x in _labels) h.Add(x);
            return h.ToHashCode();
        }
    }
}
