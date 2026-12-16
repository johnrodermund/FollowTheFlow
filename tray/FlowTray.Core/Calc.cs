using System.Globalization;

namespace FlowTray.Core;

/// <summary>Where a limit's current pace leads. Exactly one of FullAt and AtReset is set.</summary>
public sealed record Pace(double PerHour, long? FullAt, double? AtReset);

/// <summary>One project's live sessions and their time summed.</summary>
public sealed record ProjectGroup(string Project, List<Card> Cards, Bucket Spent);

/// <summary>One share of a session's active time: its kind (model, tool, agentModel, agentTool, agents, you), milliseconds and whole percent.</summary>
public sealed record Share(string Kind, double Ms, int Pct);

/// <summary>Steps done, all steps, and the index of the one in progress.</summary>
public sealed record Steps(int Done, int Total, int? Current);

public enum Light { Idle, Working, NeedsYou, Warning }

/// <summary>The same sums the add-on's pane does, so both show the same figures.</summary>
public static class Calc
{
    public const string Prompt = "permission prompt";
    public static readonly string[] Phases = ["model", "tool", "agents", "you", "idle"];

    const long Hour = 3_600_000;
    const long PaceMinSpanMs = 10 * 60_000;

    /// <summary>Milliseconds per phase, the running phase counted up to now.</summary>
    public static Bucket Spent(Card c, long now)
    {
        double of(string phase) =>
            c.Spent.GetValueOrDefault(phase) + (c.Phase == phase ? Math.Max(0, now - c.Since) : 0);
        var work = WorkOf(c, now);
        return new Bucket
        {
            Model = of("model"), Tool = of("tool"), Agents = of("agents"), You = of("you"), Idle = of("idle"),
            AgentModel = work?.Model ?? 0, AgentTool = work?.Tool ?? 0,
        };
    }

    /// <summary>
    /// Active time in shares, in display order, those under half a percent left
    /// out; null with no activity. The time spent waiting on background agents
    /// is divided as their own work was, between the model and tools; where no
    /// agent work was recorded (before add-on 0.7) it stays one "agents" share.
    /// </summary>
    public static List<Share>? Shares(Bucket b)
    {
        var act = b.Active;
        if (act <= 0) return null;
        var work = b.AgentModel + b.AgentTool;
        var parts = new List<(string, double)> { ("model", b.Model), ("tool", b.Tool) };
        if (work > 0) parts.AddRange([("agentModel", b.Agents * b.AgentModel / work), ("agentTool", b.Agents * b.AgentTool / work)]);
        else parts.Add(("agents", b.Agents));
        parts.Add(("you", b.You));
        return parts.Select(x => new Share(x.Item1, x.Item2, (int)Math.Round(x.Item2 / act * 100))).Where(x => x.Pct > 0).ToList();
    }

    public static string ShareName(string kind) => kind switch
    {
        "model" => "LLM",
        "tool" => "Tools",
        "agentModel" => "Agent LLM",
        "agentTool" => "Agent tools",
        "agents" => "Agents",
        "you" => "You",
        _ => kind,
    };

    /// <summary>One helper's work up to now: its own time plus its running phase (none between turns).</summary>
    public static AgentWork HelperWork(Helper h, long now)
    {
        var ms = Math.Max(0, now - (h.PhaseSince ?? h.Since));
        var phase = h.Phase ?? "model";
        return new AgentWork
        {
            Model = (h.Spent?.Model ?? 0) + (phase == "model" ? ms : 0),
            Tool = (h.Spent?.Tool ?? 0) + (phase == "tool" ? ms : 0),
        };
    }

