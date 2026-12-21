using System.Globalization;

namespace DotNetPprof.Proto;

/// <summary>Counts the frames of a profile that have a function name and those that have none, by where their code is.</summary>
internal sealed class FrameNames
{
    private readonly Dictionary<string, long> _unnamed = [];
    private long _total;

    /// <summary>Counts a frame of <paramref name="samples"/> samples; <paramref name="unnamed"/> is what it shows as when it has no name, else null.</summary>
    public void Count(string? unnamed, long samples = 1)
    {
        _total += samples;
        if (unnamed is not null) _unnamed[unnamed] = _unnamed.GetValueOrDefault(unnamed) + samples;
    }

    /// <summary>Puts the share without a name into the quality of <paramref name="b"/>.</summary>
    public void AddTo(ProfileBuilder b, string reason, bool degrades, string commentPrefix = "dotnet-pprof: ")
    {
        if (_total == 0 || b.Quality is null) return;
        var ratio = (double)_unnamed.Values.Sum() / _total;
        b.Quality.UnnamedRatio = ratio;
        if (ratio == 0) return;
        var top = _unnamed.OrderByDescending(u => u.Value).Take(3).Select(u => u.Key);
        b.AddIssue(QualityIssueKind.NamesMissing, string.Create(CultureInfo.InvariantCulture,
            $"{ratio * 100:0.##} % of the frames have no function name (most: {string.Join(", ", top)}): {reason}"), degrades, commentPrefix);
    }
}
