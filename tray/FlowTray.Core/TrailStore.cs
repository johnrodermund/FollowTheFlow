using System.Text.Json;

namespace FlowTray.Core;

/// <summary>
/// The app's own trail of plan-limit readings. A session's trail goes when the
/// session closes; this one stays, so the pace survives a restart of either.
/// </summary>
public sealed class TrailStore
{
    public const long KeepMs = 24 * 3_600_000L;
    const long EveryMs = 5 * 60_000;
    const int Max = 400;

    readonly string? _path;
    Dictionary<string, List<Sample>> _trail = new();

    /// <param name="path">Where to keep it; null keeps it in memory only.</param>
    public TrailStore(string? path)
    {
        _path = path;
        if (path is null || !File.Exists(path)) return;
        try
        {
            _trail = JsonSerializer.Deserialize<Dictionary<string, List<Sample>>>(File.ReadAllText(path)) ?? new();
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            _trail = new(); // unreadable: start a new trail
        }
    }

    public IReadOnlyList<Sample> Of(string kind) => _trail.TryGetValue(kind, out var list) ? list : [];

    /// <summary>
    /// Adds the reading when the percentage moved or five minutes passed. A
    /// falling percentage means the window reset: what came before is dropped.
    /// </summary>
    public void Note(IEnumerable<Limit> limits, long measuredAt, long now)
    {
        var changed = false;
        foreach (var l in limits)
        {
            if (!_trail.TryGetValue(l.Kind, out var list)) _trail[l.Kind] = list = new();
            var last = list.Count > 0 ? list[^1] : null;
            if (last is not null && measuredAt <= last.At) continue; // already have this reading
            if (last is not null && l.PercentUsed < last.Pct) { list.Clear(); last = null; }
            if (last is null || last.Pct != l.PercentUsed || measuredAt - last.At >= EveryMs)
            {
                list.Add(new Sample { At = measuredAt, Pct = l.PercentUsed });
                changed = true;
            }
            var before = list.Count;
            list.RemoveAll(s => now - s.At > KeepMs);
            if (list.Count > Max) list.RemoveRange(0, list.Count - Max);
            changed |= list.Count != before;
        }
        if (changed) Save();
    }

    void Save()
    {
        if (_path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(_trail));
        }
        catch (IOException)
        {
            // kept in memory; the next reading tries again
        }
    }
}