    /// <summary>
    /// A session's subagent work up to now: what finished phases added, plus
    /// each running helper's open phase. Null from an add-on before 0.7.
    /// </summary>
    public static AgentWork? WorkOf(Card c, long now)
    {
        if (c.AgentWork is null && c.Helpers.All(h => h.Phase is null)) return null;
        var w = new AgentWork { Model = c.AgentWork?.Model ?? 0, Tool = c.AgentWork?.Tool ?? 0 };
        foreach (var h in c.Helpers)
        {
            var ms = Math.Max(0, now - (h.PhaseSince ?? h.Since));
            if (h.Phase == "tool") w.Tool += ms;
            else if (h.Phase is "model" or null) w.Model += ms;
        }
        return w;
    }

    /// <summary>
    /// Whole percentages of active time (idle left out); null with no activity.
    /// Model and Tool are the main loop's own; Agents is time after its turn
    /// ended while background agents it started kept working.
    /// </summary>
    public static (int Model, int Tool, int Agents, int You)? Split(Bucket b)
    {
        var act = b.Active;
        if (act <= 0) return null;
        int p(double ms) => (int)Math.Round(ms / act * 100);
        return (p(b.Model), p(b.Tool), p(b.Agents), p(b.You));
    }

    /// <summary>The newest limit readings any session holds: the limits are the account's.</summary>
    public static Card? LatestLimits(IEnumerable<Card> cards) =>
        cards.Where(c => c.Limits.Count > 0 && c.MeasuredAt is not null).OrderByDescending(c => c.MeasuredAt).FirstOrDefault();

    /// <summary>Every reading of one limit, from the sessions and the app's own trail, oldest first.</summary>
    public static List<Sample> Trail(IEnumerable<Card> cards, IEnumerable<Sample> kept, string kind)
    {
        var all = cards.SelectMany(c => c.Burn?.GetValueOrDefault(kind) ?? []).Concat(kept).OrderBy(s => s.At).ToList();
        // the same reading often sits in several sessions
        return all.Where((s, i) => i == 0 || s.At != all[i - 1].At || s.Pct != all[i - 1].Pct).ToList();
    }

    /// <summary>
    /// How fast a limit fills: percent per hour over the last hour of use (six
    /// hours for the weekly one). Readings from before the window last reset
    /// are left out. Null without ten minutes of rising readings, or once the
    /// newest reading is older than that span.
    /// </summary>
    public static Pace? PaceOf(IReadOnlyList<Sample> trail, Limit limit, long now)
    {
        var span = limit.Kind == "five_hour" ? Hour : 6 * Hour;
        var start = 0;
        for (var i = trail.Count - 1; i > 0; i--)
        {
            if (trail[i].Pct < trail[i - 1].Pct) { start = i; break; } // the window reset here
        }
        if (trail.Count == 0) return null;
        var last = trail[^1];
        if (now - last.At > span) return null;
        Sample? first = null;
        for (var i = start; i < trail.Count; i++)
        {
            if (trail[i].At >= last.At - span) { first = trail[i]; break; }
        }
        if (first is null || last.At - first.At < PaceMinSpanMs || last.Pct <= first.Pct) return null;
        var perMs = (last.Pct - first.Pct) / (last.At - first.At);
        var fullAt = last.At + (100 - last.Pct) / perMs;
        var reset = ParseTime(limit.ResetsAt);
        if (reset is null || fullAt < reset) return new Pace(perMs * Hour, (long)fullAt, null);
        return new Pace(perMs * Hour, null, Math.Min(100, last.Pct + perMs * (reset.Value - last.At)));
    }

    public static long? ParseTime(string? iso) =>
        DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
            ? d.ToUnixTimeMilliseconds()
            : null;

    /// <summary>Low memory: under 2 GB or 10% free.</summary>
    public static bool IsRamLow(RamInfo? r) => r is not null && r.FreeMB < Math.Max(2048, r.TotalMB * 0.1);

    public static double? RamOf(RamInfo? r, Card c) =>
        r is not null && c.Pid is not null && r.PerPid.TryGetValue(c.Pid, out var mb) ? mb : null;

