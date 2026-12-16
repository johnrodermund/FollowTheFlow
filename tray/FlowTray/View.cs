using FlowTray.Core;

namespace FlowTray;

public sealed record LimitView(Limit Limit, Pace? Pace);

/// <summary>One moment's data, worked out once for the tray icon and the window alike.</summary>
public sealed class View
{
    public required Snapshot Snap { get; init; }
    public required long Now { get; init; }
    public required DateTime Today { get; init; }
    public required List<LimitView> Limits { get; init; }
    /// <summary>Set when memory is low.</summary>
    public string? Advice { get; init; }
    /// <summary>Memory per kind of program, from the tray's own scan; null before the first.</summary>
    public IReadOnlyList<(string Kind, double Mb)>? Use { get; init; }
    /// <summary>The add-on's store file was not found.</summary>
    public bool IsMissing { get; init; }

    /// <summary>Only low memory warns: plan limits are shown, not warned about.</summary>
    public bool HasWarning => Advice is not null;
    public Light Light => Calc.LightOf(Snap.Cards, HasWarning);
    public List<Card> NeedYou => Snap.Cards.Where(c => c.Phase == "you").ToList();

    public string Headline
    {
        get
        {
            if (IsMissing) return "Add-on data not found";
            var need = NeedYou;
            if (need.Count > 0)
                return $"{need.Count} need{(need.Count == 1 ? "s" : "")} you: {string.Join(", ", need.Select(c => c.Project))}";
            return $"{Fmt.Plural(Snap.Cards.Count, "session")} · none waiting";
        }
    }

    public static View Build(Snapshot? snap, TrailStore trail, long now, DateTime today, IReadOnlyList<(string Kind, double Mb)>? use = null)
    {
        var s = snap ?? new Snapshot();
        var latest = Calc.LatestLimits(s.Cards);
        if (latest is not null) trail.Note(latest.Limits, latest.MeasuredAt ?? now, now);
        var limits = (latest?.Limits ?? [])
            .Select(l => new LimitView(l, Calc.PaceOf(Calc.Trail(s.Cards, trail.Of(l.Kind), l.Kind), l, now)))
            .ToList();
        return new View
        {
            Snap = s,
            Now = now,
            Today = today,
            Limits = limits,
            Advice = Calc.RamAdvice(s.Ram, s.Cards),
            Use = use,
            IsMissing = snap is null,
        };
    }
}