    /// <summary>When memory is low: the biggest session that is not working right now, else the biggest.</summary>
    public static string? RamAdvice(RamInfo? r, IReadOnlyList<Card> cards)
    {
        if (!IsRamLow(r)) return null;
        var sized = cards.Select(c => (c, mb: RamOf(r, c) ?? 0)).Where(x => x.mb > 0).OrderByDescending(x => x.mb).ToList();
        var quiet = sized.Where(x => x.c.Phase is "idle" or "you").Select(x => ((Card c, double mb)?)x).FirstOrDefault();
        var pick = quiet ?? (sized.Count > 0 ? sized[0] : null);
        var text = $"Memory low: {Fmt.Gb(r!.FreeMB)} free";
        if (pick is null) return text;
        var state = quiet is null ? "busy" : pick.Value.c.Phase == "idle" ? "idle" : "waiting on you";
        return $"{text}. Consider closing {pick.Value.c.Project} ({Fmt.Gb(pick.Value.mb)}, {state})";
    }

    /// <summary>Local date as YYYY-MM-DD, `back` days before `today`.</summary>
    public static string DayKey(DateTime today, int back = 0) =>
        today.AddDays(-back).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Totals over the last `days` days, and each project's own totals, busiest first.</summary>
    public static (Bucket Total, List<(string Project, Bucket Sum)> Projects) SumHistory(
        Dictionary<string, Dictionary<string, Bucket>> history, DateTime today, int days)
    {
        var total = new Bucket();
        var by = new Dictionary<string, Bucket>();
        for (var back = 0; back < days; back++)
        {
            if (!history.TryGetValue(DayKey(today, back), out var day)) continue;
            foreach (var (project, b) in day)
            {
                total.Add(b);
                if (!by.TryGetValue(project, out var sum)) by[project] = sum = new Bucket();
                sum.Add(b);
            }
        }
        var projects = by.Where(x => x.Value.Active > 0 || x.Value.CostUsd > 0)
            .OrderByDescending(x => x.Value.Active).Select(x => (x.Key, x.Value)).ToList();
        return (total, projects);
    }

    /// <summary>One day's total across projects; empty when nothing was saved.</summary>
    public static Bucket DayTotal(Dictionary<string, Dictionary<string, Bucket>> history, string day)
    {
        var total = new Bucket();
        if (history.TryGetValue(day, out var d)) foreach (var b in d.Values) total.Add(b);
        return total;
    }

    /// <summary>Sessions by project: a project with someone waiting first, then by name. Card order kept within.</summary>
    public static List<ProjectGroup> Groups(IReadOnlyList<Card> cards, long now) =>
        cards.GroupBy(c => c.Project, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var spent = new Bucket();
                foreach (var c in g) spent.Add(Spent(c, now));
                return new ProjectGroup(g.First().Project, g.ToList(), spent);
            })
            .OrderBy(g => g.Cards.Any(c => c.Phase == "you") ? 0 : 1)
            .ThenBy(g => g.Project, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>A session's task list as counts and where it stands; null with no tasks.</summary>
    public static Steps? StepsOf(Card c)
    {
        if (c.Tasks.Count == 0) return null;
        var cur = c.Tasks.FindIndex(t => t.Status == "in_progress");
        return new Steps(c.Tasks.Count(t => t.Status == "completed"), c.Tasks.Count, cur < 0 ? null : cur);
    }

    /// <summary>A short name for a session: its model ("Opus 5.5"), numbered when its project has several (index -1: alone).</summary>
    public static string Label(Card c, int indexInGroup)
    {
        var m = c.Model;
        var tag = m.IndexOf('[');
        if (tag > 0) m = m[..tag]; // "claude-opus-5-5[1m]": the context-size tag is not part of the name
        if (m.StartsWith("claude-", StringComparison.OrdinalIgnoreCase))
        {
            var parts = m[7..].Split('-');
            var family = parts[0].Length > 0 ? char.ToUpperInvariant(parts[0][0]) + parts[0][1..] : parts[0];
            var version = string.Join('.', parts.Skip(1).TakeWhile(p => p.All(char.IsDigit) && p.Length <= 2));
            m = version.Length > 0 ? $"{family} {version}" : family;
        }
        if (m.Length == 0) m = "session";
        return indexInGroup < 0 ? m : $"{m} #{indexInGroup + 1}";
    }

    /// <summary>A saved order of keys made whole: unknown and repeated keys dropped, missing ones added in default order.</summary>
    public static List<string> Order(IEnumerable<string>? saved, string[] all)
    {
        var order = (saved ?? []).Where(all.Contains).Distinct().ToList();
        order.AddRange(all.Where(k => !order.Contains(k)));
        return order;
    }

    /// <summary>The tray icon's colour: someone waiting beats a warning beats working.</summary>
    public static Light LightOf(IReadOnlyList<Card> cards, bool hasWarning)
    {
        if (cards.Any(c => c.Phase == "you")) return Light.NeedsYou;
        if (hasWarning) return Light.Warning;
        return cards.Any(c => c.Phase is "model" or "tool" or "agents") ? Light.Working : Light.Idle;
    }
}

public static class Area
{
    /// <summary>
    /// Whether two windows, each as left, top, right, bottom, lie over one
    /// another by more than `edge` pixels. A window's rectangle reaches a few
    /// pixels past what is drawn, so two windows side by side do not overlap.
    /// </summary>
    public static bool Overlaps((int L, int T, int R, int B) a, (int L, int T, int R, int B) b, int edge = 8) =>
        a.L < b.R - edge && b.L + edge < a.R && a.T < b.B - edge && b.T + edge < a.B;

    /// <summary>Whether a point lies in one of the screens' work areas (left, top, right, bottom), not just the box around them all.</summary>
    public static bool OnAnyScreen(double x, double y, IEnumerable<(double L, double T, double R, double B)> screens) =>
        screens.Any(s => x >= s.L && x < s.R && y >= s.T && y < s.B);
}

public static class Fmt
{
    public static string Mins(double ms)
    {
        var m = (long)Math.Round(ms / 60_000);
        return m >= 60 ? $"{m / 60}h{m % 60:00}" : $"{m}m";
    }

    /// <summary>A wait's length: seconds under a minute, else as Mins.</summary>
    public static string Brief(double ms) => ms < 60_000 ? $"{Math.Round(ms / 1000)}s" : Mins(ms);

    public static string Gb(double mb) =>
        mb >= 1024 ? (mb / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " GB" : $"{Math.Round(mb)} MB";

    /// <summary>A token count, short: 850, 108k, 1.5M.</summary>
    public static string Tokens(double n) =>
        n >= 1_000_000 ? (n / 1_000_000).ToString("0.#", CultureInfo.InvariantCulture) + "M"
        : n >= 1000 ? $"{Math.Round(n / 1000)}k"
        : $"{Math.Round(n)}";

    /// <summary>A clock time today, or with the weekday when on another day.</summary>
    public static string Clock(long epochMs, DateTime now)
    {
        var d = DateTimeOffset.FromUnixTimeMilliseconds(epochMs).LocalDateTime;
        return d.Date == now.Date ? d.ToString("HH:mm") : d.ToString("ddd HH:mm", CultureInfo.InvariantCulture);
    }

    public static string LimitName(string kind) => kind switch
    {
        "five_hour" => "5-hour",
        "seven_day" => "Weekly",
        _ => kind,
    };

    public static string PaceRate(string kind, double perHour) =>
        kind == "seven_day" ? $"+{Math.Round(perHour * 24)}%/day" : $"+{Math.Round(perHour)}%/h";

    public static string Plural(double n, string word) => $"{n:0} {word}{(Math.Round(n) == 1 ? "" : "s")}";
}
